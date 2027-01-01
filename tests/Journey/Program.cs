using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Lumina;
using Sparrow;

#if JOURNAL
if (args is ["--signals",var destination]) return await RecordingChecks.Run(destination,true);
#endif
if (args is ["--recording", var output]) return await RecordingChecks.Run(output);
if (args.Length != 1) throw new ArgumentException("请提供本机国服 game/sqpack 目录");
using var game = new GameData(args[0],new LuminaOptions { DefaultExcelLanguage = Lumina.Data.Language.ChineseSimplified });
int checks = 0, failures = 0;
var x = Vector3.UnitX;
var gateStart = new Vector3(154.713f,64.91241f,284.8504f);
var landing = new Vector3(240.426f,74.44337f,-332.7264f);
var example = new Vector3(199.025f,9.88926f,670.933f);

void Run(string label, Action action)
{
    try { action(); Console.WriteLine("PASS " + label); }
    catch (Exception e) { failures++; Console.WriteLine("FAIL " + label + " " + e.Message); }
}

var api = new IDalamudPluginInterface();
var frame = new IFramework();
var client = new IClientState();
var objects = new IObjectTable();
var me = objects.LocalPlayer!;
var flags = new ICondition();
var identity = new IPlayerState();
var commands = new ICommandManager();
using var sp = new Plugin(api,frame,client,objects,flags,new(game),commands,new(),new(),new(),new(),identity);
var busy = api.Get<Func<bool>>("Busy");
var state = api.Get<Func<ulong,int>>("State");
var stop = api.Get<Func<ulong,bool>>("Stop");
var driving = api.Get<Func<ulong,bool>>("Driving");
var start = api.Get<Func<Vector3,float,int,ulong>>("Start");
var travel = api.Get<Func<uint,Vector3,float,bool,ulong>>("Travel");
var hops = api.Get<Func<uint,uint,int>>("Hops");
var exit = api.Get<Func<uint,(int,uint,uint,Vector3,Vector3)>>("Exit");
var calculate = api.Get<Func<Vector3,Vector3,bool,CancellationToken,Task<IReadOnlyList<Vector3>>>>("GroundPath");
var follow = api.Get<Func<List<Vector3>,bool,ulong>>("Follow");

void Check(bool ok, string label)
{
    if (!ok) throw new Exception($"{label} ({sp.Status})");
    checks++;
}
void Reset(Vector3 from = default)
{
    if (busy()) { commands.Command.Run("/sparrow","stop"); frame.Run(); }
    Drive.Stalled = Drive.ManualInput = Scene.Blocked = false;
    Drive.ReplaySpeed = 0;
    Scene.Wall = Drive.HiddenWall = 0;
    Scene.RailWidth = 0;
    flags[ConditionFlag.Jumping] = flags[ConditionFlag.Jumping61] = false;
    Drive.Denied = 0;
    sp.Allow(true);
    flags[ConditionFlag.Mounted] = flags[ConditionFlag.InFlight] = flags[ConditionFlag.Swimming] = false;
    flags[ConditionFlag.OccupiedInQuestEvent] = false;
    flags[ConditionFlag.BetweenAreas] = flags[ConditionFlag.BetweenAreas51] = false;
    objects.LocalPlayer = me;
    me.Position = from;
    Scene.Floor = from.Y;
    Scene.Slope = 0;
    Scene.Current = SceneState.Ready;
    client.TerritoryType = 134;
    client.IsPvP = false;
    client.Instance = 1;
    identity.CurrentWorld.RowId = 1;
    identity.ContentId = 100;
    frame.Run(600);
}
void Advance(Func<bool> done, int limit = 1000)
{
    for (int i = 0; i < limit && !done(); i++) frame.Run();
    Check(done(),"timed out");
}
List<Vector3> Query(CancellationToken token = default)
{
    var task = calculate(me.Position,me.Position + x*24,client.IsPvP,token);
    Advance(() => task.IsCompleted);
    Check(task.IsCompletedSuccessfully && task.Result.Count > 0 && !busy(),"query never moves or reserves");
    return task.Result.ToList();
}
ulong Approach(Vector3 goal)
{
    Reset(gateStart);
    flags[ConditionFlag.Mounted] = true;
    var id = travel(135,goal,2.85f,false);
    Check(id != 0 && state(id) == 1 && busy() && sp.Active,"mounted travel accepted");
    Advance(() => sp.AtGate || !busy(),2000);
    Check(sp.AtGate && state(id) == 1 && !driving(id),"at gate and awaiting server");
    return id;
}
void Load()
{
    flags[ConditionFlag.BetweenAreas] = true;
    objects.LocalPlayer = null;
    frame.Run();
}
void Land(Vector3 goal, uint area = 135)
{
    client.TerritoryType = area;
    flags[ConditionFlag.BetweenAreas] = false;
    me.Position = landing;
    me.GameObjectId++;
    Scene.Floor = landing.Y;
    Scene.OriginZ = landing.Z;
    Scene.Slope = (goal.Y - landing.Y)/(goal.Z - landing.Z);
    objects.LocalPlayer = me;
    frame.Run();
}

Run("CN paired exits",() =>
{
    Reset(gateStart);
    Check(hops(134,135) == -2,"cold graph");
    Advance(() => hops(134,135) != -2);
    var gate = exit(135);
    Check(hops(134,135) == 1 && gate is { Item1:1, Item2:135, Item3:2464048 },"CN 134 to 135");
    Check(hops(135,134) == 1 && hops(128,134) == 2 && hops(177,134) == -1,"reverse, relay and no free route");
    Check(travel(135,example,103,false) == 0 && !busy(),"oversized radius");
    flags[ConditionFlag.InFlight] = true;
    Check(travel(135,example,2.85f,false) == 0,"reject in flight");
    Console.WriteLine($"134 > 135 #{gate.Item3} {gate.Item4} > {gate.Item5}");
});
foreach (var dest in new Vector3[] { new(189.353f,4.50365f,608.73f), example, new(162.6855f,8.957031f,613.981f),
             new(199.5117f,14.1145f,670.6492f), new(217.1952f,8.957031f,615.7876f) })
Run("134 > 135 " + dest,() =>
{
    var id = Approach(dest);
    Load();
    int writes = Drive.Writes;
    frame.Run(12000);
    Scene.Current = SceneState.Missing;
    Land(dest);
    frame.Run(5100);
    Check(busy() && state(id) == 1 && Drive.Writes == writes && !driving(id),"no movement during delayed landing");
    Scene.Current = SceneState.Ready;
    frame.Run();
    Advance(() => driving(id));
    for (int i = 0; i < 120; i++) frame.Run();
    Scene.Current = SceneState.Streaming;
    frame.Run();
    Check(!driving(id) && busy(),"pause same ticket");
    frame.Run(300);
    Scene.Current = SceneState.Ready;
    Advance(() => !busy(),6000);
    Check(state(id) == 2 && !sp.Active && Drive.Writes > writes+3000 &&
          Vector3.Distance(me.Position,dest) <= 2.85f,"finished under same ticket");
});

foreach (var via in new ushort[] { 129,135 })
Run($"128 > {via} > 134 two verified exits",() =>
{
    Reset();
    client.TerritoryType = 128;
    // Start at the 135 exit. The complete walk via 129 is shorter even
    // from here. A journey that has already visited 129 must avoid a loop.
    var gate = exit(135);
    Check(gate is { Item1:1, Item2:135, Item3:2210360 },"128 exit");
    me.Position = gate.Item4;
    void GradeTo(Vector3 target)
    {
        Scene.Floor = me.Position.Y;
        Scene.OriginZ = me.Position.Z;
        Scene.Slope = (target.Y - me.Position.Y)/(target.Z - me.Position.Z);
    }
    GradeTo(via == 129 ? new(-10.68927f,42.99934f,-25.813f) : gate.Item5);
    var goal = gateStart + x*5;
    var id = travel(134,goal,1,true);
    Check(id != 0 && exit(134).Item2 == 135,"nearest exit still leads to 135");
    if (via == 135) sp.PreviouslyVisited(129);
    Advance(() => sp.AtGate || !busy(),3000);
    Check(state(id) == 1 && sp.AtGate && sp.ActiveExit is { } first &&
        first.To == via && first.Id == (via == 129 ? 2210364 : 2210360),"first exit chosen for the full trip");
    Load();
    client.TerritoryType = via;
    flags[ConditionFlag.BetweenAreas] = false;
    objects.LocalPlayer = me;
    me.Position = via == 129 ? new(.005767126f,20.0008f,27.91055f) : new(-41.87275f,71.95358f,116.2238f);
    GradeTo(via == 129 ? new(51.08121f,20,-.1533324f) : landing);
    Advance(() => driving(id));
    Check(exit(134).Item3 == (via == 129 ? 3876614 : 2453662),"return exit");
    Advance(() => sp.AtGate || !busy(),3000);
    Check(state(id) == 1 && sp.AtGate && sp.ActiveExit?.To == 134,"second exit");
    Load();
    client.TerritoryType = 134;
    flags[ConditionFlag.BetweenAreas] = false;
    objects.LocalPlayer = me;
    me.Position = via == 129 ? new(-26.88685f,38.20986f,146.8576f) : gateStart + x*30;
    if (via == 129) GradeTo(goal);
    else { Scene.Floor = gateStart.Y; Scene.Slope = 0; }
    Advance(() => !busy(),3000);
    Check(state(id) == 2 && !sp.Active && Vector3.Distance(me.Position,goal) <= 1,"same lease after both crossings");
});
Run("compare detour, leap once, wait for real landing and resume same ticket",() =>
{
    Reset();
    Drive.ReplaySpeed=6;
    Scene.RailWidth=2.6f;
    int initial=sp.Jumps;
    var id=start(7*x,.45f,0);
    Advance(()=>sp.JumpActive,150);
    Check(sp.Jumps==initial && driving(id),"align before issuing jump");
    frame.Run();
    Check(sp.Jumps==initial+1 && driving(id),"one grounded jump");
    flags[ConditionFlag.Jumping]=true;
    for(int i=0;i<18;i++) frame.Run();
    Check(sp.Jumps==initial+1 && busy() && sp.JumpActive && me.Position.X>3.4f,"no second tap");
    flags[ConditionFlag.Jumping]=false;
    frame.Run();
    Check(!sp.JumpActive && state(id)==1,"continue original journey");
    Advance(()=>!busy());
    Check(state(id)==2 && sp.Jumps==initial+1 && Vector3.Distance(me.Position,7*x)<=.45f,"reach after landing");
});
Run("unconfirmed jump reroutes, no repeated input",() =>
{
    Reset();
    Drive.ReplaySpeed=6;
    Scene.RailWidth=2.6f;
    int initial=sp.Jumps;
    var id=start(7*x,.45f,0);
    Advance(()=>sp.Jumps>initial);
    Advance(()=>!sp.JumpActive);
    Check(state(id)==1 && me.Position.X<1.72f,"no running over the edge");
    Advance(()=>!busy());
    Check(state(id)==2 && sp.Jumps==initial+1,"reroute after unconfirmed takeoff");
});
Run("stop cancels pending jump and suppresses late response",() =>
{
    foreach(bool sent in new[]{false,true})
    {
        Reset();
        Drive.ReplaySpeed=6;
        Scene.RailWidth=2.6f;
        var id=start(7*x,.45f,0);
        Advance(()=>sp.JumpActive);
        if(sent) frame.Run();
        int count=sp.Jumps;
        Check(stop(id),"stop current hop");
        flags[ConditionFlag.Jumping61]=true;
        frame.Run(600);
        flags[ConditionFlag.Jumping61]=false;
        frame.Run(5000);
        Check(!busy() && !sp.JumpActive && !driving(id) && state(id)==4 && sp.Jumps==count,"no stale jump");
    }
});
Run("walk around a small detour and avoid mounted jumps",() =>
{
    foreach(bool mounted in new[]{false,true})
    {
        Reset();
        Drive.ReplaySpeed=6;
        flags[ConditionFlag.Mounted]=mounted;
        Scene.RailWidth=mounted?2.6f:.13f;
        int count=sp.Jumps;
        var id=start(7*x,.45f,0);
        Advance(()=>!busy());
        Check(id!=0 && state(id)==2 && sp.Jumps==count,"walk around or respect mount");
    }
});
Run("movement, stale stop and takeover",() =>
{
    Reset();
    var id = start(20*x,1,0);
    Advance(() => driving(id));
    for (int i = 0; i < 20; i++) frame.Run();
    Check(driving(id) && me.Position.X > 4 && !stop(0) && !stop(id+1) && !driving(id+1),"only current ticket controls");
    int writes = Drive.Writes;
    Drive.ManualInput = true;
    frame.Run();
    Check(Drive.Writes == writes && !busy() && !driving(id) && !sp.Active && state(id) == 4,"manual takeover");
    Check(start(20*x,1,0) == 0 && !busy(),"cannot restart against player input");
    Drive.ManualInput = false;
    frame.Run(600);
    var next = start(20*x,1,0);
    Check(next != 0 && !stop(id) && state(next) == 1 && stop(next) && !stop(next) && state(next) == 4,"stop while planning");
});
Run("loading takeover",() =>
{
    var id = Approach(example);
    Load();
    Drive.ManualInput = true;
    frame.Run();
    Drive.ManualInput = false;
    int writes = Drive.Writes;
    Land(example);
    frame.Run();
    Check(Drive.Writes == writes && !busy() && !sp.Active && state(id) == 4,"short input must cancel even between areas");
});
Run("caller cancels while loading",() =>
{
    var id = Approach(example);
    Load();
    int writes = Drive.Writes;
    Check(!stop(id+1) && stop(id) && !stop(id),"stop ownership while loading");
    Land(example);
    frame.Run();
    Check(!busy() && !sp.Active && state(id) == 4 && Drive.Writes == writes,"no automatic restart");
});
Run("late replacement of the landing actor",() =>
{
    var id = Approach(example);
    Load();
    client.TerritoryType = 135;
    flags[ConditionFlag.BetweenAreas] = false;
    objects.LocalPlayer = me;
    int writes = Drive.Writes;
    frame.Run();
    Land(example);
    Check(busy() && state(id) == 1 && Drive.Writes == writes,"defer stale departure pose");
    Advance(() => driving(id));
    Check(stop(id),"uses settled player and instance");
});
Run("confirmed crossing cannot restart in old zone",() =>
{
    var id = Approach(example);
    Load();
    flags[ConditionFlag.BetweenAreas] = false;
    objects.LocalPlayer = me;
    int writes = Drive.Writes;
    frame.Run(800);
    Check(Drive.Writes == writes && busy() && !driving(id),"no old-zone movement");
    frame.Run(60000);
    Check(state(id) == 3 && !busy() && Drive.Writes == writes,"bounded zone wait");
});
Run("wrong area and owner",() =>
{
    var id = Approach(example);
    Load();
    Land(example,128);
    Check(!busy() && state(id) == 4,"unexpected area");
    id = Approach(example);
    Load();
    identity.ContentId++;
    Land(example);
    Check(!busy() && state(id) == 4,"identity changed");
});
Run("brief player loss before gate",() =>
{
    Reset(gateStart);
    var id = travel(135,example,2.85f,false);
    Advance(() => driving(id));
    objects.LocalPlayer = null;
    frame.Run();
    Check(!driving(id) && state(id) == 1,"pause while unavailable");
    objects.LocalPlayer = me;
    frame.Run(250);
    Advance(() => driving(id),30);
    Check(stop(id),"same actor in same instance recovers");
});
Run("calculation and offer cancellation",() =>
{
    Reset();
    using var token = new CancellationTokenSource();
    var task = calculate(me.Position,x*35,false,token.Token);
    token.Cancel();
    frame.Run();
    Check(task.IsCanceled && !busy(),"cancel pending");
    using var token2 = new CancellationTokenSource();
    var route = Query(token2.Token);
    token2.Cancel();
    Check(follow(route,false) == 0 && !busy(),"cancel after offer");
    route = Query();
    Drive.ManualInput = true;
    frame.Run();
    Drive.ManualInput = false;
    frame.Run(600);
    Check(follow(route,false) == 0 && !busy(),"input invalidates unclaimed offer");
});
Run("player displaced before gate",() =>
{
    Reset(gateStart);
    var id = travel(135,example,2.85f,false);
    Advance(() => driving(id));
    objects.LocalPlayer = null;
    frame.Run();
    objects.LocalPlayer = me;
    me.Position += x*8;
    frame.Run(250);
    Check(!busy() && state(id) == 4,"do not resume from unexpected position");
});
Run("fixed path revalidation",() =>
{
    Reset();
    var route = Query();
    var id = follow(route,false);
    Advance(() => driving(id));
    route.Clear();
    Scene.Current = SceneState.Missing;
    frame.Run();
    Check(!driving(id) && busy() && state(id) == 1,"pause while keeping lease");
    frame.Run(3300);
    Scene.Current = SceneState.Ready;
    frame.Run();
    Check(driving(id) && sp.Replans == 0,"same approved segment after delay");
    Advance(() => !busy());
    Check(state(id) == 2 && sp.Replans == 0 && me.Position.X > 23,"unchanged approved end");
});
Run("blocked approved route",() =>
{
    Reset();
    var id = follow(Query(),false);
    Advance(() => driving(id));
    Scene.Current = SceneState.Missing;
    frame.Run();
    Scene.Blocked = true;
    Scene.Current = SceneState.Ready;
    frame.Run(500);
    Check(state(id) == 3 && !driving(id) && sp.Replans == 0 && !sp.Status.Contains("绕行"),"refuse alternate path");
});
Run("fixed path drift and cancellation",() =>
{
    Reset();
    var id = follow(Query(),false);
    Advance(() => driving(id));
    Scene.Current = SceneState.Missing;
    frame.Run();
    me.Position += Vector3.UnitZ*2;
    Scene.Current = SceneState.Ready;
    int writes = Drive.Writes;
    frame.Run(300);
    Check(!busy() && state(id) == 3 && sp.Replans == 0 && Drive.Writes == writes,"do not steer back from outside approved segment");
    Reset();
    id = follow(Query(),false);
    Advance(() => driving(id));
    Scene.Current = SceneState.Missing;
    frame.Run();
    Check(stop(id) && !busy() && !sp.Active,"stop during scene pause");
    writes = Drive.Writes;
    Scene.Current = SceneState.Ready;
    frame.Run(300);
    Check(state(id) == 4 && Drive.Writes == writes,"cancelled route stays ended after scene returns");
});
Run("expired PvP follow",() =>
{
    Reset();
    client.IsPvP = true;
    var id = follow(Query(),true);
    Advance(() => driving(id));
    Scene.Current = SceneState.Missing;
    frame.Run();
    frame.Run(5100);
    Check(!busy() && state(id) == 4,"pause does not extend PvP deadline");
});
Run("stuck recovery and bounded retries",() =>
{
    Reset();
    Drive.Stalled = true;
    var id = start(30*x,1,0);
    Advance(() => sp.Replans > 0);
    Check(sp.Replans == 1 && me.Position == Vector3.Zero,"first retry while stalled");
    Drive.Stalled = false;
    Advance(() => me.Position.LengthSquared() > .25f);
    Check(sp.Replans == 1 && driving(id),"first retry restores movement");
    // Cutting the corner can require one more refresh to avoid the
    // previously stalled direction after the actor has moved.
    Advance(() => !busy());
    Check(state(id) == 2 && sp.Replans is 1 or 2 && !driving(id),"arrive after avoiding blocked direction");
    Reset();
    Drive.Stalled = true;
    id = start(30*x,1,0);
    Advance(() => !busy(),2000);
    Check(state(id) == 3 && sp.Replans == 3 && !driving(id),"no endless steering");
});
Run("stationary repeated streaming",() =>
{
    Reset();
    Drive.Stalled = true;
    var id = start(30*x,1,0);
    for (int i = 0; i < 14 && busy(); i++)
    {
        frame.Run(2100);
        Scene.Current = SceneState.Missing;
        frame.Run();
        Scene.Current = SceneState.Ready;
        frame.Run(200);
    }
    Check(!busy() && state(id) == 3 && !sp.Active,"pause cannot reset stall budget forever");
});
Run("stationary waterline bounce",() =>
{
    Reset();
    Drive.Stalled = true;
    var id = start(30*x,1,0);
    for (int i = 0; i < 20 && busy(); i++)
    {
        frame.Run(800);
        flags[ConditionFlag.Swimming] = !flags[ConditionFlag.Swimming];
    }
    Check(!busy() && state(id) == 3 && !sp.Active,"waterline replan has a limit");
});
Run("external access and owner controls",() =>
{
    Reset();
    var id = start(30*x,1,0);
    Advance(() => driving(id));
    sp.Allow(false);
    frame.Run();
    Check(!busy() && state(id) == 4,"external disabled");
    sp.Allow(true);
    commands.Command.Run("/sparrow","go 40 0 0");
    frame.Run();
    Check(busy() && !stop(id+1),"cannot cancel local owner");
    commands.Command.Run("/sparrow","stop");
    frame.Run();
    Check(!busy() && !sp.Active,"explicit local stop");
});

Run("failed gate selection and cooldown",() =>
{
    var id = Approach(example);
    frame.Run(4501);
    Check(state(id) == 1 && hops(134,135) == 2 && exit(135) is { Item2:137, Item3:2464051 },"alternate free exit");
    Check(stop(id) && !busy(),"stop before retry");
    frame.Run(120000);
    Check(hops(134,135) == 1 && exit(135).Item3 == 2464048,"blocked exit expires");
});
Run("ground streaming replay",() =>
{
    Reset();
    client.TerritoryType = 340;
    Drive.ReplaySpeed = 6;
    var id = start(x*340,2,0);
    int t = 3843;
    int stops = 0;
    void AdvanceTo(int until, bool streaming)
    {
        Scene.Current = streaming ? SceneState.Streaming : SceneState.Ready;
        while (t < until)
        {
            int step = Math.Min(16,until-t);
            frame.Run(step);
            t += step;
        }
    }
    // Recovery timestamp and duration only. Position, speed and flat street
    // are simulated. No live character or destination data is recorded.
    foreach (var (end, duration) in new (int,int)[] {
        (6776,140),(9546,203),(10510,313),(11315,172),(12635,110),(17552,125),(20851,141),
        (27306,297),(30004,141),(33526,125),(37232,172),(40542,156),(44121,94),(49550,94) })
    {
        AdvanceTo(end-duration-1,false);
        Scene.Current = SceneState.Streaming;
        frame.Run(1);
        t++;
        AdvanceTo(end-1,true);
        if (!driving(id)) stops++;
        AdvanceTo(end,false);
        Check(state(id) == 1,"same ticket across pulse");
    }
    int replans = sp.Replans;
    Advance(() => !busy());
    Console.WriteLine($"Streaming pulses 14, stopped {stops}, replans {replans}, arrived {state(id) == 2}");
    Check(state(id) == 2 && stops is >= 2 and < 10 && replans == 0,"bounded coasting and original route kept");
});
Run("no ground renewal while loading",() =>
{
    foreach (string cause in new [] { "manual", "missing", "mounted", "combat", "jump", "swim", "stop", "expiry" })
    {
        Reset();
        Drive.ReplaySpeed = 6;
        var id = start(x*35,1,0);
        Advance(() => driving(id));
        for (int i = 0; i < 10; i++) frame.Run(16);
        Scene.Current = SceneState.Streaming;
        int writes = Drive.Writes;
        frame.Run(16);
        Check(driving(id) && writes == Drive.Writes,"coast uses old command");
        switch (cause)
        {
            case "manual": Drive.ManualInput = true; break;
            case "missing": Scene.Current = SceneState.Missing; break;
            case "mounted": flags[ConditionFlag.Mounted] = true; break;
            case "combat": flags[ConditionFlag.InCombat] = true; break;
            case "jump": flags[ConditionFlag.Jumping] = true; break;
            case "swim": flags[ConditionFlag.Swimming] = true; break;
            case "stop": Check(stop(id),"caller stop during ground pulse"); break;
            case "expiry": frame.Run(220); break;
        }
        frame.Run(16);
        Check(!driving(id) && writes == Drive.Writes,"stop ground steering on " + cause);
        if (cause is "manual" or "stop") Check(!busy() && state(id) == 4,"manual or caller cancels");
        else Check(stop(id),"paused route still owned");
        flags[ConditionFlag.InCombat] = flags[ConditionFlag.Jumping] = false;
    }
});
Run("search survives short streaming",() =>
{
    Reset();
    Scene.Blocked = true;
    var id = start(x*18,1,0);
    frame.Run();
    int writes = Drive.Writes;
    for (int pulse = 0; pulse < 4; pulse++)
    {
        Scene.Current = SceneState.Streaming;
        frame.Run();
        frame.Run(100);
        Scene.Current = SceneState.Ready;
        frame.Run(40);
        Check(state(id) == 1 && !driving(id) && Drive.Writes == writes && sp.Replans == 0,
            "no command or repeated planner reset while blocked");
    }
    Advance(() => !busy());
    Check(state(id) == 3 && !sp.Active && Drive.Writes == writes,"bounded search with no route");
});
void Local(string text = "go 35 0 0")
{
    commands.Command.Run("/sparrow",text);
    frame.Run();
}
void Started()
{
    int writes = Drive.Writes;
    Advance(() => sp.Active && Drive.Writes > writes);
}
void Completed(float goal = 35)
{
    Advance(() => !busy());
    Check(!sp.Active && Vector3.Distance(me.Position,goal*x) <= 1.5f,"local destination reached");
    int writes = Drive.Writes;
    frame.Run(60000);
    Check(!busy() && writes == Drive.Writes,"completed local route never revives");
}
Run("uninterrupted flat street",() =>
{
    Reset();
    Drive.ReplaySpeed = 6;
    var id = start(x*340,2,0);
    Advance(() => driving(id));
    int stops = 0;
    bool stopped = false;
    for (int i = 0; i < 5000 && busy(); i++)
    {
        frame.Run(16);
        if (!busy()) break;
        if (!driving(id) && !stopped) stops++;
        stopped = !driving(id);
    }
    Console.WriteLine($"Flat street 340m, segment stops {stops}, arrived {state(id) == 2}");
    Check(state(id) == 2 && stops == 0,"prefetch across local horizons");
});
Run("prepared segment is rechecked",() =>
{
    Reset();
    Drive.ReplaySpeed = 6;
    var id = start(x*140,1,0);
    Advance(() => me.Position.X > 59.15f);
    Scene.Blocked = true;
    Advance(() => sp.Replans > 0 || !busy());
    Check(me.Position.X < 60.1f && !driving(id),"never enter newly blocked continuation");
    Check(!busy() || stop(id),"cancel after rejecting the old continuation");
});
Run("local manual takeover and resume",() =>
{
    Reset();
    Local();
    Started();
    Drive.ManualInput = true;
    int writes = Drive.Writes;
    frame.Run();
    frame.Run(3000);
    Check(busy() && !sp.Active && writes == Drive.Writes,"no steering under player control");
    Check(start(x*60,1,0) == 0,"paused local destination cannot be stolen");
    me.Position = new(11,0,5);
    Drive.ManualInput = false;
    frame.Run();
    frame.Run(550);
    Check(!sp.Active && writes == Drive.Writes,"wait for stable idle before resuming");
    Completed();
});
Run("owner, server and instance must return",() =>
{
    Reset();
    Local();
    Started();
    int writes = Drive.Writes;
    identity.ContentId++;
    frame.Run();
    frame.Run(18000);
    Check(busy() && !sp.Active && writes == Drive.Writes,"different character not controlled");
    identity.ContentId--;
    identity.CurrentWorld.RowId++;
    frame.Run(5000);
    identity.CurrentWorld.RowId--;
    client.Instance++;
    frame.Run(5000);
    Check(busy() && !sp.Active && writes == Drive.Writes,"different server or instance not controlled");
    client.Instance--;
    me.GameObjectId++;
    Completed();
});
Run("manual arrival is final",() =>
{
    Reset();
    Local();
    Started();
    Drive.ManualInput = true;
    frame.Run();
    int writes = Drive.Writes;
    me.Position = x*35;
    frame.Run();
    Check(!busy(),"manual passage through goal ends immediately while key held");
    Drive.ManualInput = false;
    Completed();
    me.Position = x*60;
    frame.Run(5000);
    Check(writes == Drive.Writes,"no extra step after manual arrival");
});
Run("local request during a quest and explicit stop in retry delay",() =>
{
    Reset();
    flags[ConditionFlag.OccupiedInQuestEvent] = true;
    Local();
    Check(busy() && !sp.Active,"request preserved until event ends");
    flags[ConditionFlag.OccupiedInQuestEvent] = false;
    Started();
    Scene.Current = SceneState.Missing;
    frame.Run();
    frame.Run(5000);
    Check(busy() && !sp.Active,"local destination retained after timeout");
    Check(sp.Status.Contains("重试") && !sp.Status.Contains("已停止"),"pause status tells the player about upcoming retry");
    Local("  STOP   ");
    Scene.Current = SceneState.Ready;
    int writes = Drive.Writes;
    frame.Run(60000);
    frame.Run(2000);
    Check(!busy() && !sp.Active && writes == Drive.Writes,"stop revokes delayed retry");
});
Run("no repeated launch after landing",() =>
{
    Reset();
    flags[ConditionFlag.Mounted] = true;
    flags[ConditionFlag.InFlight] = true;
    Local("fly go 35 0 0");
    Started();
    flags[ConditionFlag.InFlight] = false;
    frame.Run();
    int writes = Drive.Writes;
    frame.Run(1800);
    frame.Run(1800);
    Check(busy() && !sp.Active && writes == Drive.Writes,"launch not reissued on landing");
    Check(!sp.Status.Contains("停止飞行导航"),"landing remains a pause");
    flags[ConditionFlag.InFlight] = true;
    Completed();
});
Run("missing player, long streaming and initial scene delay",() =>
{
    Reset();
    Scene.Current = SceneState.Streaming;
    Local();
    Check(busy() && !sp.Active,"remember the goal before scene initialization");
    Scene.Current = SceneState.Ready;
    Started();
    objects.LocalPlayer = null;
    frame.Run();
    frame.Run(6500);
    Check(busy() && !sp.Active,"local route waits without actor");
    objects.LocalPlayer = me;
    Started();
    Scene.Current = SceneState.Missing;
    frame.Run();
    frame.Run(5000);
    Check(busy() && !sp.Active,"long scene loss preserves local goal");
    Scene.Current = SceneState.Ready;
    Completed();
});
Run("local route recovers after repeated stalls",() =>
{
    Reset();
    Drive.Stalled = true;
    Local();
    Started();
    Advance(() => !sp.Active,2500);
    Check(busy(),"retry limit releases movement, retains destination");
    Check(sp.Status.Contains("重试") && sp.Status.Contains("已保留"),"retry shown instead of terminal failure");
    Drive.Stalled = false;
    Completed();
});
Run("local route retries after a closed road opens",() =>
{
    Reset();
    Scene.Blocked = true;
    Local();
    Advance(() => !sp.Active,1600);
    Check(busy(),"unreachable route remains pending");
    Scene.Blocked = false;
    Completed();
});
Run("stop clears suspended goal and takes priority",() =>
{
    Reset();
    Local();
    Started();
    Drive.ManualInput = true;
    frame.Run();
    int writes = Drive.Writes;
    commands.Command.Run("/sparrow","stop");
    commands.Command.Run("/sparrow","go 52 0 0");
    Drive.ManualInput = false;
    frame.Run();
    frame.Run(90000);
    Check(!busy() && !sp.Active && writes == Drive.Writes,"old command and same-frame input discarded");
    var id = start(x*55,1,0);
    Advance(() => driving(id));
    Check(stop(id) && !busy(),"subsequent external ticket stays independent");
});
Run("stop while original owner is missing",() =>
{
    Reset();
    Local();
    Started();
    identity.ContentId = 0;
    objects.LocalPlayer = null;
    frame.Run();
    Local("stop");
    int writes = Drive.Writes;
    identity.ContentId = 100;
    objects.LocalPlayer = me;
    frame.Run(90000);
    frame.Run(5000);
    Check(!busy() && !sp.Active && writes == Drive.Writes,"returning owner cannot revive a stopped command");
});
Run("local cross-area interruption resumes toward final goal",() =>
{
    Reset(gateStart);
    Local("travel 135 199.025 9.88926 670.933");
    Advance(() => sp.AtGate,2000);
    Load();
    Drive.ManualInput = true;
    frame.Run();
    Check(busy() && !sp.Active,"destination retained through manual crossing");
    Drive.ManualInput = false;
    Land(example);
    Advance(() => !busy(),6000);
    Check(!sp.Active && Vector3.Distance(me.Position,example) <= 1.5f,"actual landing continues to destination");
});
Run("calculation and offered path survive short streaming",() =>
{
    Reset();
    int writes = Drive.Writes;
    var task = calculate(me.Position,x*20,false,default);
    Scene.Current = SceneState.Streaming;
    frame.Run();
    frame.Run(180);
    Check(!task.IsCompleted && !busy() && writes == Drive.Writes,"query paused without reserving movement");
    Scene.Current = SceneState.Ready;
    Advance(() => task.IsCompleted);
    Check(task.IsCompletedSuccessfully,"same query completed");
    var path = task.Result.ToList();
    Scene.Current = SceneState.Streaming;
    frame.Run();
    Check(follow(path,false) == 0 && !busy(),"never accept movement while loading");
    Scene.Current = SceneState.Ready;
    frame.Run(150);
    var id = follow(path,false);
    Advance(() => driving(id));
    Check(stop(id),"unexpired offer can be explicitly submitted once");
    frame.Run(60000);
    Check(!busy() && state(id) == 4 && follow(path,false) == 0,"no restart after stop");
});
Run("query cancellation and expiry remain absolute",() =>
{
    Reset();
    using var source = new CancellationTokenSource();
    var task = calculate(me.Position,x*20,false,source.Token);
    Scene.Current = SceneState.Streaming;
    frame.Run();
    source.Cancel();
    frame.Run();
    Check(task.IsCanceled && !busy(),"cancellation interrupts loading");
    Scene.Current = SceneState.Ready;
    task = calculate(me.Position,x*20,false,default);
    Scene.Current = SceneState.Missing;
    frame.Run();
    Check(task.IsCanceled,"missing collision infrastructure invalidates query");
    Scene.Current = SceneState.Ready;
    client.IsPvP = true;
    task = calculate(me.Position,x*20,true,default);
    Scene.Current = SceneState.Streaming;
    frame.Run();
    frame.Run(160);
    Check(task.IsCanceled && !busy(),"PvP calculation cannot wait indefinitely");
});
foreach (float width in new[] { 2f, 4f, 6f })
Run($"unmodelled movement barrier {width}",() =>
{
    Reset();
    Local("stop");
    Drive.HiddenWall = width;
    int attempts = 0;
    ulong id = 0;
    while (attempts < 3 && state(id) != 2)
    {
        id = travel(client.TerritoryType,new(25,20*attempts,0),1,true);
        Check(id != 0,"flag accepted");
        attempts++;
        Advance(() => !busy(),2200);
        frame.Run(1200);
    }
    Console.WriteLine($"Hidden wall {width}m, attempts {attempts}, blocked frames {Drive.Denied}, arrived {state(id) == 2}");
    Check(state(id) == 2 && me.Position.X >= 24,"fresh authorized tickets learn a different approach");
});
Run("intermittent collision across same flag requests",() =>
{
    Reset();
    Local("stop");
    Drive.HiddenWall = 4;
    int rejections = 0;
    ulong id = 0;
    int attempts = 0;
    while (attempts < 3 && state(id) != 2)
    {
        id = travel(client.TerritoryType,new(25,10*attempts,0),1,true);
        attempts++;
        for (int i = 0; i < 1800 && busy(); ++i)
        {
            var aim = Drive.LastTarget;
            var p = me.Position;
            if (driving(id) && p.X < .8f && aim.X >= .8f &&
                MathF.Abs(p.Z+(aim.Z-p.Z)*(.8f-p.X)/(aim.X-p.X)) < 4)
            {
                // Collision visible during execution, absent while replanning.
                Scene.Wall = 4;
                frame.Run(190);
                Scene.Wall = 0;
                rejections++;
            }
            else frame.Run();
        }
        Check(!busy(),"bounded response to intermittent collision");
        frame.Run(1000);
    }
    Console.WriteLine($"Transient wall, attempts {attempts}, failed edges {rejections}, arrived {state(id) == 2}");
    Check(state(id) == 2 && rejections > 0,"verified failed edges guide the alternate route");
});
Run("local stop clears blocked directions; IPC releases only its own movement",() =>
{
    foreach (bool ipc in new[] { true,false })
    {
        Reset();
        Local("stop");
        Drive.Stalled = true;
        var id = travel(client.TerritoryType,x*25,1,true);
        Advance(() => sp.Replans > 0);
        Advance(() => driving(id));
        Check(MathF.Abs(Drive.LastTarget.Z) > .2f,"blocked approach has a visible detour");
        if (ipc) Check(stop(id),"release only that ticket");
        else Local("stop");
        var previous = id;
        Check(!busy() && state(previous)==4 && !driving(previous),"cancelled ticket no longer drives");
        Drive.Stalled = false;
        id = travel(client.TerritoryType,x*25,1,true);
        Advance(() => driving(id));
        Check(id!=previous && !stop(previous) && driving(id),"old ticket cannot cancel new movement");
        Check(ipc ? MathF.Abs(Drive.LastTarget.Z) > .2f : MathF.Abs(Drive.LastTarget.Z) < .001f,
            "caller release preserves recent physical obstruction only; local stop clears it");
        Check(stop(id),"new owner can release its ticket");
    }
});
foreach (var distance in new[] { 14f,67f })
Run($"search budget retry with wider sampling {distance}",() =>
{
    Reset();
    Local("stop");
    Scene.Wall = 92;
    ulong id = travel(client.TerritoryType,x*distance,2,true);
    Advance(() => !busy(),1800);
    Console.WriteLine($"Wide wall, first state {state(id)} ({sp.Status})");
    Check(state(id) == 3 && !sp.Active,"first bounded search yields control");
    int writes = Drive.Writes;
    frame.Run(1800);
    Check(writes == Drive.Writes && !busy(),"failure never reissues an external ticket");
    id = travel(client.TerritoryType,x*distance,2,true);
    Advance(() => !busy(),3500);
    Console.WriteLine($"Wide wall, second state {state(id)} ({sp.Status})");
    Check(state(id) == 2 && Vector3.Distance(me.Position,x*distance)<=2,"new ticket tries wider detour");
});
Run("closed road remains blocked even after wider sampling",() =>
{
    Reset();
    Local("stop");
    Scene.Wall = 500;
    int writes = Drive.Writes;
    for (int i = 0; i < 2; i++)
    {
        ulong id = travel(client.TerritoryType,x*25,1,true);
        Advance(() => !busy(),2000);
        Check(state(id) == 3 && writes == Drive.Writes,"no invented passage or movement through closed wall");
    }
});
Run("checked corner before switching to next segment",() =>
{
    var map = new Corner();
    var route = new RouteSession(map,Vector3.Zero,new(3,0,2),.4f,TravelMode.Ground,ThreatMap.Empty,
        1,submitted:[new(0,0,2),new(3,0,2)]);
    route.Tick(new(0,0,1.60f),ThreatMap.Empty,16);
    Check(route.State == Phase.Active && route.Aim == new Vector3(0,0,2),"reach the checked turn before taking its exit");
    route.Tick(new(0,0,2),ThreatMap.Empty,32);
    Check(route.State == Phase.Active && route.Aim == new Vector3(3,0,2),"use original outgoing edge");
});
Console.WriteLine($"Journey checks: {checks}, failed scenarios: {failures}");
return failures == 0 ? 0 : 1;

internal sealed class Corner : ITerrain
{
    public bool Clear(Vector3 from,Vector3 to,TravelMode mode) => to.X == 0 || from.Z >= 1.95f;
    public bool TryStep(Vector3 from,Vector3 toward,TravelMode mode,out Vector3 point)
    { point = toward; return Clear(from,toward,mode); }
}
