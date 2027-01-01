using System.Numerics;
using Sparrow;

int passed = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    ++passed;
    Console.WriteLine($"PASS {name}");
}
if(args is [] or ["--routing"])
{
    LandingChecks.Run(Check);
    AirspaceChecks.Run(Check);
    SpatialChecks.Run(Check);
    RouteChangeChecks.Run(Check);
    if(args.Length!=0) return;
}
if(args is ["--drop"]) { DropChecks.Run(Check);return; }
if(args is ["--entry",..]) { EntryChecks.Run(Check,args[1..]); return; }
if(args is ["--coast"]) { CoastChecks.Run(Check); return; }
if(args is ["--water"]) { WaterChecks.Run(Check); return; }
if(args is ["--planner"]) { PlannerTests.Run(Check); return; }
ShoreChecks.Run(Check);
if (args is ["--shore"]) return;
JumpChecks.Run(Check);
SpliceChecks.Run(Check);
{
    var track = new RouteTrail();
    Check(track.Observe(1, 10, 1, Vector3.Zero, 0) && track.Count == 1, "first player observation");
    track.Observe(1, 10, 1, Vector3.UnitX, 50);
    Check(track.Count == 1 && track.Here == Vector3.UnitX, "live marker follows sub-sample movements");
    track.Observe(1, 10, 1, new(.1f, 0, 0), 100);
    Check(track.Count == 1, "standing still does not crowd out the trail");
    for (int i = 1; i <= RouteTrail.Capacity + 7; i++)
        track.Observe(1, 10, 1, new(i, 0, 0), i * 100L);
    Check(track.Count == RouteTrail.Capacity && track[0].X == 8 && track[track.Count - 1] == track.Here,
        "bounded trail drops oldest points in order");
    Check(track.Observe(1, 10, 1, Vector3.Zero, 60000) && track.Count == 1, "teleport does not draw a shortcut");
    Check(track.Observe(1, 11, 1, Vector3.Zero, 60001), "territory change clears trail");
    Check(track.Observe(1, 11, 2, Vector3.Zero, 60002), "instance change clears trail");
    Check(track.Observe(2, 11, 2, Vector3.Zero, 60003), "character change clears trail");
    track.Clear();
    Check(track.Count == 0, "logout clears trail");

    var bounds = new RouteView(Vector3.Zero);
    bounds.Include(new(4.2f, 0, 0));
    Check(bounds.Center == new Vector2(2.1f, 0) && 4.2f * bounds.Scale(new(3418, 1269)) > 200,
        "nearby destination remains distinct even without a path");
    bounds.Include(new(-420, 5000, 40));
    bounds.Include(new(210, -5000, -220));
    Check(bounds.Center == new Vector2(-105, -90), "north-up horizontal projection ignores altitude");
    foreach (Vector2 size in new Vector2[] { new(3418,1269), new(494,424), new(304,315), new(120,98) })
    {
        var ratio = bounds.Scale(size);
        Check(ratio > 0 && 630 * ratio <= size.X - 55.99f && 260 * ratio <= size.Y - 71.99f,
            $"fit entire trail and remaining waypoints {size}");
    }
    foreach (float ratio in new[] { .001f, .01f, .1f, 1, 10, 110, 360 })
    {
        var step = ratio * RouteView.Grid(ratio);
        Check(step >= 47.99f && step <= 120.01f, $"readable grid at scale {ratio}");
    }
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
{
    var flat = new Terrain(new World());
    Check(flat.FlightGoal(new(4,50,5), out var airGoal) && airGoal == new Vector3(4,1.8f,5),
        "flight projects the flag before adding clearance");
    Check(!new Terrain(new World(broken:true)).FlightGoal(new(4,15,1),out _),
        "no movement without a verified flag floor");
    Check(!new Terrain(new World(roof:true)).FlightGoal(new(4,1,1),out _),
        "reject flight under a low roof");
    var water = new WaterSurface(flat);
    Check(water.TryStep(new(0,15,0), new(3,-10,0), TravelMode.Ground, out var stepOnWater) &&
        stepOnWater.Y == 15 && stepOnWater.X == 3, "swimming never pursues a different floor");
    Check(!new WaterSurface(new Terrain(new World(wall:true))).Clear(new(0,15,0),new(4,15,0),TravelMode.Ground),
        "surface swimming respects obstacles");
    var startPoint = Vector3.Zero;
    var plan = new GroundSearch(flat,ThreatMap.Empty,startPoint,new(140,0,0));
    for (int n=0; n<30000 && !plan.Advance(); n++) { }
    Check(plan.Result.Count > 20 && plan.Result[^1].X >= 139.5f,"ground IPC query spans multiple local horizons");
    Check(GroundSearch.Accept(startPoint,plan.Result,plan.Result,false),"accept a complete checked route");
    Check(GroundSearch.Accept(startPoint,plan.Result,[plan.Result[0] * .5f],false),"bounded combat approach prefix");
    Check(!GroundSearch.Accept(startPoint,plan.Result,[plan.Result[0] + Vector3.UnitZ],false),"reject substituted route");
    Check(!GroundSearch.Accept(startPoint,plan.Result,plan.Result,true),"reject long PvP pursuit");
    Check(GroundSearch.Accept(startPoint,plan.Result,plan.Result.Take(3).ToArray(),true),"short PvP path");
    Check(!GroundSearch.Accept(startPoint,plan.Result,[new(float.NaN,0,0)],true),"reject invalid coordinates");
    Check(!GroundSearch.Accept(startPoint,[new(1,4,0)],[new(1,4,0)],true),"reject wrong floor");
    Check(flat.Nearest(new(1,1,0),1,2) is {Y:0},"floor within height");
    Check(flat.Nearest(new(1,8,0),1,2)==null && flat.Nearest(startPoint,-1,5)==null,"floor bounds");
    Check(FactoryDrop.Allowed(new(-500,484.25f,221),new(-500,484.25f,215)) &&
        !FactoryDrop.Allowed(new(-500,470,221),new(-500,484.25f,215)) &&
        !FactoryDrop.Allowed(new(-500,484.25f,221),new(-500,484.25f,205)),"slide is limited to surveyed endpoints");
    var fixedRoute = new RouteSession(new Terrain(new World(wall:true)), startPoint, new(4,0,0),
        .35f,TravelMode.Ground,ThreatMap.Empty,1,submitted:[new(4,0,0)]);
    fixedRoute.Tick(startPoint,ThreatMap.Empty,2);
    Check(fixedRoute.State==Phase.Failed && fixedRoute.Replans==0 && fixedRoute.Aim==null,
        "blocked approved segment cannot widen or detour");
    var p = new Passages();
    Gate G(uint a,uint b,uint id,uint left,uint right,float x=2) =>
        new(a,b,id,right,left,new(x,0,0),new(x+1,0,0));
    var gate = G(1,2,10,100,200);
    p.Add(1,[gate,G(1,2,20,101,201,20),G(1,3,31,100,300)]);
    p.Add(2,[G(2,1,11,200,100),G(2,1,21,201,101),G(2,3,30,210,310)]);
    p.Add(3,[G(3,2,33,310,210)]);
    Check(p.Hops(1,3,10)==2 && p.Next(1,startPoint,3,10)==gate,"ignore unpaired shortcut; choose closer exit");
    Check(p.Next(2,startPoint,3,10)?.To==3 && p.Next(3,startPoint,3,10)==null,"only cross toward destination");
    p.Reject(gate,20);
    Check(p.Next(1,startPoint,3,21)?.Id==20 && p.Hops(3,1,21)==2,"alternate exit without blocking return");
    p.Reject(p.Next(1,startPoint,3,22)!.Value,22);
    Check(p.Hops(1,3,23)==-1 && p.Hops(1,3,120020)==2,"failed gates expire");
    Check(p.Hops(1,4,30)==-1 && p.Hops(1,1,30)==0,"unreachable and same-zone cases");
    Check(Passages.Decode(1,new byte[100],1,2).Length==0,"reject unknown layouts");
}
StreetTests.Run(Check);
AtlasChecks.Run(Check);
Console.WriteLine($"Success: {passed} cases");

sealed class World(bool broken=false,bool gap=false,bool wall=false,bool roof=false) : IProbe
{
    public bool Cast(Vector3 origin, Vector3 direction, float distance, out Vector3? hit)
    {
        hit=null;
        if(broken)return false;
        if(roof && direction.Y>0 && origin.Y<2 && origin.Y+distance>=2)hit=origin with {Y=2};
        if(direction.Y<0 && origin.Y+direction.Y*distance<=0 && !(gap && origin.X>1.4 && origin.X<2.8))
            hit=origin with {Y=0};
        if(wall && origin.X<2 && origin.X+direction.X*distance>=2)
            hit=origin with {X=2};
        return true;
    }
}

