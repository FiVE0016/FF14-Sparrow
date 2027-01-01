using System.Numerics;

namespace Sparrow;

internal static class SpatialChecks
{
    private sealed class Baseline : IRisk
    {
        public float Cost(Vector3 from,Vector3 to) => 3;
    }

    internal static void Run(Action<bool,string> check)
    {
        var memory = new SpatialExperience();
        var risk = new Baseline();
        var start = Vector3.Zero;
        var x = Vector3.UnitX;
        var y = Vector3.UnitY;
        var z = Vector3.UnitZ;
        const int t = 100;
        void Bind() => memory.Bind(11,22,0,TravelMode.Flight);
        bool Empty(long now = t) => ReferenceEquals(memory.Apply(risk,now),risk);

        memory.Report(start,4*x,t);
        Bind();
        memory.Report(start,start,t);
        memory.Report(start,new(float.NaN,0,0),t);
        memory.Report(new(0,float.PositiveInfinity,0),x,t);
        check(Empty(),"unbound, zero and invalid spatial directions do not teach obstacles");
        memory.Report(start,x*400,t);
        Bind();
        var first = memory.Apply(risk,t);
        float cost = first.Cost(start,x*4);
        check(cost > 3 && float.IsFinite(cost) && first.Cost(x*4,x*8) == 3 &&
            first.Cost(start,1.5f*x)+first.Cost(1.5f*x,x*4) == cost+3,
            "local soft cost only once for a subdivided long heading, preserves underlying risk");
        check(first.Cost(x*4,start) == 3 && first.Cost(start,z*4) == 3 &&
            first.Cost(2*y,2*y+4*x) == 3 && first.Cost(2*z,2*z+4*x) == 3 &&
            first.Cost(x,2*x+3*y) == 3,
            "reverse, perpendicular, steep bypass and adjacent flight levels remain available");
        memory.Report(start,x*4,t);
        check(memory.Apply(risk,t).Cost(start,x*4) == cost &&
            memory.Apply(risk,t+30_000).Cost(start,x*4) == (cost+3)/2 && Empty(t+60_000) &&
            first.Cost(start,x*4) == cost,
            "repeat does not stack, new searches decay and expire, original snapshot stays immutable");

        foreach (var identity in new (ulong actor,uint zone,uint instance,TravelMode mode)[] {
            (12,22,0,TravelMode.Flight),(11,23,0,TravelMode.Flight),(11,22,1,TravelMode.Flight),
            (11,22,0,TravelMode.Dive),(11,22,0,TravelMode.Ground),(0,22,0,TravelMode.Flight),(11,0,0,TravelMode.Dive) })
        {
            Bind();
            memory.Report(start,x*4,t);
            memory.Bind(identity.actor,identity.zone,identity.instance,identity.mode);
            check(Empty(),"spatial experience never crosses actor, territory, instance or medium");
        }

        memory.Bind(11,22,0,TravelMode.Dive);
        memory.Report(start,-y*6,t);
        var down = memory.Apply(risk,t);
        check(down.Cost(start,-y*4) > 3 && down.Cost(-y*4,start) == 3 &&
            down.Cost(2*x,2*x-4*y) == 3 && down.Cost(start,-y) == 3,
            "vertical dive is directional and limited to the blocked depth and location");
        memory.Passed(-y*3,start,t+1);
        memory.Passed(start,-y,t+2);
        memory.Passed(x,x-4*y,t+3);
        memory.Passed(start,-y*20,t+4);
        check(!Empty(t+4),"retreat, partial progress, parallel swim and discontinuous jump do not erase a dive obstruction");
        memory.Passed(-1.45f*y,-1.55f*y,t+5);
        check(Empty(t+5) && down.Cost(start,-y*4) > 3,
            "actual consecutive positions crossing the core clear only subsequent plans");

        Bind();
        for (int i=0; i<13; i++) memory.Report(i*4*z,i*4*z+4*x,t+i);
        var capped = memory.Apply(risk,t+13);
        check(capped.Cost(start,4*x) == 3 && capped.Cost(4*z,4*z+4*x) > 3 &&
            capped.Cost(48*z,48*z+4*x) > 3 && Empty(t-1),
            "bounded history evicts the oldest direction and discards future timestamps");
        memory.Report(start,x*4,t);
        memory.Clear();
        memory.Report(start,x*4,t);
        check(Empty(),"clear releases all spatial marks and requires a fresh binding");
    }
}
