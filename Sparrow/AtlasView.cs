using System.Numerics;

namespace Sparrow;

internal readonly record struct AtlasView(string Status, IReadOnlyList<Vector3> FullPath, int Next,
    IReadOnlyList<Vector3> Floors, IReadOnlyList<Vector3> Walls, float Speed, int Repairs);
