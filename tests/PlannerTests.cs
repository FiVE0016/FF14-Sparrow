using System;
using System.Linq;
using System.Numerics;

namespace Sparrow;

internal static class PlannerTests
{
    internal static void Run(Action<bool, string> check)
    {
        FlightChecks.Run(check);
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

        // A short flight under a roof can require moving up before crossing a
        // sill. Neither the starting height nor the next two-metre layer fits.
        var near = new Vector3(7, .4f, 0);
        var lowRoof = new World(p => p.Y is < -.1f or > 1.8f || p.X is > .8f and < 5 && p.Y < 1.2f);
        var through = Solve(lowRoof, origin, near, TravelMode.Flight, empty, 1);
        check(through.Reached && through.Path.Any(p => p.Y is >= 1.2f and <= 1.8f),
              "Short flight checks an intermediate layer with the same per-frame budget");
        var sealedWall = new World(p => p.Y is < -.1f or > 1.8f || p.X is > .8f and < 5);
        var sealedFlight = Solve(sealedWall, origin, near, TravelMode.Flight, empty);
        check(!sealedFlight.Reached && sealedFlight.Path.Count == 0,
              "Refined flight cannot cross a solid wall or claim a nearby arrival");
        var below = Solve(new World(p => p.Y < -.1f), origin, new(.2f, -9, 0), TravelMode.Flight, empty);
        check(!below.Reached && below.Path.Count == 0, "Flying over an underground target never counts as arrival");

        // The only passage is 1.5 m above or below the start. Beyond it the
        // actor must keep climbing or descending to reach a different level.
        World Shelf(float sign, float limit = float.PositiveInfinity) => new(p =>
            p.Y * sign > limit || p.X < -.5f || MathF.Abs(p.Z) > 3.1f ||
            p.X < 4 && p.Y * sign > 1.75f || p.X is > .75f and < 4 && p.Y * sign < 1.25f);
        foreach (float height in new[] { -6.65f, 4.84f, 8f })
        {
            var sign = MathF.Sign(height);
            var threat = new Danger(new(3, sign * 1.5f, 0), 1);
            var turn = Solve(Shelf(sign), origin, new(6, height, 0), TravelMode.Flight, threat, 1);
            check(turn.Reached && EdgesSafe(turn, origin, threat) &&
                  turn.Path.Any(p => MathF.Abs(p.Y * sign - 1.5f) < .01f),
                  $"Steep flight {height} m uses a clear intermediate layer and avoids aggro");
        }
        var tooHigh = Solve(Shelf(1), origin, new(6, 8.1f, 0), TravelMode.Flight, empty);
        var tooFar = Solve(Shelf(1), origin, new(16, 6, 0), TravelMode.Flight, empty);
        var dive = Solve(Shelf(-1), origin, new(6, -6, 0), TravelMode.Dive, empty);
        check(!tooHigh.Reached && !tooFar.Reached && !dive.Reached,
              "Steep flight refinement stays local and does not change diving");
        var deadEnd = Solve(Shelf(-1, 4), origin, new(6, -6, 0), TravelMode.Flight, empty);
        check(!deadEnd.Reached && deadEnd.Path.Count == 0,
              "A steep refined detour cannot lead to a dead end above a buried marker");

        var descent = new Vector3(0, -6, 0);
        var rim = new World(p => p.Y < -4.35f);
        var edge = Solve(rim, origin, descent, TravelMode.Flight, empty, 1, 1.85f);
        check(edge.Reached && edge.Path[^1].Y is >= -4.35f and <= -4.15f && rim.Calls < 10,
              "A blocked exact point can be approached inside the 3D radius without a grid search");
        var barrier = new World(p => p.Y < -.1f);
        var sealedDescent = Solve(barrier, origin, descent, TravelMode.Flight, empty, 1, 2.85f);
        var control = new World(p => p.Y < -.1f);
        Solve(control, origin, descent, TravelMode.Dive, empty, 1, 2.85f);
        check(!sealedDescent.Reached && sealedDescent.Path.Count == 0 &&
              barrier.Calls > control.Calls && barrier.Calls - control.Calls <= 160 * 28,
              "A sealed lower floor stays unreachable within the extra search budget");

        // Being inside the intermediate waypoint radius is not enough to
        // turn upward while the last part of a low ceiling is still overhead.
        var bend = new World(p => p.X < 1.9f && p.Y > .1f);
        var hover = new Vector3(2, 2.65f, 0);
        var precise = Solve(bend, origin, hover, TravelMode.Flight, empty, 1, .55f);
        check(precise.Reached && Vector3.Distance(precise.Path[^1], hover) < .001f,
              "Do not replace a clear precise hover edge with a shorter point on its tolerance sphere");
        var corner = new Vector3(2, 0, 0);
        var exit = new Vector3(2, 2, 0);
        var route = new RouteSession(bend, origin, exit, .15f, TravelMode.Flight, empty, 0);
        long now = 0;
        while (route.Aim == null && now < 1000 && route.State == Phase.Active)
            route.Tick(origin, empty, now += 16);
        route.Tick(new(1.4f, 0, 0), empty, now += 16);
        check(route.Aim == corner && route.Replans == 0,
              "Finish a tight flight corner before turning through the ceiling");
        route.Tick(corner, empty, now += 16);
        check(route.Aim == exit && route.Replans == 0, "Turn as soon as the next flight edge is clear");
        route.Tick(exit, empty, now + 16);
        check(route.State == Phase.Arrived && route.Aim == null, "Flight arrival requires the observed position");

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

        Planner Solve(World world, Vector3 from, Vector3 to, TravelMode mode, IRisk risk, int budget = 7,
            float tolerance = .05f)
        {
            var plan = new Planner(from, to, mode, tolerance, world, risk);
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
                if (plan.Reached && Vector3.Distance(previous, to) > tolerance)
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
