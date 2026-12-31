using System.Numerics;

namespace Sparrow;

internal static class CoastChecks
{
    // A dry platform above a water sheet, a solid obstruction requiring
    // a lateral swim, and a ledge that cannot be walked up from the water.
    private sealed class Bay : IProbe
    {
        public bool Support(Vector3 p,float depth,out Vector3? hit,out bool water)
        {
            float floor=p.X<.18f ? 1.33f : p.X>=41 ? Math.Clamp(1.47f+(p.X-43)*.55f,1.47f,5.3f) : -20;
            water=floor<0 || p.Y<floor;
            var y=water?(p.Y>=.60f?.60f:0):floor;
            hit=p.Y>=y && p.Y-depth<=y?p with {Y=y}:null;
            return true;
        }
        public bool Cast(Vector3 p,Vector3 dir,float length,out Vector3? hit)
        {
            bool Block(Vector3 q)=>q.X>17 && q.X<24 && Math.Abs(q.Z)<4.5f;
            hit=Block(p) || Block(p+dir*length)?p:null;
            return true;
        }
    }

    internal static void Run(Action<bool,string> check)
    {
        var probe=new Bay();
        var dry=new Terrain(probe);
        var goal=new Vector3(51,0,0);
        var start=new Vector3(0,1.33f,0);
        bool found=dry.ProjectFlag(goal,out var sheet,out bool wet);
        var deck=dry.DeckOverWater(sheet,out var destination);
        check(found && wet && deck && destination.Y>5 && destination.X==goal.X,
            "flag resolves a standable upper floor above a water hit");
        check(!dry.DeckOverWater(new(12,.6f,0),out _),"open water stays a water destination");
        var free=ThreatMap.Empty;
        var route=new RouteSession(dry,start,destination,1,TravelMode.Ground,free,0){AllowWaterEntry=true};
        long now=300;
        for(int i=0;i<200 && !route.EnteringWater && route.State==Phase.Active;i++)
            route.Tick(start,free,now+=16);
        check(route.EnteringWater && route.Aim is {Y:0},"find a turning swim route beyond a short straight probe");
        var entry=route.Aim!.Value;
        var notes=new List<string>();
        while(route.NextBankNote() is {} note) notes.Add(note);
        check(notes.Any(n=>n.Contains("步行岸坎过高") && n.Contains("首例")) &&
              notes.Any(n=>n.Contains("泳道净空不足")) && notes.Any(n=>n.Contains("找到跳跃出口")),
            "shore audit includes reason, relative sample, and chosen exit");
        var water=new WaterSurface(dry,0);
        route.Refresh(entry,free,now+=120,water);
        route.UpdateJump(probe,false,entry,free,now+=16);
        route.Tick(entry,free,now);
        check(route.Path.Any(p=>Math.Abs(p.Z)>4.5f) && route.Path[^1].X>=41 &&
              route.Path[^1].Y>1.4f && route.Aim!=null,"reuse a checked path with a preserved launch edge");
        for(int n=0;n<40 && !route.ShoreJump && route.Aim is {} aim;n++)
        {
            route.UpdateJump(probe,false,aim,free,now+=180);
            route.Tick(aim,free,now);
        }
        check(route.ShoreJump && !route.JumpRequested,"shore jump planned before hitting the bank");
        var launch=route.Path[^2];
        route.UpdateJump(probe,false,launch,free,now+=90);
        check(route.JumpRequested,"confirmed approach requests the shore jump");
        route.JumpDispatched(true,launch,free,now);
        var end=route.ExpectedLanding!.Value;
        route.UpdateJump(probe,true,Vector3.Lerp(launch,end,.5f)+Vector3.UnitY,free,now+=110);
        route.Refresh(end,free,now+=410,dry);
        route.Tick(end,free,now+=16);
        check(!route.ShoreJump && route.State==Phase.Active && route.Goal==destination,
            "confirmed landing returns to the original dry destination");
    }
}
