using System.Numerics;

namespace Sparrow;

internal sealed partial class AtlasMesh
{
    private readonly record struct AirCell(int Along, int Sideways, int Lift);
    private readonly record struct AirVisit(float Cost, AirCell Previous, bool Closed);

    // A sparse corridor in the frame of the requested trip. Only consult
    // cached static spans. They cannot prove that a space contains water,
    // that an overhang is clear, or that the game allows movement through it.
    // Results exclude both endpoints and must go through the live planner.
    internal Vector3[] AirHints(Vector3 from, Vector3 goal, bool diving, CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();
        var delta = goal - from;
        float distance = delta.Length();
        var lateral = new Vector3(-delta.Z, 0, delta.X);
        if (!(from.LengthSquared() <= 1e8f && goal.LengthSquared() <= 1e8f &&
            distance is >= 8 and <= 3072 && lateral.LengthSquared() >= 16)) return [];

        int columns = 196608;
        if (!AirLine(from, from, ref columns) || !AirLine(goal, goal, ref columns) ||
            AirLine(from, goal, ref columns)) return [];

        // If just one end is under a low deck, begin on that floor.
        // Otherwise the search can spend its budget on top of the deck
        // before finding an opening to the lower passage.
        var rise = Vector3.UnitY * 6;
        bool reverse = !AirLine(goal, goal + rise, ref columns) && AirLine(from, from + rise, ref columns);
        if (reverse)
        {
            (from, goal) = (goal, from);
            delta = -delta;
            lateral = -lateral;
        }

        float pitch = Math.Clamp(distance / 256, 4, 8);
        int steps = (int)MathF.Ceiling(distance / pitch);
        lateral = Vector3.Normalize(lateral) * 4;
        var finish = new AirCell(steps, 0, 0);
        var maxY = Math.Max(from.Y, goal.Y);
        Vector3 Position(AirCell k) => k == finish ? goal :
            from + delta * (k.Along / (float)steps) + lateral * k.Sideways + Vector3.UnitY * (k.Lift * 3);

        // The grid is local to this query. No volume proportional to the
        // area of the territory, persisted cache changes or shared scratch.
        ReadOnlySpan<AirCell> moves =
        [
            new(1,0,0), new(1,1,0), new(1,-1,0), new(1,0,1), new(1,0,-1),
            new(0,1,0), new(0,-1,0), new(0,0,1), new(0,0,-1), new(-1,0,0)
        ];
        var open = new PriorityQueue<AirCell, float>();
        var visited = new Dictionary<AirCell, AirVisit>(512) { [default] = default };
        open.Enqueue(default, 0);
        while (open.TryDequeue(out var k, out _))
        {
            cancel.ThrowIfCancellationRequested();
            var current = visited[k];
            if (current.Closed) continue;
            if (k == finish) break;
            visited[k] = current with { Closed = true };
            var here = Position(k);
            foreach (var m in moves)
            {
                var next = new AirCell(k.Along + m.Along, k.Sideways + m.Sideways, k.Lift + m.Lift);
                if (next.Along < 0 || next.Along > steps || Math.Abs(next.Sideways) > 12 || Math.Abs(next.Lift) > 12)
                    continue;
                bool known = visited.TryGetValue(next, out var old);
                if (known && old.Closed) continue;
                var p = Position(next);
                // No water surface is recorded in the static walkable mesh.
                // Never propose surfacing above the shallower trusted end.
                if (diving && p.Y > maxY) continue;
                float cost = current.Cost + Vector3.Distance(here, p);
                if (known && cost >= old.Cost) continue;
                if (!AirLine(here, p, ref columns))
                {
                    if (columns <= 0) return [];
                    continue;
                }
                if (visited.Count >= 4096) return [];
                visited[next] = new(cost, k, false);
                open.Enqueue(next, cost + Vector3.Distance(p, goal) * 1.12f);
            }
        }
        if (!visited.ContainsKey(finish)) return [];

        // Don't spend the visibility budget checking hundreds of points
        // on the same straight run in a kilometre-long corridor.
        List<Vector3> path = [goal];
        var ahead = finish;
        for (var k = visited[finish].Previous; k != default; k = visited[k].Previous)
        {
            var back = visited[k].Previous;
            if (ahead.Along + back.Along != k.Along * 2 ||
                ahead.Sideways + back.Sideways != k.Sideways * 2 ||
                ahead.Lift + back.Lift != k.Lift * 2)
                path.Add(Position(k));
            ahead = k;
        }
        path.Add(from);
        if (reverse) path.Reverse();
        // Trace backwards through the parent chain. Skip an intermediate
        // point only after checking every column along the replacement leg.
        List<Vector3> hints = [];
        for (int i = path.Count - 1; i > 0;)
        {
            cancel.ThrowIfCancellationRequested();
            int j = 0;
            while (!AirLine(path[i], path[j], ref columns))
            {
                if (columns <= 0 || ++j == i) return [];
            }
            if (j == 0) break;
            if (hints.Count == 24) return [];
            hints.Add(path[j]);
            i = j;
        }
        return hints.ToArray();
    }

    // Grid traversal checks the entire vertical interval in each crossed
    // column. Isolated point samples can jump through a thin bridge deck.
    private bool AirLine(Vector3 a, Vector3 b, ref int budget)
    {
        float x0 = a.X / size + .5f, z0 = a.Z / size + .5f;
        float x1 = b.X / size + .5f, z1 = b.Z / size + .5f;
        int x = (int)MathF.Floor(x0), z = (int)MathF.Floor(z0);
        int endX = (int)MathF.Floor(x1), endZ = (int)MathF.Floor(z1);
        int sx = Math.Sign(endX - x), sz = Math.Sign(endZ - z);
        float entry = a.Y;
        while (--budget >= 0)
        {
            if (x == endX && z == endZ) return AirColumn(x, z, entry, b.Y);
            float tx = x == endX ? float.PositiveInfinity : (x + (sx > 0 ? 1 : 0) - x0) / (x1 - x0);
            float tz = z == endZ ? float.PositiveInfinity : (z + (sz > 0 ? 1 : 0) - z0) / (z1 - z0);
            float exit = a.Y + (b.Y - a.Y) * Math.Min(tx, tz);
            if (!AirColumn(x, z, entry, exit)) return false;
            if (tx == tz && ((budget -= 2) < 0 ||
                !AirColumn(x + sx, z, exit, exit) || !AirColumn(x, z + sz, exit, exit)))
                return false;
            if (tx <= tz) x += sx;
            if (tz <= tx) z += sz;
            entry = exit;
        }
        return false;
    }

    private bool AirColumn(int x, int z, float a, float b)
    {
        int first = First(x, z);
        float foot = Math.Min(a, b) - .65f, head = Math.Max(a, b) + 1.8f;
        // No support is unknown space. A second floor above the head is
        // compatible with a lower passage, but crossing it is never a hint.
        if (first < 0 || points[first].Height > foot) return false;
        for (int i = first + 1; Same(i, x, z); ++i)
        {
            float h = points[i].Height;
            if (h > head) break;
            if (h >= foot) return false;
        }
        return true;
    }
}
