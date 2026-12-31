using System.Globalization;
using System.Numerics;
using Dalamud.Configuration;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;

namespace Sparrow;

[Serializable]
public sealed class Settings : IPluginConfiguration
{
    public int Version { get; set; } = 1;
    public bool Avoid = true, UseSites = true, AllowIpc = true;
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
    private readonly Drive drive;
    private readonly Scene scene = new();
    private readonly Terrain terrain;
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
    private string? pending;
    private Vector3 position;
    private long savedAt;
    private bool Busy => route?.State == Phase.Active;
    private bool Ready => !disposed && settings.AllowIpc && drive.Available && framework.IsInFrameworkUpdateThread &&
        client.IsLoggedIn && !client.IsPvP && client.TerritoryType != 0;
    private bool Stable => client.IsLoggedIn && !client.IsPvP && !client.IsGPosing &&
        !flags[ConditionFlag.BetweenAreas] && !flags[ConditionFlag.BetweenAreas51] &&
        !flags[ConditionFlag.LoggingOut] && !flags[ConditionFlag.Unconscious] &&
        !flags[ConditionFlag.OccupiedInQuestEvent] && !flags[ConditionFlag.OccupiedInCutSceneEvent] &&
        !flags[ConditionFlag.WatchingCutscene] && !flags[ConditionFlag.WatchingCutscene78];

    public Plugin(IDalamudPluginInterface pi, IFramework framework, IClientState client, IObjectTable objects,
        ICondition flags, IDataManager data, ICommandManager commands, ITargetManager targets,
        IGameInteropProvider interop, IPluginLog log, IGameConfig config)
    {
        this.pi = pi;
        this.framework = framework;
        this.client = client;
        this.objects = objects;
        this.flags = flags;
        this.targets = targets;
        this.commands = commands;
        this.log = log;
        settings = pi.GetPluginConfig() as Settings ?? new();
        terrain = new(scene);
        sensor = new(objects, data, client, flags);
        drive = new(framework, client, objects, flags, interop, log, config);
        try
        {
            var ready = pi.GetIpcProvider<bool>("Sparrow.Ready");
            ready.RegisterFunc(() => Ready);
            unregister.Push(ready.UnregisterFunc);
            var busy = pi.GetIpcProvider<bool>("Sparrow.Busy");
            busy.RegisterFunc(() => Busy);
            unregister.Push(busy.UnregisterFunc);
            var start = pi.GetIpcProvider<Vector3, float, int, ulong>("Sparrow.Start");
            start.RegisterFunc((target, tolerance, mode) => Ready && mode is >= 0 and <= 2
                ? Begin(target, tolerance, (TravelMode)mode, true, false, 0) : 0);
            unregister.Push(start.UnregisterFunc);
            var state = pi.GetIpcProvider<ulong, int>("Sparrow.State");
            state.RegisterFunc(id => !framework.IsInFrameworkUpdateThread || id == 0 ? 0 :
                id == ticket && route != null ? (int)route.State : history.GetValueOrDefault(id));
            unregister.Push(state.UnregisterFunc);
            var driving = pi.GetIpcProvider<ulong, bool>("Sparrow.Driving");
            driving.RegisterFunc(id => framework.IsInFrameworkUpdateThread &&
                route?.Driving(id, ticket, external, drive.Driving) == true);
            unregister.Push(driving.UnregisterFunc);
            var stop = pi.GetIpcProvider<ulong, bool>("Sparrow.Stop");
            stop.RegisterFunc(id =>
            {
                if (!framework.IsInFrameworkUpdateThread || !Busy || !external || id == 0 || id != ticket) return false;
                Finish(Phase.Cancelled, "调用方已停止导航");
                return true;
            });
            unregister.Push(stop.UnregisterFunc);
            if (!commands.AddHandler("/sparrow", new CommandInfo(Command) {
                HelpMessage = "打开导航。flag 旗标 · target 目标 · go X Y Z 坐标 · stop 停止" }))
                throw new InvalidOperationException("命令 /sparrow 已被占用。");
            unregister.Push(() => commands.RemoveHandler("/sparrow"));
            framework.Update += Update;
            pi.UiBuilder.Draw += Draw;
            pi.UiBuilder.OpenMainUi += Open;
            pi.UiBuilder.OpenConfigUi += Open;
            log.Information("[SPARROW] 导航已就绪，移动接口 {Available}，自动避怪 {Avoid}", drive.Available, settings.Avoid);
        }
        catch { Dispose(); throw; }
    }

    private void Open() => open = true;
    private void Command(string cmd, string args)
    {
        args = args.Trim().ToLowerInvariant();
        if (args != "stop") open = true;
        if (args != "") pending = args;
    }

    private TravelMode Natural => flags[ConditionFlag.Diving] ? TravelMode.Dive :
        flags[ConditionFlag.InFlight] ? TravelMode.Flight : TravelMode.Ground;

    private unsafe void Request(string command)
    {
        if (command == "stop") { if (Busy) Finish(Phase.Cancelled, "已停止导航"); return; }
        if (Busy) { message = "已有路线正在执行，请先停止"; return; }
        if (!Stable || objects.LocalPlayer is not { } me) { message = "请在非 PvP 区域且角色可移动时使用"; return; }
        Vector3 goal;
        ulong ignore = 0;
        float radius = 1.5f;
        var mode = Natural;
        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return;
        bool inspect = parts[0] == "preview";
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
                if (flag.TerritoryId != client.TerritoryType) { message = "首版只支持同区域旗标"; return; }
                var near = new Vector3(flag.XFloat, me.Position.Y, flag.YFloat);
                if (!Valid(near) || !terrain.ProjectFlag(near, out goal))
                { message = "无法确认旗标所在地面，请接近后重试或输入三维坐标"; return; }
                if (mode == TravelMode.Flight) goal.Y += 1.8f;
                break;
            case "go" when parts.Length == (parts[0] == "go" ? 4 : 5):
                if (!Number(parts[^3], out goal.X) || !Number(parts[^2], out goal.Y) || !Number(parts[^1], out goal.Z))
                { message = "请输入有效的三维世界坐标"; return; }
                break;
            default:
                message = "/sparrow flag、target、go X Y Z 或 stop";
                return;
        }
        Begin(goal, radius, mode, false, inspect, ignore);
        static bool Number(string s, out float number) =>
            float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out number);
    }

    private static bool Valid(Vector3 p) => float.IsFinite(p.LengthSquared()) && p.LengthSquared() < 10000 * 10000;
    private ThreatMap Capture() => sensor.Capture(settings.Avoid, settings.Radius, settings.Margin, exclude, settings.UseSites);

    private ulong Begin(Vector3 target, float tolerance, TravelMode mode, bool ipc, bool inspect, ulong excluded)
    {
        if (Busy || disposed || !framework.IsInFrameworkUpdateThread) return 0;
        if (!Stable || !scene.Ready || objects.LocalPlayer is not { IsDead: false } me ||
            !Valid(target) || !Valid(me.Position) || !float.IsFinite(tolerance) || tolerance is < .1f or > 50f)
        { message = "场景或坐标不可用"; return 0; }
        if (!inspect && (!drive.Available || mode == TravelMode.Ground && Natural != mode ||
            mode == TravelMode.Dive && !flags[ConditionFlag.Diving] ||
            mode == TravelMode.Flight && (!flags[ConditionFlag.Mounted] || flags[ConditionFlag.Diving])))
        { message = !drive.Available ? drive.Status : "飞行需先骑乘，水下导航需先潜水"; return 0; }
        exclude = excluded;
        risk = Capture();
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
        route = new(terrain, position, target, tolerance, mode, risk, Environment.TickCount64, inspect);
        activity.Set(!inspect);
        ticket = ++counter;
        message = route.Status;
        return ticket;
    }

    private void Finish(Phase state, string reason)
    {
        drive.Stop();
        activity.Dispose();
        message = reason;
        if (route == null) return;
        route.End(state, reason);
        history[ticket] = (int)state;
        recent.Enqueue(ticket);
        if (recent.Count > 16) history.Remove(recent.Dequeue());
        log.Information("[SPARROW] {Mode} {Status}，重选 {Replans} 次，{Risk}", route.Mode, reason, route.Replans, risk.Summary);
    }

    private void Update(IFramework _)
    {
        try
        {
            long now = Environment.TickCount64;
            if (savedAt != 0 && now >= savedAt) { savedAt = 0; pi.SavePluginConfig(settings); }
            if (Interlocked.Exchange(ref pending, null) is { } request) Request(request);
            if (!Busy || route == null) return;
            var me = objects.LocalPlayer;
            if (zone != client.TerritoryType || instance != client.Instance)
            { Finish(Phase.Cancelled, "区域或副本实例已切换"); return; }
            if (me == null || me.IsDead || me.GameObjectId != actor)
            { Finish(Phase.Cancelled, me == null ? "角色暂不可用" : me.IsDead ? "角色已倒下" : "角色已更换"); return; }
            if (!Stable)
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
            if (!preview && drive.Manual) { Finish(Phase.Cancelled, "玩家已接管移动"); return; }
            position = me.Position;
            bool flying = flags[ConditionFlag.InFlight];
            bool landed = wasFlying && !flying && route.Mode == TravelMode.Flight;
            long paused = wait.Duration(now);
            var sceneStep = wait.Tick(scene.State, now);
            if (landed && sceneStep is SceneStep.Pause or SceneStep.Brief or SceneStep.TimedOut)
            { Finish(Phase.Cancelled, "已着陆，停止飞行导航"); return; }
            switch (sceneStep)
            {
                case SceneStep.Brief:
                    if (!preview && !refresh && wasFlying && flying && route.CanCoast(position, Capture(), now))
                        drive.LimitFlight(wait.Deadline);
                    else drive.Stop();
                    return;
                case SceneStep.Pause:
                    drive.Stop();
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
                    refresh = true;
                    log.Information("[SPARROW] 场景恢复，等待 {Pause} 毫秒，从当前位置重算", paused);
                    break;
            }
            waitingForScene = false;
            risk = Capture();
            if (refresh || route.Mode == TravelMode.Flight && !wasFlying && flying)
            {
                route.Refresh(position, risk, now);
                refresh = false;
            }
            wasFlying = flying;
            route.Tick(position, risk, now, sceneStep == SceneStep.Revalidate);
            message = route.Status;
            if (!Busy) { Finish(route.State, message); return; }
            if (landed) { Finish(Phase.Cancelled, "已着陆，停止飞行导航"); return; }
            if (preview || route.Aim is not { } next) { drive.Stop(); return; }
            if (!drive.Aim(position, next, route.Mode))
                Finish(drive.Manual ? Phase.Cancelled : Phase.Failed, drive.Status);
        }
        catch (Exception ex)
        {
            Finish(Phase.Failed, "场景读取异常，已停止");
            log.Warning("[SPARROW] {Error}", ex.GetType().Name);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        framework.Update -= Update;
        pi.UiBuilder.Draw -= Draw;
        pi.UiBuilder.OpenMainUi -= Open;
        pi.UiBuilder.OpenConfigUi -= Open;
        activity.Dispose();
        drive.Dispose();
        while (unregister.TryPop(out var release)) release();
        if (savedAt != 0) pi.SavePluginConfig(settings);
    }
}

