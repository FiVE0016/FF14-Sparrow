using System;
using System.Collections.Generic;
using System.Numerics;

namespace Sparrow;

/// <summary>Frame-driven local search. All collision queries run on the caller's thread.</summary>
internal sealed class Planner
{
    private const float MaxShortcut = 6f;
    private readonly Vector3 start;
    private readonly Vector3 destination;
    private readonly TravelMode mode;
    private readonly float tolerance;
    private readonly ITerrain terrain;
    private readonly Terrain.FlightField? flight;
    private readonly IRisk risk;
    private readonly float step;
    private readonly float horizon;
    private readonly float initialDistance;
    private readonly bool widen;
    private IEnumerator<byte>? work;
    private Node? endpoint;
    internal bool Landing => terrain is WaterSurface water && endpoint != null && water.Bank(endpoint.Point);
    internal bool JumpExit => endpoint?.Leap==true;
    internal WaterSurface? Surface => terrain as WaterSurface;
    internal string WaterStage {get;init;}="水面选路";
    internal bool Survey {get;init;}
    internal bool JoinSwim(Vector3 here,IRisk current)
    {
        if(Surface is not {} water || Path.Count==0 || work!=null ||
            Vector3.DistanceSquared(here,start)>16 || Math.Abs(here.Y-start.Y)>.16f ||
            !water.Clear(here,start,mode) || current.Cost(here,start)>.001f) return false;
        var prev=start;
        foreach(var p in Path)
        {
            if(current.Cost(prev,p)>risk.Cost(prev,p)+.01f) return false;
            prev=p;
        }
        if(Vector3.DistanceSquared(here,start)>.09f) Path=[start,..Path];
        return true;
    }
    private bool hasEdge, budgetHit;
#if JOURNAL
    private int sampledEdges,rejectedEdges,finishOptions,closeEdges;
    private bool refinedFlight;
    internal string CandidateReport => $"局部探测 {sampledEdges} · 地形未通过 {rejectedEdges} · 到达候选 {finishOptions}"+
        (refinedFlight?" · 已复查近处飞行通道":"")+
        (closeEdges>0?$" · 飞行余量偏小候选 {closeEdges}":"")+
        (endpoint==null?"":$" · 采用代价 {endpoint.Cost:F1}（风险 {endpoint.Risk:F1}）")+
        (endpoint is { Margin: > 0 } ? $" · 飞行净空代价 {endpoint.Margin:F1}" : "");
#endif

    internal IReadOnlyList<Vector3> Path { get; private set; } = Array.Empty<Vector3>();
    internal bool Reached { get; private set; }
    internal bool Exhausted => budgetHit;
    internal string Failure => !hasEdge ? "起点周围未核实可通行路段" :
        budgetHit ? "在搜索上限内未找到通路" : "没有可接近目标的路段";
    internal string Status { get; private set; } = "检查直线路径";

    internal Planner(Vector3 start, Vector3 destination, TravelMode mode, float tolerance, ITerrain terrain, IRisk risk,
        bool widen = false,(Vector3 Goal,float Tolerance)? flightArrival = null)
    {
        this.start = start;
        this.destination = destination;
        this.mode = mode;
        this.widen = widen && mode == TravelMode.Ground;
        this.tolerance = Math.Max(0f, tolerance);
        this.terrain = terrain;
        // Static guidance may ask for a short leg to a transit point. Keep
        // landing relief tied to the caller's actual three-dimensional goal.
        if(mode==TravelMode.Flight && terrain is Terrain air)
            flight=air.Flight(flightArrival?.Goal??destination,flightArrival?.Tolerance??this.tolerance,start);
        this.risk = risk;
        step = mode == TravelMode.Ground ? 1.25f : 2f;
        initialDistance = Vector3.Distance(start, destination);
        // Limit how far a costly local detour has to be solved before it
        // can begin. A clear direct flight can still be solved in one go.
        horizon = mode == TravelMode.Ground ? 60f :
            flight!=null && initialDistance>48 ? 28f : 96f;
        if (!float.IsFinite(initialDistance) || !float.IsFinite(tolerance))
            Status = "无效的寻路坐标或距离";
        else if (AtGoal(start,initialDistance))
        {
            Reached = true;
            Status = "已在目标范围内";
        }
        else
            work = Plan();
    }

    private bool AtGoal(Vector3 point,float distance) => distance <= tolerance &&
        (terrain is not WaterSurface water || !water.NeedsBank(destination) || water.Bank(point));

    // Each yield follows at most one terrain call, including shortcut checks.
    // An exhausted search may return a useful prefix. Only Reached marks a complete route.
    internal bool Advance(int budget)
    {
        while (work != null && budget-- > 0)
        {
            if (work.MoveNext())
                continue;
            work.Dispose();
            work = null;
        }
        return work == null;
    }

    private IEnumerator<byte> Plan()
    {
        var surface=Surface;
        if(surface!=null) surface.Audit.Begin(start,WaterStage,surface.NeedsBank(destination),surface.MayJump);
        var root = new Node(start, null, 0, 0, initialDistance);
        foreach (var tick in Straight(root))
            yield return tick;
        if (endpoint == null || endpoint.Risk > 0 || endpoint.Leap || endpoint.Detour>0 || endpoint.Margin>0)
        {
            // Preserve a verified route into an unavoidable danger zone as a last
            // resort, while letting A* look for a safer route first.
            var direct = endpoint;
            endpoint = null;
            Status = "搜索可通行路线";
            if (widen && direct == null)
            {
                Status = "上次搜索到达上限，扩大绕行范围";
                foreach (var tick in Search(root,step*3,1800)) yield return tick;
            }
            if(surface!=null)
            {
                // Pick launch points before reaching the lip. Retain a finer
                // pass for narrow coves. Both passes use full sweep samples.
                Status="搜索泳道与上岸点";
                foreach(var tick in Search(root,2.2f,320)) yield return tick;
                if(endpoint==null || !surface.Bank(endpoint.Point) && !AtGoal(endpoint.Point,endpoint.Distance) &&
                    initialDistance-endpoint.Distance<4)
                {
                    var prefix=endpoint;
                    endpoint=null;
                    foreach(var tick in Search(root,1.1f,130)) yield return tick;
                    endpoint??=prefix;
                }
            }
            else if (endpoint == null)
                foreach (var tick in Search(root,step,mode == TravelMode.Ground ? 1500 :
                    direct is { Margin: > 0, Risk: 0 } ? 240 : 1000))
                    yield return tick;
            // A shelf or a turn can fall between two flight grid layers. Search
            // only if no usable prefix survived. A steep final approach may also
            // be a marker below solid ground, so bound that pass more tightly.
            var height = MathF.Abs(destination.Y - start.Y);
            if (mode == TravelMode.Flight && endpoint == null && direct == null &&
                initialDistance <= 8 * step && height <= 4 * step)
            {
                Status = "复查近处飞行通道";
#if JOURNAL
                refinedFlight = true;
#endif
                bool steep = height > 2 * step;
                foreach (var tick in Search(root, step * .75f, steep ? 160 : 800)) yield return tick;
                // Approaching a buried marker from a different side can cost a
                // long detour without finding a way down. Only steer a newly
                // refined steep route if its endpoint passed the arrival test.
                if (steep && endpoint != null && !AtGoal(endpoint.Point, endpoint.Distance))
                    endpoint = null;
            }
            // A narrow opening can sit between two grid lines. A long wall
            // can require walking away from the goal beyond the first grid.
            // Try two bounded scales only when there was no usable prefix.
            // Terrain sampling and clearance do not change with grid spacing.
            if (surface==null && endpoint == null && direct == null && mode == TravelMode.Ground)
            {
                Status = "复查附近窄路";
                foreach (var tick in Search(root,step*.5f,480)) yield return tick;
                if (endpoint == null && hasEdge)
                {
                    Status = "查找绕过远处障碍的通路";
                    foreach (var tick in Search(root,step*2,1150)) yield return tick;
                }
            }
            if (direct != null && (endpoint == null || (terrain is WaterSurface beach && beach.Bank(direct.Point)
                ? !beach.Bank(endpoint.Point) || endpoint.Cost+endpoint.Distance>direct.Cost+direct.Distance
                : PreferDirect(direct,endpoint))))
                endpoint = direct;
        }
        if (endpoint == null)
        {
            Status = Failure;
            yield break;
        }

        Status = "检查路线转角";
        var chain = new List<Node>();
        for (var node = endpoint; node != null; node = node.Parent)
            chain.Add(node);
        chain.Reverse();
        var path = new List<Vector3>();
        for (int i = 0; i < chain.Count - 1;)
        {
            int next = i + 1;
            // Never smooth across an unsampled gap or undo an aggro detour.
            for (int j = Math.Min(i + 8, chain.Count - 1); j > i + 1; j--)
            {
                Vector3 from = chain[i].Point, to = chain[j].Point;
                if (chain[j].Leap || Vector3.DistanceSquared(from, to) > MaxShortcut * MaxShortcut ||
                    risk.Cost(from, to) > chain[j].Risk - chain[i].Risk + 0.001f)
                    continue;
                var clear = terrain.Clear(from, to, mode) && (flight is not {} air ||
                    air.Cost(from,to,true)<=chain[j].Margin-chain[i].Margin+.001f);
                yield return 0;
                if (!clear)
                    continue;
                next = j;
                break;
            }
            path.Add(chain[next].Point);
            i = next;
        }
        Path = path;
        Reached = AtGoal(endpoint.Point,endpoint.Distance);
        Status = Reached ? "已找到路线" : "已找到分段路线";
    }

    private bool PreferDirect(Node direct,Node other)
    {
        if(flight!=null && direct.Risk==0 && other.Risk>0) return true;
        if(flight!=null && direct.Margin>0 && other.Risk<=direct.Risk &&
            other.Distance>tolerance && initialDistance-other.Distance>=horizon)
        {
            // Compare the same amount of progress. A verified distant straight
            // line must not discard a safer local climb just because it is longer.
            var prefix=direct;
            while(prefix.Parent is {} p && p.Distance<=other.Distance) prefix=p;
            return prefix.Cost+prefix.Distance<=other.Cost+other.Distance;
        }
        return other.Distance>tolerance || other.Cost>direct.Cost;
    }

    private IEnumerable<byte> Straight(Node root)
    {
        var current = root;
        // A straight open-water or air corridor has no floor to rasterize.
        // Keep probing within the same per-frame budget while it stays clear.
        // If it leaves loaded collision, retain the verified prefix.
        int probes=mode==TravelMode.Ground?(int)(horizon/step):
            (int)MathF.Ceiling(MathF.Min(2048,initialDistance)/step);
        for (int i = 0; i < probes; i++)
        {
            // Once a low corridor is confirmed, compare a local bypass before
            // probing hundreds of metres that the climb would invalidate.
            if(current.Margin>0 && current.Risk==0 && i*step>=horizon)
            {
                endpoint=current;
                yield break;
            }
            var delta = destination - current.Point;
            if (mode == TravelMode.Ground)
                delta.Y = 0; // Never switch floors by aiming a ray at the destination's height.
            float length = delta.Length();
            if (length < 0.0001f)
                yield break;
            var target = length <= step ? current.Point + delta : current.Point + delta * (step / length);
            var next = Probe(current, target,straight:true);
            yield return 0;
            if(next is { Margin: > 0 } && current.Margin==0 && current.Risk==0 && i*step>=horizon)
            {
                endpoint=current;
                yield break;
            }
            if (next == null)
            {
                if (TryApproach(current,out var at))
                {
                    var edge = Probe(current,at);
                    yield return 0;
                    if (edge != null && AtGoal(edge.Point,edge.Distance)) endpoint = edge;
                }
                if(endpoint==null && mode!=TravelMode.Ground && i*step>=horizon && current.Risk==0)
                    endpoint=current;
                yield break;
            }
            current = next;
            if (AtGoal(current.Point,current.Distance) || terrain is WaterSurface water &&
                water.NeedsBank(destination) && water.Bank(current.Point))
            {
                endpoint = current;
                yield break;
            }
        }
        if (current.Risk == 0 && current.Distance < initialDistance - step)
            endpoint = current;
    }

    // The destination itself can be inside scenery. A verified position just
    // inside the requested radius is sufficient, even between grid points.
    private bool TryApproach(Node node, out Vector3 at)
    {
        at = default;
        if (tolerance < .3f || node.Distance > tolerance + 2.2f) return false;
        var delta = destination - node.Point;
        if (mode == TravelMode.Flight)
        {
            // Probe an edge to the inside of the requested sphere, never a
            // horizontal projection or a change to the caller's tolerance.
            if (node.Distance <= tolerance) return false;
            at = destination - delta * ((tolerance - .1f) / node.Distance);
            return true;
        }
        if (mode != TravelMode.Ground) return false;
        float radius = (tolerance-.1f)*(tolerance-.1f) - delta.Y*delta.Y;
        if (!(radius > 0)) return false;
        delta.Y = 0;
        float distance = delta.Length();
        if (distance <= .001f) return false;
        at = destination with { Y = node.Point.Y } - delta * (MathF.Sqrt(radius)/distance);
        return true;
    }

    private IEnumerable<byte> Search(Node root,float spacing,int remaining)
    {
        var open = new PriorityQueue<Node, float>();
        var best = new Dictionary<Cell, float> { [Key(start,spacing)] = 0 };
        open.Enqueue(root, 0);
        Node? closest = null, shore = null;
        var water = terrain as WaterSurface;
        bool needLand = water?.NeedsBank(destination)==true;
        float distance = initialDistance - Math.Min(step, initialDistance * 0.5f);
        var ground = mode == TravelMode.Ground;
        // Weighted A* favors forward progress on a limited local collision budget.
        while (remaining-- > 0 && open.TryDequeue(out var node, out float priority))
        {
            if (endpoint != null && endpoint.Cost <= priority)
                break;
            if (needLand && shore != null && priority > shore.Cost + 1.2f*shore.Distance + 2) break;
            if (node.Cost > best[Key(node.Point,spacing)])
            {
                yield return 0;
                continue;
            }
            // Risk already affects queue order. Counting it again here could prevent
            // any partial route when the player begins inside an aggro radius.
            if (node.Distance < distance)
            {
                closest = node;
                distance = node.Distance;
                if (initialDistance - distance >= horizon)
                    break;
            }

            // Try the exact destination between grid points. A risky final edge must
            // compete with detours just like every other edge.
            bool blocked = false;
            if (node.Distance <= spacing * 1.75f)
            {
                var target = destination;
                if (ground)
                    target.Y = node.Point.Y;
                var last = Probe(node, target);
                blocked = last == null;
                yield return 0;
                if (last != null && AtGoal(last.Point,last.Distance))
                    ConsiderGoal(last);
            }
            // A cheaper point at the edge of a hover sphere may no longer
            // have support underneath. Prefer the verified precise approach.
            if ((ground || blocked) && TryApproach(node,out var at))
            {
                var edge = Probe(node,at);
                yield return 0;
                if (edge != null && AtGoal(edge.Point,edge.Distance)) ConsiderGoal(edge);
            }

            for (int y = ground ? 0 : -1; y <= (ground ? 0 : 1); y++)
            for (int x = -1; x <= 1; x++)
            for (int z = -1; z <= 1; z++)
            {
                if (x == 0 && y == 0 && z == 0)
                    continue;
                var target = node.Point + new Vector3(x, y, z) * spacing;
                // On the ground another floor may exist at the same X/Z, so get its
                // actual height before checking the cost map.
                if ((!ground || water!=null) && best.TryGetValue(Key(target,spacing), out float known) &&
                    known <= node.Cost + Vector3.Distance(node.Point, target)*(1+(flight?.KnownPenalty(target)??0)))
                    continue;
                var next = Probe(node, target);
                yield return 0;
                if (next == null)
                    continue;
                if (AtGoal(next.Point,next.Distance))
                {
                    ConsiderGoal(next);
                    continue;
                }
                if (water!=null && water.Bank(next.Point))
                {
                    // The usable beach can be farther from the destination
                    // than the nearest point against a retaining wall.
                    if (shore==null || next.Cost+next.Distance < shore.Cost+shore.Distance)
                    {
                        if(shore!=null) Replaced(shore);
                        shore=next;
                    }
                    else Replaced(next);
                    continue;
                }
                var cell = Key(next.Point,spacing);
                if (best.TryGetValue(cell, out known) && known <= next.Cost + 0.001f)
                    continue;
                best[cell] = next.Cost;
                open.Enqueue(next, next.Cost + 1.2f * Math.Max(0, next.Distance - tolerance));
            }
        }
        budgetHit |= remaining < 0;
        // Even a water pin can be separated by a strip of dry land. Keep a
        // fallback exit only if it makes progress beyond the swimming prefix.
        if(!needLand && shore!=null && shore.Distance>=(closest?.Distance??initialDistance)-.35f)
        {
            water!.Audit.Reject("借岸未缩短余程",shore.Point);
            shore=null;
        }
        endpoint ??= shore ?? closest;

        void Replaced(Node losing)
        {
            water!.Audit.Reject(losing.Detour>=24?"岸后道路分离":losing.Risk>0?"威胁代价较高":
                losing.Leap?"有更短或可步行出口":"另有更近出口",losing.Point);
        }
    }

    private void ConsiderGoal(Node candidate)
    {
#if JOURNAL
        finishOptions++;
#endif
        if (endpoint == null || candidate.Cost < endpoint.Cost)
            endpoint = candidate;
    }

    private Node? Probe(Node parent, Vector3 target,bool straight=false)
    {
#if JOURNAL
        sampledEdges++;
#endif
        var water=terrain as WaterSurface;
        bool leap=false;
        if (!terrain.TryStep(parent.Point, target, mode, out var point) &&
            !(leap=water!=null && water.TryLeap(parent.Point,target,out point)))
        {
#if JOURNAL
            rejectedEdges++;
#endif
            return null;
        }
        float length = Vector3.Distance(parent.Point, point);
        float penalty = Math.Max(0, risk.Cost(parent.Point, point));
        float detour=0;
        float remaining=Vector3.Distance(point,destination);
        if(water!=null && water.Bank(point))
        {
            detour=water.ExitPenalty(point,destination);
            if(Survey && remaining>tolerance && remaining>initialDistance-.6f && detour>0)
            { water.Audit.Reject("出口折返原岸",point);return null; }
            if(remaining>tolerance)
                detour+=3*Math.Max(0,remaining-initialDistance+Math.Min(4,initialDistance*.3f));
        }
        float margin=flight?.Cost(parent.Point,point,straight)??0;
        float cost = parent.Cost + length + penalty + detour + margin + (leap?2.4f:0);
        if(!float.IsFinite(cost)) water?.Audit.Reject("近期受阻方向",point);
        if (!(length > 0.0001f) || !float.IsFinite(cost))
            return null;
#if JOURNAL
        if(margin>0) closeEdges++;
#endif
        hasEdge = true;
        return new Node(point, parent, cost, parent.Risk + penalty,remaining,leap,detour,parent.Margin+margin);
    }

    private Cell Key(Vector3 point,float spacing)
    {
        Vector3 delta = point - start;
        return new Cell((int)MathF.Round(delta.X / spacing),
                        (int)MathF.Round(delta.Y / (mode == TravelMode.Ground ? 0.25f : spacing)),
                        (int)MathF.Round(delta.Z / spacing));
    }

    private readonly record struct Cell(int X, int Y, int Z);
    private sealed record Node(Vector3 Point, Node? Parent, float Cost, float Risk, float Distance,
        bool Leap=false,float Detour=0,float Margin=0);
}
