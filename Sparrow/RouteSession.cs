using System.Diagnostics;
using System.Numerics;

namespace Sparrow;

internal enum Phase { Unknown, Active, Arrived, Failed, Cancelled }

// One journey can span several local graphs. All time values are monotonic milliseconds.
internal sealed class RouteSession
{
    private readonly ITerrain terrain;
    private readonly HashSet<(int X, int Y, int Z)> stalls = [];
    private readonly float tolerance;
    private Planner? planner;
    private IRisk plannedRisk;
    private long plannedAt, lastProgress, lastCheck;
    private float closest = float.PositiveInfinity;
    private Vector3 origin;
    private int index, failures, stagnant, checkedIndex = -1;
    private Vector3 checkedFrom;
    private float bestDistance = float.PositiveInfinity;
    private readonly bool preview;
    internal Vector3 Goal { get; }
    internal TravelMode Mode { get; }
    internal IReadOnlyList<Vector3> Path { get; private set; } = [];
    internal int Index => index;
    internal Phase State { get; private set; } = Phase.Active;
    internal string Status { get; private set; } = "";
    internal int Replans { get; private set; }
    internal bool ReadyPreview { get; private set; }
    internal bool Exposed { get; private set; }
    internal Vector3? Aim { get; private set; }

    internal RouteSession(ITerrain terrain, Vector3 from, Vector3 to, float tolerance,
        TravelMode mode, IRisk risk, long now, bool preview = false)
    {
        this.terrain = terrain;
        this.tolerance = tolerance;
        Goal = to;
        Mode = mode;
        this.preview = preview;
        plannedRisk = risk;
        Plan(from, risk, now, "开始选路");
    }

    private void Plan(Vector3 from, IRisk risk, long now, string reason)
    {
        origin = from;
        plannedAt = lastProgress = now;
        closest = float.PositiveInfinity;
        plannedRisk = risk;
        Aim = null;
        Path = [];
        index = 0;
        checkedIndex = -1;
        planner = new(from, Goal, Mode, tolerance, terrain,
            stalls.Count == 0 ? risk : new WithStalls(risk, stalls));
        Status = reason;
    }

    internal void End(Phase state, string reason)
    {
        State = state;
        Status = reason;
        Aim = null;
        planner = null;
    }

    internal void Refresh(Vector3 from, IRisk risk, long now)
    {
        if (State != Phase.Active) return;
        ++Replans;
        Plan(from, risk, now, "重新选路");
    }

    private void Retry(Vector3 from, IRisk risk, long now, string reason)
    {
        if (++failures > 3) { End(Phase.Failed, reason + "，多次调整仍未通过。"); return; }
        if (index < Path.Count)
        {
            var delta = Path[index] - from;
            stalls.Add(Cell(from + delta / Math.Max(1, delta.Length() / 1.6f)));
        }
        Refresh(from, risk, now);
        Status = reason + "，尝试绕行";
    }

    internal bool Driving(ulong id, ulong ticket, bool external, bool armed) =>
        id != 0 && id == ticket && external && State == Phase.Active && Aim.HasValue && armed;

    // During a brief loading pulse only coast along a previously checked
    // straight segment. Do not enter a new segment, turn or pass the goal.
    internal bool CanCoast(Vector3 here, IRisk risk, long now)
    {
        if (Mode != TravelMode.Flight || State != Phase.Active || Aim is not { } next ||
            checkedIndex != index || now - lastCheck > 220 || !float.IsFinite(here.LengthSquared()) ||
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

    internal void Tick(Vector3 here, IRisk risk, long now, bool revalidate = false)
    {
        if (State != Phase.Active) return;
        Aim = null;
        if (!float.IsFinite(here.LengthSquared())) { End(Phase.Failed, "角色坐标不可用"); return; }
        if (Vector3.Distance(here, Goal) <= tolerance) { End(Phase.Arrived, "已到达目标范围"); return; }
        bool fresh = planner != null;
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
            if (!done) return;
            Path = planner.Path;
            if (Path.Count == 0) { End(Phase.Failed, "本段没有可走路线"); return; }
            Exposed = Exposure(here, risk, float.PositiveInfinity) > 0.001f;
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
            float allowed = index == Path.Count - 1 ? Math.Min(0.60f, tolerance * .5f) :
                Mode == TravelMode.Ground ? .53f : .85f;
            if (d > allowed) break;
            ++index;
            lastProgress = now;
            closest = float.PositiveInfinity;
        }
        if (index >= Path.Count)
        {
            var distance = Vector3.Distance(here, Goal);
            if (distance < bestDistance - .75f)
            {
                failures = stagnant = 0;
                bestDistance = distance;
            }
            else if (++stagnant > 2) { End(Phase.Failed, "连续多段未接近目标"); return; }
            Plan(here, risk, now, "接续下一段");
            return;
        }

        var next = Path[index];
        if (fresh || revalidate || checkedIndex != index || now - lastCheck >= 160)
        {
            lastCheck = now;
            if (!terrain.Clear(here, next, Mode)) { Retry(here, risk, now, "前路受阻"); return; }
            checkedFrom = here;
            checkedIndex = index;
            if (!ReferenceEquals(risk, plannedRisk) && (revalidate || now - plannedAt >= 650) &&
                Exposure(here, risk, 24f) > Exposure(here, plannedRisk, 24f) + (revalidate ? .001f : 1f))
            {
                Refresh(here, risk, now);
                Status = "沿途敌情改变，重新选路";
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
        if (now - lastProgress > 2700) { Retry(here, risk, now, "移动受阻"); return; }
        Aim = next;
        Status = Exposed ? "前进中 · 仍有引怪风险" : "前进中";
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

