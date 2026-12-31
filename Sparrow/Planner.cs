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
    private readonly IRisk risk;
    private readonly float step;
    private readonly float horizon;
    private readonly float initialDistance;
    private IEnumerator<byte>? work;
    private Node? endpoint;

    internal IReadOnlyList<Vector3> Path { get; private set; } = Array.Empty<Vector3>();
    internal bool Reached { get; private set; }
    internal string Status { get; private set; } = "检查直线路径";

    internal Planner(Vector3 start, Vector3 destination, TravelMode mode, float tolerance, ITerrain terrain, IRisk risk)
    {
        this.start = start;
        this.destination = destination;
        this.mode = mode;
        this.tolerance = Math.Max(0f, tolerance);
        this.terrain = terrain;
        this.risk = risk;
        step = mode == TravelMode.Ground ? 1.25f : 2f;
        horizon = mode == TravelMode.Ground ? 60f : 96f;
        initialDistance = Vector3.Distance(start, destination);
        if (!float.IsFinite(initialDistance) || !float.IsFinite(tolerance))
            Status = "无效的寻路坐标或距离";
        else if (initialDistance <= this.tolerance)
        {
            Reached = true;
            Status = "已在目标范围内";
        }
        else
            work = Plan();
    }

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
        var root = new Node(start, null, 0, 0, initialDistance);
        foreach (var tick in Straight(root))
            yield return tick;
        if (endpoint == null || endpoint.Risk > 0)
        {
            // Preserve a verified route into an unavoidable danger zone as a last
            // resort, while letting A* look for a safer route first.
            var direct = endpoint;
            endpoint = null;
            Status = "搜索可通行路线";
            foreach (var tick in Search(root))
                yield return tick;
            if (direct != null && (endpoint == null || endpoint.Distance > tolerance || endpoint.Cost > direct.Cost))
                endpoint = direct;
        }
        if (endpoint == null)
        {
            Status = "附近未找到可通行路线";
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
                if (Vector3.DistanceSquared(from, to) > MaxShortcut * MaxShortcut ||
                    risk.Cost(from, to) > chain[j].Risk - chain[i].Risk + 0.001f)
                    continue;
                var clear = terrain.Clear(from, to, mode);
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
        Reached = endpoint.Distance <= tolerance;
        Status = Reached ? "已找到路线" : "已找到分段路线";
    }

    private IEnumerable<byte> Straight(Node root)
    {
        var current = root;
        for (int i = 0; i < (int)(horizon / step); i++)
        {
            var delta = destination - current.Point;
            if (mode == TravelMode.Ground)
                delta.Y = 0; // Never switch floors by aiming a ray at the destination's height.
            float length = delta.Length();
            if (length < 0.0001f)
                yield break;
            var target = length <= step ? current.Point + delta : current.Point + delta * (step / length);
            var next = Probe(current, target);
            yield return 0;
            if (next == null)
                yield break;
            current = next;
            if (current.Distance <= tolerance)
            {
                endpoint = current;
                yield break;
            }
        }
        if (current.Risk == 0 && current.Distance < initialDistance - step)
            endpoint = current;
    }

    private IEnumerable<byte> Search(Node root)
    {
        var open = new PriorityQueue<Node, float>();
        var best = new Dictionary<Cell, float> { [Key(start)] = 0 };
        open.Enqueue(root, 0);
        Node? closest = null;
        float distance = initialDistance - Math.Min(step, initialDistance * 0.5f);
        var ground = mode == TravelMode.Ground;
        int remaining = ground ? 1500 : 1000;
        // Weighted A* favors forward progress on a limited local collision budget.
        while (remaining-- > 0 && open.TryDequeue(out var node, out float priority))
        {
            if (endpoint != null && endpoint.Cost <= priority)
                break;
            if (node.Cost > best[Key(node.Point)])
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
            if (node.Distance <= step * 1.75f)
            {
                var target = destination;
                if (ground)
                    target.Y = node.Point.Y;
                var last = Probe(node, target);
                yield return 0;
                if (last != null && last.Distance <= tolerance)
                    ConsiderGoal(last);
            }

            for (int y = ground ? 0 : -1; y <= (ground ? 0 : 1); y++)
            for (int x = -1; x <= 1; x++)
            for (int z = -1; z <= 1; z++)
            {
                if (x == 0 && y == 0 && z == 0)
                    continue;
                var target = node.Point + new Vector3(x, y, z) * step;
                // On the ground another floor may exist at the same X/Z, so get its
                // actual height before checking the cost map.
                if (!ground && best.TryGetValue(Key(target), out float known) &&
                    known <= node.Cost + Vector3.Distance(node.Point, target))
                    continue;
                var next = Probe(node, target);
                yield return 0;
                if (next == null)
                    continue;
                if (next.Distance <= tolerance)
                {
                    ConsiderGoal(next);
                    continue;
                }
                var cell = Key(next.Point);
                if (best.TryGetValue(cell, out known) && known <= next.Cost + 0.001f)
                    continue;
                best[cell] = next.Cost;
                open.Enqueue(next, next.Cost + 1.2f * Math.Max(0, next.Distance - tolerance));
            }
        }
        endpoint ??= closest;
    }

    private void ConsiderGoal(Node candidate)
    {
        if (endpoint == null || candidate.Cost < endpoint.Cost)
            endpoint = candidate;
    }

    private Node? Probe(Node parent, Vector3 target)
    {
        if (!terrain.TryStep(parent.Point, target, mode, out var point))
            return null;
        float length = Vector3.Distance(parent.Point, point);
        float penalty = Math.Max(0, risk.Cost(parent.Point, point));
        float cost = parent.Cost + length + penalty;
        if (!(length > 0.0001f) || !float.IsFinite(cost))
            return null;
        return new Node(point, parent, cost, parent.Risk + penalty, Vector3.Distance(point, destination));
    }

    private Cell Key(Vector3 point)
    {
        Vector3 delta = point - start;
        return new Cell((int)MathF.Round(delta.X / step),
                        (int)MathF.Round(delta.Y / (mode == TravelMode.Ground ? 0.25f : step)),
                        (int)MathF.Round(delta.Z / step));
    }

    private readonly record struct Cell(int X, int Y, int Z);
    private sealed record Node(Vector3 Point, Node? Parent, float Cost, float Risk, float Distance);
}
