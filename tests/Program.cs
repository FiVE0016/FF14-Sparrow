using System.Numerics;
using Sparrow;

int passed = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    ++passed;
    Console.WriteLine($"PASS {name}");
}
var wait = new SceneWait();
Check(wait.Tick(true, 0) == SceneStep.Navigate, "ready immediately");
Check(wait.Tick(false, 10) == SceneStep.Pause && wait.Tick(false, 4509) == SceneStep.Pause, "keeps ticket while streaming");
Check(wait.Tick(true, 4510) == SceneStep.Resume && wait.Tick(true, 4511) == SceneStep.Navigate, "replan once after streaming");
Check(wait.Tick(false, 7600) == SceneStep.Pause && wait.Tick(false, 12100) == SceneStep.TimedOut, "stuck scene releases provider");
wait = new();
for (int n = 0; n < 8; n++)
{
    Check(wait.Tick(false, n * 200) == SceneStep.Pause, "short streaming gap");
    Check(wait.Tick(true, n * 200 + 50) == SceneStep.Resume, "short streaming resume");
}
Check(wait.Tick(false, 1600) == SceneStep.TimedOut, "rapid flicker cannot hold forever");
wait = new();
for (int n = 0; n < 16; n++)
{
    Check(wait.Tick(false, n * 5000) == SceneStep.Pause && wait.Tick(true, n * 5000 + 35) == SceneStep.Resume, "long flight with terrain streaming");
}
PlannerTests.Run(Check);
ThreatTests.Run(Check);
DriveTests.Run(Check);
Vector3 zero = Vector3.Zero;
Vector3 X = Vector3.UnitX;
var free = ThreatMap.Empty;
var terrain = new Terrain(new World());
var danger = new ThreatMap(new(50, Radius: 7, Margin: 1), zero, [new(21, 123, X*14, 50)], []);
Check(terrain.Clear(zero, X*3, TravelMode.Ground), "real terrain samples walkable floor");
Check(!terrain.Clear(zero, X*3+Vector3.UnitY*3, TravelMode.Ground), "no floor switch");
Check(!new Terrain(new World(gap: true)).Clear(zero, X*4, TravelMode.Ground), "hole between endpoints");
Check(!new Terrain(new World(wall: true)).Clear(zero, X*4, TravelMode.Ground), "thin wall");
Check(!new Terrain(new World(wall: true)).Clear(zero, X*4, TravelMode.Dive), "underwater wall");
Check(!new Terrain(new World(broken:true)).Clear(zero,X,TravelMode.Flight), "unloaded collision is not empty air");
Check(terrain.ProjectFlag(new(5,9,7), out var flag) && flag==new Vector3(5,0,7), "world height lookup");

void Plan(RouteSession session, Vector3 pos, IRisk risk, ref long now)
{
    for (int j=0; j<300 && session.State == Phase.Active && !session.Aim.HasValue; ++j)
        session.Tick(pos,risk,now+=16);
}
var journey = new RouteSession(terrain, zero, X*30,1,TravelMode.Ground, free, 0);
long clock=0;
Plan(journey, zero, free, ref clock);
Check(journey.Aim != null && journey.Path.All(p=>p.Z==0), "fast direct path");
clock += 800;
journey.Tick(zero,danger,clock);
Check(journey.Replans == 1 && !journey.Aim.HasValue, "new enemy immediately releases current steering");
Plan(journey,zero,danger,ref clock);
Check(journey.Path.Max(p=>Math.Abs(p.Z)) >= 6.5, "new route around patrol");
var here=zero;
float exposure=0;
for(int j=0;j<100 && journey.State==Phase.Active;j++)
{
    if (journey.Aim is { } aim)
    {
        exposure+=danger.Cost(here,aim);
        here=aim;
    }
    journey.Tick(here, danger, clock+=170);
}
Check(exposure < .15f * danger.Cost(zero,X*30), $"crossing risk reduced from {danger.Cost(zero,X*30):F2} to {exposure:F2}");
Check(journey.State==Phase.Arrived && journey.Aim==null && journey.Replans==1,"arrival and stable enemy snapshot");
var stuck = new RouteSession(terrain, zero,X*32,1,TravelMode.Ground,free,0);
clock=0;
for(int i=0;i<8 && stuck.State == Phase.Active;i++)
{
    Plan(stuck,zero,free,ref clock);
    stuck.Tick(zero,free,clock+=3000);
}
Check(stuck.State == Phase.Failed && stuck.Replans==3 && stuck.Aim==null,"bounded retries on movement loss");
var preview = new RouteSession(terrain, zero,X*150,1,TravelMode.Ground,free,0,true);
clock=0;
Plan(preview,zero,free,ref clock);
Check(preview.ReadyPreview && preview.Aim==null && preview.Path.Count>0 && preview.Path[^1].X<=60,"preview first chunk without movement");
var longRoute = new RouteSession(terrain, zero,X*150,1,TravelMode.Ground,free,0);
clock=0;
here=zero;
for (int i=0; i<500 && longRoute.State==Phase.Active;i++)
{
    longRoute.Tick(here,free,clock+=16);
    if (longRoute.Aim is { } next) here=next;
}
Check(longRoute.State==Phase.Arrived && Vector3.Distance(here,X*150)<=1,"continue across several local graphs");
var cancel = new RouteSession(terrain, zero,X*60,1,TravelMode.Ground,free,0);
cancel.End(Phase.Cancelled,"stop");
cancel.Tick(zero,free,2000);
Check(cancel.State==Phase.Cancelled && cancel.Aim==null,"cancel during search cannot restart");
Console.WriteLine($"Success: {passed} cases");

sealed class World(bool broken=false,bool gap=false,bool wall=false) : IProbe
{
    public bool Cast(Vector3 origin, Vector3 direction, float distance, out Vector3? hit)
    {
        hit=null;
        if(broken)return false;
        if(direction.Y<0 && origin.Y+direction.Y*distance<=0 && !(gap && origin.X>1.4 && origin.X<2.8))
            hit=origin with {Y=0};
        if(wall && origin.X<2 && origin.X+direction.X*distance>=2)
            hit=origin with {X=2};
        return true;
    }
}

