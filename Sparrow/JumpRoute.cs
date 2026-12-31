using System.Numerics;

namespace Sparrow;

// One jump is a short edge in the active walking route. Only the framework
// thread probes the live scene and the plugin owns the single action dispatch.
internal sealed partial class RouteSession
{
    private enum Hop { None, Align, Send, Sent, Air }
    private Hop hop;
    private Vector3 takeoff, landing, forward;
    private long phaseAt, scanAfter;
    private IProbe? jumpScene;
    internal bool JumpRequested => hop == Hop.Send;
    internal bool JumpActive => hop != Hop.None;
    private bool bankHop,jumpExit;
    internal bool ShoreJump => bankHop && JumpActive;

    private bool StartShoreJump(Vector3 here,Vector3 target,IRisk risk,long now)
    {
        if(terrain is not WaterSurface water || jumpScene==null || !water.MayJump)
        {Observe("上岸起跳条件已变化",true);return false;}
        water.Audit.Begin(here,"起跳复核",true,true);
        if(!water.TryLeap(here,target,out var end))
        {ReportBank(water.Audit,"落点复核未通过");return false;}
        if(Vector3.DistanceSquared(end,target)>1.1f)
        {ReportBank(water.Audit,"实际落点偏离候选位置");return false;}
        if(!float.IsFinite(planningCost.Cost(here,end)) || risk.Cost(here,end)>plannedRisk.Cost(here,end)+.01f)
        {ReportBank(water.Audit,"方向受阻或威胁增加");return false;}
        ReportBank(water.Audit,"落点复核通过");
        takeoff=here;
        forward=Vector3.Normalize(Flat(end-here));
        landing=end;
        phaseAt=now;
        hop=Hop.Align;
        bankHop=true;
        level=false;
        Aim=end;
        Status="对准上岸跳跃方向";
        Observe(Status);
        return true;
    }

    private static Vector3 Flat(Vector3 v) => v with { Y=0 };

    private bool TryJump(Vector3 here,IRisk risk,long now,bool obstructed)
    {
        if(jumpScene==null || Mounted || preview || fixedPath || Mode!=TravelMode.Ground || terrain is not Terrain ground ||
           hop!=Hop.None || !obstructed && now<scanAfter || obstacles?.JumpFailedHere(here,now)==true ||
           Vector3.Distance(here,Goal)<=tolerance) return false;
        scanAfter=now+90;
        bankHop=false;
        // Compare the cost to the SAME downstream waypoint. A small bend
        // does not justify a jump. With no walking path, try toward the goal.
        Vector3 target=Goal;
        float best=.95f,walk=0;
        Vector3 last=here;
        bool shortcut=false;
        for(int i=index;i<Path.Count && i<index+10 && walk<22;i++)
        {
            var p=Path[i];
            walk+=Vector3.Distance(last,p);
            last=p;
            float direct=Flat(p-here).Length();
            if(direct<JumpGeometry.Reach || direct>10.5f || Math.Abs(p.Y-here.Y)>1.1f) continue;
            float saved=walk-direct;
            if(saved<=best) continue;
            best=saved;
            target=p;
            shortcut=true;
        }
        // A partial solution ending just before the obstacle would consume
        // the run-up. Probe while there is still room to clear it.
        if(!shortcut && !obstructed && (CompletePath.Count!=0 || index>=Path.Count ||
           Vector3.Distance(here,Path[^1])>JumpGeometry.Reach)) return false;
        if(!JumpGeometry.TryPlan(jumpScene,here,target,out var end) || risk.Cost(here,end)>.001f ||
            !float.IsFinite(planningCost.Cost(here,end))) return false;
        if(shortcut && (!ground.Clear(end,target,Mode) || risk.Cost(end,target)>.001f)) return false;

        takeoff=here;
        forward=Vector3.Normalize(Flat(end-here));
        landing=end;
        phaseAt=now;
        hop=Hop.Align;
        level=false;
        Aim=end;
        Status="对准起跳方向";
        Observe(shortcut?"跳跃候选可缩短绕行":"步行受阻，检查跳跃候选");
        return true;
    }

    // Observe real forward motion before committing. A movement request
    // alone does not establish either a running start or a successful jump.
    internal bool UpdateJump(IProbe? scene,bool airborne,Vector3 here,IRisk risk,long now)
    {
        jumpScene=airborne?null:scene;
        if(terrain is WaterSurface water) water.MayJump=jumpScene!=null && !preview && !fixedPath;
        if(hop==Hop.None) return false;
        long elapsed=now-phaseAt;
        var moved=Flat(here-takeoff);
        float along=Vector3.Dot(moved,forward);
        float drift=(moved-forward*along).Length();
        Aim=null;
        if(scene==null || elapsed<0 || drift>.65f || along<-.2f ||
           dropHop && hop==Hop.Align && (!AllowDrop || Mounted!=dropMounted))
            return ResumeWalk(false,here,risk,now);
        if(hop==Hop.Align)
        {
            if(airborne || elapsed>230 || drift>.15f || along>.66f)
                return ResumeWalk(false,here,risk,now);
            Aim=landing;
            if(elapsed<16 || (bankHop ? along<.085f && elapsed<70 : along<.085f)) return true;
            float speed=along*1000/elapsed;
            Vector3 verified;
            if(dropHop)
            {
                verified=landing;
                if(!DropGeometry.Check(scene,here,landing,EnteringWater,Mounted,out var reason))
                {
                    Observe("放弃跳落，"+reason,true);
                    return ResumeWalk(false,here,risk,now);
                }
                if(along<.90f*moved.Length() || !float.IsFinite(planningCost.Cost(here,landing)) ||
                    risk.Cost(here,landing)>.001f) return ResumeWalk(false,here,risk,now);
            }
            else if(bankHop)
            {
                var audit=((WaterSurface)terrain).Audit;
                audit.Begin(here,"起跳前",true,true);
                if(!JumpGeometry.TryShore(scene,here,landing,out verified,audit))
                {
                    ReportBank(audit,"弧线或落点变化");
                    return ResumeWalk(false,here,risk,now);
                }
                if(Vector3.DistanceSquared(verified,landing)>1.1f ||
                    !float.IsFinite(planningCost.Cost(here,verified)) ||
                    risk.Cost(here,verified)>plannedRisk.Cost(here,verified)+.01f)
                {
                    ReportBank(audit,"落点偏移、方向受阻或威胁增加");
                    return ResumeWalk(false,here,risk,now);
                }
                audit.Clear();
            }
            else if(speed is < 3.5f or > 8.5f || along<.95f*moved.Length() ||
               !JumpGeometry.TryPlan(scene,here,here+forward*5,out verified) || risk.Cost(here,verified)>.001f)
                return ResumeWalk(false,here,risk,now);
            takeoff=here;
            Aim=landing=verified;
            hop=Hop.Send;
            return true;
        }
        if(hop==Hop.Sent && airborne) hop=Hop.Air;
        if(dropHop && hop==Hop.Air) observedRise=Math.Max(observedRise,here.Y-takeoff.Y);
        if(hop==Hop.Sent && elapsed>380 || elapsed>(dropHop?3000:1900))
            return ResumeWalk(false,here,risk,now);
        if(dropHop && hop==Hop.Air && !airborne)
        {
            // Swimming and ground support may arrive a frame after Jumping clears.
            if(terrain is not Terrain ground || !ground.DryFooting(here))
            { Status="等待跳落位置确认";return true; }
            return ResumeWalk(!EnteringWater && Flat(here-landing).Length()<=1.55f &&
                Math.Abs(here.Y-landing.Y)<.55f,here,risk,now);
        }
        if(hop==Hop.Air && !airborne)
            return ResumeWalk(!bankHop && along>=JumpGeometry.Reach-.72f &&
                MathF.Abs(here.Y-landing.Y)<.55f && terrain.Clear(here,here+forward*.25f,Mode),here,risk,now);
        // Do not turn back to the landing marker on overshoot, or run
        // blindly into a gap while the client has not confirmed takeoff.
        float reach=bankHop || dropHop?Flat(landing-takeoff).Length():JumpGeometry.Reach;
        float release=dropHop ? (dropMounted ? .85f : .55f) : .14f;
        if(along<(hop==Hop.Air?reach-release:.42f)) Aim=landing;
        Status=hop==Hop.Air?"正在跳越，等待落地":"等待确认起跳";
        return true;
    }

    internal void JumpDispatched(bool accepted,Vector3 here,IRisk risk,long now)
    {
        if(!JumpRequested) return;
        var kind=bankHop?"上岸":!dropHop?"徒步":EnteringWater?"跳崖入水":landing.Y>takeoff.Y?"上方平台":"下方平台";
        Observe(accepted?$"已发出{kind}跳跃指令":$"{kind}跳跃指令未被接受",!accepted);
        if(!accepted) { ResumeWalk(false,here,risk,now); return; }
        phaseAt=now;
        hop=Hop.Sent;
        Status="已请求起跳";
    }

    private bool ResumeWalk(bool success,Vector3 here,IRisk risk,long now)
    {
        string result=success?"已确认落地":hop==Hop.Align?"起跳前复核未通过":
            hop==Hop.Sent?"未确认离地":"跳跃未按预期完成";
        if(dropHop && success)
            result=$"已确认平台落地，上升 {observedRise:F2} 米，距预期落点 {Flat(here-landing).Length():F1} 米";
        Observe(result,!success);
        hop=Hop.None;
        jumpScene=null;
        scanAfter=now+(success?1100:4000);
        if(dropHop) nextLedge=retryLedgeAt=scanAfter;
        if(success)
        {
            failures=stagnant=restarts=queries=0;
            localOnly=false;
        }
        else obstacles?.Report(takeoff,landing,bankHop?Obstruction.Shore:Obstruction.Jump,now);
        Refresh(here,risk,now);
        if(State==Phase.Active) Status=success?"已落地，重新接入路线":"跳跃未通过，改走其他路线";
        return false;
    }
}
