using System.Numerics;
using System.Diagnostics;

namespace Sparrow;

internal sealed partial class RouteSession
{
    private long changedAt;
    private Vector3 changedFrom;
    private Vector3 previousPosition;
    private readonly SpatialExperience? experience;
    private Task<Vector3[]>? airSearch;
    private CancellationTokenSource? airCancel;
    private Vector3[] hints=[];
    private int hintIndex;
    private bool triedHints;
    private long hintStarted;
    private Vector3 hintStart;
    private Vector3? Hint => hintIndex<hints.Length ? hints[hintIndex] : null;

    private void PrepareAir(IRisk risk,long now)
    {
        if (fixedPath || preview || terrain is not Terrain ||
            Mode==TravelMode.Flight && !Airborne || Path.Count-index>6 ||
            Vector3.Distance(Path[^1],Goal)<=tolerance) return;
        if (ahead==null || now-aheadAt>4500)
        {
            predictedFrom=Path[^1];
            futureHint=hintIndex;
            if (Hint is { } turn && Vector3.DistanceSquared(predictedFrom,turn)<=1.25f*1.25f)
                futureHint++;
            bool via=futureHint<hints.Length;
            ahead=new(predictedFrom,via?hints[futureHint]:Goal,Mode,via?1f:tolerance,
                terrain,Cost(risk,now),flightArrival:(Goal,tolerance));
            aheadRisk=risk;
            aheadAt=now;
            prepared=false;
        }
        if (prepared) return;
        var start=Stopwatch.GetTimestamp();
        for (int i=0;i<96;i++)
        {
            if (ahead.Advance(1)) { prepared=true; break; }
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds>=.8) break;
        }
    }

    // A search in progress can be continued at the turn, subject to the
    // same checks as a completed plan. Never steer from a predicted pose.
    private Planner? NextAir(Vector3 here,long now,bool revalidate) =>
        ahead!=null && !revalidate && futureHint==hintIndex && now-aheadAt<=4500 &&
        Vector3.DistanceSquared(here,predictedFrom)<=1.35f*1.35f ? ahead : null;

    private bool VerifyAirJoin(Vector3 here,ref IReadOnlyList<Vector3> path,IRisk earlier,IRisk risk)
    {
        if (path.Count==0) return false;
        var end=path[0];
        var oldCost=earlier.Cost(predictedFrom,end);
        if (Vector3.DistanceSquared(here,end)>8*8)
        {
            // Turns are consumed slightly before the theoretical endpoint.
            // Split an overlength join instead of bypassing the 8 m sweep.
            var mid=Vector3.Lerp(predictedFrom,end,.5f);
            if (!terrain.Clear(here,mid,Mode) || !terrain.Clear(mid,end,Mode) ||
                risk.Cost(here,mid)+risk.Cost(mid,end)>oldCost+.001f) return false;
            path=[mid,..path];
        }
        else if (!terrain.Clear(here,end,Mode) || risk.Cost(here,end)>oldCost+.001f) return false;
        if (!ReferenceEquals(earlier,risk))
            for (int i=1;i<path.Count;i++)
                if (risk.Cost(path[i-1],path[i])>earlier.Cost(path[i-1],path[i])+.001f) return false;
        return true;
    }

    private void DropHints()
    {
        airCancel?.Cancel();
        airCancel?.Dispose();
        airCancel=null;
        airSearch=null;
        hints=[];
        hintIndex=0;
    }

    // A background suggestion may steer a search, never a character. Only
    // accept it while still planning at the same origin. No waiting for it.
    internal void OfferAir(AtlasMesh mesh,Vector3 here,IRisk risk,long now)
    {
        if (State!=Phase.Active || fixedPath || preview || Mode==TravelMode.Ground ||
            Mode==TravelMode.Flight && !Airborne) return;
        if (!triedHints)
        {
            if (planner==null || Vector3.DistanceSquared(here,Goal)<36*36) return;
            triedHints=true;
            hintStarted=now;
            hintStart=here;
            airCancel=new();
            var token=airCancel.Token;
            var goal=Goal;
            var diving=Mode==TravelMode.Dive;
            if (!diving && terrain is Terrain world && world.DryFooting(goal) &&
                world.Clear(goal,goal+Vector3.UnitY*1.8f,TravelMode.Flight)) goal+=Vector3.UnitY*1.8f;
            airSearch=Task.Run(()=>mesh.AirHints(here,goal,diving,token),token);
            return;
        }
        if (airSearch is not { } task) return;
        if (planner==null || now-hintStarted>160 || Vector3.DistanceSquared(here,hintStart)>1 ||
            task.IsFaulted || task.IsCanceled)
        { DropHints(); return; }
        if (!task.IsCompletedSuccessfully) return;
        DropHints();
        var points=task.Result;
        if(points.Length==0 || Vector3.DistanceSquared(here,points[0])<=2) return;
        hints=points;
        Plan(here,risk,now,"复核三维绕行路线");
        Observe($"静态地形建议 {hints.Length} 个绕行点，逐段现场验证");
    }

    // A moving endpoint is not a collision or an unsuccessful path search.
    // Invalidate all asynchronous work belonging to the previous endpoint.
    internal bool MoveGoal(Vector3 here, Vector3 target, IRisk risk, long now)
    {
        if (State != Phase.Active || fixedPath || preview || JumpActive || entry != null ||
            !float.IsFinite(here.LengthSquared()) || !(target.LengthSquared() < 10000f * 10000f)) return false;
        if (target == Goal) return true;
        // Reaching obsolete coordinates must not finish a moving-target
        // request. Otherwise allow the active planner and stall timer to run.
        bool obsolete=Vector3.DistanceSquared(here,Goal)<=tolerance*tolerance &&
            Vector3.DistanceSquared(here,target)>tolerance*tolerance;
        if (!obsolete && changedAt!=0 && (now-changedAt<350 ||
            Vector3.DistanceSquared(here,changedFrom)<.25f && Aim.HasValue)) return false;
        DropHints();
        triedHints=false;
        Goal = target;
        changedAt = now;
        changedFrom = here;
        restartDistance = Vector3.Distance(here,target);
        lastFailureRange = bestDistance = float.PositiveInfinity;
        restarts = failures = stagnant = queries = 0;
        localOnly = false;
        Plan(here,risk,now,"目标移动，更新路线");
        Observe("同一行程更新终点");
        return true;
    }
}
