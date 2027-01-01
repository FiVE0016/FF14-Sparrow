using System.Globalization;
using System.Numerics;
using Dalamud.Configuration;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using LocalToolkit.Styling;

namespace Sparrow;

public enum RoutePreference { Fastest, Cheapest, Safest }

[Serializable]
public sealed class Settings : IPluginConfiguration
{
    public int Version { get; set; } = 1;
    public bool Avoid = true, UseSites = true, AllowIpc = true;
    public bool RecordRoutes = true;
    public RoutePreference Preference { get; set; } = RoutePreference.Fastest;
    public Dictionary<string,uint>? UiColors { get; set; }
    public float Radius = 15f, Margin = 3f;
}

public sealed partial class Plugin : IDalamudPlugin
{
    private readonly IDalamudPluginInterface pi;
    private readonly IFramework framework;
    private readonly IObjectTable objects;
    private readonly IClientState client;
    private readonly ITargetManager targets;
    private readonly ICondition flags;
    private readonly ICommandManager commands;
    private readonly IPluginLog log;
    private readonly StarterGuide guide;
    private readonly Drive drive;
    private readonly Scene scene = new();
    private readonly Terrain terrain;
    private readonly Obstacles obstacles = new();
    private Obstacles? GroundObstacles(Vector3 goal, long now, bool flag = false)
    {
        if (preview || shortPvp || boundGround) return null;
        return obstacles.Bind(identity.ContentId,identity.CurrentWorld.RowId,zone,instance,goal,now,flag);
    }
    private bool surface;
    private bool Swimming => !flags[ConditionFlag.Diving] && !flags[ConditionFlag.InFlight] &&
        (flags[ConditionFlag.Swimming] || objects.LocalPlayer is {} swimmer && terrain.SwimPlane(swimmer.Position,out _));
    private ITerrain LegTerrain(TravelMode mode)
    {
        surface = !boundGround && mode == TravelMode.Ground && Swimming;
        return surface ? new WaterSurface(terrain,terrain.SwimPlane(position,out var feet)?feet.Y:position.Y,
            atlasZone==zone?atlas:null) : terrain;
    }
    private readonly ThreatSensor sensor;
    private readonly Settings settings;
    private readonly Stack<Action> unregister = new();
    private readonly Dictionary<ulong, int> history = [];
    private readonly Queue<ulong> recent = new();
    private ThreatMap risk = ThreatMap.Empty;
    private RouteSession? route;
    private SceneWait wait = new();
    private bool waitingForScene;
    private readonly TravelActivity activity = new("Sparrow");
    private uint zone, instance;
    private ulong actor, exclude, ticket, counter = (ulong)Random.Shared.NextInt64(1, long.MaxValue);
    private bool external, open, disposed, preview, refresh, wasFlying;
    private string message = "请选择目标或在当前地图插旗";
    private sealed record LocalRequest(string Command,bool Panel);
    private LocalRequest? pending;
    private Vector3 position;
    private readonly RouteTrail trail = new();
    private long nextTrack;
    private long savedAt;
    private bool ActiveLeg => trip != null || route?.State == Phase.Active;
    private bool Busy => personal != null || ActiveLeg;
    private bool checkingPathfinder;
    private string? pathfinderHold;
    // The IPC binding lives with the host-specific travel activity adapter.
    partial void ReadPathfinder(ref string? hold);
    private string? PathfinderHold()
    {
        if (disposed || !framework.IsInFrameworkUpdateThread || checkingPathfinder)
            return "等待核实导航状态";
        string? hold = null;
        checkingPathfinder = true;
        try { ReadPathfinder(ref hold); }
        finally { checkingPathfinder = false; }
        return hold;
    }

    private void CheckNavigationOwner()
    {
        // Inspect on the framework thread, never in a movement hook or Draw.
        pathfinderHold = open || Busy || pending != null || calculating != null || offered != null
            ? PathfinderHold() : null;
        if (pathfinderHold is not { } reason) return;
        if (calculating != null || offered != null) DropCalculation();
        if (preview && ActiveLeg) return;
        if (ActiveLeg)
        {
            drive.Pause();
            Finish(Phase.Cancelled, reason + "，快雀已让出移动");
        }
        if (personal is not { } goal) return;
        // Retain the original destination without consuming a retry. Restart
        // the normal stability window only after the other driver releases.
        goal.Waiting = true;
        goal.StableAt = -1;
        goal.Reason = "快雀已让出移动";
        message = "快雀已让出移动，目的地已保留";
    }
    private bool Ready => !disposed && settings.AllowIpc && drive.Available && framework.IsInFrameworkUpdateThread &&
        client.IsLoggedIn && !client.IsPvP && client.TerritoryType != 0;
    private bool Stable => SceneStable && !client.IsPvP;
    private bool SceneStable => client.IsLoggedIn && !client.IsGPosing &&
        !flags[ConditionFlag.BetweenAreas] && !flags[ConditionFlag.BetweenAreas51] &&
        !flags[ConditionFlag.LoggingOut] && !flags[ConditionFlag.Unconscious] &&
        !flags[ConditionFlag.OccupiedInQuestEvent] && !flags[ConditionFlag.OccupiedInCutSceneEvent] &&
        !flags[ConditionFlag.WatchingCutscene] && !flags[ConditionFlag.WatchingCutscene78];

    public Plugin(IDalamudPluginInterface pi, IFramework framework, IClientState client, IObjectTable objects,
        ICondition flags, IDataManager data, ICommandManager commands, ITargetManager targets,
        IGameInteropProvider interop, IPluginLog log, IGameConfig config, IPlayerState identity)
    {
        log.Information("[卫月环境] {Runtime}", DalamudRuntime.Current);
        this.pi = pi;
        this.identity = identity;
        this.data = data;
        this.framework = framework;
        this.client = client;
        this.objects = objects;
        this.flags = flags;
        this.targets = targets;
        this.commands = commands;
        this.log = log;
        guide = new StarterGuide(pi, log, "/sparrow", "在附近插一个旗标，看看 SPARROW 怎样规划路线。",
            new StarterGuide.Step("在地图上插旗",
                "在非 PvP 区域打开游戏地图，按住 Ctrl 并右键点击想去的位置。第一次可以选同一张地图上看得见的地方。",
                "输入 /sparrow 可以随时返回导航页。"),
            new StarterGuide.Step("先预览路线",
                "点击「预览旗标」只计算路线，角色会留在原地。双击路线图可放大或还原，用滚轮缩放、拖动平移。点击「适应路线」可看全程，窄窗口中叫「全览」。",
                "也可以输入 /sparrow preview flag。路线图只显示当前区域。"),
            new StarterGuide.Step("出发与停止",
                "点击「前往旗标」开始移动，按钮会变成「停止前往」。再次点击即可停止。跨区前先着陆，SPARROW 会寻找免费的地图出口。",
                "关闭窗口后仍会导航。输入 /sparrow stop 可停止自主导航并清除待恢复目标。"),
            new StarterGuide.Step("让其他插件请求导航",
                "在「设置」的「联动与操作」中勾选「允许 WAYFINDER 等插件请求导航」。接到请求后，SPARROW 会显示本段路线。",
                "要结束整趟外部行程，请在发起导航的插件里停止。"),
            new StarterGuide.Step("排查卡住的路段",
                "在「设置」里开启「在本机记录寻路与故障回放」。遇到绕路或停顿时，打开「故障回放」（窄窗口中叫「回放」），选中那趟记录，点击「下个异常」查看附近几帧。",
                "输入 /sparrow replay 可打开只读回放，不会让角色重走路线。"));
        settings = pi.GetPluginConfig() as Settings ?? new();
#if JOURNAL
        JourneyJournal.Attach("Sparrow",()=>pi.GetPluginConfigDirectory());
#endif
        terrain = new(scene);
        sensor = new(objects, data, client, flags);
        drive = new(framework, client, objects, flags, interop, log, config);
        try
        {
            var ready = pi.GetIpcProvider<bool>("Sparrow.Ready");
            ready.RegisterFunc(() => Ready && PathfinderHold() == null);
            unregister.Push(ready.UnregisterFunc);
            var busy = pi.GetIpcProvider<bool>("Sparrow.Busy");
            // This getter must not call Pathfinder.Travelling. While yielding,
            // a saved destination is not a live movement reservation.
            busy.RegisterFunc(() => ActiveLeg || personal != null && pathfinderHold == null);
            unregister.Push(busy.UnregisterFunc);
            var start = pi.GetIpcProvider<Vector3, float, int, ulong>("Sparrow.Start");
            start.RegisterFunc((target, tolerance, mode) => Ready && mode is >= 0 and <= 2
                ? Begin(target, tolerance, (TravelMode)mode, true, false, 0) : 0);
            unregister.Push(start.UnregisterFunc);
            var retarget = pi.GetIpcProvider<ulong, Vector3, bool>("Sparrow.Retarget");
            retarget.RegisterFunc(Retarget);
            unregister.Push(retarget.UnregisterFunc);
            var state = pi.GetIpcProvider<ulong, int>("Sparrow.State");
            state.RegisterFunc(id => !framework.IsInFrameworkUpdateThread || id == 0 ? 0 :
                id == ticket && ActiveLeg ? (int)Phase.Active : history.GetValueOrDefault(id));
            unregister.Push(state.UnregisterFunc);
            var driving = pi.GetIpcProvider<ulong, bool>("Sparrow.Driving");
            driving.RegisterFunc(id => framework.IsInFrameworkUpdateThread &&
                ((directSlide || transfer?.Stage==AirTransfer.Step.Descend) &&
                 ActiveLeg && id != 0 && id == ticket && external && drive.Driving ||
                 route?.Driving(id, ticket, external, drive.Driving) == true));
            unregister.Push(driving.UnregisterFunc);
            var stop = pi.GetIpcProvider<ulong, bool>("Sparrow.Stop");
            stop.RegisterFunc(id =>
            {
                if (!framework.IsInFrameworkUpdateThread || !ActiveLeg || !external || id == 0 || id != ticket) return false;
                Finish(Phase.Cancelled, "调用方已停止导航");
                return true;
            });
            unregister.Push(stop.UnregisterFunc);
            RegisterGround();
            RegisterTravel();
            if (!commands.AddHandler("/sparrow", new CommandInfo(Command) {
                HelpMessage = "打开导航。help 使用说明 · guide 新手教程 · settings 设置 · map 路线图 · flag 跨区旗标 · target 目标 · go X Y Z 坐标 · travel 区域号 X Y Z · replay 故障回放 · stop 停止" }))
                throw new InvalidOperationException("命令 /sparrow 已被占用。");
            unregister.Push(() => commands.RemoveHandler("/sparrow"));
            framework.Update += Update;
            pi.UiBuilder.Draw += Draw;
            pi.UiBuilder.OpenMainUi += Open;
            pi.UiBuilder.OpenConfigUi += OpenSettings;
            log.Information("[SPARROW] 导航已就绪，移动接口 {Available}，自动避怪 {Avoid}", drive.Available, settings.Avoid);
        }
        catch { Dispose(); throw; }
    }

    private enum Panel { Navigation, Review, Settings, Manual }
    private Panel panel;
    private int manualTab;

    private void SelectPanel(Panel next)
    {
        if (mapOnly && next!=panel) ToggleMap();
        panel = next;
        playAt = 0;
        if (next==Panel.Review) OpenReplay();
        open = true;
    }

    private void Open() => SelectPanel(Panel.Navigation);
    private void OpenSettings() => SelectPanel(Panel.Settings);

    private void OpenGuide()
    {
        if (guide == null) return;
        SelectPanel(Panel.Manual);
        manualTab = 1;
        guide.Restart();
    }

    private void Command(string cmd, string args)
    {
        args = args.Trim().ToLowerInvariant();
        if (args == "guide") { OpenGuide(); return; }
        if (args == "stop") { RequestStop(); return; }
        if (args is "help" or "manual") { manualTab=0; SelectPanel(Panel.Manual); return; }
        if (args is "settings" or "config") { OpenSettings(); return; }
        if (args=="replay") { SelectPanel(Panel.Review); return; }
        Open();
        if (args == "map") { mapOnly = true; ResetMapView(); }
        else if (args != "") pending = new(args,false);
    }

    private TravelMode Natural => flags[ConditionFlag.Diving] ? TravelMode.Dive :
        flags[ConditionFlag.InFlight] ? TravelMode.Flight : TravelMode.Ground;

    private unsafe void Request(string command)
    {
        if (Busy) { message = "已有路线正在执行，请先停止"; return; }
        if (!client.IsLoggedIn || client.IsPvP || client.TerritoryType == 0 || flags[ConditionFlag.LoggingOut] ||
            flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] || objects.LocalPlayer is not { } me)
        { message = "请在非 PvP 区域、角色和当前地图可核实时使用"; return; }
        Vector3 goal;
        ulong ignore = 0;
        float radius = 1.5f;
        var mode = Natural;
        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return;
        bool inspect = parts[0] == "preview";
        if (!inspect && pathfinderHold != null)
        { message = "快雀未启动，移动控制已让出"; return; }
        if (parts[0] == "fly") mode = TravelMode.Flight;
        string what = parts[0] is "fly" or "preview" ? parts.ElementAtOrDefault(1) ?? "target" : parts[0];
        switch (what)
        {
            case "target":
                var target = targets.Target;
                if (target == null || target.GameObjectId == me.GameObjectId || !target.IsTargetable)
                { message = "请选择其他可选中的目标"; return; }
                goal = target.Position;
                ignore = target.GameObjectId;
                radius = Math.Clamp(target.HitboxRadius + 1.6f, 1.6f, 20);
                break;
            case "flag":
                var map = AgentMap.Instance();
                if (map == null || map->FlagMarkerCount == 0) { message = "请先在当前地图插旗"; return; }
                var flag = map->FlagMapMarkers[0];
                var near = new Vector3(flag.XFloat, me.Position.Y, flag.YFloat);
                if (flag.TerritoryId != client.TerritoryType)
                {
                    if (mode != TravelMode.Ground) { message = "跨区请先着陆，再使用前往旗标"; return; }
                    if (inspect) Travel(flag.TerritoryId,near,radius,true,false,true);
                    else Remember(flag.TerritoryId,near,radius,mode,travel:true,flag:true);
                    return;
                }
                if (!inspect) { Remember(flag.TerritoryId,near,radius,mode,flag:true); return; }
                if (!Valid(near) || !(mode == TravelMode.Flight
                    ? FlightDestination(near, out goal) : PinFloor(near, out goal)))
                { message = "无法确认旗标所在地面，请接近后重试或输入三维坐标"; return; }
                break;
            case "travel" when parts.Length == (inspect ? 6 : 5) && parts[0] != "fly":
                if (!uint.TryParse(parts[^4], out var area) || !Number(parts[^3],out goal.X) ||
                    !Number(parts[^2],out goal.Y) || !Number(parts[^1],out goal.Z))
                { message = "/sparrow travel 区域号 X Y Z"; return; }
                if (inspect) Travel(area,goal,radius,false,false,true);
                else Remember(area,goal,radius,TravelMode.Ground,travel:true);
                return;
            case "go" when parts.Length == (parts[0] == "go" ? 4 : 5):
                if (!Number(parts[^3], out goal.X) || !Number(parts[^2], out goal.Y) || !Number(parts[^1], out goal.Z))
                { message = "请输入有效的三维世界坐标"; return; }
                break;
            default:
                message = "/sparrow guide、flag、target、go X Y Z、travel 区域号 X Y Z 或 stop";
                return;
        }
        if (inspect) Begin(goal, radius, mode, false, true, ignore);
        else Remember(client.TerritoryType,goal,radius,mode,ignore:ignore);
        static bool Number(string s, out float number) =>
            float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out number);
    }

    private static bool Valid(Vector3 p) => float.IsFinite(p.LengthSquared()) && p.LengthSquared() < 10000 * 10000;
    private ThreatMap Capture() => sensor.Capture(settings.Avoid, settings.Radius, settings.Margin, exclude, settings.UseSites);

    private ulong Begin(Vector3 target, float tolerance, TravelMode mode, bool ipc, bool inspect, ulong excluded,
        IReadOnlyList<Vector3>? submitted = null, bool pvp = false)
    {
        if (ActiveLeg || personal != null && (ipc || inspect) || disposed || !framework.IsInFrameworkUpdateThread) return 0;
        if (ipc && PathfinderHold() != null) return 0;
        if (!SceneStable || client.IsPvP != pvp || (pvp && (!ipc || submitted == null)) ||
            !scene.Ready || objects.LocalPlayer is not { IsDead: false } me ||
            !Valid(target) || !Valid(me.Position) || !float.IsFinite(tolerance) || tolerance is < .1f or > 50f)
        { message = "场景或坐标不可用"; return 0; }
        if (!inspect && drive.Manual) { message = drive.InterruptReason; return 0; }
        if (!inspect && (!drive.Available || mode == TravelMode.Ground && Natural != mode ||
            mode == TravelMode.Dive && !flags[ConditionFlag.Diving] ||
            mode == TravelMode.Flight && (!flags[ConditionFlag.Mounted] || flags[ConditionFlag.Diving])))
        { message = !drive.Available ? drive.Status : "飞行需先骑乘，水下导航需先潜水"; return 0; }
        DropCalculation();
        shortPvp = pvp;
        boundGround = submitted != null;
        directSlide = false;
        exclude = excluded;
        risk = boundGround ? ThreatMap.Empty : Capture();
        position = me.Position;
        zone = client.TerritoryType;
        instance = client.Instance;
        actor = me.GameObjectId;
        external = ipc;
        preview = inspect;
        refresh = false;
        wasFlying = flags[ConditionFlag.InFlight];
        wait = new();
        waitingForScene = false;
        if (trail.Observe(actor, zone, instance, position, Environment.TickCount64)) ResetMapView();
        var localTerrain = LegTerrain(mode);
        var now = Environment.TickCount64;
        route = new(localTerrain, position, target, tolerance, mode, risk, now, inspect, submitted,
            mode == TravelMode.Ground ? GroundObstacles(target,now) : null, Experience(mode));
        activity.Set(!inspect);
        ticket = ++counter;
#if JOURNAL
        if(!inspect && settings.RecordRoutes)
        {
            JourneyJournal.Navigation(ticket,pvp?"战场短程":boundGround?"指定路段":mode==TravelMode.Flight?"飞行":mode==TravelMode.Dive?"潜水":surface?"水面":"地面");
            RecordLocalRequest();
        }
#endif
        message = route.Status;
        return ticket;
    }

    private void Finish(Phase state, string reason)
    {
        RecordRoute(state,reason);
        DropTransfer();
#if JOURNAL
        var recordedReason = reason;
#endif
        // A caller can release an individual ticket before retrying the
        // same trip. Only physical observations survive, never its controls.
        if (state == Phase.Arrived && !preview && !boundGround) obstacles.Clear();
        if (personal is { Mode:TravelMode.Flight } flight && (wasFlying || drive.JumpSent))
            flight.RequireAirborne = true;
        if (personal is { } pendingRoute && state != Phase.Arrived)
        {
            long now = Environment.TickCount64;
            pendingRoute.Defer(now,reason,state == Phase.Failed);
            reason = pendingRoute.Status(now);
        }
        drive.Stop();
#if JOURNAL
        if (!preview && JourneyJournal.Active)
        {
            if (settings.RecordRoutes)
                JourneyJournal.Motion(state == Phase.Arrived ? "到达" : state == Phase.Cancelled ? "让出" : "受阻",
                    (external ? "外部导航" : "自主导航") + " · " + recordedReason);
            JourneyJournal.End(state==Phase.Arrived?"导航到达":state==Phase.Cancelled?"导航让出":"导航受阻",recordedReason,state==Phase.Failed);
        }
#endif
        activity.Dispose();
        message = reason;
        if (trip == null && route == null) return;
        trip = null;
        shortPvp = boundGround = directSlide = false;
        route?.End(state, reason);
        history[ticket] = (int)state;
        recent.Enqueue(ticket);
        if (recent.Count > 16) history.Remove(recent.Dequeue());
        if (state == Phase.Failed)
        {
            // Distances only. Keep housing addresses, exact points and player
            // identifiers out of the failure log.
            if (route != null)
                log.Information("[SPARROW] 区域 {Zone} · 起终直距 {Start:F0} 米 · 余距 {Remaining:F0} 米 · {Failure}",
                    zone,route.InitialDistance,Vector3.Distance(position,route.Goal),reason);
            else log.Information("[SPARROW] 区域 {Zone} · {Failure}",zone,reason);
        }
        else log.Information("[SPARROW] {Mode} {Status}，重选 {Replans} 次，{Risk}", route?.Mode ?? TravelMode.Ground, reason, route?.Replans ?? 0, risk.Summary);
        if (personal == null) return;
        if (state == Phase.Arrived) { personal = null; return; }
        route = null;
        risk = ThreatMap.Empty;
    }

    private void TrackPlayer(long now)
    {
        if (now < nextTrack) return;
        nextTrack = now + 100;
        var reset = !client.IsLoggedIn || client.IsPvP || client.TerritoryType == 0 ||
            flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] || flags[ConditionFlag.LoggingOut];
        if (reset) trail.Clear();
        else if (objects.LocalPlayer is { } player && Valid(player.Position))
        {
            // Let Update finish the old ticket before observing a different owner.
            if (ActiveLeg && (actor != player.GameObjectId || zone != client.TerritoryType || instance != client.Instance))
            {
                nextTrack = 0;
                return;
            }
            reset = trail.Observe(player.GameObjectId, client.TerritoryType, client.Instance, player.Position, now);
        }
        if (!reset) return;
        ResetMapView();
        // IPC completion is stored separately in history. Never cancel an
        // active request here, or mix the old area's snapshot into a new map.
        if (!Busy && route != null)
        {
            route = null;
            risk = ThreatMap.Empty;
            message = "请选择目标或在当前地图插旗";
        }
    }

    private void Update(IFramework _)
    {
        try
        {
            long now = Environment.TickCount64;
            if (Interlocked.Exchange(ref stopRequested,0) != 0) { StopRequested(); return; }
            CheckNavigationOwner();
            if (!client.IsLoggedIn || client.IsPvP || flags[ConditionFlag.LoggingOut] ||
                flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51]) spatial.Clear();
            if (obstacles.Bound)
            {
                if (!client.IsLoggedIn || client.IsPvP || flags[ConditionFlag.LoggingOut] ||
                    flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51]) obstacles.Clear();
                else obstacles.Check(identity.ContentId,identity.CurrentWorld.RowId,client.TerritoryType,client.Instance,now);
                if (!ActiveLeg && obstacles.Empty) obstacles.Clear();
            }
            if (savedAt != 0 && now >= savedAt) { savedAt = 0; pi.SavePluginConfig(settings); }
            ReportZone();
            UpdateAtlas(now);
            ReadMaps();
            TickCalculation(now);
            if (Interlocked.Exchange(ref pending, null) is { } request)
            {
                var previous=personal;
                Request(request.Command);
                if(personal!=null && previous!=personal) personal.Panel=request.Panel;
            }
            TrackPlayer(now);
            if (pathfinderHold != null && !preview) return;
            if (TickPersonal(now)) return;
            // TickTravel may consume a whole frame while changing territories.
            // Check even a short takeover before entering that wait.
            if (Busy && !preview && drive.Manual) { Finish(Phase.Cancelled, drive.InterruptReason); return; }
            if (trip != null && TickTravel(trip, now)) return;
            if (!Busy || route == null) return;
            var me = objects.LocalPlayer;
            if (zone != client.TerritoryType || instance != client.Instance)
            { Finish(Phase.Cancelled, "区域或副本实例已切换"); return; }
            if (me == null || me.IsDead || me.GameObjectId != actor)
            { Finish(Phase.Cancelled, me == null ? "角色暂不可用" : me.IsDead ? "角色已倒下" : "角色已更换"); return; }
            if (!SceneStable || client.IsPvP != shortPvp)
            {
                string cause = !client.IsLoggedIn || flags[ConditionFlag.LoggingOut] ? "退出游戏" :
                    client.IsPvP ? "进入 PvP" : client.IsGPosing ? "集体动作" :
                    flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] ? "换区" :
                    flags[ConditionFlag.Unconscious] ? "无法行动" :
                    flags[ConditionFlag.OccupiedInQuestEvent] ? "任务事件" : "过场剧情";
                Finish(Phase.Cancelled, cause + "，已让出导航");
                return;
            }
            if (external && !settings.AllowIpc) { Finish(Phase.Cancelled, "已关闭外部导航"); return; }
            position = me.Position;
            if (directSlide) { Slide(now); return; }
            if (boundGround && (Swimming || Natural != TravelMode.Ground || shortPvp && now >= shortDeadline))
            { Finish(Phase.Cancelled,"短程引导已到期"); return; }
            bool flying = flags[ConditionFlag.InFlight];
            bool landed = wasFlying && !flying && route.Mode == TravelMode.Flight;
            long paused = wait.Duration(now);
            var sceneState = scene.State;
            recordedScene=sceneState;
            var sceneStep = wait.Tick(sceneState, now);
            if (landed && sceneStep is SceneStep.Pause or SceneStep.Brief or SceneStep.TimedOut)
            { Finish(Phase.Failed, "已着陆，停止飞行导航"); return; }
            if (sceneState == SceneState.Streaming && !wait.Lost && sceneStep is SceneStep.Brief or SceneStep.Pause &&
                paused < SceneWait.GroundGraceMs && !preview && !refresh && !boundGround && !shortPvp &&
                route.Mode == TravelMode.Ground && !surface && !Swimming && Natural == TravelMode.Ground &&
                trip is not { Crossing:true } && !flags[ConditionFlag.InCombat] && !flags[ConditionFlag.Mounted] &&
                !flags[ConditionFlag.Jumping] && !flags[ConditionFlag.Jumping61] && drive.Driving)
            {
                long until = route.GroundDeadline(position,Capture(),now,paused);
                if (until > now) { drive.LimitGround(until); return; }
            }
            switch (sceneStep)
            {
                case SceneStep.Brief:
                    if (!preview && !refresh && wasFlying && flying && route.CanCoast(position, Capture(), now))
                        drive.LimitFlight(wait.Deadline);
                    else drive.Pause();
                    return;
                case SceneStep.Pause:
                    drive.Pause();
                    if (paused == 0 || !waitingForScene)
                    {
                        waitingForScene = true;
                        message = Scene.PendingReason() + "，暂停移动并保留路线";
                        log.Information("[SPARROW] {Status}", message);
                    }
                    return;
                case SceneStep.TimedOut:
                    Finish(Phase.Failed, Scene.PendingReason() + "，场景持续或反复不可用，交还调用方重新选路");
                    return;
                case SceneStep.Resume:
                    // A short counter pulse does not invalidate every verified
                    // turn or a search in progress. Check the next leg first.
                    refresh |= wait.Lost || paused > 600 || route.Mode != TravelMode.Ground || surface;
                    if (waitingForScene) log.Information("[SPARROW] 场景恢复，等待 {Pause} 毫秒，复核前路", paused);
                    break;
            }
            waitingForScene = false;
            risk = boundGround ? ThreatMap.Empty : Capture();
            if (!landed) TrackMovingTarget(now);
            if (TickTransfer(now,flying,landed)) return;
            route.Airborne=flying;
            bool airborne=flags[ConditionFlag.Jumping] || flags[ConditionFlag.Jumping61];
            bool swimmingNow=!boundGround && route.Mode==TravelMode.Ground && Swimming;
            if(route.ShoreJump && !swimmingNow && !airborne && !terrain.DryFooting(position))
                airborne=true;
            bool changeSurface = !boundGround && route.Mode == TravelMode.Ground && swimmingNow != surface &&
                !(airborne && (route.ShoreJump || route.DropJump && !flags[ConditionFlag.Swimming]));
            bool revalidate = sceneStep is SceneStep.Revalidate or SceneStep.Resume || boundGround && refresh;
            if (changeSurface || !boundGround && refresh && !route.DropJump || route.Mode == TravelMode.Flight && !wasFlying && flying)
                route.Refresh(position, risk, now, changeSurface ? LegTerrain(route.Mode) : null);
            refresh = false;
            wasFlying = flying;
            bool canCross = !preview && !boundGround && !shortPvp && !flying &&
                route.Mode==TravelMode.Ground && trip?.Stage!=Segment.Enter &&
                !flags[ConditionFlag.Diving] && !flags[ConditionFlag.InCombat] &&
                !flags[ConditionFlag.CarryingItem] && !flags[ConditionFlag.CarryingObject];
            route.AllowWaterEntry=canCross && !surface;
            route.Mounted=flags[ConditionFlag.Mounted];
            route.AllowDrop=canCross && !surface && drive.CanJumpDown;
            bool canJump=canCross && (surface || !route.Mounted || route.AllowDrop || route.DropJump);
            bool wasJumping=route.JumpActive;
            if(!route.UpdateJump(canJump?scene:null,airborne,position,risk,now))
            {
                if(wasJumping) log.Information("[SPARROW] {Result}",route.Status);
                if(airborne && !surface && !boundGround && !preview && route.Mode==TravelMode.Ground)
                {
                    // Walking off a lip can raise Jumping too. Keep the checked
                    // direction, but don't consume a waypoint or arrive in air.
                    if(route.EnteringWater && route.Aim is {} inlet) drive.Aim(position,inlet,route.Mode,shortPvp);
                    else drive.Pause();
                    return;
                }
                PlanArea(now);
                route.Tick(position, risk, now, revalidate, paused);
            }
            message = route.Status;
            if (route.State != Phase.Active) { if (!ContinueTransfer(now,flying)) EndLeg(now); return; }
            if (landed) { Finish(Phase.Failed, "已着陆，停止飞行导航"); return; }
            if (trip is { Crossing:true } crossing)
                message = $"步行 {zone} → {crossing.Gate.To} · 目的地 {crossing.Destination} · {message}";
            if (preview || route.Aim is not { } next) { drive.Pause(); return; }
            if (!drive.Aim(position, next, route.Mode, shortPvp))
            {
                if(route.DropJump && airborne && !drive.Manual) { drive.Pause();return; }
                Finish(drive.Manual ? Phase.Cancelled : Phase.Failed, drive.Status);
            }
            else if(route.JumpRequested)
            {
                bool sent=drive.TryGroundJump(route.ShoreJump?terrain:null,route.DropJump);
                route.JumpDispatched(sent,position,risk,now);
                if(!sent) drive.Pause();
                message=route.Status;
                log.Information("[SPARROW] {Jump}",message);
            }
        }
        catch (Exception ex)
        {
            DropCalculation();
            if (ActiveLeg) Finish(Phase.Failed, "场景读取异常，已停止");
            else if (personal is { } goal) goal.Defer(Environment.TickCount64,"等待场景读取恢复",true);
            log.Warning("[SPARROW] {Error}", ex.GetType().Name);
        }
        finally
        {
            RecordRoute();
#if JOURNAL
            if(personal!=null && !ActiveLeg && settings.RecordRoutes && JourneyJournal.Enabled)
            {
                var source=drive.ConsumeSource(out var jump,true);
                if(jump) JourneyJournal.Note("玩家按下跳跃键","自主导航等待恢复期间",source:source);
            }
            JourneyJournal.Pulse();
#endif
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ReleaseAtlas();
        obstacles.Clear();
        personal = null;
        if (ActiveLeg) Finish(Phase.Cancelled,"导航已卸载");
        archive?.Dispose();
#if JOURNAL
        JourneyJournal.Close();
#endif
        DropCalculation();
        framework.Update -= Update;
        pi.UiBuilder.Draw -= Draw;
        pi.UiBuilder.OpenMainUi -= Open;
        pi.UiBuilder.OpenConfigUi -= OpenSettings;
        activity.Dispose();
        drive.Dispose();
        while (unregister.TryPop(out var release)) release();
        if (savedAt != 0) pi.SavePluginConfig(settings);
    }
}

