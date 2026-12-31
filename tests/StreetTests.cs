using System.Numerics;

namespace Sparrow;

internal static class StreetTests
{
    public static void Run(Action<bool,string> check)
    {
        var start = Vector3.Zero;
        int failures = 0;
        foreach (var (description,scene,goal,tolerance,expected) in new (string,Road,Vector3,float,bool)[] {
            ("offset narrow gate",new Road(narrow:true),new(10,0,0),.4f,true),
            ("housing wall detour",new Road(wall:52),new(14,0,0),2,true),
            ("door near blocked center",new Road(wall:100,edge:1.8f),new(3.5f,0,0),2,true),
            ("up stairs",new Road(stairs:true),new(15,5,0),1,true),
            ("down ramp",new Road(slope:-.45f),new(35,-15.75f,0),1,true),
            ("closed alley",new Road(wall:500),new(12,0,0),2,false),
            ("unreachable floor",new Road(),new(0,8,0),2,false),
        })
        {
            var map = new Terrain(scene);
            var planner = new Planner(start,goal,TravelMode.Ground,tolerance,map,ThreatMap.Empty);
            int probes = 0;
            while (probes < 60000 && !planner.Advance(1)) probes++;
            bool correct = planner.Reached == expected && probes < 60000;
            Console.WriteLine($"Street: {description} reached={planner.Reached} probes={probes} points={planner.Path.Count}");
            if (!correct) failures++;
            var at = start;
            foreach (var p in planner.Path)
            {
                if (!map.Clear(at,p,TravelMode.Ground)) throw new InvalidOperationException("unvalidated edge " + description);
                at = p;
            }
            if (planner.Reached && Vector3.Distance(at,goal) > tolerance) failures++;
            if (expected)
            {
                var session = new RouteSession(map,start,goal,tolerance,TravelMode.Ground,ThreatMap.Empty,0);
                var here = start;
                for (int frame = 1; frame < 3000 && session.State == Phase.Active; frame++)
                {
                    session.Tick(here,ThreatMap.Empty,frame*16);
                    if (session.Aim is not { } next) continue;
                    var delta = next-here;
                    here += delta * MathF.Min(1,.096f/delta.Length());
                }
                if (session.State != Phase.Arrived || Vector3.Distance(here,goal) > tolerance)
                    throw new InvalidOperationException($"failed street traversal {description} {session.Status}");
            }
        }
        check(failures == 0, "detours, narrow entrances, terminal radius, stairs and isolated floors");

        var free = ThreatMap.Empty;
        var x = Vector3.UnitX;
        RouteSession Move(Road road, float speed = 6, float distance = 30)
        {
            var session = new RouteSession(new Terrain(road),start,x*distance,1,TravelMode.Ground,free,0);
            for (int i = 0; i <= 10; i++) session.Tick(x*(speed*i*.016f),free,i*16);
            return session;
        }
        const long begin = 176;
        var active = Move(new Road());
        var pos = x*1.056f;
        var limit = active.GroundDeadline(pos,free,begin,0);
        check(limit > begin && limit <= begin + 220,"brief ground command only on verified level approach");
        check(active.GroundDeadline(pos + Vector3.UnitZ,free,begin,0) == 0 &&
              active.GroundDeadline(pos + Vector3.UnitY,free,begin,0) == 0 &&
              active.GroundDeadline(pos,free,begin+220,220) == 0 &&
              active.GroundDeadline(pos,free,begin+450,1) == 0,"deviation, stale check and hard time limit");
        check(Move(new Road(),12).GroundDeadline(pos*2,free,begin,0) == 0 &&
              Move(new Road(),0).GroundDeadline(start,free,begin,0) == 0 &&
              Move(new Road(),distance:2.5f).GroundDeadline(pos,free,begin,0) == 0,
              "fast movement, no progress and near goal stop immediately");
        check(Move(new Road(bump:true)).GroundDeadline(pos,free,begin,0) == 0 &&
              Move(new Road(slope:.3f)).GroundDeadline(pos,free,begin,0) == 0,
              "stairs and bumps between level endpoints cannot coast");
        var danger = new ThreatMap(new(50,Radius:7,Margin:1),start,[new(21,123,x*14,50)],[]);
        check(active.GroundDeadline(pos,danger,begin,0) == 0,"new threat invalidates ground command");
        var memory = new Obstacles();
        var goalPoint = x*20;
        void Seed(Obstruction kind = Obstruction.Collision,bool flag = true)
        {
            memory.Clear();
            memory.Bind(11,12,13,14,goalPoint,100,flag);
            memory.Report(start,x*5,kind,100);
        }
        Seed();
        float Cost(long now) => memory.Apply(free,now).Cost(start,x*5);
        check(Cost(100)>Cost(45100) && Cost(45100)>0 && Cost(90100)==0,"verified collision cost decays for 90 seconds");
        Seed(Obstruction.NoProgress);
        check(Cost(100)>Cost(30100) && Cost(60100)==0,"no-progress cost decays for 60 seconds");
        Seed();
        var remembered = memory.Apply(free,100);
        check(remembered.Cost(x*5,start)==0 && remembered.Cost(start,Vector3.UnitZ*4)==0 &&
              remembered.Cost(Vector3.UnitY*3,x*5+Vector3.UnitY*3)==0,"retreat, side step and other floor are not blocked");
        memory.Bind(11,12,13,14,goalPoint+Vector3.UnitY*30,200,true);
        check(Cost(200)>0,"same XZ flag can be reprojected at a different height");
        memory.Bind(11,12,13,14,goalPoint+Vector3.UnitZ*2,300,true);
        check(Cost(300)>0,"nearby flag kept");
        memory.Bind(11,12,13,14,goalPoint+Vector3.UnitZ*4,400,true);
        check(Cost(400)==0,"scope cannot walk away by chaining nearby targets");
        Seed(flag:false);
        memory.Bind(11,12,13,14,goalPoint+Vector3.UnitY*4,200);
        check(Cost(200)==0,"explicit three-dimensional destination must stay on the same floor");
        foreach (var identity in new (ulong owner,uint world,uint zone,uint instance)[] {
            (99,12,13,14),(11,99,13,14),(11,12,99,14),(11,12,13,99),(0,12,13,14) })
        {
            Seed();
            memory.Check(identity.owner,identity.world,identity.zone,identity.instance,300);
            check(!memory.Bound && memory.Count==0,"identity, world, area or instance mismatch clears all evidence");
        }
        memory.Bind(11,12,13,14,goalPoint,100);
        var changing = new RouteSession(new Terrain(new Road()),start,goalPoint,1,TravelMode.Ground,free,100,obstacles:memory);
        for (int n = 0; n < 20 && changing.Aim == null; n++) changing.Tick(start,free,110+16*n);
        changing.Tick(start,danger,900,true);
        check(changing.Replans == 1 && memory.Empty,"threat changes do not teach a physical obstacle");
        memory.Exhausted(start,1100);
        check(memory.Count == 0 && memory.Widen(start,1200) && !memory.Widen(x*20,1200) &&
              !memory.Widen(start,91100),"search exhaustion varies sampling near original start without inventing a wall");
        check(new Terrain(new Road(wall:4)).BlockedEdge(start,x*5,out var safe) && safe.X is > 0 and < .9f &&
              !new Terrain(new World(broken:true)).BlockedEdge(start,x*5,out _),"confirm failed edge and reject a missing collision probe");
        Seed();
        for (int n = 0; n < 25; n++) memory.Report(start,x*5,Obstruction.Collision,200+n);
        check(memory.Count == 16,"bounded in-memory obstacle observations");
        memory.Clear();
        check(!memory.Bound && memory.Empty,"clear releases scope and all route costs");
    }

    // Analytic road surfaces, not a capture of any player's district.
    internal sealed class Road(bool narrow = false, float wall = 0, float edge = .9f, bool stairs = false,
        float slope = 0, bool bump = false) : IProbe
    {
        public bool Cast(Vector3 a, Vector3 d, float length, out Vector3? hit)
        {
            hit = null;
            if (d == -Vector3.UnitY)
            {
                float floor = stairs ? .25f*MathF.Floor(a.X / .75f) : slope*a.X;
                if (bump && a.X is >= 2 and <= 3.5f) floor += .25f;
                if (a.Y >= floor && a.Y-length <= floor) hit = a with { Y = floor };
                return true;
            }
            if (wall != 0 && d.X != 0)
            {
                float t = (edge-a.X)/d.X;
                if (t >= 0 && t <= length && MathF.Abs(a.Z + d.Z*t) <= wall) hit = a + d*t;
            }
            if (narrow)
            {
                int count = (int)MathF.Ceiling(length/.08f);
                for (int i = 0; i <= count; i++)
                {
                    var p = a + d*(length*i/count);
                    if (p.X is >= 2 and <= 5 && MathF.Abs(p.Z-.625f) >= .42f) { hit = p; break; }
                }
            }
            return true;
        }
    }
}
