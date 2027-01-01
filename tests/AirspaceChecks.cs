using System.Numerics;
using Sparrow;

internal static class AirspaceChecks
{
    internal static void Run(Action<bool, string> check)
    {
        List<AtlasTriangle> faces = [];
        void Floor(float lo, float hi, float side, float y)
        {
            faces.Add(new(new(lo, y, -side), new(lo, y, side), new(hi, y, side)));
            faces.Add(new(new(lo, y, -side), new(hi, y, side), new(hi, y, -side)));
        }

        static bool Avoids(Vector3 a, Vector3[] hints, Vector3 b, Func<Vector3, bool> blocked)
        {
            if (hints.Length is 0 or > 24) return false;
            foreach (var end in hints.Append(b))
            {
                float length = Vector3.Distance(a, end);
                if (!float.IsFinite(length) || length <= .001f) return false;
                int n = (int)MathF.Ceiling(length * 10);
                for (int k = 0; k <= n; ++k)
                    if (blocked(Vector3.Lerp(a, end, k / (float)n))) return false;
                a = end;
            }
            return true;
        }

        var start = new Vector3(-60, 3, 0);
        var goal = new Vector3(60, 3, 0);
        Floor(-65, 65, 22, 0);
        var flat = AtlasMesh.Bake(faces, 1);
        check(flat.AirHints(start, goal, false).Length == 0,
            "a clear direct line does not replace live flight planning");
        Floor(-2, 2, 22, 3);
        var ridge = AtlasMesh.Bake(faces, 1);
        var air = ridge.AirHints(start, goal, false);
        check(air.All(p => p != start && p != goal) &&
            Avoids(start, air, goal, p => Math.Abs(p.X) < 2.49f && p.Y < 3.64f),
            "fly above a continuous ridge, returning only intermediate hints");
        check(ridge.AirHints(start, goal, true).Length == 0,
            "a submerged trip cannot escape a ridge by leaving the known depth range");
        check(ridge.AirHints(start with { Y = 0 }, goal, false).Length == 0 &&
            ridge.AirHints(start, goal with { X = 77 }, false).Length == 0 &&
            ridge.AirHints(start, new(float.NaN, 0, 0), false).Length == 0,
            "missing support, grounded or invalid endpoints produce no speculative controls");

        faces.Clear();
        Floor(-65, 65, 28, -10);
        Floor(-2, 2, 8, -8);
        var bay = AtlasMesh.Bake(faces, 1);
        var deep = start with { Y = -8 };
        var shallows = goal with { Y = -8 };
        var dive = bay.AirHints(deep, shallows, true);
        check(dive.All(p => p.Y <= -8) && Avoids(deep, dive, shallows,
            p => Math.Abs(p.X) < 2.49f && Math.Abs(p.Z) < 8.49f),
            "route around a submerged obstruction without assuming free space above the waterline");

        faces.Clear();
        Floor(-65, 65, 12, 0);
        Floor(-12, 12, 12, 6);
        var deck = AtlasMesh.Bake(faces, 1);
        var high = goal with { Y = 10 };
        check(deck.AirHints(start, goal, false).Length == 0 &&
            Avoids(start, deck.AirHints(start, high, false), high,
                p => Math.Abs(p.X) < 12.49f && p.Y is > 4.21f and < 6.64f),
            "allow the lower passage but never cut up through the deck when simplifying");
        faces.Clear();
        Floor(-65, -1, 22, 0);
        Floor(1, 65, 22, 0);
        check(AtlasMesh.Bake(faces, 1).AirHints(start, goal, false).Length == 0,
            "a single missing column across the corridor remains unknown even between coarse nodes");

        faces.Clear();
        Floor(-1510, 1510, 10, 0);
        Floor(-6, 6, 5, 3);
        var far = AtlasMesh.Bake(faces, .625f);
        var west = new Vector3(-1500, 3, 0);
        var east = new Vector3(1500, 3, 0);
        check(Avoids(west, far.AirHints(west, east, true), east, p =>
            p.Y > 3 || Math.Abs(p.X) < 5.93f && Math.Abs(p.Z) < 5.30f),
            "a three-kilometre dive around a bank fits the same search budget");

        faces.Clear();
        Floor(-360, 360, 10, 0);
        Floor(-6, 6, 10, 3);
        Floor(32, 360, 10, 5);
        var tunnel = AtlasMesh.Bake(faces, 1.25f);
        west = new(-350, 3, 0);
        east = new(350, 3, 0);
        static bool Blocked(Vector3 p) => Math.Abs(p.X) < 5.62f && p.Y < 3.64f ||
            p.X > 31.88f && p.Y > 3.21f;
        check(Avoids(west, tunnel.AirHints(west, east, false), east, Blocked) &&
            Avoids(east, tunnel.AirHints(east, west, false), west, Blocked),
            "climb over a ridge and enter the lower passage in either direction");

        var key = AtlasMesh.CacheKey("airspace", "test");
        var file = Path.Combine(Path.GetTempPath(), $"sparrow-air-{Guid.NewGuid():N}.bin");
        try
        {
            ridge.Save(file, key);
            var loaded = AtlasMesh.Load(file, key);
            check(loaded.AirHints(start, goal, false).SequenceEqual(air) &&
                loaded.Route(start with { Y = 0 }, goal with { Y = 0 }).Length > 1,
                "disk cache retains both the original ground route and derived air hints");
        }
        finally { if (File.Exists(file)) File.Delete(file); }
        bool cancelled = false;
        try { ridge.AirHints(start, goal, false, new CancellationToken(true)); }
        catch (OperationCanceledException) { cancelled = true; }
        check(cancelled, "cancelled volume searches cannot produce late control points");
    }
}
