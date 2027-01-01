using System.Numerics;
using Dalamud.Game.ClientState.Conditions;

namespace Sparrow;

public sealed partial class Plugin
{
    // An accepted local command owns its destination, not a particular route
    // or IPC ticket. Never retain native pointers, persist character details
    // or reread a changed target/flag. Preview and IPC never enter this path.
    private sealed class PersonalRoute(ulong owner, uint world, uint destination, uint instance, Vector3 point,
        float radius, TravelMode mode, bool travel, bool flag, ulong ignore)
    {
        internal readonly ulong Owner = owner;
        internal readonly uint World = world, Destination = destination, Instance = instance;
        internal Vector3 Point = point;
        internal readonly float Radius = radius;
        internal readonly TravelMode Mode = mode;
        internal readonly bool Travel = travel;
        // Flag becomes false after height projection. The button still
        // represents this flag until the whole trip has ended.
        internal readonly bool FromFlag = flag;
        internal bool Panel,Requested;
        internal string Projection="";
        internal bool Flag = flag;
        internal readonly ulong Ignore = ignore;
        internal bool RequireAirborne, Waiting;
        internal int Failures;
        internal long RetryAt, StableAt = -1;
        internal string Reason = "";

        internal void Defer(long now, string reason, bool failed)
        {
            Waiting = true;
            StableAt = -1;
            int suffix = reason.IndexOf("，停止",StringComparison.Ordinal);
            Reason = (suffix < 0 ? reason : reason[..suffix]).Replace("，已停止","").TrimEnd('。');
            RetryAt = now + (failed ? Math.Min(30000, 1500 << Math.Min(Failures++, 5)) : 0);
        }

        internal string Status(long now)
        {
            string why = Reason.Length == 0 ? "等待角色站稳" : Reason;
            return now < RetryAt
                ? $"{why}。目的地已保留，约 {(RetryAt-now+999)/1000} 秒后重试"
                : $"{why}。目的地已保留，条件恢复后继续";
        }
    }

    private PersonalRoute? personal;
    private int stopRequested;

    private void RecordLocalRequest()
    {
#if JOURNAL
        if (external)
        {
            // JourneyHistory resolves the plugin from its matching ticket.
            // Neither the current zone nor the request kind identifies a caller.
            JourneyJournal.Motion("接受导航", shortPvp ? "外部请求 · 战场短程" :
                boundGround ? "外部请求 · 指定路段" : trip != null ? "外部请求 · 跨区行程" : "外部请求 · 同区导航");
            return;
        }
        if(personal is not {} goal) return;
        JourneyJournal.Motion("接受导航", (goal.FromFlag ? "自主旗标" : "自主导航") +
            (goal.Requested ? " · 自动续行" : goal.Panel ? " · 面板请求" : " · 命令请求，输入来源未明"));
        if(goal.Requested) JourneyJournal.Note("自动续行");
        else JourneyJournal.Note(goal.Panel?"面板请求导航":"指令请求导航",source:goal.Panel?"玩家输入":"来源未明");
        goal.Requested=true;
#endif
    }

    private void RequestStop(bool panel=false)
    {
#if JOURNAL
        if(settings.RecordRoutes && !preview && (personal!=null || ActiveLeg))
            JourneyJournal.Note(panel?"面板停止导航":"收到停止指令",source:panel?"玩家输入":"来源未明");
#endif
        Interlocked.Exchange(ref pending,null);
        Interlocked.Exchange(ref stopRequested,1);
    }

    private void StopRequested()
    {
        obstacles.Clear();
        Interlocked.Exchange(ref pending,null);
        personal = null;
        DropCalculation();
        if (ActiveLeg) Finish(Phase.Cancelled,"已停止导航");
        else
        {
            drive.Stop();
            activity.Dispose();
            message = "已停止导航";
        }
    }

    private void Remember(uint destination, Vector3 point, float radius, TravelMode mode,
        bool travel = false, bool flag = false, ulong ignore = 0)
    {
        if (identity.ContentId == 0 || identity.CurrentWorld.RowId == 0 || destination is 0 or > ushort.MaxValue ||
            !Valid(point) || !(radius is >= .1f and <= 50))
        { message = "未能核实角色、服务器或目的地"; return; }
        DropCalculation();
        external = preview = false;
        route = null;
        personal = new(identity.ContentId,identity.CurrentWorld.RowId,destination,client.Instance,
            point,radius,mode,travel,flag,ignore);
        message = "已保留目的地，正在核对出发条件";
    }

    private bool TickPersonal(long now)
    {
        if (personal is not { } goal) return false;
        var same = identity.ContentId == goal.Owner && identity.CurrentWorld.RowId == goal.World;
        if (ActiveLeg)
        {
            if (goal.Mode == TravelMode.Flight && wasFlying) goal.RequireAirborne = true;
            // Travel handles the temporary zero identity while crossing.
            if (same || trip != null && (identity.ContentId == 0 || objects.LocalPlayer == null ||
                client.TerritoryType == 0 || flags[ConditionFlag.BetweenAreas] || flags[ConditionFlag.BetweenAreas51]) &&
                (identity.ContentId == 0 || identity.ContentId == goal.Owner) &&
                (identity.CurrentWorld.RowId == 0 || identity.CurrentWorld.RowId == goal.World)) return false;
            Finish(Phase.Cancelled,"等待原角色和服务器恢复");
            return true;
        }

        bool Wait(string reason)
        {
            goal.Waiting = true;
            goal.StableAt = -1;
            message = reason + "，已保留目的地";
            return true;
        }
        if (!same || !client.IsLoggedIn) return Wait("等待原角色和服务器");
        if (!Stable || !scene.Ready || client.TerritoryType == 0 ||
            objects.LocalPlayer is not { IsDead:false } me || me.GameObjectId is 0 or 0xE0000000 or ulong.MaxValue ||
            !Valid(me.Position)) return Wait("等待角色和场景就绪");
        if (!goal.Travel && (client.TerritoryType != goal.Destination || client.Instance != goal.Instance))
            return Wait("等待返回原区域和实例");
        bool Arrived() => client.TerritoryType == goal.Destination && !goal.Flag &&
            Vector3.DistanceSquared(me.Position,goal.Point) <= goal.Radius*goal.Radius &&
            (goal.Mode!=TravelMode.Ground || !Swimming || !new WaterSurface(terrain,me.Position.Y).NeedsBank(goal.Point));
        bool ArriveIfClose()
        {
            if (!Arrived()) return false;
            obstacles.Clear();
            personal = null;
            message = "已到达目标范围";
#if JOURNAL
            if (settings.RecordRoutes)
                JourneyJournal.Motion("到达", "自主目标已在范围内，无需启动轴引导");
#endif
            return true;
        }
        if (ArriveIfClose()) return true;
        if (drive.Manual) return Wait(drive.InterruptReason);
        if (!drive.Available || flags[ConditionFlag.Casting] || flags[ConditionFlag.Casting87] ||
            flags[ConditionFlag.Occupied] || flags[ConditionFlag.OccupiedInEvent] ||
            flags[ConditionFlag.Jumping] || flags[ConditionFlag.Jumping61] ||
            flags[ConditionFlag.Mounting] || flags[ConditionFlag.Mounting71] || flags[ConditionFlag.MountOrOrnamentTransition])
            return Wait("等待角色可移动");
        if (goal.Waiting)
        {
            if (goal.StableAt < 0) goal.StableAt = now;
            if (now-goal.StableAt < 650 || now < goal.RetryAt)
            {
                message = goal.Status(now);
                return true;
            }
        }

        if (goal.Flag && client.TerritoryType == goal.Destination)
        {
            var near = goal.Point with { Y = me.Position.Y };
            if (!(goal.Mode == TravelMode.Flight ? terrain.FlightGoal(near,out var projected) :
                PinFloor(near,out projected,out goal.Projection)))
            {
                goal.Defer(now,"等待核实旗标高度",true);
                message = goal.Status(now);
                return true;
            }
            goal.Point = projected;
            goal.Flag = false;
            if (ArriveIfClose()) return true;
        }
        if (goal.Mode == TravelMode.Ground && Natural != TravelMode.Ground) return Wait("等待返回地面");
        if (goal.Mode == TravelMode.Dive && Natural != TravelMode.Dive) return Wait("等待进入潜水状态");
        if (goal.Mode == TravelMode.Flight && (!flags[ConditionFlag.Mounted] || flags[ConditionFlag.Diving] ||
            goal.RequireAirborne && Natural != TravelMode.Flight))
            return Wait(goal.RequireAirborne ? "等待重新飞起，未重复请求起飞" : "等待可飞行骑乘状态");

        ulong id = goal.Travel
            ? Travel(goal.Destination,goal.Point,goal.Radius,goal.Flag,false,false)
            : Begin(goal.Point,goal.Radius,goal.Mode,false,false,goal.Waiting ? 0 : goal.Ignore);
        if (id == 0)
        {
            goal.Defer(now,"等待出发条件恢复",true);
            message = goal.Status(now);
            return true;
        }
        if(goal.Projection.Length!=0) route?.Observe(goal.Projection);
        return false;
    }
}
