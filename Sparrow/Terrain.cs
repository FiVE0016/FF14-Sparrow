using System.Numerics;

namespace Sparrow;

internal interface IProbe
{
    // False means scene unavailable. Null hit means the entire ray was free.
    bool Cast(Vector3 origin, Vector3 direction, float distance, out Vector3? hit);
}

internal sealed class Terrain(IProbe scene) : ITerrain
{
    private static readonly Vector3 Up = Vector3.UnitY;

    internal bool ProjectFlag(Vector3 near, out Vector3 point)
    {
        point = near;
        // Map flags don't specify a floor. Prefer the surface nearest the player's height.
        foreach (var height in new float[] { 1.4f, 12, 50, 240 })
        {
            if (!scene.Cast(near + height * Up, -Up, 2 * height + 1f, out var hit)) return false;
            if (hit is { } floor) { point = floor; return true; }
        }
        return false;
    }

    public bool Clear(Vector3 from, Vector3 to, TravelMode mode)
        => TryStep(from, to, mode, out var end) && Math.Abs(end.Y - to.Y) < 0.58f;

    public bool TryStep(Vector3 from, Vector3 toward, TravelMode mode, out Vector3 point)
    {
        point = from;
        var offset = toward - from;
        if (mode == TravelMode.Ground) offset.Y = 0;
        var length = offset.Length();
        if (!float.IsFinite(length) || length > 8) return false;
        if (length < 0.001f) return true;
        var lateral = Vector3.Cross(offset, Up);
        lateral = lateral.LengthSquared() > 0.0001f ? Vector3.Normalize(lateral) : Vector3.UnitX;
        var ground = mode == TravelMode.Ground;
        int n = ground ? (int)MathF.Ceiling(length / 0.64f) : 1;
        for (int i = 1; i <= n; ++i)
        {
            var next = from + offset * ((float)i / n);
            if (ground)
            {
                next.Y = point.Y;
                if (!scene.Cast(next + Up * 0.86f, -Up, 1.75f, out var floor) ||
                    floor is not { } support || MathF.Abs(support.Y - point.Y) > 0.32f + length / n * 0.7f)
                    return false;
                next.Y = support.Y;
            }
            var delta = next - point;
            var distance = delta.Length();
            var forward = delta / distance;
            var waist = point + Up * 0.72f;
            if (!Free(waist, forward, distance + 0.08f) ||
                !Free(waist + lateral * 0.26f, forward, distance) ||
                !Free(waist - lateral * 0.26f, forward, distance) ||
                !Free(point + Up * 1.55f, forward, distance) ||
                !ground && !Free(point + Up * 0.12f, forward, distance))
                return false;
            point = next;
        }
        return true;
    }

    private bool Free(Vector3 from, Vector3 direction, float length)
        => scene.Cast(from, direction, length, out var hit) && !hit.HasValue;
}

