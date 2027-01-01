using System.Numerics;

namespace Sparrow;

internal sealed partial class Terrain
{
    // Only soft preferences are cached. The actor sweep, narrow ledges and
    // live steering always query the scene on the framework thread.
    internal FlightField Flight(Vector3 goal,float tolerance,Vector3? start=null) => new(scene,goal,tolerance,[],start);

    internal readonly struct FlightField(IProbe source, Vector3 goal, float tolerance,
        Dictionary<Vector3,float>? samples,Vector3? start=null)
    {
        private const float Floor = 1.25f;
        private static readonly Vector3[] Sides = [Vector3.UnitX,-Vector3.UnitX,Vector3.UnitZ,-Vector3.UnitZ];

        private float Margin(Vector3 p,bool full)
        {
            if(samples!=null && samples.TryGetValue(p,out var prior)) return prior;
            if(!source.Cast(p+Up*.12f,-Up,Floor+.12f,out var ground)) return float.PositiveInfinity;
            float cost=ground is {} floor ? 4*Math.Clamp(1-(p.Y-floor.Y)/Floor,0,1) : 0;
            if(!full) return cost;
            if(cost<1)
            {
                if(!source.Cast(p+Up*1.55f,Up,.45f,out var roof)) return float.PositiveInfinity;
                if(roof.HasValue) cost=1;
                else foreach(var side in Sides)
                {
                    if(!source.Cast(p+Up*.74f,side,.68f,out var wall)) return float.PositiveInfinity;
                    if(wall.HasValue) { cost=1;break; }
                }
            }
            if(samples!=null)
            {
                // A field belongs to one planner and one loaded scene only.
                if(samples.Count>=4096) samples.Clear();
                samples[p]=cost;
            }
            return cost;
        }

        // Keep room to descend into the requested sphere. There is no
        // required minimum altitude at takeoff or inside a tight passage.
        private float Weight(Vector3 p) => Math.Clamp(Vector3.Distance(p,goal)-tolerance-2,0,1);

        internal float KnownPenalty(Vector3 p) =>
            samples!=null && samples.TryGetValue(p,out var value) ? Weight(p)*value : 0;

        internal float Cost(Vector3 from,Vector3 to,bool shortcut=false)
        {
            float length=Vector3.Distance(from,to);
            if(length<.001f || Vector3.Distance(from,goal)<=tolerance+2 &&
                Vector3.Distance(to,goal)<=tolerance+2) return 0;
            // An edge can graze the lip of a step between two downcasts.
            // Sweep below the feet too, independently of the hard body rays.
            if(!source.Cast(from-Up*.55f,(to-from)/length,length,out var lip))
                return float.PositiveInfinity;
            float cost=0;
            if(lip is {} hit)
            {
                var above=hit+Up*.55f;
                // On ascent the lowered probe can start below the takeoff pad.
                if(from!=start || to.Y<=from.Y || Vector3.DistanceSquared(above,from)>1)
                    cost=3*Weight(above);
            }
            int n=(int)MathF.Ceiling(length/1.2f);
            for(int i=1;i<=n;i++)
            {
                var p=i==n ? to : Vector3.Lerp(from,to,i/(float)n);
                float weight=Weight(p);
                // Adjacent A* nodes share the endpoint probes. Straight runs
                // and shortcuts also check the sides between endpoints.
                if(weight>0) cost=Math.Max(cost,weight*Margin(p,shortcut || i==n));
            }
            // A short wall can sit wholly between two grid columns. Check
            // cross-track distance even on sloped edges between those columns.
            var side=Vector3.Cross(to-from,Up);
            if(!shortcut && cost<1 && side.LengthSquared()>.01f)
            {
                var mid=Vector3.Lerp(from,to,.5f);
                var chest=mid+Up*.74f;
                side=Vector3.Normalize(side);
                if(!source.Cast(chest,side,.68f,out var left) ||
                    !source.Cast(chest,-side,.68f,out var right)) return float.PositiveInfinity;
                if(left.HasValue || right.HasValue) cost=Math.Max(cost,Weight(mid));
            }
            return length*cost;
        }
    }

    // Live correction for a low pass, including drift from the planned line.
    // Keep both legs short and return to the original waypoint. No change to
    // waypoint consumption, automatic landing or the caller's goal tolerance.
    internal bool TryFlightLift(Vector3 from,Vector3 next,Vector3 goal,float tolerance,
        IRisk risk,out Vector3 aim)
    {
        aim=next;
        var delta=next-from;
        float length=delta.Length();
        if(!(length is >=1.8f and <=8f) || (delta with {Y=0}).LengthSquared()<2.25f ||
            Vector3.Distance(next,goal)<=tolerance+2 || Vector3.Distance(from,goal)<=tolerance+2) return false;
        float lift=0;
        int n=(int)MathF.Ceiling(length/.75f);
        for(int i=1;i<n;i++)
        {
            var p=Vector3.Lerp(from,next,i/(float)n);
            if(!scene.Cast(p+Up*.12f,-Up,1.02f,out var floor)) return false;
            if(floor is {} h) lift=MathF.Max(lift,1.25f-(p.Y-h.Y));
        }
        if(!scene.Cast(from-Up*.55f,delta/length,length,out var lip)) return false;
        if(lip.HasValue) lift=Math.Max(lift,1.1f);
        if(lift<=0) return false;
        var raised=Vector3.Lerp(from,next,.5f)+Up*Math.Min(length*.33f,lift);
        float cost=risk.Cost(from,raised)+risk.Cost(raised,next);
        float allowed=risk.Cost(from,next);
        if(!float.IsFinite(cost) || !float.IsFinite(allowed) || cost>allowed+.001f ||
            !Clear(from,raised,TravelMode.Flight) || !Clear(raised,next,TravelMode.Flight)) return false;
        var field=new FlightField(scene,goal,tolerance,null);
        float direct=field.Cost(from,next);
        if(!float.IsFinite(direct) || !(field.Cost(from,raised)+field.Cost(raised,next)<direct-.05f)) return false;
        aim=raised;
        return true;
    }
}
