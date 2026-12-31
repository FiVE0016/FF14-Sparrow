using System.Numerics;

namespace Sparrow;

internal static class ShoreChecks
{
    internal static void Run(Action<bool,string> check)
    {
        var start=Vector3.Zero;
        var x=Vector3.UnitX;
        var y=Vector3.UnitY;
        var free=ThreatMap.Empty;
        var mode=TravelMode.Ground;
        var goal=x*9;
        var dry=new Terrain(new Sheet(_=>(0,false)));
        var memory=new Obstacles();
        memory.Bind(1,2,3,4,goal,0,true);
        var first=new RouteSession(dry,start,goal,.5f,mode,free,0,obstacles:memory);
        for(int n=0;n<20 && first.Aim==null;n++) first.Tick(start,free,n*16);
        first.Tick(start,free,2250);
        first.End(Phase.Cancelled,"released");
        var retry=memory.Bind(1,2,3,4,goal+3*y,42000,true)!;
        var cost=retry.Apply(free,42000);
        var detour=new Planner(start,goal,mode,.5f,dry,cost);
        check(retry.Count==1 && detour.Advance(1000) && detour.Reached &&
            detour.Path.Any(p=>Math.Abs(p.Z)>1) && cost.Cost(goal,start)==0,
            "released ticket keeps the stall direction on a delayed retry, allowing retreat");
        memory.Check(1,2,3,5,43000);
        check(memory.Empty,"instance change forgets the stall");

        AtlasTriangle Tile(float height,ulong mat) => new(new(-3,height,-3),new(-3,height,4),new(4,height,-3),mat);
        var mesh=AtlasMesh.Bake([Tile(0,0x606400),Tile(.6f,0xbc0d),Tile(4,0x7005)]);
        check(mesh.Project(start,1)==null && mesh.Project(4*y,1)!=null,
            "both swim sheets excluded, elevated bridge preserved");
        var edge=new Terrain(new Sheet(p=>p.X>1 ? (.60f,true) : (.85f,false)));
        check(!edge.GroundLine(.85f*y,2*x+.60f*y,out _) &&
            edge.BlockedEdge(.85f*y,2*x+.60f*y,out _) && !edge.GroundLine(.85f*y,2*x+.85f*y,out _),
            "shallow water is not a walkable descent or a level road");
        var ledge=new Terrain(new Sheet(p=>(p.X<.3f ? 0f : -.50f,false)));
        var ramp=new Terrain(new Sheet(p=>(-.45f*p.X,false)));
        check(!ledge.GroundLine(start,.6f*x-.5f*y,out _) && ramp.GroundLine(start,2*x-.9f*y,out _),
            "distinguish a sudden drop from a continuous slope");

        // The direct bank is too high. The only exit lies off to the side.
        var coast=new Terrain(new Sheet(p=>p.X<1.6f ? (.6f,true) :
            MathF.Abs(p.Z)<2 ? (1.4f,false) : (.76f,false)));
        var water=new WaterSurface(coast,0);
        var shoreGoal=4*x+2*y;
        var escape=new Planner(start,shoreGoal,mode,.6f,water,free);
        bool done=escape.Advance(1800);
        check(done && escape.Landing && !escape.Reached &&
            MathF.Abs(escape.Path[^1].Z)>=2 && !water.Clear(start,2*x+1.4f*y,mode),
            "seek a reachable side exit instead of steering into the high bank");
        var walk=new RouteSession(water,start,2*x+.76f*y,3,mode,free,0);
        walk.Tick(start,free,16);
        check(walk.State==Phase.Active,"a land goal inside the radius still requires leaving water");
        walk.Refresh(2*x+.76f*y,free,32,dry);
        walk.Tick(2*x+.76f*y,free,48);
        check(walk.State==Phase.Arrived,"confirmed landing resumes the original goal");
    }

    private sealed class Sheet(Func<Vector3,(float Y,bool Water)> sample) : IProbe
    {
        public bool Support(Vector3 top,float depth,out Vector3? hit,out bool water)
        {
            var layer=sample(top);
            hit=top.Y>=layer.Y && top.Y-depth<=layer.Y ? top with {Y=layer.Y} : null;
            water=hit!=null && layer.Water;
            return true;
        }
        public bool Cast(Vector3 origin,Vector3 direction,float distance,out Vector3? hit)
        { hit=null;return true; }
    }
}
