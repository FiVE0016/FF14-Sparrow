using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Bindings.ImGui;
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
    private readonly DrivePolicy.Takeover takeover = new();
    private long expires, jumpedAt, typingThrough;
    private int jumps;
    private bool legacy, groundJumpReady;
    private uint territory, instance;
    private ulong actor;
    private TravelMode mode;
    private Vector3 goal;

    internal string Status { get; private set; } = "待命";
    internal bool Available => !disposed && walk != null;
    internal bool JumpSent => jumps > 0;
    internal bool Driving => !disposed && armed && Environment.TickCount64 < expires;
    internal bool Manual
    {
        get
        {
            if (disposed) return false;
            if (takeover.Held(Environment.TickCount64)) return true;
            if (!framework.IsInFrameworkUpdateThread || framework.IsFrameworkUnloading || !client.IsLoggedIn)
                return false;
            try
            {
                if (SampleInput(false) != Input.Manual) return false;
                takeover.Observe(Environment.TickCount64, false);
                return true;
            }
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

    private void OnZone(uint _) => Pause();
    private void OnLogout(int type, int code) => Pause();
    private void OnCondition(ConditionFlag flag, bool set)
    {
        if (set && flag is ConditionFlag.BetweenAreas or ConditionFlag.BetweenAreas51 or ConditionFlag.LoggingOut)
            Pause();
    }

    private bool shortPvp;
    private bool CanMove(bool pvp) => !disposed && framework.IsInFrameworkUpdateThread && !framework.IsFrameworkUnloading &&
        client.IsLoggedIn && client.TerritoryType != 0 && client.IsPvP == pvp && !client.IsGPosing &&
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
    internal void CaptureTyping(bool active)
    {
        long now = Environment.TickCount64;
        typingThrough = active ? now + 200 : 0;
        // This stricter gate is for attribution only. It does not change steering.
        var io = ImGui.GetIO();
        Volatile.Write(ref jumpUiUntil, active || io.WantCaptureKeyboard ? 0 : now + 200);
    }

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);

    // Corroborate an action reported by the game with its current binding.
    // A plugin can pulse a game-side key without touching the keyboard.
    private static bool BoundControl(UIInputData* input,InputId id)
    {
        if(InputData.MemberFunctionPointers.GetKeybind==null) return false;
        var binding=input->GetKeybind(id);
        if(binding==null) return false;
        foreach(var control in binding->KeySettings)
            if((int)control.Key is >0 and <255 && input->IsKeyDown(control.Key) &&
                GetAsyncKeyState((int)control.Key)<0) return true;
        return false;
    }

    // Latch observations between framework ticks. A jump signal alone does
    // not confer player ownership, and neither result changes SelectInput.
    private const int JumpPress = 1 << 8, JumpSignal = 1 << 9;
    private long jumpUiUntil;
    private JumpEvidence jumpEvidence;
    private bool ObserveJump(UIInputData* input, bool typing)
    {
#if JOURNAL
        if (typing || Environment.TickCount64 >= Volatile.Read(ref jumpUiUntil))
            jumpEvidence.Block();
        else
        {
            var press = JumpObservation.Sample(ref jumpEvidence, input);
            if (press == JumpEvidence.Result.Confirmed)
                Interlocked.Or(ref observations, JumpPress | (int)DrivePolicy.Evidence.Control);
            else if (press == JumpEvidence.Result.GameOnly)
                Interlocked.Or(ref observations, JumpSignal);
        }
#endif
        return (Volatile.Read(ref observations) & JumpPress) != 0;
    }

    private Input SampleInput(bool axes)
    {
        if (InputData.MemberFunctionPointers.IsInputIdDownIgnoreGamepadModifier == null ||
            InputManager.MemberFunctionPointers.IsAutoRunning == null ||
            AtkModule.MemberFunctionPointers.IsTextInputActive == null) return Input.Unavailable;
        var input = UIInputData.Instance();
        var ui = RaptureAtkModule.Instance();
        if (input == null || input->Keybinds == null || ui == null) return Input.Unavailable;
        bool typing = Environment.TickCount64 < typingThrough || ui->IsTextInputActive();
        bool jump = ObserveJump(input, typing);
        const MouseButtonFlags both = MouseButtonFlags.LBUTTON | MouseButtonFlags.RBUTTON;
        ref var pad = ref input->GamepadInputs;
        bool autorun = InputManager.IsAutoRunning();
        bool mouse = (input->CursorInputs.MouseButtonHeldFlags & both) == both;
        bool physical = mouse ||
            pad.LeftStickLeft > .15f || pad.LeftStickRight > .15f || pad.LeftStickDown > .15f || pad.LeftStickUp > .15f;
        bool direct = autorun || physical;
        bool key = false,confirmed=false;
        if (!typing && !direct)
            foreach (var id in Interrupts)
                if (input->IsInputIdDownIgnoreGamepadModifier(id))
                {
                    key=true;
                    confirmed=id!=InputId.JUMP && BoundControl(input,id);
                    break;
                }
        var kind=DrivePolicy.SelectInput(typing, direct, key, axes);
        if(kind==Input.Manual)
        {
            var clientFrame=FFXIVClientStructs.FFXIV.Client.System.Framework.Framework.Instance();
            playerControl=clientFrame!=null && !clientFrame->WindowInactive && (physical || confirmed || jump);
            ObserveInput(playerControl ? DrivePolicy.Evidence.Control : DrivePolicy.Evidence.External);
#if JOURNAL
            inputEvidence |= playerControl ? DrivePolicy.Evidence.Control : DrivePolicy.Evidence.External;
            inputReason = playerControl ? mouse ? "前台鼠标双键" : physical ? "前台手柄摇杆" :
                jump ? "已核实跳跃按键" : "前台移动或取消键与游戏绑定匹配" :
                autorun ? "自动跑步已开启" : key ? "仅游戏按键状态" : physical ? "设备输入未核实" : "仅原始移动轴";
#endif
        }
        else if(axes) ObserveInput(DrivePolicy.Evidence.External);
        return kind;
    }

    private bool playerControl;
    private int observations;
    private void ObserveInput(DrivePolicy.Evidence value) => Interlocked.Or(ref observations,(int)value);
    internal string ConsumeSource(out bool manualJump, bool ending=false)
    {
        // The caller can release its ticket before our own Update sees the key.
        if ((Volatile.Read(ref observations) & JumpPress) == 0)
        {
            try
            {
                if (!disposed && framework.IsInFrameworkUpdateThread && !framework.IsFrameworkUnloading &&
                    client.IsLoggedIn && InputData.MemberFunctionPointers.IsInputIdDownIgnoreGamepadModifier != null &&
                    AtkModule.MemberFunctionPointers.IsTextInputActive != null)
                {
                    var input = UIInputData.Instance();
                    var ui = RaptureAtkModule.Instance();
                    if (input != null && input->Keybinds != null && ui != null)
                        ObserveJump(input, Environment.TickCount64 < typingThrough || ui->IsTextInputActive());
                }
            }
            catch { /* Preserve observations already made by the movement reader. */ }
        }
#if JOURNAL
        // The final ticket has no later sample. A deferred personal trip
        // still receives ticks and keeps its full matching interval.
        if (ending && JourneyJournal.Active && jumpEvidence.Flush() == JumpEvidence.Result.GameOnly)
            Interlocked.Or(ref observations, JumpSignal);
#endif
        var seen = Interlocked.Exchange(ref observations,0);
        manualJump = (seen & JumpPress) != 0;
#if JOURNAL
        if ((seen & JumpSignal) != 0 && JourneyJournal.Enabled)
            JourneyJournal.Note("跳跃输入", "仅游戏信号，未核实设备按下", source:"来源未明");
#endif
        return DrivePolicy.Source((DrivePolicy.Evidence)(seen & ~(JumpPress | JumpSignal)));
    }
    internal string InterruptReason => playerControl ? "检测到玩家移动或取消输入" : "检测到其他移动输入，来源未明";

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
        takeover.Observe(Environment.TickCount64, true);
        return Reject(InterruptReason);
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

    internal bool Aim(Vector3 from, Vector3 target, TravelMode travel, bool pvp = false)
    {
        armed = false;
        try
        {
            if (!Available || walk == null) return Reject("地面移动接口不可用");
            if (travel is not (TravelMode.Ground or TravelMode.Flight or TravelMode.Dive))
                return Reject("未知的移动模式");
            if ((pvp && travel != TravelMode.Ground) || !CanMove(pvp) || objects.LocalPlayer is not { IsDead: false, IsCasting: false, Address: not 0 } player)
                return Reject("当前无法移动");
            if (!float.IsFinite((target - from).LengthSquared()) || !(Vector3.DistanceSquared(player.Position, from) <= 4))
                return Reject("移动坐标无效或起点已变化");
            if (!MaySteer(false)) return false;
            if (takeover.Held(Environment.TickCount64)) return Reject(InterruptReason);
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
            shortPvp = pvp;
            mode = travel;
            expires = Environment.TickCount64 + 250;
            groundJumpReady = mode == TravelMode.Ground && !shortPvp;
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

    // A mounted descent must not accidentally initiate a flight.
    internal bool CanJumpDown => !flags[ConditionFlag.Mounted] ||
        Control.MemberFunctionPointers.GetFlightAllowedStatus!=null &&
        Control.GetFlightAllowedStatus()!=Control.FlightAllowedStatus.CanFly;

    // Only the most recent successful walking aim can authorize one attempt.
    // A ground hop must never use or replenish the take-off sequence.
    internal bool TryGroundJump(Terrain? shore=null,bool drop=false)
    {
        if (!groundJumpReady || !Driving || mode != TravelMode.Ground || shortPvp) return false;
        groundJumpReady = false;
        try
        {
            if (!CanMove(false) || client.TerritoryType != territory || client.Instance != instance ||
                objects.LocalPlayer is not { IsDead: false, IsCasting: false, Address: not 0 } player ||
                player.GameObjectId != actor || flags[ConditionFlag.Jumping] || flags[ConditionFlag.Jumping61] ||
                flags[ConditionFlag.InFlight] || (shore==null ? flags[ConditionFlag.Mounted] && (!drop || !CanJumpDown) || flags[ConditionFlag.Swimming] :
                    !flags[ConditionFlag.Swimming] && !shore.SwimPlane(player.Position,out _)) ||
                flags[ConditionFlag.Diving] || flags[ConditionFlag.InCombat] || flags[ConditionFlag.CarryingItem] ||
                flags[ConditionFlag.CarryingObject] || takeover.Held(Environment.TickCount64) || !MaySteer(false) ||
                ActionManager.Addresses.Instance.Value == 0 || ActionManager.MemberFunctionPointers.UseAction == null)
                return false;
            var actions = ActionManager.Instance();
            bool accepted=actions != null && !actions->ActionQueued && actions->AreaTargetingActionId == 0 &&
                actions->AnimationLock <= 0 && Driving && SendJump(actions);
            if(accepted) ObserveInput(DrivePolicy.Evidence.Output);
            return accepted;
        }
        catch (Exception ex)
        {
            log.Warning(ex, "[SPARROW] 无法核实徒步跳跃条件，已放弃本次跳跃。");
            return false;
        }
    }

    private static bool SendJump(ActionManager* actions)
    {
        using var submission=PluginActionScope.Enter((uint)ActionType.GeneralAction,2);
        return actions->UseAction(ActionType.GeneralAction,2,0xE0000000);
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
        if (!SendJump(actions))
            return Reject("游戏未接受起飞请求");
        if (++jumps == 1) jumpedAt = now;
        FlightJumpCount++;
        ObserveInput(DrivePolicy.Evidence.Output);
        return true;
    }
    internal int FlightJumpCount { get; private set; }
#if JOURNAL
    // Capture values only. The input callbacks never format text, retain
    // pointers or write a journal page. Do not refresh output time on replay.
    private readonly record struct Axes(long At, TravelMode Mode, bool Legacy, Vector4 Before,
        Vector4 After, Vector2 Direction, bool Written);
    private Axes lastAxes, pendingWrite, pendingNative, previousWrite;
    private Vector2 worldDirection;
    private DrivePolicy.Evidence inputEvidence;
    private string inputReason = "";
    private long nextWrite, nextNative, nextTurn, nextControl, nextStart, nextStop;
    private bool writing;

    private void CaptureAxes(Vector4 before, Vector4 after, bool wrote)
    {
        var output = wrote && (after.X != 0 || after.Y != 0 || after.Z != 0);
        if (output) JourneyJournal.OutputMotion();
        else if (!framework.IsInFrameworkUpdateThread) return;
        lastAxes = new(Environment.TickCount64, mode, legacy, before, after, worldDirection, output);
        if (output) pendingWrite = lastAxes;
        else if (before != Vector4.Zero) pendingNative = lastAxes;
    }

    private static string Describe(Axes sample)
    {
        bool airMode = sample.Mode != TravelMode.Ground;
        string Pair(Vector4 v) => airMode ? $"{v.X:G3}/{v.Y:G3}/{v.Z:G3}" : $"{v.X:G3}/{v.Y:G3}";
        var axes = airMode ? "左/前/仰" : "左/前";
        var result = sample.Written ? $"写后 {Pair(sample.After)}" : "未写入";
        return $"{axes} 原轴 {Pair(sample.Before)} → {result} · 转向 {sample.Before.W:G3}（未改）";
    }

    internal string AxisObservation(long now) => lastAxes.At > 0 && now - lastAxes.At is >= 0 and <= 200
        ? Describe(lastAxes) : "近期无轴采样";

    internal void FlushMotion(bool recording)
    {
        var sent = pendingWrite;
        var native = pendingNative;
        var evidence = inputEvidence;
        pendingWrite = pendingNative = default;
        inputEvidence = default;
        if (!recording)
        {
            previousWrite = lastAxes = default;
            writing = false;
            return;
        }
        var now = Environment.TickCount64;
        if (sent.At != 0)
        {
            var previous = previousWrite;
            var recent = writing && previous.Mode == sent.Mode && sent.At - previous.At is >= 0 and <= 350;
            var reversed = recent && DrivePolicy.Reversed(previous.Direction, sent.Direction);
            var axisTurn = recent && DrivePolicy.Reversed(new(previous.After.X,previous.After.Y),
                new(sent.After.X,sent.After.Y));
            if ((reversed || axisTurn) && now >= nextTurn)
            {
                nextTurn = now + 750;
                JourneyJournal.Motion("方向突变", (reversed ? "目标方向" : "相对移动轴") +
                    $"变化至少 120° · 间隔 {sent.At-previous.At} 毫秒 · 上次左/前 {previous.After.X:G3}/{previous.After.Y:G3} · " +
                    Describe(sent));
            }
            if (now >= nextStart && (!writing || now >= nextWrite || previous.Mode != sent.Mode))
            {
                var kind = sent.Mode switch { TravelMode.Flight => "飞行", TravelMode.Dive => "潜水", _ => "地面" };
                JourneyJournal.Motion(writing ? "持续写入" : "开始写入",
                    $"{kind} · {(sent.Legacy ? "镜头" : "角色")}朝向 · {Describe(sent)}");
                nextWrite = now + 2000;
                nextStart = now + 500;
            }
            previousWrite = sent;
            writing = true;
        }
        if (native.At != 0 && now >= nextNative)
        {
            nextNative = now + 750;
            JourneyJournal.Motion("保留原轴", Describe(native), source:"来源未明");
        }
        if (evidence != 0 && now >= nextControl)
        {
            nextControl = now + 750;
            JourneyJournal.Motion("输入让出", inputReason, source: DrivePolicy.Source(evidence));
        }
        if (writing && (!Driving || native.At > previousWrite.At || now - previousWrite.At > 250))
            StopMotion(!Driving ? Status : native.At > previousWrite.At ? "保留原轴" : "超过 250 毫秒未见新写入");
    }

    private void StopMotion(string reason)
    {
        if (!writing) return;
        writing = false;
        var now = Environment.TickCount64;
        if (now < nextStop) return;
        nextStop = now + 500;
        JourneyJournal.Motion("停写", $"{reason} · 末次轴输出距今 {now-previousWrite.At} 毫秒");
    }
#endif

    private void OnWalk(void* controller, float* left, float* forward, float* turn, byte* strafe, byte* extra, byte additive)
    {
        walk!.Original(controller, left, forward, turn, strafe, extra, additive);
        if (!armed || mode != TravelMode.Ground || additive != 0 || controller == null ||
            left == null || forward == null || turn == null) return;
        var input = *left != 0 || *forward != 0 || *turn != 0;
#if JOURNAL
        var before = new Vector4(*left, *forward, 0, *turn);
#endif
        var wrote = ReadAxes(input, out var x, out var z, out _);
        if (wrote)
        {
            *left = x;
            *forward = z;
            ObserveInput(DrivePolicy.Evidence.Output);
        }
#if JOURNAL
        CaptureAxes(before, wrote ? new(*left, *forward, 0, *turn) : before, wrote);
#endif
    }

    private void OnAir(void* controller, AirAxes* axes)
    {
        air!.Original(controller, axes);
        if (!armed || mode == TravelMode.Ground || controller == null || axes == null) return;
        var input = axes->Forward != 0 || axes->Left != 0 || axes->Pitch != 0 || axes->Turn != 0;
#if JOURNAL
        var before = new Vector4(axes->Left, axes->Forward, axes->Pitch, axes->Turn);
#endif
        var wrote = ReadAxes(input, out var x, out var z, out var pitch);
        if (wrote)
        {
            axes->Left = x;
            axes->Forward = z;
            axes->Pitch = pitch;
            ObserveInput(DrivePolicy.Evidence.Output);
        }
#if JOURNAL
        CaptureAxes(before, wrote ? new(axes->Left, axes->Forward, axes->Pitch, axes->Turn) : before, wrote);
#endif
    }

    private bool ReadAxes(bool input, out float left, out float forward, out float pitch)
    {
        left = forward = pitch = 0;
        try
        {
            if (Environment.TickCount64 >= expires || !CanMove(shortPvp) || client.TerritoryType != territory ||
                client.Instance != instance || objects.LocalPlayer is not { IsDead: false, IsCasting: false, Address: not 0 } p ||
                p.GameObjectId != actor) return Reject("引导已失效");
            if (!MaySteer(input)) return false;
            var live = flags[ConditionFlag.Diving] ? TravelMode.Dive :
                flags[ConditionFlag.InFlight] ? TravelMode.Flight : TravelMode.Ground;
            if (live != mode) return Reject("移动状态已变化");
            if (!TryHeading(p.Rotation, out float heading)) return Reject("无法确认移动方向");
            var delta = goal - p.Position;
#if JOURNAL
            worldDirection = new(delta.X, delta.Z);
#endif
            return DrivePolicy.TryAxes(delta, heading, mode != TravelMode.Ground, out left, out forward, out pitch) && armed;
        }
        catch (Exception) { return Reject("读取移动状态失败"); }
    }

    private bool Reject(string reason)
    {
        Pause();
        Status = reason;
        return false;
    }

    // Never renew a steering command while the scene is streaming.
    internal void LimitFlight(long deadline)
    {
        if (mode != TravelMode.Flight || !armed) Pause();
        else expires = Math.Min(expires, deadline);
    }

    internal void LimitGround(long deadline)
    {
        if (mode != TravelMode.Ground || shortPvp || !armed) Pause();
        else expires = Math.Min(expires, deadline);
    }

    // Loading, recalculation and temporary loss of control must not renew the
    // take-off allowance or discard a pending manual interruption.
    internal void Pause()
    {
        armed = false;
        Status = walk == null ? "地面移动接口不可用" : "已停止";
    }

    internal void Stop()
    {
        Pause();
#if JOURNAL
        StopMotion("已结束本段引导");
        previousWrite = pendingWrite = pendingNative = lastAxes = default;
        inputEvidence = default;
        nextNative = nextControl = nextTurn = nextStart = nextStop = 0;
#endif
        jumps = 0;
        takeover.Acknowledge();
        Interlocked.Exchange(ref observations,0);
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

#if JOURNAL
public sealed partial class Plugin
{
    // Replay-only hosts omit Drive.cs and use their existing synthetic samples.
    partial void FlushDriveMotion(bool recording) => drive.FlushMotion(recording);
}
#endif
