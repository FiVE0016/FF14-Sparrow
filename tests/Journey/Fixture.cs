using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Plugin.Services;
using Lumina;
using Lumina.Excel;

// Deliberately no Dalamud assembly or game process. Only map files come from Lumina.
namespace Dalamud.Configuration { public interface IPluginConfiguration {} }
namespace LocalToolkit.Styling
{
    internal sealed class StarterGuide
    {
        internal readonly record struct Step(string Title, string Text, string Tip);
        internal StarterGuide(Dalamud.Plugin.IDalamudPluginInterface pi, IPluginLog log, string command, string intro, params Step[] steps) {}
        internal void Restart() {}
    }
}
namespace Dalamud.Game.ClientState.Conditions
{
    public enum ConditionFlag
    {
        BetweenAreas, BetweenAreas51, LoggingOut, Unconscious, OccupiedInQuestEvent, OccupiedInCutSceneEvent,
        WatchingCutscene, WatchingCutscene78, Diving, InFlight, Mounted, Swimming, InCombat, Jumping, Jumping61,
        Casting,Casting87,Occupied,OccupiedInEvent,Mounting,Mounting71,MountOrOrnamentTransition,CarryingItem,CarryingObject,
    }
}
namespace Dalamud.Game.Command
{
    public class CommandInfo(Action<string,string> handler)
    {
        public string HelpMessage = "";
        public Action<string,string> Run = handler;
    }
}
namespace FFXIVClientStructs.FFXIV.Client.UI.Agent
{
    public unsafe struct AgentMap
    {
        public struct Flag { public float XFloat, YFloat; public uint TerritoryId; }
        public int FlagMarkerCount;
        public Flag* FlagMapMarkers;
        public static AgentMap* Instance() => null;
    }
}
namespace Dalamud.Plugin
{
    public interface IDalamudPlugin : IDisposable {}
    public class Provider<T>(Dictionary<string,Delegate> map, string name) where T : Delegate
    {
        public void RegisterFunc(T fn)
        {
            if (!name.StartsWith("Sparrow.")) throw new Exception("Unexpected IPC " + name);
            map.Add(name, fn);
        }
        public void UnregisterFunc() => map.Remove(name);
    }
    public class IDalamudPluginInterface
    {
        public string GetPluginConfigDirectory() => throw new InvalidOperationException("Offline replay cannot write to the game");
        public object? GetPluginConfig() => null;
        public void SavePluginConfig(object _) {}
        public class Ui { public Action? Draw, OpenMainUi, OpenConfigUi; }
        public Ui UiBuilder { get; } = new();
        private readonly Dictionary<string,Delegate> channels = new();
        public T Get<T>(string name) where T : Delegate => (T)channels["Sparrow." + name];
        public Provider<Func<A>> GetIpcProvider<A>(string s) => new(channels,s);
        public Provider<Func<A,B>> GetIpcProvider<A,B>(string s) => new(channels,s);
        public Provider<Func<A,B,C>> GetIpcProvider<A,B,C>(string s) => new(channels,s);
        public Provider<Func<A,B,C,D>> GetIpcProvider<A,B,C,D>(string s) => new(channels,s);
        public Provider<Func<A,B,C,D,E>> GetIpcProvider<A,B,C,D,E>(string s) => new(channels,s);
    }
}
namespace Dalamud.Plugin.Services
{
    public class IFramework
    {
        public bool IsInFrameworkUpdateThread = true;
        public Action<IFramework>? Update;
        public void Run(int elapsed = 32)
        {
            Sparrow.Drive.Advance(elapsed);
            Sparrow.Environment.TickCount64 += elapsed;
            Update!(this);
        }
    }
    public class IClientState { public bool IsLoggedIn = true, IsPvP, IsGPosing; public uint TerritoryType = 134, Instance = 1; }
    public class IPlayerState
    {
        public ulong ContentId = 100;
        public class World { public uint RowId = 1; }
        public World CurrentWorld = new();
    }
    public class Player
    {
        public ulong GameObjectId = 42;
        public Vector3 Position;
        public bool IsDead, IsTargetable = true;
        public float HitboxRadius = 1;
    }
    public class IObjectTable { public Player? LocalPlayer = new(); }
    public class ITargetManager { public Player? Target; }
    public class IGameInteropProvider {}
    public class IGameConfig {}
    public class IPluginLog
    {
        public void Information(string text, params object[] info) {}
        public void Warning(string text, params object[] info) => throw new Exception(text + info[0]);
    }
    public class ICondition
    {
        private readonly Dictionary<ConditionFlag,bool> flags = new();
        public bool this[ConditionFlag f] { get => flags.GetValueOrDefault(f); set => flags[f] = value; }
    }
    public class ICommandManager
    {
        public CommandInfo Command = null!;
        public bool AddHandler(string name, CommandInfo cmd) { Command = cmd; return true; }
        public void RemoveHandler(string name) {}
    }
    public class IDataManager(GameData game)
    {
        public ExcelSheet<T> GetExcelSheet<T>() where T : struct,IExcelRow<T> => game.Excel.GetSheet<T>();
        public T? GetFile<T>(string path) where T : Lumina.Data.FileResource,new() => game.GetFile<T>(path);
    }
}
namespace Sparrow
{
    // This name shadows System.Environment in the linked navigation sources only.
    internal static class Environment { internal static long TickCount64 = 10000; }
    internal sealed class Scene : IProbe
    {
        internal static float Floor, Slope, OriginZ;
        internal static SceneState Current = SceneState.Ready;
        internal static bool Blocked;
        internal static float Wall, RailWidth;
        public bool Cast(Vector3 a, Vector3 d, float len, out Vector3? hit)
        {
            float floor = Floor + (a.Z - OriginZ) * Slope;
            hit = null;
            if (d.Y < 0 && a.Y >= floor && a.Y + d.Y * len <= floor) hit = a with { Y = floor };
            if (Blocked && Math.Abs(d.X) > .01f) hit = a;
            if (RailWidth > 0 && d.X != 0)
            {
                float t = (1.72f-a.X)/d.X;
                var p=a+d*t;
                if(t>=0 && t<=len && MathF.Abs(p.Z)<RailWidth && p.Y<=floor+.78f) hit=p;
            }
            if (Wall > 0 && d.X != 0)
            {
                float t = (.8f-a.X)/d.X;
                if (t >= 0 && t <= len && MathF.Abs(a.Z+t*d.Z) < Wall) hit = a+d*t;
            }
            return Ready;
        }
        public bool Ready => Current == SceneState.Ready;
        public SceneState State => Current;
        public static string PendingReason() => "模拟加载";
    }
    internal sealed class TravelActivity
    {
        public TravelActivity(string name) {}
        public bool On;
        public void Set(bool on) => On = on;
        public void Dispose() => On = false;
    }
    internal sealed class ThreatSensor
    {
        public ThreatSensor(IObjectTable o,IDataManager d,IClientState c,ICondition f) {}
        public ThreatMap Capture(bool a,float r,float m,ulong e,bool s) => ThreatMap.Empty;
    }
    internal sealed class Drive
    {
        private readonly IObjectTable objects;
        private readonly IClientState client;
        private readonly ICondition conditions;
        private bool groundJumpReady;
        internal int GroundJumps { get; private set; }
        internal static bool ManualInput, Stalled;
        internal static int Writes;
        internal static int Denied;
        internal static Vector3 LastTarget;
        internal static float HiddenWall;
        internal static float ReplaySpeed;
        private static Action<int>? advance;
        private long expires;
        internal bool Driving => expires > Environment.TickCount64;
        internal static void Advance(int elapsed) => advance?.Invoke(elapsed);
        internal bool Manual => ManualInput;
        internal string InterruptReason => "玩家已接管移动";
        internal string ConsumeSource(out bool manualJump, bool ending=false)
        {
            manualJump = false;
            return ManualInput ? "玩家输入" : Driving ? "SPARROW" : "来源未明";
        }
        internal bool JumpSent => false;
        internal int FlightJumpCount => 0;
#if JOURNAL
        internal string AxisObservation(long now) => Driving?"模拟轴输出":"模拟无输出";
#endif
        internal bool Available => true;
        internal string Status => "模拟输入";
        internal Drive(IFramework f,IClientState c,IObjectTable objs,ICondition flags,IGameInteropProvider i,IPluginLog l,IGameConfig g)
        {
            objects = objs;
            client = c;
            conditions = flags;
        }
        internal void Dispose() => Stop();
        internal void Stop() => Pause();
        internal void Pause() { expires = 0; advance = null; }
        internal void LimitFlight(long deadline) {}
        internal void LimitGround(long deadline) => expires = Math.Min(expires,deadline);
        internal bool CanJumpDown => true;
        internal bool TryGroundJump(Terrain? shore=null,bool drop=false)
        {
            if (!groundJumpReady || !Driving) return false;
            groundJumpReady = false;
            if (Manual || !client.IsLoggedIn || client.IsPvP || client.IsGPosing ||
                objects.LocalPlayer is not { IsDead:false } || Scene.Current != SceneState.Ready ||
                conditions[ConditionFlag.InCombat] || shore==null && !drop && conditions[ConditionFlag.Mounted] ||
                conditions[ConditionFlag.Jumping] || conditions[ConditionFlag.Jumping61] ||
                conditions[ConditionFlag.InFlight] || conditions[ConditionFlag.Swimming]!=(shore!=null) ||
                conditions[ConditionFlag.Diving] || conditions[ConditionFlag.Casting] ||
                conditions[ConditionFlag.Casting87] || conditions[ConditionFlag.Mounting] ||
                conditions[ConditionFlag.Mounting71] || conditions[ConditionFlag.MountOrOrnamentTransition])
                return false;
            GroundJumps++;
            return true;
        }
        internal bool Aim(Vector3 start, Vector3 to, TravelMode mode, bool pvp = false)
        {
            groundJumpReady = false;
            if (client.IsPvP != pvp || Manual || Scene.Current != SceneState.Ready)
                throw new Exception("Invalid movement");
            LastTarget = to;
            float heading = .41f;
            if (!DrivePolicy.TryAxes(to - start,heading,mode != TravelMode.Ground,out var x,out var z,out var pitch))
                return false;
            var (s,c) = MathF.SinCos(heading);
            var dir = new Vector3(x*c + z*s,0,z*c - x*s);
            var delta = to - start;
            float distance = new Vector2(delta.X,delta.Z).Length();
            if (mode == TravelMode.Ground && distance > 0) dir.Y = delta.Y / distance;
            else
            {
                dir *= MathF.Cos(pitch);
                dir.Y = MathF.Sin(pitch);
                distance = delta.Length();
            }
            // A write cannot teleport to the next waypoint. Always integrate a small step.
            if (ReplaySpeed > 0)
                advance = elapsed =>
                {
                    if (!Driving || Manual || Stalled || objects.LocalPlayer is not { } actor) return;
                    var milliseconds = Math.Min(elapsed, expires - Environment.TickCount64);
                    actor.Position += dir * (milliseconds * ReplaySpeed / 1000f);
                };
            else if (!Stalled)
            {
                var candidate = start+dir*Math.Min(.30f,distance);
                if (HiddenWall > 0 && start.X <= .45f && candidate.X > .45f && MathF.Abs(candidate.Z) < HiddenWall)
                    Denied++;
                else objects.LocalPlayer!.Position = candidate;
            }
            Writes++;
            expires = Environment.TickCount64 + 250;
            groundJumpReady = mode == TravelMode.Ground && !pvp;
            return true;
        }
    }
    public sealed partial class Plugin
    {
        private bool mapOnly;
        private void ToggleMap() => mapOnly = !mapOnly;
        private void ResetMapView() {}
        private void Draw() => _ = mapOnly || panel==Panel.Manual && manualTab==1 || open;
        internal bool AtGate => trip?.Stage == Segment.Wait;
        internal Gate? ActiveExit => trip?.Gate;
        internal void PreviouslyVisited(uint area) => trip!.Seen.Add(area);
        internal bool Active => activity.On;
        internal int Jumps => drive.GroundJumps;
        internal bool JumpActive => route?.JumpActive==true;
        internal string Status => message;
        internal int Replans => route?.Replans ?? 0;
        internal void Allow(bool enable) => settings.AllowIpc = enable;
    }
}
