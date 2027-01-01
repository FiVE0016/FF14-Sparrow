using System.Diagnostics;
using System.Numerics;

namespace Sparrow;

internal enum Phase { Unknown, Active, Arrived, Failed, Cancelled }

// One journey can span several local graphs. All time values are monotonic milliseconds.
internal sealed partial class RouteSession
{
    private ITerrain terrain;
    private readonly HashSet<(int X, int Y, int Z)> stalls = [];
    private readonly Obstacles? obstacles;
    private IRisk planningCost = ThreatMap.Empty;
    private readonly float tolerance;
    private Planner? planner;
    private Planner? ahead;
    private IRisk? aheadRisk;
    private IRisk? inheritedRisk;
    private Vector3 predictedFrom;
    private int futureHint;
    private long aheadAt;
    private bool prepared;
    private IRisk plannedRisk;
    private long plannedAt, lastProgress, lastCheck;
    private float closest = float.PositiveInfinity;
    private Vector3 origin;
    private int index, failures, stagnant, checkedIndex = -1;
    private Vector3 checkedFrom;
    private bool level;
    private long sampledAt = -1, priorAt = -1;
    private Vector3 sampled, prior;
    private float bestDistance = float.PositiveInfinity;
    private float restartDistance;
    private float lastFailureRange = float.PositiveInfinity;
    private int restarts;
    private readonly bool preview, fixedPath;
    internal Vector3 Goal { get; private set; }
    internal bool Airborne { get; set; }
    internal float InitialDistance { get; }
    internal float Tolerance => tolerance;
    internal TravelMode Mode { get; }
    internal IReadOnlyList<Vector3> Path { get; private set; } = [];
    internal int Index => index;
    internal Phase State { get; private set; } = Phase.Active;
    internal string Status { get; private set; } = "";
    internal int Replans { get; private set; }
    internal bool ReadyPreview { get; private set; }
    internal bool Exposed { get; private set; }
    internal Vector3? Aim { get; private set; }
    // Observations only. No part of path search or steering consumes these.
    internal string Observation = "";
    internal Vector3? BlockedAt;
    internal Vector3? ExpectedLanding => JumpActive ? landing : null;
    internal bool Issue;
#if JOURNAL
    internal string Footing {get;private set;}="未复查";
#endif
    internal void Observe(string text,bool warning=false)
    {
        if(Observation.Length<320)
            Observation=Observation.Length==0?text:Observation+" · "+text;
        Issue|=warning;
    }

    internal RouteSession(ITerrain terrain, Vector3 from, Vector3 to, float tolerance,
        TravelMode mode, IRisk risk, long now, bool preview = false, IReadOnlyList<Vector3>? submitted = null,
        Obstacles? obstacles = null, SpatialExperience? experience = null)
    {
        this.terrain = terrain;
        this.tolerance = tolerance;
        Goal = to;
        Mode = mode;
        this.preview = preview;
        this.obstacles = !preview && submitted == null && mode == TravelMode.Ground ? obstacles : null;
        this.experience = !preview && submitted == null && mode != TravelMode.Ground ? experience : null;
        plannedRisk = risk;
        InitialDistance = restartDistance = Vector3.Distance(from,to);
        if (submitted != null)
        {
            fixedPath = true;
            origin = from;
            Path = submitted.ToArray();
            plannedAt = lastProgress = now;
            Status = "检查指定路线";
        }
        else Plan(from, risk, now, "开始选路");
    }

    private void Plan(Vector3 from, IRisk risk, long now, string reason, Planner? continuation = null)
    {
        hop=Hop.None;
        jumpExit=bankHop=dropHop=false;
        ResetCrossing();
        DropArea();
        origin = from;
        plannedAt = lastProgress = now;
        closest = float.PositiveInfinity;
        plannedRisk = risk;
        inheritedRisk = continuation!=null && Mode!=TravelMode.Ground ? aheadRisk : null;
        Aim = null;
        Path = [];
        index = 0;
        checkedIndex = -1;
        sampledAt = priorAt = -1;
        ahead = null;
        aheadRisk = null;
        prepared = false;
        planningCost = Cost(risk,now);
        planner = continuation ?? new(from, Hint ?? Goal, Mode, Hint.HasValue ? 1f : tolerance, terrain,planningCost,
            terrain is Terrain && obstacles?.Widen(from,now) == true, flightArrival:(Goal,tolerance));
        Status = reason;
    }

    private IRisk Cost(IRisk risk,long now)
    {
        if (obstacles != null) return obstacles.Apply(risk,now,terrain is WaterSurface);
        var cost = experience?.Apply(risk,now) ?? risk;
        return stalls.Count == 0 ? cost : new WithStalls(cost,stalls);
    }

    // Spend a separate, small framework-thread budget near the end of a
    // partial route. Never issue steering from this speculative search.
    private void PrepareNext(IRisk risk,long now)
    {
        if (Mode!=TravelMode.Ground)
        {
            PrepareAir(risk,now);
            return;
        }
        if (guided || fixedPath || preview || Mode != TravelMode.Ground || terrain is not Terrain ||
            Path.Count-index > 3 || Vector3.Distance(Path[^1],Goal) <= tolerance) return;
        if (ahead == null || !ReferenceEquals(aheadRisk,risk) || now-aheadAt > 4500)
        {
            ahead = new(Path[^1],Goal,Mode,tolerance,terrain,Cost(risk,now));
            aheadRisk = risk;
            aheadAt = now;
            prepared = false;
        }
        if (prepared) return;
        var start = Stopwatch.GetTimestamp();
        for (int i = 0; i < 36; i++)
        {
            if (ahead.Advance(1)) { prepared = true; break; }
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= .35) break;
        }
    }

    internal void End(Phase state, string reason)
    {
        DropHints();
        CloseBankReport(reason);
        ResetCrossing();
        hop=Hop.None;
        jumpScene=null;
        DropArea(preview && ReadyPreview);
        State = state;
        Status = reason;
        Aim = null;
        planner = null;
        ahead = null;
        aheadRisk = null;
        planningCost = ThreatMap.Empty;
        stalls.Clear();
    }

    internal void Refresh(Vector3 from, IRisk risk, long now, ITerrain? newTerrain = null)
    {
        if (State != Phase.Active) return;
        if (fixedPath) { End(Phase.Failed, "指定路线已失效，等待重新确认"); return; }
        // Repeated streaming, waterline changes or origin drift used to reset
        // lastProgress on every new planner, even while completely stationary.
        float remaining = Vector3.Distance(from,Goal);
        if (remaining < restartDistance - 1.5f)
        {
            restartDistance = remaining;
            restarts = 0;
        }
        if (++restarts > 6) { End(Phase.Failed, "反复重算仍未接近目标，已停止"); return; }
        Planner? saved=null;
        CloseBankReport("地形或角色状态改变，复核");
        if (newTerrain != null)
        {
            if(newTerrain is WaterSurface && entry!=null)
            {
                if(DropJump)
                {
                    string result=hop==Hop.Align?"起跳前已入水":observedRise>.18f?"已确认跳崖入水":"已入水，未观测到起跳上升";
                    Observe($"{result}，上升 {observedRise:F2} 米，距预期落点 {Flat(from-landing).Length():F1} 米");
                }
                if(swimPlan?.JoinSwim(from,risk)==true) saved=swimPlan;
                Observe(saved!=null?"已入水，接续预查泳道":"已入水，按实际位置复核泳道");
            }
            else if (newTerrain is WaterSurface && terrain is Terrain && Aim is {} heading && checkedIndex == index)
            {
                obstacles?.Report(checkedFrom,heading,Obstruction.WaterEntry,now);
                Observe("入水，记录原地面方向并搜索上岸点",true);
            }
            else if (terrain is WaterSurface && newTerrain is Terrain)
                Observe(ShoreJump?"已确认跳跃上岸，恢复地面路线":"已上岸，恢复原目标地面路线");
            terrain = newTerrain;
            localOnly=false;
            queries=0;
            failures=stagnant=0;
        }
        ++Replans;
        Plan(from, risk, now, "重新选路",saved);
    }

    private void Retry(Vector3 from, IRisk risk, long now, Obstruction cause)
    {
        Observe(cause==Obstruction.Collision?"前方地形检查未通过":"持续未接近路点",true);
        if(TryJump(from,risk,now,true)) return;
        string reason = cause == Obstruction.Collision ? "前路受阻" : "移动受阻";
        if (fixedPath) { End(Phase.Failed, reason + "，指定路线需重新确认"); return; }
        if (index < Path.Count)
        {
            if (obstacles != null && terrain is WaterSurface)
            {
                obstacles.Report(from,Path[index],Obstruction.Shore,now);
                Observe("水面方向受阻，改选上岸路径",true);
            }
            else if (obstacles != null && terrain is Terrain ground)
            {
                if (cause == Obstruction.NoProgress) obstacles.Report(from,Path[index],cause,now);
                else if (ground.BlockedEdge(from,Path[index],out var last))
                {
                    BlockedAt=last;
                    obstacles.Report(last,Path[index],cause,now);
                }
            }
            else
            {
                if (experience!=null && (Mode==TravelMode.Dive || Airborne))
                    experience.Report(from,Path[index],now);
                else
                {
                    var delta = Path[index] - from;
                    stalls.Add(Cell(from + delta / Math.Max(1, delta.Length() / 1.6f)));
                }
                if (Hint.HasValue) DropHints();
            }
        }
        // A fence at the other end of the street is a new problem. Count
        // consecutive failures without progress, not all bumps on this trip.
        if(Mode==TravelMode.Ground && terrain is Terrain)
        {
            float remaining=Vector3.Distance(from,Goal);
            if(remaining<lastFailureRange-5)
            {
                if(float.IsFinite(lastFailureRange)) queries=0;
                lastFailureRange=remaining;
                failures=0;
            }
        }
        if (++failures > 3) { End(Phase.Failed, reason + "，多次调整仍未通过。"); return; }
        if(failures<=2 && BeginRepair(from,risk,now)) return;
        Refresh(from, risk, now);
        if (State == Phase.Active) Status = reason + "，尝试绕行";
    }

    internal bool Driving(ulong id, ulong ticket, bool external, bool armed) =>
        id != 0 && id == ticket && external && State == Phase.Active && Aim.HasValue && armed;

    // During a brief loading pulse only coast along a previously checked
    // straight segment. Do not enter a new segment, turn or pass the goal.
    internal bool CanCoast(Vector3 here, IRisk risk, long now)
    {
        if (Mode != TravelMode.Flight || State != Phase.Active || Aim is not { } next ||
            checkedIndex != index || index >= Path.Count || next != Path[index] ||
            now - lastCheck > 220 || !float.IsFinite(here.LengthSquared()) ||
            Vector3.Distance(here, Goal) <= tolerance || Vector3.DistanceSquared(here, next) <= .85f * .85f)
            return false;
        var segment = next - checkedFrom;
        if (segment.LengthSquared() < .01f) return false;
        float t = Vector3.Dot(here - checkedFrom, segment) / segment.LengthSquared();
        if (t < 0 || t >= 1 || Vector3.DistanceSquared(here, checkedFrom + segment * t) > .25f * .25f)
            return false;
        return ReferenceEquals(risk, plannedRisk) ||
            Exposure(here, risk, 24f) <= Exposure(here, plannedRisk, 24f) + .001f;
    }

    // Never issue a fresh command during streaming. Use observed progress
    // on the current flat segment and leave room to stop before either end.
    internal long GroundDeadline(Vector3 here, IRisk risk, long now, long elapsed)
    {
        if (Mode != TravelMode.Ground || fixedPath || preview || !level || Exposed ||
            State != Phase.Active || Aim is not { } next || checkedIndex != index ||
            elapsed is < 0 or >= SceneWait.GroundGraceMs || now-lastCheck > 380 ||
            priorAt < 0 || now-priorAt is < 32 or > 400) return 0;
        var line = next - checkedFrom;
        var moved = here - prior;
        float speed = moved.Length()*1000/(now-priorAt);
        if (!(speed is >= 1 and <= 9) || !(line.LengthSquared() > .01f) ||
            MathF.Abs(moved.Y) > .1f || Vector3.Dot(moved,line) < .98f*moved.Length()*line.Length()) return 0;
        float t = Vector3.Dot(here - checkedFrom,line)/line.LengthSquared();
        if (!(t is >= 0 and < 1) || Vector3.DistanceSquared(here,checkedFrom + line*t) > .15f*.15f) return 0;
        float remaining = MathF.Min(new Vector2(here.X-next.X,here.Z-next.Z).Length(),
            new Vector2(here.X-Goal.X,here.Z-Goal.Z).Length()-tolerance);
        if (!(remaining > .85f) || !ReferenceEquals(risk,plannedRisk) && Exposure(here,risk,24f) > .001f) return 0;
        long safe = (long)((remaining-.85f)*1000/MathF.Max(9,1.3f*speed));
        return Math.Min(lastCheck + 380, Math.Min(now + safe, now - elapsed + SceneWait.GroundGraceMs));
    }

    private bool OnApprovedSegment(Vector3 here)
    {
        if (index >= Path.Count) return false;
        var from = index == 0 ? origin : Path[index - 1];
        var edge = Path[index] - from;
        float t = Math.Clamp(Vector3.Dot(here - from,edge) / Math.Max(.0001f,edge.LengthSquared()),0,1);
        return Vector3.DistanceSquared(here,from + edge*t) <= 1f;
    }

    internal void Tick(Vector3 here, IRisk risk, long now, bool revalidate = false, long paused = 0)
    {
        if (State != Phase.Active) return;
        if (experience != null && (Mode == TravelMode.Dive || Airborne) && Aim.HasValue)
            experience.Passed(previousPosition,here,now);
        previousPosition=here;
        Aim = null;
        if (!float.IsFinite(here.LengthSquared())) { End(Phase.Failed, "角色坐标不可用"); return; }
        if (fixedPath)
        {
            if (!OnApprovedSegment(here)) { End(Phase.Failed, "已偏离指定路线，等待重新确认"); return; }
            // Pause movement timeout only. The caller's PvP expiry stays absolute.
            if (revalidate && paused > 0) lastProgress += paused;
        }
        if (Vector3.Distance(here, Goal) <= tolerance && (!fixedPath || index >= Path.Count - 1) &&
            (terrain is not WaterSurface swimming || !swimming.NeedsBank(Goal)))
        { End(Phase.Arrived, "已到达目标范围"); return; }
        if (Hint is { } via && Vector3.DistanceSquared(here,via) <= 1.25f*1.25f)
        {
            hintIndex++;
            bestDistance=float.PositiveInfinity;
            stagnant=0;
            Plan(here,risk,now,"复核下一段三维路线",NextAir(here,now,revalidate));
        }
        bool fresh = planner != null;
        if(entry!=null && EnterWater(here,risk,now)) return;
        if(CheckLedge(here,risk,now)) return;
        if (pendingArea != null || joining!=null)
        {
            if (UseArea(here,risk,now)) return;
            fresh = planner != null;
        }
        if (planner != null)
        {
            if (Vector3.DistanceSquared(here, origin) > 1f) { Refresh(here, risk, now); return; }
            if (now - plannedAt > 18000) { End(Phase.Failed, "本段选路超时"); return; }
            // Yield to the game after 1.3 ms or 144 probes, whichever comes first.
            var start = Stopwatch.GetTimestamp();
            var done = false;
            for (int i = 0; i < 144 && !done; ++i)
            {
                done = planner.Advance(1);
                if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 1.3) break;
            }
            Status = planner.Status;
            if ((!done && now-plannedAt>=280 || done && planner.Path.Count==0) &&
                CheckCrossing(here,risk,now,done)) return;
            if (!done) return;
            var solved=planner.Path;
            if (inheritedRisk is { } earlier)
            {
                inheritedRisk=null;
                if (!VerifyAirJoin(here,ref solved,earlier,risk))
                {
                    Plan(here,risk,now,"衔接点或威胁已变，重新核实航线");
                    return;
                }
                Observe("接续提前计算的航段，现场检查通过");
            }
            if (planner.Landing) Observe(planner.JumpExit?"采用跳跃上岸路线":"采用步行上岸路线");
            ReportBank(planner.Surface?.Audit,planner.JumpExit?"选中跳跃出口":planner.Landing?"选中步行出口":
                planner.Reached?"游至目标":planner.Path.Count>0?"只找到部分泳道":"未找到可用出口");
#if JOURNAL
            Observe(planner.CandidateReport);
#endif
            Path = solved;
            jumpExit=planner.JumpExit;
            if (Path.Count == 0)
            {
                if (Hint.HasValue)
                {
                    DropHints();
                    Plan(here,risk,now,"绕行点未通过现场检查，按原目标重新选路");
                    return;
                }
                if(TryJump(here,risk,now,true)) return;
                if (planner.Exhausted && terrain is Terrain) obstacles?.Exhausted(here,now);
                End(Phase.Failed,planner.Failure);
                return;
            }
            Exposed = Exposure(here, risk, float.PositiveInfinity) > 0.001f;
            if (planner.Reached && !guided && !Hint.HasValue) CompletePath=Path;
            if (preview)
            {
                ReadyPreview = true;
                End(Phase.Cancelled, (planner.Reached ? "完整预览" : "首段预览") +
                    (Exposed ? " · 路线仍有引怪风险" : " · 未发现路径风险"));
                return;
            }
            planner = null;
            lastProgress = now;
        }

        while (index < Path.Count)
        {
            float d = Vector3.Distance(here, Path[index]);
            if (terrain is WaterSurface water && water.Bank(Path[index])) break;
            if (jumpExit && index==Path.Count-2)
            {
                if(d>.32f) break;
                ++index;
                break;
            }
            // A terminal point can be just inside the requested radius.
            // Consuming it like an intermediate waypoint would stop outside
            // that radius and repeatedly plan the same short final step.
            if (!fixedPath && index == Path.Count-1 && Vector3.Distance(Path[index],Goal) <= tolerance) break;
            float allowed = index == Path.Count - 1 ? Math.Min(0.60f, tolerance * .5f) :
                Mode == TravelMode.Ground ? .53f : .85f;
            if (d > allowed && !StraightThrough(here,risk,d)) break;
            // Cutting a corner half a metre early can hit an obstacle even
            // though both approved edges are clear. Finish the turn first.
            if (d <= allowed && index+1 < Path.Count &&
                (Mode == TravelMode.Flight && d > .12f || Mode == TravelMode.Ground &&
                 new Vector2(Path[index].X-here.X,Path[index].Z-here.Z).LengthSquared() > .12f*.12f) &&
                !terrain.Clear(here,Path[index+1],Mode) && terrain.Clear(here,Path[index],Mode)) break;
            ++index;
            lastProgress = now;
            closest = float.PositiveInfinity;
        }
        if (index >= Path.Count)
        {
            if (fixedPath) { End(Phase.Arrived, "已到达指定路段终点"); return; }
            if (guided) localOnly = true;
            var distance = Vector3.Distance(here, Hint ?? Goal);
            if (distance < bestDistance - .75f)
            {
                failures = stagnant = 0;
                bestDistance = distance;
            }
            else if (++stagnant > 2) { End(Phase.Failed, "连续多段未接近目标"); return; }
            bool ready = ahead != null && prepared && ahead.Path.Count != 0 &&
                ReferenceEquals(aheadRisk,risk) && now-aheadAt <= 4500 && !revalidate &&
                Vector3.DistanceSquared(here,Path[^1]) <= .6f*.6f;
            var continuation = Mode==TravelMode.Ground ? (ready ? ahead : null) : NextAir(here,now,revalidate);
            Plan(here, risk, now, "接续下一段",continuation);
            if (continuation != null) Tick(here,risk,now,true);
            return;
        }

        var next = Path[index];
        if(jumpExit && index==Path.Count-1)
        {
            if(!StartShoreJump(here,next,risk,now)) Retry(here,risk,now,Obstruction.Collision);
            return;
        }
        if(TryJump(here,risk,now,false)) return;
        if (fresh || revalidate || checkedIndex != index || now - lastCheck >= 160)
        {
            lastCheck = now;
            level = false;
            bool clear = Mode == TravelMode.Ground && !fixedPath && terrain is Terrain world
                ? world.GroundLine(here,next,out level) : terrain.Clear(here,next,Mode);
#if JOURNAL
            if(Mode==TravelMode.Ground && !fixedPath && terrain is Terrain inspected)
                Footing=inspected.LastFooting;
            else Footing=clear?"路径通过":"路径未通过";
#endif
            // A joined road or a cut corner may cross a forbidden direction
            // even though the original planner checked its own endpoints.
            if (clear && obstacles != null && !float.IsFinite(planningCost.Cost(here,next)))
            {
                Observe("绕开近期受阻方向");
                localOnly=true;
                Refresh(here,risk,now);
                return;
            }
            if (!clear) { Retry(here, risk, now, Obstruction.Collision); return; }
            checkedFrom = here;
            checkedIndex = index;
            if (!ReferenceEquals(risk, plannedRisk) && (revalidate || now - plannedAt >= 650) &&
                Exposure(here, risk, 24f) > Exposure(here, plannedRisk, 24f) + (revalidate ? .001f : 1f))
            {
                Refresh(here, risk, now);
                if (State == Phase.Active) Status = "沿途敌情改变，重新选路";
                Observe("沿途敌情变化");
                return;
            }
            Exposed = Exposure(here, risk, 24f) > .001f;
        }
        var distanceToNext = Vector3.Distance(here, next);
        if (distanceToNext + .16f < closest)
        {
            closest = distanceToNext;
            lastProgress = now;
        }
        // Record before a caller's stall watchdog releases the route.
        if (now - lastProgress > (obstacles != null ? 2000 : 2700))
        { Retry(here, risk, now, Obstruction.NoProgress); return; }
        if (level && (sampledAt < 0 || now-sampledAt >= 64))
        {
            priorAt = sampledAt;
            prior = sampled;
            sampledAt = now;
            sampled = here;
        }
        Aim = next;
        if (Airborne && Mode == TravelMode.Flight && !fixedPath && terrain is Terrain nearby &&
            nearby.TryFlightLift(here,next,Goal,tolerance,risk,out var higher))
            Aim = higher;
        Status = Exposed ? "前进中 · 仍有引怪风险" : guided ?
            (CompletePath.Count>0 ? "沿本区完整路线前进" : "沿本区路线接近，末段现场核实") : "前进中";
        if (!fresh && !revalidate) PrepareNext(risk,now);
    }

    // Merge a redundant point only on a ready frame, after verifying the
    // entire straight line from the actor. Never merge a bend or a fixed path.
    private bool StraightThrough(Vector3 here,IRisk risk,float distance)
    {
        if (!level || fixedPath || Mode != TravelMode.Ground || Exposed || checkedIndex != index ||
            distance > 2.6f || index+1 >= Path.Count || terrain is not Terrain world) return false;
        var a = Path[index]-here;
        var b = Path[index+1]-Path[index];
        if (!(Vector3.Dot(a,b) > .99995f*a.Length()*b.Length()) ||
            Vector3.DistanceSquared(here,Path[index+1]) > 7.8f*7.8f ||
            risk.Cost(here,Path[index+1]) > .001f || planningCost.Cost(here,Path[index+1]) > .001f) return false;
        return world.GroundLine(here,Path[index+1],out var flat) && flat;
    }

    private float Exposure(Vector3 here, IRisk risk, float lookahead)
    {
        float sum = 0;
        for (int i = index; i < Path.Count && lookahead > 0; ++i)
        {
            sum += risk.Cost(here, Path[i]);
            lookahead -= Vector3.Distance(here, Path[i]);
            here = Path[i];
        }
        return sum;
    }

    private static (int, int, int) Cell(Vector3 p)
        => ((int)MathF.Round(p.X), (int)MathF.Round(p.Y), (int)MathF.Round(p.Z));

    private sealed class WithStalls(IRisk source, HashSet<(int, int, int)> blocked) : IRisk
    {
        public float Cost(Vector3 from, Vector3 to)
        {
            int n = Math.Max(1, (int)MathF.Ceiling(Vector3.Distance(from, to) * 2));
            for (int i = 1; i <= n; ++i)
                if (blocked.Contains(Cell(Vector3.Lerp(from, to, (float)i / n)))) return 400f + source.Cost(from, to);
            return source.Cost(from, to);
        }
    }
}

