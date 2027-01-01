using System.Numerics;

namespace Sparrow;

internal static class FlightChecks
{
    internal static void Run(Action<bool,string> check)
    {
        var low=new Vector3(0,.1f,0);
        var free=ThreatMap.Empty;
        var flat=new Terrain(new Planes(floor:0));
        var goal=new Vector3(14,0,0);
        var climb=Solve(flat,Vector3.Zero,goal);
        check(climb.Reached && climb.Path.Any(p=>p.Y>=1.2f) && climb.Path[^1]==goal,
            "Leave the takeoff pad, keep a margin in transit and descend to the actual goal");
        var longFlight=Solve(flat,low,new(164,.1f,0));
        check(longFlight.Path.Any(p=>p.Y>=1.2f) && longFlight.Path[^1].X is >=28 and <=34,
            "A long low straight line begins with a short safe climb");
        var high=Solve(flat,new(0,12,0),new(164,12,0));
        check(high.Reached && high.Path[^1].X==164,"clear high flight still uses one long plan");
        var finish=new Vector3(164,.1f,0);
        var session=new RouteSession(flat,low,finish,.65f,TravelMode.Flight,free,0) { Airborne=true };
        var here=low;
        bool joined=false;
        int pauses=0;
        for (int frame=1;frame<1400 && session.State==Phase.Active;frame++)
        {
            session.Tick(here,free,frame*16);
            joined|=session.Observation.Contains("接续提前计算");
            session.Observation="";
            if(session.Aim is not { } steer)
            {
                if (here.X>5 && session.State==Phase.Active) pauses++;
                continue;
            }
            if (!flat.Clear(here,steer,TravelMode.Flight))
                throw new InvalidOperationException("An unverified join reached steering");
            float step=Math.Min(1,.29f/Math.Max(.0001f,Vector3.Distance(here,steer)));
            here=Vector3.Lerp(here,steer,step);
        }
        check(joined && session.State==Phase.Arrived && Vector3.Distance(here,finish)<=.65f,
            "live flight carries the next search through joins all the way to the real goal");
        check(pauses<10,$"lookahead keeps moving through verified long flight joins ({pauses} idle frames)");
        // Change the threat snapshot precisely at the first handover. A
        // previously verified segment must not override the new observation.
        var changed=new RouteSession(flat,low,finish,.65f,TravelMode.Flight,free,0) { Airborne=true };
        here=low;
        var threat=new Overhead();
        for(int frame=1;frame<300;frame++)
        {
            bool atTurn=changed.Path.Count>0 && Vector3.DistanceSquared(here,changed.Path[^1])<.09f;
            changed.Tick(here,atTurn?threat:free,frame*16);
            if (atTurn) break;
            if(changed.Aim is { } next)
                here=Vector3.Lerp(here,next,Math.Min(1,.29f/Math.Max(.0001f,Vector3.Distance(here,next))));
        }
        check(changed.State==Phase.Active && changed.Aim==null && changed.Status.Contains("威胁已变"),
            "reject a prepared flight when the latest risk is higher");
        var near=new Vector3(1.8f,0,0);
        var land=Solve(flat,low,near);
        check(land.Reached && land.Path.Count==1 &&
            !flat.TryFlightLift(low,near,near,.05f,free,out _),"Do not lift away from a close landing");
        var via=new Planner(low,new(2,.1f,0),TravelMode.Flight,.05f,flat,free,
            flightArrival:(goal,.05f));
        check(via.Advance(50000) && via.Reached && via.Path[^1].X==2,
            "A low intermediate guidance point is still reachable when it is not the landing goal");

        var alley=new Terrain(new Planes(wall:.48f,lo:3,hi:9));
        var around=Solve(alley,low,goal);
        check(around.Reached && around.Path.Any(p=>Math.Abs(p.Z)>1),
            "Parallel wall clearance survives shortcut smoothing");
        var shortWall=new Terrain(new Planes(wall:.45f,lo:4.8f,hi:5.2f));
        var across=Solve(shortWall,Vector3.Zero,goal);
        check(across.Reached && across.Path.Any(p=>Math.Abs(p.Z)>1),
            "A short wall between direct-route grid points also carries a margin");
        var tunnel=new Terrain(new Planes(floor:0,roof:1.85f,wall:.4f,both:true));
        var through=Solve(tunnel,low,new(12,.1f,0));
        check(through.Reached && through.Path.All(p=>p.Y<.25f && Math.Abs(p.Z)<.3f) &&
            !tunnel.TryFlightLift(low,new(4,.1f,0),goal,.05f,free,out _),
            "An unavoidable narrow low flight remains passable without steering into its roof");

        // A climbing diagonal skims the edge of a ledge. The existing foot
        // ray at +12 cm passes even though the path itself grazes the lip.
        var ledge=new Terrain(new Planes(floor:.68f,lo:.64f,hi:.83f));
        var diagonal=new Vector3(2,2,2);
        var field=ledge.Flight(goal,.05f);
        check(ledge.Clear(Vector3.Zero,diagonal,TravelMode.Flight) && field.Cost(Vector3.Zero,diagonal)>0 &&
            ledge.TryFlightLift(Vector3.Zero,diagonal,goal,.05f,free,out var raised) &&
            raised.Y>1.5f && ledge.Clear(raised,diagonal,TravelMode.Flight),
            "Low climbing flight over a thin ledge is detected and both legs of a lift are valid");
        var shelf=new Terrain(new Planes(floor:.95f,lo:1.4f,hi:2.6f));
        var begin=Vector3.UnitY;
        var end=new Vector3(4,1,0);
        check(shelf.TryFlightLift(begin,end,goal,.05f,free,out var aim) && aim.Y>1.5f &&
            !shelf.TryFlightLift(begin,end,goal,.05f,new Overhead(),out _),
            "An airborne correction cannot add threat exposure");
        var lowRisk=Solve(shelf,begin,new(10,1,0),new Overhead());
        check(lowRisk.Reached && lowRisk.Path.All(p=>p.Y<=1.1f),
            "A clearance detour cannot trade a safe direct route for a threatening one");

        var open=new Planes(lo:1.8f,hi:2.2f);
        var terrain=new Terrain(open);
        var local=terrain.Flight(goal,.05f);
        var path=Vector3.UnitX*2;
        var first=local.Cost(Vector3.Zero,path);
        int queries=open.Calls;
        local.Cost(Vector3.Zero,path);
        check(first==0 && open.Calls-queries<queries && open.Calls>queries,
            "Local flight samples reuse soft clearance but always recheck a swept edge");
        open.Floor=0;
        check(local.Cost(Vector3.UnitY*.3f,path+Vector3.UnitY*.3f)>0 &&
            terrain.Flight(goal,.05f).Cost(Vector3.Zero,path)>0,
            "A new planner reads changed terrain and heights in a column stay distinct");
    }

    private static Planner Solve(Terrain terrain,Vector3 from,Vector3 goal,IRisk? risk=null)
    {
        var plan=new Planner(from,goal,TravelMode.Flight,.05f,terrain,risk??ThreatMap.Empty);
        if(!plan.Advance(50000)) throw new InvalidOperationException("Flight search did not finish");
        foreach(var p in plan.Path)
        {
            if(!terrain.Clear(from,p,TravelMode.Flight)) throw new InvalidOperationException("Flight crossed a barrier");
            from=p;
        }
        return plan;
    }

    private sealed class Overhead : IRisk
    {
        public float Cost(Vector3 from,Vector3 to) => Math.Max(from.Y,to.Y)>1.1f?1:0;
    }

    // Horizontal and vertical collision surfaces with a finite span along X.
    private sealed class Planes(float? floor=null,float? roof=null,float? wall=null,bool both=false,
        float lo=float.NegativeInfinity,float hi=float.PositiveInfinity) : IProbe
    {
        internal int Calls;
        internal float? Floor=floor;

        public bool Cast(Vector3 origin,Vector3 direction,float distance,out Vector3? hit)
        {
            Calls++;
            Vector3? best=null;
            Plane(Floor,origin.Y,direction.Y);
            Plane(roof,origin.Y,direction.Y);
            Plane(wall,origin.Z,direction.Z);
            if(both) Plane(-wall,origin.Z,direction.Z);
            hit=best;
            return true;

            void Plane(float? value,float axis,float speed)
            {
                if(value==null || Math.Abs(speed)<1e-5f) return;
                float t=(value.Value-axis)/speed;
                if(t<0 || t>distance) return;
                var p=origin+direction*t;
                if(p.X<lo || p.X>hi) return;
                best=p;
                distance=t;
            }
        }
    }
}
