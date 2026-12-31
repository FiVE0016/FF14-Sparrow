using System.Numerics;

namespace Sparrow;

// Local collision geometry. Positions are in game world coordinates, Y is up.
internal readonly record struct AtlasTriangle(Vector3 A, Vector3 B, Vector3 C, ulong Material = 0)
{
    // Both the top sheet and the submerged swim plane carry the general
    // collision bit. Only flat faces with these materials are water layers.
    internal static bool WaterLayer(ulong material, Vector3 a, Vector3 b, Vector3 c) =>
        (material & 0xffffff) is 0x00bc0d or 0x606400 &&
        MathF.Abs(a.Y-b.Y) < .02f && MathF.Abs(a.Y-c.Y) < .02f;
}
