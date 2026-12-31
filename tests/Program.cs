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
Check(wait.Tick(SceneState.Ready, 0) == SceneStep.Navigate, "ready immediately");
Check(wait.Tick(SceneState.Missing, 10) == SceneStep.Pause && wait.Tick(SceneState.Missing, 4509) == SceneStep.Pause, "keeps ticket while streaming");
Check(wait.Tick(SceneState.Ready, 4509) == SceneStep.Resume && wait.Tick(SceneState.Ready, 4511) == SceneStep.Navigate, "replan once after streaming");
Check(wait.Tick(SceneState.Missing, 7600) == SceneStep.Pause && wait.Tick(SceneState.Missing, 12100) == SceneStep.TimedOut, "stuck scene releases provider");
wait = new();
for (int n = 0; n < 8; n++)
{
    Check(wait.Tick(SceneState.Missing, n * 200) == SceneStep.Pause, "short streaming gap");
    Check(wait.Tick(SceneState.Ready, n * 200 + 50) == SceneStep.Resume, "short streaming resume");
}
Check(wait.Tick(SceneState.Missing, 1600) == SceneStep.TimedOut, "rapid flicker cannot hold forever");
wait = new();
for (int n = 0; n < 16; n++)
{
    Check(wait.Tick(SceneState.Missing, n * 5000) == SceneStep.Pause && wait.Tick(SceneState.Ready, n * 5000 + 35) == SceneStep.Resume, "long flight with terrain streaming");
}
wait = new();
bool held = true;
for (int n = 0; n < 60; ++n)
    held &= wait.Tick(SceneState.Streaming, n * 200) == SceneStep.Brief &&
            wait.Tick(SceneState.Ready, n * 200 + 16) == SceneStep.Revalidate;
Check(held, "isolated loading frames never trigger repeated replans or provider loss");
Check(wait.Tick(SceneState.Streaming, 12000) == SceneStep.Brief && wait.Deadline == 12080 &&
      wait.Tick(SceneState.Streaming, 12079) == SceneStep.Brief &&
      wait.Tick(SceneState.Streaming, 12080) == SceneStep.Pause &&
      wait.Tick(SceneState.Ready, 12300) == SceneStep.Resume, "overdue loading stops steering before a single replan");
wait = new();
Check(wait.Tick(SceneState.Streaming, 1) == SceneStep.Brief && wait.Tick(SceneState.Missing, 2) == SceneStep.Pause &&
      wait.Tick(SceneState.Streaming, 3) == SceneStep.Pause, "lost scene immediately ends grace");
wait = new();
bool expired = false;
for (int n = 0; n < 120 && !expired; ++n)
    expired = wait.Tick(SceneState.Streaming, n * 76) == SceneStep.TimedOut ||
              wait.Tick(SceneState.Ready, n * 76 + 60) == SceneStep.TimedOut;
Check(expired, "dense short flicker eventually releases provider");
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
var airborne = new RouteSession(terrain, zero, X*30,1,TravelMode.Flight,free,0);
long elapsed = 0;
Check(!airborne.CanCoast(zero,free,0), "unplanned flight cannot coast");
Check(!airborne.Driving(1,1,true,true), "planning is not movement");
Plan(airborne,zero,free,ref elapsed);
Check(airborne.Driving(1,1,true,true) && !airborne.Driving(1,2,true,true) &&
      !airborne.Driving(0,0,true,true) && !airborne.Driving(1,1,false,true) &&
      !airborne.Driving(1,1,true,false), "driving only acknowledges a live external command with the right ticket");
var segment = airborne.Aim;
Check(segment.HasValue && airborne.CanCoast(zero,free,elapsed+20), "verified flight segment can finish a brief pulse");
Check(!airborne.CanCoast(segment!.Value,free,elapsed+20) && !airborne.CanCoast(Vector3.UnitZ,free,elapsed+20) &&
      !airborne.CanCoast(zero,free,elapsed+221), "no coasting across a turn, deviation or stale check");
Check(!airborne.CanCoast(zero,danger,elapsed+20), "new threats stop coasting immediately");
airborne.Tick(zero,free,elapsed+=32, true);
Check(airborne.Aim == segment && airborne.Replans == 0, "valid route kept after short loading");
airborne.Tick(zero,danger,elapsed+=16, true);
Check(airborne.Aim == null && airborne.Replans == 1, "enemy rechecked immediately after loading");
var journey = new RouteSession(terrain, zero, X*30,1,TravelMode.Ground, free, 0);
long clock=0;
Plan(journey, zero, free, ref clock);
Check(!journey.CanCoast(zero,free,clock+5), "no coasting on foot");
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

