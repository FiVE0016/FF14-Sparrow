using System.Numerics;

namespace Sparrow;

internal sealed partial class RouteSession
{
    private CancellationTokenSource? planning;
    private Task<AtlasMesh.Connection>? pendingArea;
    private Planner? joining;
    private Vector3[] remainder=[];
    private long areaStarted;
    private Vector3 areaStart;
    private int queries,totalQueries,repairIndex;
    private bool guided,localOnly,repairing;
    internal int Repairs {get;private set;}
    private string? notice;
    internal int AtlasReplans=>Math.Max(0,totalQueries-1);
    internal IReadOnlyList<Vector3> CompletePath {get;private set;}=[];
    internal int CompleteIndex=>repairing?repairIndex:ReferenceEquals(CompletePath,Path)?index:0;
    internal string? TakeNotice()
    {
        string? text=notice;
        notice=null;
        return text;
    }

    // Work on an immutable mesh and threat snapshot only. No worker owns a
    // game input. A cancelled request cannot later replace a newer path.
    internal void Offer(AtlasMesh mesh,Vector3 here,IRisk risk,long now)
    {
        crossingMap=mesh;
        if(fixedPath || State!=Phase.Active || Mode!=TravelMode.Ground || terrain is WaterSurface || entry!=null || JumpActive ||
            guided || joining!=null || pendingArea!=null || localOnly || queries>=3 || Vector3.Distance(here,Goal)<8) return;
        var goal=Goal;
        float radius=tolerance;
        var cost=Cost(risk,now);
        Func<Vector3,Vector3,float>? penalty=cost==ThreatMap.Empty?null:cost.Cost;
        areaStart=here;
        areaStarted=now;
        queries++;
        totalQueries++;
        planning=new();
        var token=planning.Token;
        pendingArea=Task.Run(()=>mesh.PlanRoad(here,goal,radius,token,penalty),token);
    }

    private void DropArea(bool keepPreview=false)
    {
        pendingArea=null;
        joining=null;
        repairing=false;
        remainder=[];
        if(planning!=null) {planning.Cancel();planning.Dispose();planning=null;}
        guided=false;
        if(!keepPreview) CompletePath=[];
    }

    // Keep the long route past the obstruction. Only rebuild the short
    // approach to a later waypoint, using current collision and threat data.
    private bool BeginRepair(Vector3 here,IRisk risk,long now)
    {
        if(!guided || preview || fixedPath || terrain is not Terrain || index+1>=Path.Count) return false;
        int resume=-1;
        float along=0;
        var prev=here;
        for(int i=index;i<Path.Count && along<18;i++)
        {
            var p=Path[i];
            along+=Vector3.Distance(prev,p);
            prev=p;
            if(i==index || Vector3.DistanceSquared(here,p)<3*3 || Math.Abs(p.Y-here.Y)>5) continue;
            resume=i;
            if(along>=9) break;
        }
        if(resume<0) return false;
        var tail=Path.Skip(resume).ToArray();
        var original=CompletePath;
        repairIndex=CompleteIndex;
        Refresh(here,risk,now);
        if(State!=Phase.Active) return true;
        CompletePath=original;
        remainder=tail;
        areaStart=here;
        areaStarted=now;
        repairing=true;
        joining=new(here,tail[0],TravelMode.Ground,.38f,terrain,Cost(risk,now));
        Status="现场绕过障碍，保留后续路线";
        return true;
    }

    private bool UseArea(Vector3 here,IRisk risk,long now)
    {
        if(joining is { } entry)
        {
            if(Vector3.DistanceSquared(here,areaStart)>1 || now-areaStarted>4600)
            {
                DropArea();localOnly=true;
                notice="接入道路时位置变化或超时，按现场复核";
                return false;
            }
            long tick=System.Diagnostics.Stopwatch.GetTimestamp();
            // A static road entrance can be on a different height from the
            // live pavement. Give the original search a share of this frame
            // instead of making it wait for the entire approach timeout.
            bool race=now-areaStarted>=160 && planner!=null;
            if(race)
            {
                for(int n=0;n<56;n++)
                {
                    if(planner!.Advance(1))
                    {
                        if(planner.Path.Count==0) break;
                        DropArea();
                        localOnly=true;
                        notice="现场路线先通过核实，沿已检查的路段出发";
                        return false;
                    }
                    if(System.Diagnostics.Stopwatch.GetElapsedTime(tick).TotalMilliseconds>=.48) break;
                }
            }
            for(int n=0;n<(race?72:128);n++)
            {
                if(entry.Advance(1))
                {
                    if(!entry.Reached || entry.Path.Count==0)
                    {
                        DropArea();localOnly=true;
                        notice="接入主路的短途未通过现场校验，改用局部选路";
                        return false;
                    }
                    bool patch=repairing;
                    var path=entry.Path.Prepend(areaStart).Concat(remainder.Skip(1)).ToArray();
                    DropArea();
                    var done=Adopt(path,here,risk,now);
                    if(patch && guided)
                    {
                        Repairs++;
                        notice=$"已规划绕行并接回原路线 · 距终点 {Vector3.Distance(here,Goal):F0} 米";
                    }
                    return done;
                }
                if(System.Diagnostics.Stopwatch.GetElapsedTime(tick).TotalMilliseconds>=1.1) break;
            }
            Status=repairing?"现场绕过障碍，保留后续路线":"核对进入主路的走法";
            return true;
        }
        if(pendingArea is not { } work) return false;
        if(!work.IsCompleted)
        {
            if(now-areaStarted>1800)
            {
                DropArea();
                localOnly=true;
                notice="整区计算超时，继续局部选路";
                return false;
            }
            if(planner==null) return false;
            Status="正在规划本区完整路线";
            return true;
        }
        var route=work.IsCompletedSuccessfully?work.Result:new AtlasMesh.Connection([],
            work.IsFaulted?"整区计算异常":"已撤销计算");
        var solved=route.Path;
        if(work.IsFaulted) _=work.Exception;
        DropArea();
        if(Vector3.DistanceSquared(here,areaStart)>2.25f) return false;
        if(solved.Length<2)
        {
            localOnly=true;
            notice=route.Reason+"，继续现场选路";
            return false;
        }
        if(route.Join || Vector3.DistanceSquared(here,solved[0])>1.4f*1.4f)
        {
            areaStart=here;
            areaStarted=now;
            remainder=solved;
            joining=new Planner(here,solved[0],TravelMode.Ground,.48f,terrain,Cost(risk,now));
            notice=route.Reason+"，现场接入附近道路";
            return true;
        }
        return Adopt(solved,here,risk,now);
    }

    private bool Adopt(Vector3[] solved,Vector3 here,IRisk risk,long now)
    {
        bool complete=Vector3.Distance(solved[^1],Goal)<=tolerance;
        float direct=Vector3.Distance(here,Goal);
        if(direct<25)
        {
            float length=0;
            for(int i=1;i<solved.Length;i++) length+=Vector3.Distance(solved[i-1],solved[i]);
            if(length>direct*3)
            {
                // Check short yard entrances in the live scene before
                // committing to a long loop around the same block.
                localOnly=true;
                notice="近处静态绕行过长，先按现场地形选路";
                return false;
            }
        }
        // Never trade an unverified stream of short segments for a label
        // saying the target was reached. The original goal stays authoritative.
        Path=solved;
        int begin=Vector3.DistanceSquared(here,solved[0])<=.70f*.70f?1:0;
        index=begin;
        CompletePath=complete?solved:[];
        guided=true;
        planner=ahead=null;
        prepared=false;
        aheadRisk=null;
        checkedIndex=-1;
        plannedRisk=risk;
        planningCost=Cost(risk,now);
        origin=here;
        lastProgress=plannedAt=now;
        closest=float.PositiveInfinity;
        sampledAt=priorAt=-1;
        notice=complete?$"已规划本区全程，共 {Path.Count} 点":$"已规划至目标附近，共 {Path.Count} 点，末段现场核实";
        if(preview)
        {
            Exposed=Exposure(here,risk,float.PositiveInfinity)>.001f;
            ReadyPreview=true;
            End(Phase.Cancelled,(complete?"本区全程预览":"仅预览至附近")+
                (Exposed?" · 路线仍有引怪风险":" · 静态地形"));
            return true;
        }
        return false;
    }
}
