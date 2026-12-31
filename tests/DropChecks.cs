using System.Numerics;

namespace Sparrow;

internal static class DropChecks
{
    // The upper/lower surfaces meet across an abrupt edge. A water sheet
    // and the swimming layer below it can be removed independently.
    private sealed class Ledge(float start,bool pool=false,float lip=1.75f) : IProbe
    {
        internal bool Roof,MissingLayer,Narrow,Lost;
        public bool Support(Vector3 p,float depth,out Vector3? hit,out bool water)
        {
            bool beyond=p.X>lip;
            water=pool && beyond;
            float y=!beyond?start:!pool?0:p.Y>=.6f?.6f:MissingLayer?-90:0;
            hit=!Lost && (!Narrow || !beyond || Math.Abs(p.Z)<.22f) && p.Y>=y && p.Y-depth<=y
                ? p with {Y=y}:null;
            return !Lost;
        }
        public bool Cast(Vector3 p,Vector3 axis,float distance,out Vector3? hit)
        {
            var q=p+axis*distance;
            hit=Roof && p.Y<start+2.5f && q.Y>=start+2.5f?p:null;
            // Include the vertical face and floor in the arc check.
            if(p.X<=lip && q.X>lip && Vector3.Lerp(p,q,(lip-p.X)/(q.X-p.X)).Y<Math.Max(0,start)) hit=p;
            if(q.Y<(q.X<=lip?start:0)-.001f) hit=q;
            return !Lost;
        }
    }

    internal static void Run(Action<bool,string> check)
    {
        var risk=ThreatMap.Empty;
        foreach(var (height,water,mounted) in new[]{(3f,true,true),(9f,true,false),(4f,false,false),(-1f,false,false)})
        {
            var scene=new Ledge(height,water);
            var from=new Vector3(0,height,0);
            var goal=new Vector3(water?14:8,0,0);
            var terrain=new Terrain(scene);
            var route=new RouteSession(terrain,from,goal,1,TravelMode.Ground,risk,0)
                {AllowWaterEntry=true,AllowDrop=true,Mounted=mounted};
            long now=0;
            for(int i=0;i<40 && !route.JumpActive && route.State==Phase.Active;i++)
            {
                now+=16;
                route.UpdateJump(scene,false,from,risk,now);
                route.Tick(from,risk,now);
            }
            string label=$"height {height}, swimming {water}, mounted {mounted}";
            check(route.DropJump && route.EnteringWater==water && !route.JumpRequested,"select "+label);
            var end=route.ExpectedLanding!.Value;
            var run=from+Vector3.UnitX*.18f;
            check(route.UpdateJump(scene,false,run,risk,now+=30) && route.JumpRequested,"recheck "+label);
            route.JumpDispatched(true,run,risk,now);
            check(route.UpdateJump(scene,true,run+Vector3.UnitX+Vector3.UnitY,risk,now+=180) &&
                !route.JumpRequested && route.State==Phase.Active,"one command and wait for contact "+label);
            if(water)
            {
                route.Refresh(end,risk,now+900,new WaterSurface(terrain,0));
                check(route.Observation.Contains("已确认跳崖入水") && route.Observation.Contains("接续预查泳道") &&
                    !route.JumpActive && !route.EnteringWater && route.State==Phase.Active,"resume swim "+label);
            }
            else
                check(!route.UpdateJump(scene,false,end,risk,now+900) && !route.JumpActive &&
                    route.Observation.Contains("已确认平台落地") && route.State==Phase.Active,"resume walk "+label);
        }
        var ledge=new Ledge(3,true);
        bool Valid() => DropGeometry.Check(ledge,new(0,3,0),new(4.65f,0,0),true,false,out _);
        ledge.MissingLayer=true;
        check(!Valid(),"a lone water sheet cannot authorize the jump");
        ledge.MissingLayer=false;ledge.Narrow=true;
        check(!Valid(),"pad narrower than the body");
        ledge.Narrow=false;ledge.Roof=true;
        check(!Valid(),"ceiling intersects the arc");
        ledge.Roof=false;ledge.Lost=true;
        check(!Valid(),"missing ground data");
        check(!DropGeometry.Check(new Ledge(0),Vector3.Zero,new(4.65f,0,0),false,false,out _),
            "level ground remains a walking route");
        foreach(bool block in new[]{true,false})
        {
            var scene=new Ledge(3,true);
            var from=new Vector3(0,3,0);
            var ground=new Terrain(scene);
            var route=new RouteSession(ground,from,new(14,0,0),1,TravelMode.Ground,risk,0)
                {AllowWaterEntry=true,AllowDrop=true};
            long now=0;
            while(!route.DropJump && now<600)
            {
                route.UpdateJump(scene,false,from,risk,now+=16);
                route.Tick(from,risk,now);
            }
            var pad=route.ExpectedLanding!.Value;
            scene.Roof=block;
            var lip=from+.16f*Vector3.UnitX;
            route.UpdateJump(scene,false,lip,risk,now+=30);
            if(block)
                check(!route.JumpActive && !route.EnteringWater && route.State==Phase.Active,
                    "obstruction appeared during alignment, replan without sending");
            else
            {
                route.JumpDispatched(true,lip,risk,now);
                route.UpdateJump(scene,true,lip+Vector3.UnitX-Vector3.UnitY,risk,now+140);
                route.Refresh(pad,risk,now+560,new WaterSurface(ground,0));
                check(route.Observation.Contains("未观测到起跳上升") && !route.Observation.Contains("已确认跳崖入水"),
                    "accepted request followed only by falling is not confirmed as an active leap");
            }
        }
    }
}
