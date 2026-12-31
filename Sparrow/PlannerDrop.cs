using System.Numerics;

namespace Sparrow;

// The jump key starts a real game action. This model only checks a candidate
// against collision. Recheck the same pad from the actual takeoff position.
internal static class DropGeometry
{
    private static readonly Vector3 Up=Vector3.UnitY;
    internal static float Reach(bool mounted,bool rising=false) =>
        rising ? (mounted?5.8f:3.55f) : (mounted?7.4f:4.65f);

    internal static bool Check(IProbe scene,Vector3 from,Vector3 end,bool water,bool mounted,out string reason)
    {
        reason="跳落距离或高差不符";
        var delta=(end-from) with {Y=0};
        float distance=delta.Length();
        var surface=water?end+Up*.60f:end;
        float drop=from.Y-surface.Y;
        float reach=Reach(mounted,drop<0);
        if(!float.IsFinite(distance+drop) || drop is < -1.15f or >30 ||
            Math.Abs(drop)<.75f || water && drop<0 || distance<reach-1 || distance>reach+.3f) return false;
        var terrain=new Terrain(scene);
        var dir=delta/distance;
        var side=Vector3.Cross(dir,Up)*.3f;
        bool Clear(Vector3 p,Vector3 axis,float length) =>
            scene.Cast(p,axis,length,out var hit) && hit==null;
        reason="起跳位置缺少支撑";
        if(!terrain.DryFooting(from)) return false;
        reason="落点可直接步行或地形未确认";
        if(!terrain.BlockedEdge(from,end,out _)) return false;

        // A short release before contact leaves room for horizontal inertia.
        // For high falls check the descent above the pad as well as the arc.
        float flight=.42f+MathF.Sqrt(.42f*.42f+drop/10);
        float moving=MathF.Min(flight,distance/(mounted?10f:6f));
        int steps=Math.Max(12,(int)MathF.Ceiling(flight*14));
        for(int lane=-1;lane<=1;lane++)
        {
            var offset=side*lane;
            var start=from+offset;
            reason="起跳位置过窄或上方受阻";
            if(!terrain.DryFooting(start) || !Clear(start+Up*.10f,Up,1.8f)) return false;
            reason=water?"跳落范围缺少连续泳层":"跳落平台过窄或悬空";
            for(int k=-2;k<=(mounted?4:3);k++)
            {
                var pad=end+offset+dir*(.36f*k);
                if(water ? !terrain.SwimPlane(pad,out _) : !terrain.DryFooting(pad)) return false;
                if(!Clear(pad+Up*(water?.71f:.14f),Up,1.8f)) return false;
            }
            reason="跳落缓冲区被挡";
            if(!terrain.TryStep(end+offset-dir*.72f,end+offset+dir*(mounted?1.44f:1.08f),
                water?TravelMode.Dive:TravelMode.Ground,out _)) return false;
            var previous=start;
            reason="跳落弧线被挡";
            for(int i=1;i<=steps;i++)
            {
                float t=flight*i/steps;
                var feet=start+delta*Math.Min(1,t/moving)+Up*(t*(8.4f-10*t));
                var span=feet-previous;
                float length=span.Length();
                if(length>.0001f)
                {
                    var axis=span/length;
                    if(!Clear(previous+Up*.10f,axis,length) || !Clear(previous+Up*.83f,axis,length) ||
                        !Clear(previous+Up*1.75f,axis,length)) return false;
                }
                if(!Clear(feet+Up*.10f,Up,1.8f)) return false;
                previous=feet;
            }
        }
        reason="";
        return true;
    }
}

internal sealed partial class RouteSession
{
    internal bool AllowDrop {get;set;}
    internal bool Mounted {get;set;}
    internal bool DropJump => dropHop && JumpActive;
    private bool dropHop,dropMounted,checkInlet;
    private float observedRise;
    private long nextLedge,retryLedgeAt;
    private bool CanDrop(Vector3 from,long now) => AllowDrop && jumpScene!=null && !preview && !fixedPath &&
        Mode==TravelMode.Ground && terrain is Terrain && !JumpActive && now>=retryLedgeAt &&
        obstacles?.JumpFailedHere(from,now)!=true;

    private void StartDrop(Vector3 here,Vector3 target,long now)
    {
        DropArea();
        planner=ahead=null;
        Path=[target];
        index=0;
        checkedIndex=-1;
        takeoff=here;
        forward=Vector3.Normalize(Flat(target-here));
        landing=target;
        phaseAt=now;
        hop=Hop.Align;
        bankHop=level=false;
        dropHop=true;
        dropMounted=Mounted;
        observedRise=0;
        Aim=target;
        Status=EnteringWater?"对准跳崖入水方向":target.Y>here.Y?"对准上方平台":"对准下方平台";
        float delta=target.Y+(EnteringWater ? .60f : 0)-here.Y;
        Observe($"{Status}，高差 {delta:+0.00;-0.00;0} 米，水平 {Flat(target-here).Length():F2} 米");
    }

    // Check along the goal bearing while there is still room for takeoff.
    // A water landing must go through the existing swim/exit search first.
    private bool CheckLedge(Vector3 here,IRisk risk,long now)
    {
        if(checkInlet)
        {
            if(CheckCrossing(here,risk,now,true)) return true;
            checkInlet=false;
        }
        if(now<nextLedge || Math.Abs(here.Y-Goal.Y)<.75f || !CanDrop(here,now) || terrain is not Terrain dry) return false;
        nextLedge=now+150;
        var offset=Flat(Goal-here);
        float distance=offset.Length();
        if(distance<1 || !float.IsFinite(distance)) return false;
        var dir=offset/distance;
        bool rising=Goal.Y>here.Y;
        var ahead=here+dir*DropGeometry.Reach(Mounted,rising);
        if(!jumpScene!.Support(ahead+Vector3.UnitY*(rising?1.4f:.83f),32,out var hit,out bool wet) ||
            hit is not {} end || (rising ? end.Y-here.Y is <.75f or >1.15f : here.Y-end.Y is <.75f or >30)) return false;
        if(wet)
        {
            if(rising || !AllowWaterEntry || !dry.WaterAt(Goal) || !dry.SwimPlane(end-Vector3.UnitY*.6f,out _) ||
               !dry.Inlet(here+dir*(Mounted?4.6f:2.85f),out _,out _)) return false;
            if(checkedWater && Vector3.DistanceSquared(here,lastSurvey)<4) return false;
            if(crossing!=null && Vector3.DistanceSquared(here,lastSurvey)>1)
            {
                CloseBankReport("已靠近岸沿，从实际位置复查");
                ResetCrossing();
            }
            checkedWater=false;
            bool probing=CheckCrossing(here,risk,now,true);
            checkInlet=probing && !EnteringWater;
            return probing;
        }
        if(Vector3.Distance(end,Goal)+.5f>=Vector3.Distance(here,Goal) ||
           risk.Cost(here,end)>.001f || planningCost.Cost(here,end)>.001f ||
           !DropGeometry.Check(jumpScene,here,end,false,Mounted,out _)) return false;
        // A lower isolated roof is not a shortcut. Require a usable connection
        // from the landing to the destination or to the remaining route.
        if(!dry.GroundLine(end,Goal,out _) && crossingMap?.Connected(end,Goal)!=true)
        {
            bool rejoins=false;
            for(int i=index;i<Math.Min(Path.Count,index+12);i++)
                if(Vector3.DistanceSquared(end,Path[i])<64 && Vector3.Distance(Path[i],Goal)<Vector3.Distance(here,Goal) &&
                    dry.GroundLine(end,Path[i],out _)) { rejoins=true;break; }
            if(!rejoins) return false;
        }
        StartDrop(here,end,now);
        return true;
    }
}
