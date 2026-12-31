using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Input = Sparrow.DrivePolicy.Input;

namespace Sparrow;

internal sealed unsafe class Drive : IDisposable
{
    // CN API 15 movement readers. These buffers belong to the current input
    // sample. Do not retain native pointers, change the camera or start autorun.
    private const string WalkCall = "E8 ?? ?? ?? ?? 80 7B 3E 00 48 8D 3D";
    private const string AirCall = "E8 ?? ?? ?? ?? 0F B6 0D ?? ?? ?? ?? B8";
    private delegate void ReadWalk(void* controller, float* left, float* forward, float* turn,
        byte* strafe, byte* extra, byte additive);
    private delegate void ReadAir(void* controller, AirAxes* axes);

    [StructLayout(LayoutKind.Explicit)]
    private struct AirAxes
    {
        [FieldOffset(0)] internal float Forward;
        [FieldOffset(4)] internal float Left;
        [FieldOffset(8)] internal float Pitch;
        [FieldOffset(12)] internal float Turn;
    }

    private static readonly InputId[] Interrupts =
    [
        InputId.MOVE_FORE, InputId.MOVE_BACK, InputId.MOVE_LEFT, InputId.MOVE_RIGHT,
        InputId.MOVE_STRIFE_L, InputId.MOVE_STRIFE_R, InputId.MOVE_AND_STEER,
        InputId.AUTORUN_KEY, InputId.AUTORUN_PAD, InputId.JUMP, InputId.MOVE_DESCENT,
        InputId.MOVE_ANGLE_RISING, InputId.MOVE_ANGLE_DESCENT, InputId.MOVE_RETENTION,
        InputId.ESC, InputId.PAD_CANCEL,
    ];

    private readonly IFramework framework;
    private readonly IClientState client;
    private readonly IObjectTable objects;
    private readonly ICondition flags;
    private readonly IGameConfig config;
    private readonly IPluginLog log;
    private readonly Hook<ReadWalk>? walk;
    private readonly Hook<ReadAir>? air;
    private volatile bool disposed, armed;
    private long expires, manualUntil, jumpedAt, typingThrough;
    private int jumps;
    private bool legacy;
    private uint territory, instance;
    private ulong actor;
    private TravelMode mode;
    private Vector3 goal;

    internal string Status { get; private set; } = "待命";
    internal bool Available => !disposed && walk != null;
    internal bool Driving => !disposed && armed && Environment.TickCount64 < expires;
    internal bool Manual
    {
        get
        {
            if (disposed) return false;
            if (Environment.TickCount64 < manualUntil) return true;
            if (!framework.IsInFrameworkUpdateThread || framework.IsFrameworkUnloading || !client.IsLoggedIn)
                return false;
            try { return SampleInput(false) == Input.Manual; }
            catch { return false; } // Aim independently requires a successful input sample.
        }
    }

    internal Drive(IFramework framework, IClientState client, IObjectTable objects, ICondition flags,
        IGameInteropProvider interop, IPluginLog log, IGameConfig config)
    {
        this.framework = framework;
        this.client = client;
        this.objects = objects;
        this.flags = flags;
        this.config = config;
        this.log = log;
        try { walk = interop.HookFromSignature<ReadWalk>(WalkCall, OnWalk); }
        catch (Exception e)
        {
            Status = "地面移动接口不可用";
            log.Warning(e, "[SPARROW] 地面移动接口不可用，已停用引导。");
            return;
        }
        try { air = interop.HookFromSignature<ReadAir>(AirCall, OnAir); }
        catch (Exception e)
        {
            Status = "仅地面移动可用";
            log.Warning(e, "[SPARROW] 飞行及潜水接口不可用，保留地面引导。");
        }
        client.TerritoryChanged += OnZone;
        client.InstanceChanged += OnZone;
        client.Logout += OnLogout;
        flags.ConditionChange += OnCondition;
    }

    private void OnZone(uint _) => Stop();
    private void OnLogout(int type, int code) => Stop();
    private void OnCondition(ConditionFlag flag, bool set)
    {
        if (set && flag is ConditionFlag.BetweenAreas or ConditionFlag.BetweenAreas51 or ConditionFlag.LoggingOut)
            Stop();
    }

    private bool CanMove() => !disposed && framework.IsInFrameworkUpdateThread && !framework.IsFrameworkUnloading &&
        client.IsLoggedIn && client.TerritoryType != 0 && !client.IsPvP && !client.IsGPosing &&
        !flags[ConditionFlag.BetweenAreas] && !flags[ConditionFlag.BetweenAreas51] && !flags[ConditionFlag.LoggingOut] &&
        !flags[ConditionFlag.Unconscious] && !flags[ConditionFlag.Occupied] && !flags[ConditionFlag.OccupiedInEvent] &&
        !flags[ConditionFlag.OccupiedInQuestEvent] && !flags[ConditionFlag.OccupiedInCutSceneEvent] &&
        !flags[ConditionFlag.WatchingCutscene] && !flags[ConditionFlag.WatchingCutscene78] &&
        !flags[ConditionFlag.Casting] && !flags[ConditionFlag.Casting87] &&
        !flags[ConditionFlag.Mounting] && !flags[ConditionFlag.Mounting71] &&
        !flags[ConditionFlag.MountOrOrnamentTransition] && !flags[ConditionFlag.MountImmobile] &&
        !flags[ConditionFlag.RidingPillion] && !flags[ConditionFlag.UsingChocoboTaxi] &&
        !flags[ConditionFlag.BeingMoved] && !flags[ConditionFlag.OperatingSiegeMachine] &&
        !flags[ConditionFlag.PilotingMech] && !flags[ConditionFlag.Crafting] && !flags[ConditionFlag.Gathering] &&
        !flags[ConditionFlag.Fishing] && !flags[ConditionFlag.TradeOpen] && !flags[ConditionFlag.OccupiedSummoningBell];

    // ImGui state must only be sampled while drawing. Expire it if drawing stops.
    internal void CaptureTyping(bool active) => typingThrough = active ? Environment.TickCount64 + 200 : 0;

    private Input SampleInput(bool axes)
    {
        if (InputData.MemberFunctionPointers.IsInputIdDownIgnoreGamepadModifier == null ||
            InputManager.MemberFunctionPointers.IsAutoRunning == null ||
            AtkModule.MemberFunctionPointers.IsTextInputActive == null) return Input.Unavailable;
        var input = UIInputData.Instance();
        var ui = RaptureAtkModule.Instance();
        if (input == null || input->Keybinds == null || ui == null) return Input.Unavailable;
        bool typing = Environment.TickCount64 < typingThrough || ui->IsTextInputActive();
        const MouseButtonFlags both = MouseButtonFlags.LBUTTON | MouseButtonFlags.RBUTTON;
        ref var pad = ref input->GamepadInputs;
        bool direct = InputManager.IsAutoRunning() || (input->CursorInputs.MouseButtonHeldFlags & both) == both ||
            pad.LeftStickLeft > .15f || pad.LeftStickRight > .15f || pad.LeftStickDown > .15f || pad.LeftStickUp > .15f;
        bool key = false;
        if (!typing && !direct)
            foreach (var id in Interrupts)
                if (input->IsInputIdDownIgnoreGamepadModifier(id)) { key = true; break; }
        return DrivePolicy.SelectInput(typing, direct, key, axes);
    }

    private bool MaySteer(bool axes)
    {
        return SampleInput(axes) switch
        {
            Input.Manual => Yield(),
            Input.Preserve => false,
            Input.Free => true,
            _ => Reject("无法确认玩家输入"),
        };
    }

    private bool Yield()
    {
        manualUntil = Environment.TickCount64 + 450;
        return Reject("玩家已接管移动");
    }

    private bool TryHeading(float actorRotation, out float heading)
    {
        heading = actorRotation;
        if (legacy)
        {
            if (CameraManager.MemberFunctionPointers.GetActiveCamera == null) return false;
            var cameras = CameraManager.Instance();
            var camera = cameras == null ? null : cameras->GetActiveCamera();
            if (camera == null) return false;
            heading = camera->DirH + MathF.PI;
        }
        return float.IsFinite(heading);
    }

    internal bool Aim(Vector3 from, Vector3 target, TravelMode travel)
    {
        armed = false;
        try
        {
            if (!Available || walk == null) return Reject("地面移动接口不可用");
            if (travel is not (TravelMode.Ground or TravelMode.Flight or TravelMode.Dive))
                return Reject("未知的移动模式");
            if (!CanMove() || objects.LocalPlayer is not { IsDead: false, IsCasting: false, Address: not 0 } player)
                return Reject("当前无法移动");
            if (!float.IsFinite((target - from).LengthSquared()) || !(Vector3.DistanceSquared(player.Position, from) <= 4))
                return Reject("移动坐标无效或起点已变化");
            if (!MaySteer(false)) return false;
            if (Environment.TickCount64 < manualUntil) return Reject("玩家已接管移动");
            if (!config.UiControl.TryGetUInt("MoveMode", out var style) || style > 1)
                return Reject("无法确认移动模式");
            legacy = style == 1;
            if (!TryHeading(player.Rotation, out _)) return Reject("无法确认移动方向");

            bool diving = flags[ConditionFlag.Diving];
            bool flying = flags[ConditionFlag.InFlight] && !diving;
            if (travel == TravelMode.Ground)
            {
                if (flying || diving) return Reject("请先着陆或离开潜水层");
                if (!walk.IsEnabled) walk.Enable();
            }
            else
            {
                if (air == null) return Reject("飞行及潜水接口不可用");
                if (travel == TravelMode.Dive && !diving) return Reject("请先潜入水下");
                if (travel == TravelMode.Flight && (diving || !flags[ConditionFlag.Mounted]))
                    return Reject("请先在陆地骑乘可飞行坐骑");
                if (!air.IsEnabled) air.Enable();
                if (travel == TravelMode.Flight && !flying) return TakeOff();
            }

            jumps = 0;
            territory = client.TerritoryType;
            instance = client.Instance;
            actor = player.GameObjectId;
            goal = target;
            mode = travel;
            expires = Environment.TickCount64 + 250;
            Status = mode switch { TravelMode.Ground => "地面引导", TravelMode.Flight => "飞行引导", _ => "水下引导" };
            armed = true;
            return true;
        }
        catch (Exception ex)
        {
            log.Warning(ex, "[SPARROW] 无法确认移动条件，已停止引导。");
            return Reject("移动接口异常");
        }
    }

    private bool TakeOff()
    {
        long now = Environment.TickCount64;
        bool jumping = flags[ConditionFlag.Jumping] || flags[ConditionFlag.Jumping61];
        var step = DrivePolicy.NextJump(jumps, now - jumpedAt, jumping);
        if (step == DrivePolicy.Launch.Abort) return Reject("无法确认起飞，请先手动飞起");
        Status = "等待起飞";
        if (step == DrivePolicy.Launch.Wait) return true;
        if (Control.MemberFunctionPointers.GetFlightAllowedStatus == null ||
            Control.GetFlightAllowedStatus() != Control.FlightAllowedStatus.CanFly ||
            ActionManager.Addresses.Instance.Value == 0 || ActionManager.MemberFunctionPointers.UseAction == null)
            return Reject("未确认当前坐骑和区域允许飞行");
        var actions = ActionManager.Instance();
        if (actions == null || actions->ActionQueued || actions->AreaTargetingActionId != 0 || actions->AnimationLock > 0)
            return Reject("当前动作尚未结束，取消起飞");
        if (!actions->UseAction(ActionType.GeneralAction, 2, 0xE0000000))
            return Reject("游戏未接受起飞请求");
        if (++jumps == 1) jumpedAt = now;
        return true;
    }

    private void OnWalk(void* controller, float* left, float* forward, float* turn, byte* strafe, byte* extra, byte additive)
    {
        walk!.Original(controller, left, forward, turn, strafe, extra, additive);
        if (!armed || mode != TravelMode.Ground || additive != 0 || controller == null ||
            left == null || forward == null || turn == null) return;
        var input = *left != 0 || *forward != 0 || *turn != 0;
        if (!ReadAxes(input, out var x, out var z, out _)) return;
        *left = x;
        *forward = z;
    }

    private void OnAir(void* controller, AirAxes* axes)
    {
        air!.Original(controller, axes);
        if (!armed || mode == TravelMode.Ground || controller == null || axes == null) return;
        var input = axes->Forward != 0 || axes->Left != 0 || axes->Pitch != 0 || axes->Turn != 0;
        if (!ReadAxes(input, out var x, out var z, out var pitch)) return;
        axes->Left = x;
        axes->Forward = z;
        axes->Pitch = pitch;
    }

    private bool ReadAxes(bool input, out float left, out float forward, out float pitch)
    {
        left = forward = pitch = 0;
        try
        {
            if (Environment.TickCount64 >= expires || !CanMove() || client.TerritoryType != territory ||
                client.Instance != instance || objects.LocalPlayer is not { IsDead: false, IsCasting: false, Address: not 0 } p ||
                p.GameObjectId != actor) return Reject("引导已失效");
            if (!MaySteer(input)) return false;
            var live = flags[ConditionFlag.Diving] ? TravelMode.Dive :
                flags[ConditionFlag.InFlight] ? TravelMode.Flight : TravelMode.Ground;
            if (live != mode) return Reject("移动状态已变化");
            if (!TryHeading(p.Rotation, out float heading)) return Reject("无法确认移动方向");
            return DrivePolicy.TryAxes(goal - p.Position, heading, mode != TravelMode.Ground, out left, out forward, out pitch) && armed;
        }
        catch (Exception) { return Reject("读取移动状态失败"); }
    }

    private bool Reject(string reason)
    {
        Stop();
        Status = reason;
        return false;
    }

    // Never renew a steering command while the scene is streaming.
    internal void LimitFlight(long deadline)
    {
        if (mode != TravelMode.Flight || !armed) Stop();
        else expires = Math.Min(expires, deadline);
    }

    internal void Stop()
    {
        armed = false;
        jumps = 0;
        Status = walk == null ? "地面移动接口不可用" : "已停止";
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Stop();
        if (walk == null) return;
        client.TerritoryChanged -= OnZone;
        client.InstanceChanged -= OnZone;
        client.Logout -= OnLogout;
        flags.ConditionChange -= OnCondition;
        try { air?.Dispose(); }
        finally { walk.Dispose(); }
    }
}
