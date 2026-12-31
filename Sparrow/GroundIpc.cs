using System.Diagnostics;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;

namespace Sparrow;

public sealed partial class Plugin
{
    private sealed class Calculation(GroundSearch search, ulong actor, ulong ownerId, uint world, uint zone, uint instance,
        Vector3 start, bool pvp, long deadline, CancellationToken cancel)
    {
        internal readonly GroundSearch Search = search;
        internal readonly Vector3 Start = start;
        internal readonly bool Pvp = pvp;
        internal readonly TaskCompletionSource<IReadOnlyList<Vector3>> Done =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long loadingAt = -1;
        internal bool Current(Plugin owner, long now, bool submitting) =>
            !cancel.IsCancellationRequested && (submitting || now <= deadline) &&
            owner.GroundContext(Pvp) && ownerId == owner.identity.ContentId && world == owner.identity.CurrentWorld.RowId &&
            zone == owner.client.TerritoryType && instance == owner.client.Instance &&
            owner.objects.LocalPlayer is { } me && me.GameObjectId == actor &&
            Vector3.DistanceSquared(Start,me.Position) <= (Pvp ? 1 : 4);

        // Only a streaming counter pulse can pause a query. Its original
        // deadline and the separate offer expiry are never extended.
        internal bool Keep(SceneState scene, long now)
        {
            if (scene == SceneState.Missing) return false;
            if (loadingAt >= 0 && now-loadingAt >= (Pvp ? 160 : 600)) return false;
            if (scene == SceneState.Ready) loadingAt = -1;
            else if (loadingAt < 0) loadingAt = now;
            return true;
        }
    }

    private Calculation? calculating, offered;
    private long expiresOffer, shortDeadline;
    private bool boundGround, shortPvp, directSlide;
    private Vector3 slideStart;

    private void RegisterGround()
    {
        var ground = pi.GetIpcProvider<bool, bool>("Sparrow.GroundReady");
        ground.RegisterFunc(GroundReady);
        unregister.Push(ground.UnregisterFunc);
        var path = pi.GetIpcProvider<Vector3, Vector3, bool, CancellationToken, Task<IReadOnlyList<Vector3>>>("Sparrow.GroundPath");
        path.RegisterFunc(Calculate);
        unregister.Push(path.UnregisterFunc);
        var follow = pi.GetIpcProvider<List<Vector3>, bool, ulong>("Sparrow.Follow");
        follow.RegisterFunc(Follow);
        unregister.Push(follow.UnregisterFunc);
        var nearest = pi.GetIpcProvider<Vector3, float, float, Vector3?>("Sparrow.Nearest");
        nearest.RegisterFunc((at, width, height) =>
            framework.IsInFrameworkUpdateThread && !disposed && settings.AllowIpc && SceneStable &&
            client.TerritoryType != 0 && scene.Ready && Valid(at) ? terrain.Nearest(at, width, height) : null);
        unregister.Push(nearest.UnregisterFunc);
        var direct = pi.GetIpcProvider<Vector3, float, ulong>("Sparrow.Direct");
        direct.RegisterFunc(StartSlide);
        unregister.Push(direct.UnregisterFunc);
    }

    private bool GroundReady(bool pvp) => GroundContext(pvp) && scene.Ready && PathfinderHold() == null;

    private bool GroundContext(bool pvp) => !disposed && settings.AllowIpc && framework.IsInFrameworkUpdateThread &&
        drive.Available && SceneStable && client.TerritoryType != 0 && client.IsPvP == pvp &&
        identity.ContentId != 0 && identity.CurrentWorld.RowId != 0 && !Swimming &&
        Natural == TravelMode.Ground && objects.LocalPlayer is { IsDead: false };

    private Task<IReadOnlyList<Vector3>> Calculate(Vector3 start, Vector3 goal, bool pvp, CancellationToken cancel)
    {
        if (!GroundReady(pvp) || Busy || calculating != null || cancel.IsCancellationRequested || drive.Manual ||
            !Valid(start) || !Valid(goal) || objects.LocalPlayer is not { } me ||
            Vector3.DistanceSquared(me.Position,start) > 1 ||
            pvp && (Vector3.DistanceSquared(start,goal) > 44*44 || MathF.Abs(start.Y-goal.Y) > 4))
            return Task.FromResult<IReadOnlyList<Vector3>>([]);
        offered = null;
        var now = Environment.TickCount64;
        // Combat callers limit travel distance and validate the target separately.
        // Unrelated enemies must not turn a short engage into a wide detour.
        calculating = new(new GroundSearch(terrain, ThreatMap.Empty, start, goal, .65f,
                !pvp && client.TerritoryType==atlasZone?atlas:null,cancel),
            me.GameObjectId, identity.ContentId, identity.CurrentWorld.RowId, client.TerritoryType, client.Instance,
            start, pvp, now + (pvp ? 550 : 5900), cancel);
        return calculating.Done.Task;
    }

    private void DropCalculation()
    {
        offered = null;
        calculating?.Done.TrySetCanceled();
        calculating = null;
    }

    private void TickCalculation(long now)
    {
        if (calculating == null && offered == null) return;
        if (drive.Manual) { DropCalculation(); return; }
        var state = scene.State;
        if (offered is { } ready && (now > expiresOffer || !ready.Current(this,now,true) || !ready.Keep(state,now)))
            offered = null;
        if (calculating is not { } job) return;
        if (Busy || !job.Current(this,now,false) || !job.Keep(state,now)) { DropCalculation(); return; }
        if (state != SceneState.Ready) return;
        var start = Stopwatch.GetTimestamp();
        for (var step = 0; step < 160; ++step)
        {
            if (job.Search.Advance())
            {
                var completed = Environment.TickCount64;
                state = scene.State;
                if (!job.Current(this,completed,false) || !job.Keep(state,completed)) { DropCalculation(); return; }
                if (state != SceneState.Ready) return;
                calculating = null;
                if (job.Search.Result.Count > 0)
                {
                    offered = job;
                    expiresOffer = now + (job.Pvp ? 550 : 1800);
                }
                // Never share the validation copy with the requesting assembly.
                job.Done.TrySetResult(job.Search.Result.ToArray());
                return;
            }
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 1.25) break;
        }
    }

    private ulong Follow(List<Vector3> points, bool pvp)
    {
        var now = Environment.TickCount64;
        if (!framework.IsInFrameworkUpdateThread || Busy || points == null || offered is not { } job) return 0;
        var state = scene.State;
        if (now > expiresOffer || !job.Current(this,now,true) || !job.Keep(state,now) || drive.Manual)
        { offered = null; return 0; }
        if (state != SceneState.Ready || job.Pvp != pvp || !GroundSearch.Accept(job.Start, job.Search.Result, points, pvp)) return 0;
        var id = Begin(points[^1], .4f, TravelMode.Ground, true, false, 0, points, pvp);
        if (id != 0 && pvp) shortDeadline = now + 5000;
        return id;
    }

    // The survey factory's three one-way drops have no continuous floor. There
    // is deliberately no general "walk through a gap" command.
    private ulong StartSlide(Vector3 end, float tolerance)
    {
        if (!GroundReady(false) || Busy || drive.Manual || client.TerritoryType != 896 ||
            !(tolerance is >= .1f and <= 1.5f) || objects.LocalPlayer is not { } me ||
            !FactoryDrop.Allowed(me.Position,end)) return 0;
        var id = Begin(end,tolerance,TravelMode.Ground,true,false,0, [end]);
        if (id == 0) return 0;
        directSlide = true;
        slideStart = me.Position;
        shortDeadline = Environment.TickCount64 + 5200;
        return id;
    }

    private void Slide(long now)
    {
        if (route == null) return;
        if (position.Y < slideStart.Y - 2 || position.Z < route.Goal.Z - 1)
        { Finish(Phase.Arrived, "已离开滑道入口，等待调用方确认着陆"); return; }
        if (now >= shortDeadline || !scene.Ready || Natural != TravelMode.Ground ||
            Vector3.DistanceSquared(position,slideStart) > 144 ||
            MathF.Abs(position.X - route.Goal.X) > 2 || MathF.Abs(position.Y - slideStart.Y) > 2 ||
            !drive.Aim(position,route.Goal,TravelMode.Ground))
        { Finish(drive.Manual ? Phase.Cancelled : Phase.Failed, "滑道引导已中止"); return; }
        message = "通过滑道入口";
    }
}
