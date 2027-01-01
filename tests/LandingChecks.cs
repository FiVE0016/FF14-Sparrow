using System.Numerics;
using Sparrow;

internal static class LandingChecks
{
    internal static void Run(Action<bool, string> check)
    {
        List<AtlasTriangle> faces = [];
        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            faces.Add(new(a, b, c));
            faces.Add(new(a, c, d));
        }
        void Floor(float lo, float hi, float front, float back, float y) =>
            Quad(new(lo, y, front), new(lo, y, back), new(hi, y, back), new(hi, y, front));
        void Wall(float x, float front, float back) =>
            Quad(new(x, 0, front), new(x, 2, front), new(x, 2, back), new(x, 0, back));
        var air = new Vector3(70, 28, 0);
        var goal = Vector3.Zero;
        Floor(-24, 24, -24, 24, 0);
        var field = AtlasMesh.Bake(faces);
        var pads = field.LandingOptions(air, goal, .1f, true);
        check(pads.Length == 8 && pads[0].Point == goal && pads[0].GroundCost == 0 &&
            pads.Zip(pads.Skip(1)).All(pair => pair.First.Score <= pair.Second.Score) &&
            pads.All(p => p.GroundCost <= 18 && p.GroundCost + .001f >= Vector3.Distance(p.Point, goal)),
            "bounded landing options use the original floor, sorted by travel cost");
        check(pads.Any(p => p.Point.X >= 11.9f) && pads.Select(p => p.Point).Distinct().Count() == pads.Length &&
            pads.SequenceEqual(field.LandingOptions(air, goal, .1f, true)),
            "retain distinct, repeatable fallback pads beyond local roof clutter");
        check(field.LandingOptions(air, goal, 3, false).Length == 0 &&
            field.LandingOptions(air, goal with { Y = 1.8f }, 3, true).Length == 0 &&
            field.LandingOptions(air, new(.25f, 0, 0), .1f, true).Length == 0,
            "airborne aims and unsupported sub-cell tolerances cannot imply a ground target");
        check(field.LandingOptions(air, new(25, 0, 0), 4, true).Length == 0 &&
            field.LandingOptions(new(float.NaN, 0, 0), goal, 1, true).Length == 0 &&
            field.LandingOptions(air, goal, float.PositiveInfinity, true).Length == 0,
            "no projection across a missing cell or from invalid coordinates");

        Floor(-5, 5, -5, 5, 4);
        var bridge = AtlasMesh.Bake(faces);
        var below = bridge.LandingOptions(air, goal, 2, true);
        var above = bridge.LandingOptions(air, goal with { Y = 4 }, 2, true);
        check(below.Length > 1 && below.All(p => p.Point.Y == 0 &&
            Math.Max(Math.Abs(p.Point.X), Math.Abs(p.Point.Z)) > 5 + bridge.Pitch),
            "a street under a bridge requires a clear approach outside the deck");
        check(above.Length > 0 && above.All(p => p.Point.Y == 4),
            "the same coordinates on the bridge must never snap to the street");

        faces.Clear();
        Floor(-14, 14, -14, 14, 0);
        Floor(-14, 7, -14, 14, 4);
        var cave = AtlasMesh.Bake(faces);
        var mouth = cave.LandingOptions(-air, goal, .2f, true);
        check(mouth.Length > 1 && mouth.All(p => p.Point.X > 7 && p.Point.Y == 0 &&
            cave.Route(p.Point, goal, .01f) is [.., var end] && end == goal &&
            cave.Route(goal, p.Point, .01f) is [.., var pad] && pad == p.Point),
            "cave mouth supports both a verified walk in and a walk out to take off");
        Wall(1.1f, -14, 14);
        check(AtlasMesh.Bake(faces).LandingOptions(air, goal, 4, true).Length == 0,
            "an uncovered platform beyond a sealed wall is not an alternative");

        faces.Clear();
        Floor(-14, 14, -14, 14, 0);
        Floor(-14, 2, -14, 14, 4);
        Wall(1.1f, -14, 4);
        var detour = AtlasMesh.Bake(faces).LandingOptions(air, goal, .5f, true);
        check(detour.Length > 1 && detour[0].Point.Z > 3 &&
            detour[0].GroundCost > Vector3.Distance(goal, detour[0].Point) + .5f,
            "a wall prices the walk through the opening, not a straight line through the wall");

        faces.Clear();
        Floor(-8, 8, -.2f, .2f, 0);
        check(AtlasMesh.Bake(faces).LandingOptions(air, goal, 1, true).Length == 0,
            "a one-cell ledge can be walkable without being a stable landing pad");
        faces.Clear();
        Floor(-24, 24, -24, 24, 0);
        Floor(-20, 20, -20, 20, 5);
        check(AtlasMesh.Bake(faces).LandingOptions(air, goal, 1, true).Length == 0,
            "do not cross the local walk budget to escape a long tunnel");
        bool cancelled = false;
        try { field.LandingOptions(air, goal, 1, true, new CancellationToken(true)); }
        catch (OperationCanceledException) { cancelled = true; }
        check(cancelled, "cancelled searches cannot provide late landing suggestions");
    }
}
