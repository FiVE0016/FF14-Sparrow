using System.Numerics;
using E=Sparrow.DrivePolicy.Evidence;

namespace Sparrow;

internal static class WaterChecks
{
    internal static void Run(Action<bool,string> check)
    {
        var x=Vector3.UnitX;
        var y=Vector3.UnitY;
        var mode=TravelMode.Ground;
        var free=ThreatMap.Empty;
        var start=Vector3.Zero;
        var high=new Lake(p=>p.X>=1.08f?1.38f:null);
        var dry=new Terrain(high);
        var water=new WaterSurface(dry,0){MayJump=true};
        check(dry.SwimPlane(start,out _) && !new Terrain(high with {Lower=false}).SwimPlane(start,out _) &&
            !dry.SwimPlane(2*x+1.38f*y,out _) && !new WaterSurface(new Terrain(high with {Missing=true}),0)
                .TryStep(start,x,mode,out _), "paired water, no decorative sheet, no dry floor or empty ray");
        check(!water.NeedsBank(.4f*x+.60f*y) && water.NeedsBank(2*x-.1f*y) &&
            !water.TryStep(start,2*x,mode,out _),"wet target and lower dry goal remain distinct");
        check(!JumpGeometry.TryShore(high with {Roof=true},start,x,out _) &&
            !JumpGeometry.TryShore(new Lake(p=>p.X>=1.08f && Math.Abs(p.Z)<.15f?1.38f:null),start,x,out _),
            "blocked arc and narrow ledge rejected");
        var goal=5*x+1.38f*y;
        var jump=new Planner(start,goal,mode,.4f,water,free);
        check(jump.Advance(2000) && jump.Landing && jump.JumpExit && jump.Path.Count==1,
            "jump is a planned bank edge before any stall");
        var low=new Planner(start,5*x+.74f*y,mode,.4f,
            new WaterSurface(new Terrain(new Lake(p=>p.X>=1.08f?.74f:null)),0){MayJump=true},free);
        check(low.Advance(500) && low.Landing && !low.JumpExit,"ordinary low bank needs no jump");
        var memory=new Obstacles();
        memory.Bind(1,1,1,1,goal,0);
        var run=new RouteSession(water,start,goal,.4f,mode,free,0,obstacles:memory);
        long clock=0;
        for(int i=0;i<45 && !run.JumpActive;i++)
        {
            run.UpdateJump(high,false,start,free,clock+=16);
            run.Tick(start,free,clock);
        }
        check(run.ShoreJump && run.UpdateJump(high,false,start,free,clock+=85) && run.JumpRequested,
            "swimmer aligned against lip requests one jump");
        run.JumpDispatched(false,start,free,clock);
        check(!run.JumpRequested && run.State==Phase.Active && memory.Count==1 &&
            !float.IsFinite(memory.Apply(free,clock,true).Cost(start,1.83f*x+1.38f*y)),
            "rejected jump avoids the failed shore direction");
        // Relative cross-section, with a steep entry and a rising far bank.
        var section=new Lake(p=>p.X<=.15f ? 2.524f : p.X<20.75f ? null :
            Math.Min(1.434f,.76f+(p.X-20.75f)*.56f));
        var coast=new Terrain(section);
        var land=2.524f*y;
        var destination=22.76f*x+1.434f*y;
        var route=new RouteSession(coast,land,destination,.6f,mode,free,0){AllowWaterEntry=true};
        for(int i=0;i<14 && !route.EnteringWater;i++) route.Tick(land,free,320+i*16);
        check(route.EnteringWater && route.Aim is {Y:0},"connected swim lane selected from dry edge");
        var first=route.Aim!.Value;
        route.Refresh(first,free,700,new WaterSurface(coast,0));
        for(int i=0;i<90 && route.Path.Count==0;i++)
        {
            route.UpdateJump(section,false,first,free,720+i*16);
            route.Tick(first,free,720+i*16);
        }
        check(route.Path.Count>0 && route.Path[^1].Y>.6f && route.Path[^1].X>20.8f,
            "exit is inside the far bank after crossing");
        route.Refresh(route.Path[^1],free,3000,coast);
        route.Tick(destination,free,3200);
        check(route.State==Phase.Arrived,"land confirmation resumes original goal");
        check(DrivePolicy.Source(E.Control)=="玩家输入" && DrivePolicy.Source(E.Output)=="SPARROW" &&
            DrivePolicy.Source(E.External)=="来源未明" && DrivePolicy.Source(E.Output|E.Control)=="混合输入",
            "manual, applied axis, unidentified input, overlap");
    }

    private sealed record Lake(Func<Vector3,float?> Dry,bool Lower=true,bool Missing=false,bool Roof=false):IProbe
    {
        public bool Support(Vector3 p,float depth,out Vector3? hit,out bool wet)
        {
            float? floor=Dry(p);
            wet=floor==null;
            float y=floor??(p.Y>=.6f?.6f:Lower?0:-10);
            hit=!Missing && p.Y>=y && p.Y-depth<=y?p with {Y=y}:null;
            return true;
        }
        public bool Cast(Vector3 p,Vector3 dir,float length,out Vector3? hit)
        {
            hit=Roof && p.X<1 && p.Y+dir.Y*length>=2.34f?p:null;
            return true;
        }
    }
}
