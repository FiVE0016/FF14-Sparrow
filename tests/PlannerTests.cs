using System;
using System.Linq;
using System.Numerics;

namespace Sparrow;

internal static class PlannerTests
{
    internal static void Run(Action<bool, string> check)
    {
        var origin = Vector3.Zero;
        var empty = new Danger();
        var floor = new World();
        var goal = new Vector3(15, 0, 0);
        var onTarget = new Planner(goal, goal, TravelMode.Ground, 1, floor, empty);
        check(onTarget.Advance(1) && onTarget.Reached && onTarget.Path.Count == 0 && floor.Calls == 0,
              "Already within tolerance needs no probes or waypoints");

        var clear = Solve(floor, origin, goal, TravelMode.Ground, empty, 1);
        check(clear.Reached && clear.Path.Count is > 0 and <= 4 && clear.Path.All(p => p.Z == 0),
              "Straight open ground is smoothed in bounded spans");

        var danger = new Danger(new Vector3(7.5f, 0, 0), 3f);
        var detour = Solve(floor, origin, goal, TravelMode.Ground, danger);
        check(detour.Reached && EdgesSafe(detour, origin, danger), "Smoothed segments stay outside aggro radius");

        var cliff = new World(height: p => p.X is > 3 and < 7 && Math.Abs(p.Z) < 3 ? -20 : 0);
        var bridge = Solve(cliff, origin, goal, TravelMode.Ground, empty);
        check(bridge.Reached && bridge.Path.Any(p => Math.Abs(p.Z) >= 3), "Cliff requires a walkable detour");

        // The ramp returns over itself on an upper deck occupying the same X/Z cells.
        var ramp = new World(height: p => p.Y >= 3.999f ? 4 : Math.Clamp(p.X * 0.4f, 0, 4));
        var up = Solve(ramp, origin, new Vector3(0, 4, 0), TravelMode.Ground, empty);
        check(up.Reached && up.Path.Any(p => p.X >= 10), "Stacked floors can connect via a ramp");

        var enclosed = new World(p => Math.Abs(p.X) > 3 || Math.Abs(p.Z) > 3);
        var wrongFloor = Solve(enclosed, origin, new Vector3(0, 4, 0), TravelMode.Ground, empty);
        check(!wrongFloor.Reached && wrongFloor.Path.Count == 0, "Matching X/Z alone never reaches a different floor");

        foreach (var mode in new[] { TravelMode.Flight, TravelMode.Dive })
        {
            float sign = mode == TravelMode.Flight ? 1 : -1;
            var wall = new World(p => p.X is > 3 and < 7 && p.Y * sign < 3.5f);
            var aerial = Solve(wall, origin, goal, mode, empty);
            check(aerial.Reached && aerial.Path.Any(p => p.Y * sign >= 3.5f), $"{mode} can detour vertically");
        }

        var far = new Vector3(163, 0, 0);
        var escape = Solve(floor, origin, far, TravelMode.Ground, new Danger(origin, 3));
        check(!escape.Reached && escape.Path.Count > 0 && escape.Path[^1].X > 3, "Can leave a hostile starting area");
        var within = Solve(floor, origin, goal, TravelMode.Ground, new Danger(goal, 3));
        check(within.Reached, "A high but finite penalty cannot make a reachable destination impossible");

        var first = Solve(floor, origin, far, TravelMode.Ground, empty);
        check(!first.Reached && first.Path.Count > 0 && first.Path[^1].X is > 0 and <= 60,
              "Long ground trips return a local prefix");
        var second = Solve(floor, first.Path[^1], far, TravelMode.Ground, empty);
        var last = Solve(floor, second.Path[^1], far, TravelMode.Ground, empty);
        check(last.Reached, "Local prefixes compose to reach the distant destination");

        Planner Solve(World world, Vector3 from, Vector3 to, TravelMode mode, IRisk risk, int budget = 7)
        {
            var plan = new Planner(from, to, mode, 0.05f, world, risk);
            int before = world.Calls;
            if (plan.Advance(0) || world.Calls != before)
                throw new InvalidOperationException("Zero budget must leave search pending");
            for (int i = 0; i < 50000; i++)
            {
                before = world.Calls;
                bool done = plan.Advance(budget);
                if (world.Calls - before > budget)
                    throw new InvalidOperationException("Planner exceeded the per-frame collision budget");
                if (!done)
                    continue;
                var previous = from;
                foreach (var point in plan.Path)
                {
                    if (!world.Clear(previous, point, mode))
                        throw new InvalidOperationException($"Invalid route edge {previous} -> {point}");
                    previous = point;
                }
                if (plan.Reached && Vector3.Distance(previous, to) > 0.05f)
                    throw new InvalidOperationException("Route ended outside tolerance");
                before = world.Calls;
                if (!plan.Advance(1) || before != world.Calls)
                    throw new InvalidOperationException("Finished search queried terrain again");
                return plan;
            }
            throw new InvalidOperationException("Planner did not finish");
        }
    }

    private static bool EdgesSafe(Planner plan, Vector3 previous, IRisk risk)
    {
        foreach (var point in plan.Path)
        {
            if (risk.Cost(previous, point) > 0)
                return false;
            previous = point;
        }
        return true;
    }

    private sealed class Danger(Vector3 center = default, float radius = 0) : IRisk
    {
        public float Cost(Vector3 from, Vector3 to)
        {
            var edge = to - from;
            var t = Math.Clamp(Vector3.Dot(center - from, edge) / Math.Max(0.000001f, edge.LengthSquared()), 0, 1);
            return Vector3.Distance(from + t * edge, center) < radius ? 500 : 0;
        }
    }

    private sealed class World(Func<Vector3, bool>? blocked = null, Func<Vector3, float>? height = null) : ITerrain
    {
        public int Calls { get; private set; }

        public bool Clear(Vector3 from, Vector3 to, TravelMode mode) =>
            TryStep(from, to, mode, out var end) && Vector3.Distance(end, to) < 0.001f;

        public bool TryStep(Vector3 from, Vector3 toward, TravelMode mode, out Vector3 point)
        {
            Calls++;
            point = from;
            int steps = Math.Max(1, (int)MathF.Ceiling(Vector3.Distance(from, toward) * 10));
            if (steps > 80)
                return false;
            for (int i = 1; i <= steps; i++)
            {
                var p = Vector3.Lerp(from, toward, (float)i / steps);
                if (mode == TravelMode.Ground)
                {
                    p.Y = point.Y;
                    p.Y = height?.Invoke(p) ?? 0;
                    if (Math.Abs(p.Y - point.Y) > 0.4f)
                        return false;
                }
                if (blocked?.Invoke(p) == true)
                    return false;
                point = p;
            }
            return true;
        }
    }
}
