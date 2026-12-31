#if MESH
using System.Diagnostics;
using System.Numerics;
using Lumina;

namespace Sparrow;

internal static class Probe
{
    internal static AtlasMesh? Load(GameData game, string bg)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            var mesh = AtlasMesh.Build(bg, p => game.GetFile(p)?.Data, CancellationToken.None);
            Console.WriteLine($"  cells={mesh.Count} triangles={mesh.Triangles} sources={mesh.Sources} " +
                $"pitch={mesh.Pitch} buildMs={clock.Elapsed.TotalMilliseconds:F0}");
            return mesh;
        }
        catch (InvalidDataException ex)
        {
            Console.WriteLine($"  mesh error: {ex.Message}");
            return null;
        }
    }

    internal static Measurement Measure(AtlasMesh mesh, Walk walk, out Vector3[] path)
    {
        const float tolerance = 2;
        var clock = Stopwatch.StartNew();
        path = mesh.Route(walk.Start, walk.End, tolerance);
        clock.Stop();
        var (reason, from, to) = mesh.Inspect(walk, path, tolerance, out var visited, out var revisits);
        var length = 0f;
        for (var i = 1; i < path.Length; i++) length += Vector3.Distance(path[i - 1], path[i]);
        var first = path.Length > 0 ? path[0] : mesh.Project(walk.Start);
        var last = path.Length > 0 ? path[^1] : mesh.Project(walk.End);
        return new(reason, path.Length, length, clock.Elapsed.TotalMilliseconds,
            first.HasValue ? Vector3.Distance(first.Value, walk.Start) : -1,
            last.HasValue ? Vector3.Distance(last.Value, walk.End) : -1, from, to,
            mesh.CellCount(from), mesh.CellCount(to), visited, revisits);
    }
}

// Test-only inspection of the real graph. Read-only and deliberately separate
// from Route. A missing projection is never passed to Component or At.
internal sealed partial class AtlasMesh
{
    internal int CellCount(int component) => component < 0 ? 0 : -group[component];

    internal (string Reason, int From, int To) Inspect(Walk walk, Vector3[] path, float tolerance,
        out int visited, out int revisits)
    {
        visited = revisits = 0;
        var start = Snap(walk.Start, 2.7f);
        var endRadius = Math.Max(tolerance, size * .82f);
        var goal = Snap(walk.End, endRadius);
        var source = start < 0 ? -1 : Component(start);
        var destination = goal < 0 ? -1 : Component(goal);
        var reachable = source < 0 ? -1 : Snap(walk.End, endRadius, source);
        if (path.Length == 0)
        {
            var failure = start < 0 ? goal < 0 ? "no-both" : "no-start" :
                goal < 0 ? "no-goal" : reachable < 0 ? "disconnected" : "search";
            return (failure, source, destination);
        }
        if (start < 0 || reachable < 0 || path[0] != At(start) || path[^1] != At(reachable) ||
            Vector3.Distance(path[^1], walk.End) > tolerance + .0001f)
            return ("endpoint", source, destination);
        int previous = start;
        HashSet<int> cells = [start];
        for (var i = 1; i < path.Length; i++)
        {
            int next = Snap(path[i], .01f);
            if (next < 0 || previous == next || Component(next) != source || !Visible(previous, next))
                return ("segment", source, destination);
            // Follow each crossed grid edge on its actual floor. A path can
            // double back between simplified waypoints without repeating a waypoint.
            var a = points[previous];
            var b = points[next];
            int dx = Math.Abs(b.X - a.X), dz = Math.Abs(b.Z - a.Z);
            int sx = b.X > a.X ? 0 : 2, sz = b.Z > a.Z ? 1 : 3;
            var diagonal = sx == 0 ? sz == 1 ? 4 : 7 : sz == 1 ? 5 : 6;
            for (int x = 0, z = 0; x < dx || z < dz;)
            {
                int delta = (2 * x + 1) * dz - (2 * z + 1) * dx;
                previous = Move(previous, delta == 0 ? diagonal : delta < 0 ? sx : sz);
                if (previous < 0) return ("segment", source, destination);
                if (!cells.Add(previous)) revisits++;
                if (delta <= 0) x++;
                if (delta >= 0) z++;
            }
            if (previous != next) return ("segment", source, destination);
        }
        visited = cells.Count;
        return (revisits == 0 ? "ok" : "revisit", source, Component(reachable));
    }
}
#endif
