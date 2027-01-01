using System.Numerics;

namespace Sparrow;

internal sealed partial class AtlasMesh
{
    // A handoff between walking and flying, never a replacement destination.
    internal readonly record struct Landing(Vector3 Point, float GroundCost, float Score);

    // Reverse search from the requested floor, not from the nearest visible
    // rooftop. For takeoff, goal is the ground origin and from the far end.
    // The atlas contains walkable spans only. Live collision still has to
    // confirm the vertical corridor, including non-walkable eaves.
    internal Landing[] LandingOptions(Vector3 from, Vector3 goal, float tolerance, bool groundGoal,
        CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();
        if (!groundGoal || !(tolerance > 0 && tolerance <= 100) ||
            !(goal.LengthSquared() <= 1e8f && from.LengthSquared() <= 1e8f)) return [];

        // A wide interaction radius can straddle a railing or a floor gap.
        // Require support in the actual target cell, within the original radius.
        int x = (int)MathF.Round(goal.X / size), z = (int)MathF.Round(goal.Z / size);
        int anchor = Find(x, z, goal.Y, Math.Min(tolerance, .7f));
        if (anchor < 0 || links[anchor] == 0) return [];
        float initial = Vector3.Distance(At(anchor), goal);
        if (initial > tolerance) return [];

        // One bounded Dijkstra walk supplies all approaches. Move enforces the
        // same reciprocal links, height limits and corner checks as AtlasPath.
        const int visitLimit = 2048;
        const float maxWalk = 18;
        var costs = new Dictionary<int, float>(512) { [anchor] = initial };
        var queue = new PriorityQueue<int, (float Cost, int Id)>();
        queue.Enqueue(anchor, (initial, anchor));
        List<Landing> options = [];
        int visits = 0;
        while (visits < visitLimit && queue.TryDequeue(out var i, out var entry))
        {
            if (entry.Cost > costs[i]) continue;
            if ((visits++ & 31) == 0) cancel.ThrowIfCancellationRequested();
            var p = At(i);
            bool pad = links[i] == 15 && OpenColumn(i, goal.Y);
            float tilt = 0;
            for (int d = 0; d < 8; ++d)
            {
                int j = Move(i, d);
                if (j < 0) { pad = false; continue; }
                var q = At(j);
                if (pad)
                {
                    tilt = Math.Max(tilt, Math.Abs(q.Y - p.Y));
                    pad = tilt <= Math.Min(.42f, size * .55f) && OpenColumn(j, goal.Y);
                }
                float walk = entry.Cost + Vector3.Distance(p, q);
                if (walk > maxWalk || costs.TryGetValue(j, out var old) && walk >= old) continue;
                costs[j] = walk;
                queue.Enqueue(j, (walk, j));
            }
            if (pad)
            {
                // Price flight in walking metres. A pad just across a wall
                // has to pay the entire walk to a real opening.
                float score = entry.Cost + .35f * Vector3.Distance(from, p) + tilt * 2;
                options.Add(new(p, entry.Cost, score));
            }
        }
        cancel.ThrowIfCancellationRequested();
        return SpreadLandings(options);
    }

    private bool OpenColumn(int i, float floor)
    {
        var p = points[i];
        if (Same(i + 1, p.X, p.Z)) return false;
        // A ramp can connect an upper deck to the requested ground. Do not
        // target that deck when a nearer floor is directly underneath it.
        return !Same(i - 1, p.X, p.Z) ||
            Math.Abs(points[i - 1].Height - floor) > Math.Abs(p.Height - floor);
    }

    private static Landing[] SpreadLandings(List<Landing> options)
    {
        if (options.Count == 0) return [];
        static int Compare(Landing a, Landing b) => (a.Score, a.GroundCost, a.Point.X, a.Point.Z)
            .CompareTo((b.Score, b.GroundCost, b.Point.X, b.Point.Z));
        options.Sort(Compare);
        // Keep distant alternatives even on an apparently open plaza. The
        // nearby cluster can all be below one roof missing from the atlas.
        List<Landing> chosen = new(8) { options[0] };
        foreach (float spacing in new float[] { 12, 8, 5, 3, 1.5f })
        {
            foreach (var option in options)
            {
                bool distinct = true;
                foreach (var other in chosen)
                {
                    var delta = option.Point - other.Point;
                    if (delta.X * delta.X + delta.Z * delta.Z >= spacing * spacing) continue;
                    distinct = false;
                    break;
                }
                if (!distinct) continue;
                chosen.Add(option);
                if (chosen.Count == 8 || spacing >= 8) break;
            }
            if (chosen.Count == 8) break;
        }
        chosen.Sort(Compare);
        return chosen.ToArray();
    }
}
