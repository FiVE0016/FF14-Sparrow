using System.Numerics;

namespace Sparrow;

// Observations are independent of the planner. A replan can discard its
// waypoints, but those waypoints never become a record of player movement.
internal sealed class RouteTrail
{
    internal const int Capacity = 512;
    private readonly Vector3[] samples = new Vector3[Capacity];
    private int start;
    private long last;
    private (ulong Actor, uint Zone, uint Instance) owner;
    internal int Count { get; private set; }
    internal Vector3 Here { get; private set; }
    internal Vector3 this[int index] => samples[(start + index) % Capacity];

    internal void Clear()
    {
        Count = start = 0;
        owner = default;
        last = 0;
        Here = default;
    }

    internal bool Observe(ulong actor, uint zone, uint instance, Vector3 pos, long now)
    {
        var changed = Count == 0 || owner != (actor, zone, instance) ||
                      Vector3.DistanceSquared(pos, Here) > 64 * 64;
        if (changed) Clear();
        owner = (actor, zone, instance);
        Here = pos;
        if (Count > 0 && (now - last < 100 || Vector3.DistanceSquared(this[Count - 1], pos) < .36f))
            return false;
        last = now;
        if (Count == Capacity) start = (start + 1) % Capacity;
        else Count++;
        samples[(start + Count - 1) % Capacity] = pos;
        return changed;
    }
}

// The atlas stores walkable projections. Include the gap to the actual
// goal in the estimate, but never turn it into a verified line on the map.
internal readonly record struct RouteDistance(float Meters, bool Planned)
{
    internal static RouteDistance Measure(Vector3 here, Vector3 goal, IReadOnlyList<Vector3>? path, int next)
    {
        var direct = new RouteDistance(Vector3.Distance(here, goal), false);
        if (path == null || (uint)next >= path.Count) return direct;
        float length = 0;
        for (int i = next; i < path.Count; i++)
        {
            var p = path[i];
            length += Vector3.Distance(here, p);
            here = p;
        }
        length += Vector3.Distance(here, goal);
        return float.IsFinite(length) ? new(length, true) : direct;
    }

    internal string Estimate(float speed)
    {
        if (!Planned || !float.IsFinite(speed) || speed <= 0) return "—";
        var seconds = Math.Ceiling(Meters / (double)speed);
        if (seconds > int.MaxValue) return "—";
        int t = (int)seconds;
        return t switch
        {
            < 60 => $"{t} 秒",
            < 3600 => $"{t / 60} 分 {t % 60} 秒",
            _ => $"{t / 3600} 小时 {t / 60 % 60} 分",
        };
    }
}

internal struct RouteView(Vector3 here)
{
    private Vector2 min = Flat(here), max = Flat(here);
    internal static Vector2 Flat(Vector3 v) => new(v.X, v.Z);
    internal void Include(Vector3 point)
    {
        min = Vector2.Min(min, Flat(point));
        max = Vector2.Max(max, Flat(point));
    }
    internal readonly Vector2 Center => (min + max) * .5f;
    internal readonly float Scale(Vector2 size, float verticalPadding = 72)
    {
        var extent = Vector2.Max(max - min, new Vector2(12));
        return Math.Max(.001f, Math.Min((size.X - 56) / extent.X, (size.Y - verticalPadding) / extent.Y));
    }
    internal static float Grid(float scale)
    {
        var step = 48 / scale;
        var decade = MathF.Pow(10, MathF.Floor(MathF.Log10(step)));
        return decade * ((step / decade) switch { <= 1 => 1, <= 2 => 2, <= 5 => 5, _ => 10 });
    }
}
