namespace Sparrow;

// Presence of the event is the entire signal. No character or route data leaves the process.
internal sealed class TravelActivity(string owner) : IDisposable
{
    private EventWaitHandle? signal;
    private bool unavailable;
    internal void Set(bool active)
    {
        if (!active) { Dispose(); return; }
        if (signal != null || unavailable || !OperatingSystem.IsWindows()) return;
        try
        {
            signal = new EventWaitHandle(true, EventResetMode.ManualReset,
                $@"Local\FF14.Travel.{Environment.ProcessId}.{owner}");
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            unavailable = true;
        }
    }

    public void Dispose() => Interlocked.Exchange(ref signal, null)?.Dispose();
}

public sealed partial class Plugin
{
    // The subscriber stays local. Do not subscribe callbacks or hold a reference
    // to the other plugin. HasFunction also handles late load and unload.
    private Dalamud.Plugin.Ipc.ICallGateSubscriber<bool>? pathfinder;
    // Match the short hand-off interval used by the three callers, including
    // a provider that publishes Travelling only after returning from GoTo.
    private static readonly LocalDataStoreSlot travelDispatch = Thread.GetNamedDataSlot("FF14.LocalToolkit.FF14.Pathfinder.Dispatch.v1");

    partial void ReadPathfinder(ref string? hold)
    {
        try
        {
            var channel = pathfinder ??= pi.GetIpcSubscriber<bool>("Pathfinder.Travelling");
            if (!channel.HasFunction) return;
            hold = "暂时无法确认探路者状态";
            if (channel.InvokeFunc()) hold = "探路者正在导航";
            else if (Thread.GetData(travelDispatch) is ValueTuple<WeakReference<Delegate>, WeakReference<object>, long> pending &&
                     pending.Item3 > Environment.TickCount64 && pending.Item1.TryGetTarget(out _))
                hold = "等待探路者交还移动控制";
            else hold = null;
        }
        catch
        {
            // If a registered provider threw, wait for a clean read or its
            // removal. An absent channel alone never claims movement.
            pathfinder = null;
        }
    }
}
