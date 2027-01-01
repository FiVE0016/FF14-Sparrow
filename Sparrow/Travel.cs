using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel.Sheets;

namespace Sparrow;

public sealed partial class Plugin
{
    private readonly IDataManager data;
    private readonly IPlayerState identity;
    private Queue<(uint Zone, string File)>? pendingMaps;
    private readonly Passages passages = new();
    private Journey? trip;
    private uint reportedZone;

    private void ReportZone()
    {
        uint current = !client.IsLoggedIn || flags[ConditionFlag.BetweenAreas] ||
            flags[ConditionFlag.BetweenAreas51] || flags[ConditionFlag.LoggingOut] ? 0u : client.TerritoryType;
        if (reportedZone == current || current != 0 && (!scene.Ready || objects.LocalPlayer == null)) return;
        reportedZone = current;
        log.Information("[SPARROW] 区域确认 {Zone}", current);
    }

    private enum Segment { Choose, Approach, Enter, Wait, Goal }
    private sealed record GateChoice(Vector3 Start, AtlasMesh Mesh, bool Safe, long At, Gate Fallback, Task<Gate> Work);

    private sealed class Journey(ulong owner, uint area, Vector3 at, float radius, bool flag, long now)
    {
        internal readonly ulong Owner = owner;
        internal readonly uint Destination = area;
        internal readonly Vector3 Point = at;
        internal readonly float Radius = radius;
        internal readonly bool Flag = flag;
        internal readonly long Deadline = now + 30 * 60_000;
        internal readonly HashSet<uint> Seen = [];
        internal Segment Stage;
        internal Gate Gate;
        internal long Waiting, Unready, Loading = -1;
        internal bool ChangingArea, LeftExit;
        internal Passages.Attempts Attempts = new();
        internal GateChoice? Selection;
        internal (ulong Actor, uint Instance, Vector3 Position)? Landing;
        internal int Failed;
        internal bool Crossing => Stage is Segment.Approach or Segment.Enter or Segment.Wait;
    }

    private void RegisterTravel()
    {
        // Normal journeys can switch between land and water. A fixed
        // GroundIpc path still requires continuous dry ground.
        var swim = pi.GetIpcProvider<bool>("Sparrow.SurfaceReady");
        swim.RegisterFunc(() => Ready && !Busy && Stable && Swimming && Natural == TravelMode.Ground &&
            identity.ContentId != 0 && scene.Ready && !drive.Manual &&
            objects.LocalPlayer is { IsDead:false } me && Valid(me.Position) && PathfinderHold() == null);
        unregister.Push(swim.UnregisterFunc);
        var fly = pi.GetIpcProvider<Vector2,ulong>("Sparrow.FlyFlag");
        fly.RegisterFunc(FlyFlag);
        unregister.Push(fly.UnregisterFunc);
        var travel = pi.GetIpcProvider<uint,Vector3,float,bool,ulong>("Sparrow.Travel");
        travel.RegisterFunc((area,at,radius,flag) => Ready ? Travel(area,at,radius,flag,true,false) : 0);
        unregister.Push(travel.UnregisterFunc);
        var exits = pi.GetIpcProvider<uint,(int,uint,uint,Vector3,Vector3)>("Sparrow.Exit");
        exits.RegisterFunc(NextExit);
        unregister.Push(exits.UnregisterFunc);
        var hops = pi.GetIpcProvider<uint,uint,int>("Sparrow.Hops");
        hops.RegisterFunc((from,to) => !Ready ? -1 : !MapsReady() ? -2 :
            passages.Hops(from,to,Environment.TickCount64));
        unregister.Push(hops.UnregisterFunc);
    }

    private ulong FlyFlag(Vector2 pin)
    {
        if (!Ready || Busy || !Stable || !scene.Ready || !flags[ConditionFlag.Mounted] ||
            flags[ConditionFlag.Diving] || drive.Manual || objects.LocalPlayer is not { IsDead:false } me)
            return 0;
        var near = new Vector3(pin.X,me.Position.Y,pin.Y);
        if (!Valid(near) || !FlightDestination(near,out var goal)) return 0;
        return Begin(goal,1.5f,TravelMode.Flight,true,false,0);
    }

    // Lazy and incremental even if several consumers ask for candidates in
    // the same frame. Only terrain identifiers and validated gate points persist.
    private bool MapsReady()
    {
        if (pendingMaps == null)
        {
            pendingMaps = new();
            foreach (var z in data.GetExcelSheet<TerritoryType>())
            {
                if (z.RowId is 0 or > ushort.MaxValue || !z.IsInUse || z.IsPvpZone || z.Map.RowId == 0 ||
                    z.TerritoryIntendedUse.RowId > 1 || z.ExclusiveType != 0 || z.ContentFinderCondition.RowId != 0) continue;
                var path = z.Bg.ToString();
                if (path.LastIndexOf('/') is var slash && slash > 0)
                    pendingMaps.Enqueue((z.RowId, "bg/" + path[..(slash+1)] + "planmap.lgb"));
            }
        }
        return pendingMaps.Count == 0;
    }

    private void ReadMaps()
    {
        if (pendingMaps is not { Count: > 0 }) return;
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        for (int n=0; n<5 && pendingMaps.TryDequeue(out var item); n++)
        {
            try
            {
                var file = data.GetFile<Lumina.Data.FileResource>(item.File);
                passages.Add(item.Zone,Passages.Decode(item.Zone,file?.Data,
                    (int)LayerEntryType.PopRange,(int)LayerEntryType.ExitRange));
            }
            catch (Exception) { passages.Add(item.Zone,[]); }
            if (System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 1.5) break;
        }
    }

    private (int,uint,uint,Vector3,Vector3) NextExit(uint target)
    {
        if (!Ready || !Stable || objects.LocalPlayer is not { } me) return (-1,0,0,default,default);
        if (!MapsReady()) return default;
        if (passages.Next(client.TerritoryType,me.Position,target,Environment.TickCount64,
            client.TerritoryType==atlasZone?atlas:null) is not { } gate)
            return (-1,0,0,default,default);
        return (1,gate.To,gate.Id,gate.Approach,gate.Point);
    }

    private ulong Travel(uint area,Vector3 point,float radius,bool flag,bool ipc,bool inspect)
    {
        if (ActiveLeg || personal != null && (ipc || inspect) || disposed || !framework.IsInFrameworkUpdateThread) return 0;
        if (ipc && PathfinderHold() != null) return 0;
        if (!Stable || identity.ContentId == 0 || client.TerritoryType == 0 || area is 0 or > ushort.MaxValue ||
            !Valid(point) || !(radius is >= .1f and <= 50) || objects.LocalPlayer is not { IsDead:false } me ||
            !Valid(me.Position) || !scene.Ready || Natural != TravelMode.Ground || (!inspect && (!drive.Available || drive.Manual)))
        { message = "请在地面及场景就绪后发起跨区行程"; return 0; }
        if (area != client.TerritoryType) MapsReady();
        DropCalculation();
        drive.Stop();
        route = null;
        zone = client.TerritoryType;
        instance = client.Instance;
        actor = me.GameObjectId;
        position = me.Position;
        risk = ThreatMap.Empty;
        external = ipc;
        preview = inspect;
        shortPvp = boundGround = directSlide = false;
        exclude = 0;
        trip = new(identity.ContentId,area,point,radius,flag,Environment.TickCount64);
        trip.Seen.Add(zone);
        activity.Set(!preview);
        ticket = ++counter;
#if JOURNAL
        if(!inspect && settings.RecordRoutes)
        {
            JourneyJournal.Navigation(ticket,flag?"旗标行程":"区域行程");
            RecordLocalRequest();
        }
#endif
        message = "正在核对地图出口";
        return ticket;
    }

    private bool TickTravel(Journey leg,long now)
    {
        if (now >= leg.Deadline || flags[ConditionFlag.LoggingOut] || !client.IsLoggedIn ||
            client.IsPvP || external && !settings.AllowIpc || (identity.ContentId != 0 && identity.ContentId != leg.Owner))
        { Finish(Phase.Cancelled,"跨区行程已失效"); return true; }
        bool loading = flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51] || client.TerritoryType == 0;
        bool missing = identity.ContentId == 0 || objects.LocalPlayer == null;
        if (loading || missing || leg.Loading >= 0 || client.TerritoryType != zone)
        {
            drive.Pause();
            if (!leg.Crossing || preview)
            { Finish(Phase.Cancelled,"行程外的区域切换"); return true; }
            // A transient missing actor is not proof of a zone change. Once
            // any transition signal is observed, never resume in the old zone.
            if (leg.Loading < 0) leg.Loading = now;
            if (!leg.ChangingArea && (loading || client.TerritoryType != zone))
            {
                leg.ChangingArea = true;
                leg.Loading = now;
            }
            if (now-leg.Loading >= (leg.ChangingArea ? 60000 : 4500))
            { Finish(Phase.Failed,leg.ChangingArea ? "等待换区超时" : "出口附近等待角色恢复超时"); return true; }
            if (!leg.ChangingArea)
            {
                if (missing || !scene.Ready) { message = "等待角色恢复，已暂停移动"; return true; }
                if (objects.LocalPlayer is not { IsDead:false } restored || restored.GameObjectId != actor ||
                    client.Instance != instance || !Stable || Natural != TravelMode.Ground ||
                    !(Vector3.DistanceSquared(position,restored.Position) <= 4))
                { Finish(Phase.Cancelled,"角色或位置已变化，停止前往出口"); return true; }
                leg.Loading = -1;
                if (leg.Stage == Segment.Wait) leg.Waiting = now;
                refresh = true;
                message = "角色已恢复，重新核对出口路线";
                return true;
            }
            if (loading || missing || !scene.Ready || client.TerritoryType == zone)
            {
                leg.Landing = null;
                message = $"等待进入区域 {leg.Gate.To}";
                return true;
            }
            if (objects.LocalPlayer is not { IsDead:false } landed || client.TerritoryType != leg.Gate.To ||
                leg.Seen.Count > 16 || leg.Seen.Contains(client.TerritoryType) || !Stable ||
                Natural != TravelMode.Ground || !Valid(landed.Position))
            { Finish(Phase.Cancelled,"实际落点与行程不符，已停止"); return true; }
            // Territory can update a frame before LocalPlayer and instance.
            // Confirm two consistent samples before planning the next leg.
            if (leg.Landing is not { } previous || landed.GameObjectId != previous.Actor ||
                client.Instance != previous.Instance || Vector3.DistanceSquared(previous.Position,landed.Position) > 4)
            {
                leg.Landing = (landed.GameObjectId,client.Instance,landed.Position);
                message = $"已进入区域 {leg.Gate.To}，等待角色落点稳定";
                return true;
            }
            if(route?.State==Phase.Active) RecordRoute(Phase.Arrived,"通过区域出口");
            zone = client.TerritoryType;
            actor = landed.GameObjectId;
            instance = client.Instance;
            leg.Seen.Add(zone);
            leg.Landing = null;
            route = null;
            leg.Stage = Segment.Choose;
            leg.Loading = -1;
            leg.ChangingArea = false;
            leg.Failed = 0;
            leg.Attempts = new();
            leg.Selection = null;
            leg.Unready = 0;
            message = $"已进入区域 {zone}，按实际落点继续";
            return true;
        }
        if (!Stable || client.Instance != instance || Natural != TravelMode.Ground ||
            objects.LocalPlayer is not { IsDead:false } me || actor != me.GameObjectId || !Valid(me.Position))
        { Finish(Phase.Cancelled,"角色接管或通行条件变化"); return true; }
        if (route?.State == Phase.Active) return false;
        if (!scene.Ready)
        {
            if (leg.Unready == 0) leg.Unready = now;
            if (now - leg.Unready > 15000) Finish(Phase.Failed,"等待出口地形加载超时");
            return true;
        }
        if (leg.Unready != 0 && leg.Stage == Segment.Wait) leg.Waiting = now;
        leg.Unready = 0;
        position = me.Position;
        if (leg.Stage == Segment.Wait)
        {
            if (!leg.Gate.Reached(position)) leg.LeftExit = true;
            if (now-leg.Waiting >= 4500) RetryGate(leg,now);
            return true;
        }
        leg.Waiting = 0;
        Vector3 goal;
        float radius;
        string projection="";
        if (zone == leg.Destination)
        {
            goal = leg.Point;
            if (leg.Flag && !PinFloor(goal with {Y = position.Y},out goal,out projection))
            { Finish(Phase.Failed,"无法核实旗标所在楼层"); return true; }
            radius = leg.Radius;
            leg.Stage = Segment.Goal;
        }
        else if (leg.Stage == Segment.Enter)
        {
            goal = leg.Gate.Point;
            radius = Gate.Radius;
        }
        else
        {
            if (!MapsReady()) return true;
            if (ChooseGate(leg,now) is not { } gate)
            {
                if (leg.Selection == null) Finish(Phase.Failed,"未找到已核实的免费步行通路，需要其他交通方式");
                return true;
            }
            leg.Gate = gate;
            leg.Stage = Segment.Approach;
            goal = gate.Approach;
            radius = leg.Attempts.Tried(gate) ? 1 : 3;
        }
        wait = new();
        waitingForScene = refresh = wasFlying = false;
        risk = Capture();
        var localTerrain = LegTerrain(TravelMode.Ground);
        route = new(localTerrain,position,goal,radius,TravelMode.Ground,risk,now,preview,
            obstacles:GroundObstacles(goal,now,leg.Flag && leg.Stage == Segment.Goal));
        if(projection.Length!=0) route.Observe(projection);
        return false;
    }

    private Gate? ChooseGate(Journey leg,long now)
    {
        var mesh = zone == atlasZone ? atlas : null;
        bool safe = settings.Avoid && settings.Preference == RoutePreference.Safest;
        if (leg.Selection is { } pending)
        {
            if (pending.Mesh == mesh && pending.Safe == safe && Vector3.DistanceSquared(position,pending.Start) <= 4)
            {
                if (!pending.Work.IsCompleted && now-pending.At < 120) return null;
                leg.Selection = null;
                if (pending.Work.IsFaulted) _ = pending.Work.Exception;
                return pending.Work.IsCompletedSuccessfully ? pending.Work.Result : pending.Fallback;
            }
            leg.Selection = null;
        }
        var start = position;
        var options = passages.Rank(zone,start,leg.Destination,leg.Point,leg.Flag,now,leg.Seen,leg.Attempts,mesh);
        if (options.Length == 0) return null;
        var first = options[0].Gate;
        if (mesh == null || options.Length < 2 || !options[1].Connected) return first;

        // Send only immutable snapshots to the worker. A stale result cannot
        // resume a cancelled journey or overwrite the next area's choice.
        var danger = Capture();
        var lifetime = atlasLifetime?.Token ?? default;
        var work = Task.Run(() =>
        {
            long left = 90 - (Environment.TickCount64 - now);
            if (left <= 0 || lifetime.IsCancellationRequested) return first;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            budget.CancelAfter((int)left);
            return Passages.Reprice(options,mesh,start,danger,safe,budget.Token);
        });
        leg.Selection = new(start,mesh,safe,now,first,work);
        message = "正在比较免费出口的实际路程";
        return null;
    }

    private void RetryGate(Journey leg,long now)
    {
        var recovery = passages.Recover(leg.Attempts,leg.Gate,position,leg.Stage == Segment.Wait && !leg.LeftExit,
            now,terrain,zone == atlasZone ? atlas : null);
        if (recovery != Passages.Recovery.Side && ++leg.Failed >= 4)
        { Finish(Phase.Failed,"该区域的出口多次受阻"); return; }
        leg.Stage = Segment.Choose;
        route = null;
        message = recovery switch
        {
            Passages.Recovery.Side => "接近出口受阻，改查侧方路线",
            Passages.Recovery.Skip => "无法接近该出口，本次改查其他出口",
            _ => "已到出口但未换区，暂时改查其他出口"
        };
    }

    private void EndLeg(long now)
    {
        if (route == null) return;
        if (trip is not { Crossing:true } leg || preview || route.State == Phase.Cancelled)
        {
            Finish(route.State,message);
            return;
        }
        RecordRoute(route.State,route.Status);
        drive.Stop();
        if (route.State != Phase.Arrived) { RetryGate(leg,now); return; }
        if (leg.Stage == Segment.Approach) leg.Stage = Segment.Enter;
        else
        {
            leg.Stage = Segment.Wait;
            leg.LeftExit = false;
            leg.Waiting = now;
            message = $"已到出口，等待游戏确认进入区域 {leg.Gate.To}";
        }
    }
}
