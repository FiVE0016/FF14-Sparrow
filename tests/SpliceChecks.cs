using System.Numerics;

namespace Sparrow;

internal static class SpliceChecks
{
    // The static road is straight. The live scene alone knows about the
    // five fences. They are far enough apart to require separate repairs.
    private static readonly float[] Fences = [25.4f, 81.65f, 137.9f, 194.15f, 250.4f];
    private const float HalfWidth = 1.85f;

    private sealed class Street : IProbe
    {
        internal readonly bool[] Seen = new bool[Fences.Length];
        public bool Cast(Vector3 origin, Vector3 direction, float distance, out Vector3? hit)
        {
            hit = null;
            if (direction.Y < 0 && origin.Y >= 0 && origin.Y + direction.Y * distance <= 0)
            {
                distance = -origin.Y / direction.Y;
                hit = origin + direction * distance;
            }
            if (direction.X == 0) return true;
            for (int i = 0; i < Fences.Length; ++i)
            {
                float t = (Fences[i] - origin.X) / direction.X;
                if (t < 0 || t > distance) continue;
                var p = origin + t * direction;
                if (MathF.Abs(p.Z) > HalfWidth || p.Y is < 0 or > 4) continue;
                Seen[i] = true;
                hit = p;
                distance = t;
            }
            return true;
        }
    }

    internal static void Run(Action<bool, string> check)
    {
        Vector3 a = new(-8,0,-16), b = new(-8,0,16), c = new(288,0,16), d = new(288,0,-16);
        var mesh = AtlasMesh.Bake([new(a,b,c), new(a,c,d)]);
        var start = Vector3.Zero;
        var goal = new Vector3(280,0,0);
        var risk = ThreatMap.Empty;
        var initial = mesh.Route(start,goal);
        check(initial.Length > 40 && initial[^1] == goal && initial.All(p => MathF.Abs(p.Z) < .1f),
            "280m static route starts straight through the live fences");

        foreach (bool cancel in new[] { false, true })
        {
            var scene = new Street();
            var memory = new Obstacles();
            memory.Bind(1,1,1,1,goal,0,false);
            var route = new RouteSession(new Terrain(scene),start,goal,1,TravelMode.Ground,risk,0,obstacles:memory);
            var here = start;
            bool started = false, lostTail = false, clipped = false, stopped = false;
            int verified = 0;
            var crossed = new bool[Fences.Length];
            for (int frame = 0; frame < 6500 && route.State == Phase.Active; ++frame)
            {
                long now = frame * 16L;
                route.Offer(mesh,here,risk,now);
                route.Tick(here,risk,now);
                if (route.State != Phase.Active) break;
                if (cancel && scene.Seen[0] && route.Aim == null)
                {
                    route.End(Phase.Cancelled,"stop");
                    stopped = true;
                    for (int n = 1; n <= 40; ++n)
                    {
                        route.Offer(mesh,here,risk,now + n * 100);
                        route.Tick(here,risk,now + n * 100);
                        stopped &= route.State == Phase.Cancelled && route.Aim == null && route.CompletePath.Count == 0;
                    }
                    break;
                }
                started |= route.CompletePath.Count > 0;
                if ((started || route.Aim != null) && ((uint)route.CompleteIndex >= route.CompletePath.Count ||
                    route.CompletePath[^1] != goal)) lostTail = true;
                if (route.Repairs > verified)
                {
                    // Compare the untouched suffix, not just the last point:
                    // a direct line to the original goal isn't a valid splice.
                    var suffix = initial.Where(p => p.X > here.X + 20).ToArray();
                    if (suffix.Length < 2 || !route.CompletePath.TakeLast(suffix.Length).SequenceEqual(suffix))
                        lostTail = true;
                    verified = route.Repairs;
                }
                if (route.Aim is not { } aim)
                {
                    if (!started) Thread.Sleep(2);
                    continue;
                }
                var delta = aim - here;
                var next = here + delta * MathF.Min(1, .096f / MathF.Max(delta.Length(), .0001f));
                for (int i = 0; i < Fences.Length; ++i)
                {
                    if (here.X >= Fences[i] || next.X < Fences[i]) continue;
                    float t = (Fences[i] - here.X) / (next.X - here.X);
                    clipped |= MathF.Abs(Vector3.Lerp(here,next,t).Z) <= HalfWidth;
                    crossed[i] = true;
                }
                here = next;
            }
            if (cancel)
            {
                check(started && stopped, "stop during a live detour cannot revive steering or the saved tail");
                continue;
            }
            Console.WriteLine($"Splice {route.State} {route.Status} at {here}, repairs={route.Repairs}, " +
                $"atlas replans={route.AtlasReplans}, seen={scene.Seen.Count(v => v)}, lost tail={lostTail}");
            check(route.State == Phase.Arrived && Vector3.Distance(here,goal) <= 1,
                "one 280m session reaches its original goal despite separate live obstructions");
            check(started && !lostTail && verified >= 4,
                "at least four splices preserve the downstream route throughout repair and movement");
            check(!clipped && crossed.All(v => v) && scene.Seen.Count(v => v) >= 4,
                "the actor walks around the fences without crossing their collision planes");
        }
    }
}
