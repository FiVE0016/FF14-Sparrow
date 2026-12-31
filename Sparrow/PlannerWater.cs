using System.Diagnostics;
using System.Numerics;

namespace Sparrow;

internal sealed partial class RouteSession
{
    private IEnumerator<byte>? crossing;
    private bool checkedWater,jumpEntry;
    private Vector3 lastSurvey;
    private Vector3? entry;
    private Vector3 entryLip,entryFirst,entryDirection;
    private float entryDepth;
    private long entryAt;
    private AtlasMesh? crossingMap;
    private Planner? swimPlan;
    private readonly ShoreAudit entryAudit=new();
    private readonly Queue<string> bankNotes=[];
    internal bool EnteringWater => entry!=null;

    internal string? NextBankNote() => bankNotes.TryDequeue(out var line)?line:null;
    private void ReportBank(ShoreAudit? audit,string outcome)
    {
        if(audit?.Active!=true) return;
        var text=audit.Summary(outcome);
        Observe(text.Length>275?text[..275]:text);
        if(bankNotes.Count<48)
        {
            bankNotes.Enqueue(text);
            foreach(var item in audit.Examples()) bankNotes.Enqueue(item);
        }
        audit.Clear();
    }
    internal void CloseBankReport(string outcome)
    {
        ReportBank(planner?.Surface?.Audit,outcome);
        ReportBank(swimPlan?.Surface?.Audit,outcome);
        ReportBank(entryAudit,outcome);
    }

    private void ResetCrossing()
    {
        crossing?.Dispose();
        crossing=null;
        checkedWater=checkInlet=jumpEntry=false;
        entry=null;
        swimPlan=null;
    }

    // Both a visible drop toward a water goal and a failed ground search
    // use the same incremental swim/exit validation.
    private bool CheckCrossing(Vector3 here,IRisk risk,long now,bool done)
    {
        if(checkedWater || Mode!=TravelMode.Ground || fixedPath || preview ||
           terrain is not Terrain dry || !AllowWaterEntry) return false;
        if(crossing==null)
        {
            lastSurvey=here;
            crossing=Crossings(dry,here,CanDrop(here,now)).GetEnumerator();
        }
        long tick=Stopwatch.GetTimestamp();
        for(int n=0;n<(done?110:40);n++)
        {
            if(!crossing.MoveNext())
            {
                crossing.Dispose();
                crossing=null;
                checkedWater=true;
                if(entry is not {} start)
                {
                    ReportBank(entryAudit,"未找到可用入水点");
                    return false;
                }
                bool valid=jumpEntry
                    ? CanDrop(here,now) && DropGeometry.Check(jumpScene!,here,start,true,Mounted,out _)
                    : dry.GroundLine(here,entryLip,out _) &&
                      dry.EntryLane(entryLip,entryFirst,entryDirection,entryAudit,out var check) &&
                      Vector3.DistanceSquared(check,start)<=.1f;
                if(!valid || risk.Cost(here,start)>.001f ||
                    !float.IsFinite(planningCost.Cost(here,start)))
                {
                    entryAudit.Reject("入口复核失败",start);
                    ReportBank(entryAudit,"放弃该入口");
                    entry=null;swimPlan=null;jumpEntry=false;return false;
                }
                ReportBank(entryAudit,$"{(jumpEntry?"跳落入口":"步行入口")}和泳道已核实，距泳层 {entryDepth:F2} 米");
                DropArea();
                planner=ahead=null;
                entryAt=now;
                Path=[start];
                index=0;
                level=false;
                Observe("已核实入水点、连续泳道和水中目标或可用出口");
                return EnterWater(here,risk,now);
            }
            if(Stopwatch.GetElapsedTime(tick).TotalMilliseconds>=(done?1.2:.42)) break;
        }
        if(done) Status="检查水域和对岸落脚点";
        return done;
    }

    internal bool AllowWaterEntry { get; set; }
    private bool EnterWater(Vector3 here,IRisk risk,long now)
    {
        if(entry is not {} target) return false;
        if(!AllowWaterEntry || now-entryAt>2400+MathF.Sqrt(entryDepth)*400 || risk.Cost(here,target)>.001f ||
           terrain is not Terrain dry || !dry.SwimPlane(target,out _))
        {
            obstacles?.Report(origin,target,Obstruction.WaterEntry,now);
            Observe("未能确认进入泳道，改查其他路线",true);
            Refresh(here,risk,now);
            return true;
        }
        if(jumpEntry)
        {
            StartDrop(here,target,now);
            return true;
        }
        Status="进入已核实的泳道";
        Aim=target;
        return true;
    }

    private IEnumerable<byte> Crossings(Terrain dry,Vector3 from,bool allowJump)
    {
        var delta=Flat(Goal-from);
        float distance=delta.Length();
        if(distance<1 || !float.IsFinite(distance)) yield break;
        var heading=delta/distance;
        Vector3? last=null;
        foreach(float turn in new float[]{0,.31f,-.31f,.66f,-.66f,1.05f,-1.05f,1.4f,-1.4f})
        {
            var dir=Vector3.Transform(heading,Quaternion.CreateFromAxisAngle(Vector3.UnitY,turn));
            var approach=from;
            for(int i=1;i<=12;i++)
            {
                yield return 0;
                var near=approach+dir*.48f;
                if(!dry.Inlet(near,out var feet,out var sheetOnly))
                {
                    if(!sheetOnly && dry.TryStep(approach,near,TravelMode.Ground,out var next))
                    { approach=next; continue; }
                    // A steep sliver of rock at the waterline can sit between
                    // the last normal stride and the first paired swim sheet.
                    bool found=false;
                    for(int k=1;k<=4;k++)
                    {
                        yield return 0;
                        if(dry.Inlet(near+dir*(k*.36f),out feet,out var single))
                        { found=true;break; }
                        sheetOnly|=single;
                    }
                    if(!found && allowJump && dry.Inlet(from+dir*DropGeometry.Reach(Mounted),out var far,out _))
                    {found=true;feet=far;}
                    if(!found)
                    {
                        if(sheetOnly)
                        {
                            if(!entryAudit.Active) entryAudit.BeginEntry(from);
                            entryAudit.Reject("水面缺少配对泳层",near);
                        }
                        break;
                    }
                }
                if(!entryAudit.Active) entryAudit.BeginEntry(from);
                Vector3 first=default;
                bool leap=false;
                if(allowJump && jumpScene!=null && from.Y-feet.Y>=1.35f)
                {
                    yield return 0;
                    var pad=from+dir*DropGeometry.Reach(Mounted);
                    if(dry.Inlet(pad,out first,out _))
                    {
                        leap=DropGeometry.Check(jumpScene,from,first,true,Mounted,out var reason);
                        if(!leap) entryAudit.Reject(reason,first);
                    }
                    else entryAudit.Reject("跳程内没有配对泳层",pad);
                }
                if(!leap && (Flat(feet-approach).Length()>2 ||
                    !dry.EntryLane(approach,feet,dir,entryAudit,out first))) break;
                var water=new WaterSurface(dry,first.Y,crossingMap){MayJump=true};
                if(last is {} prior && Vector3.DistanceSquared(first,prior)<1.44f) break;
                if(planningCost.Cost(from,first)>.001f)
                {entryAudit.Reject("入口受阻或有威胁",first);break;}
                last=first;
                var costs=obstacles?.Apply(plannedRisk,plannedAt,true)??plannedRisk;
                swimPlan=new Planner(first,Goal,Mode,tolerance,water,costs)
                    {WaterStage="预查泳道",Survey=true};
                while(!swimPlan.Advance(1)) yield return 0;
                if(swimPlan.Landing || swimPlan.Reached)
                {
                    ReportBank(water.Audit,swimPlan.JumpExit?"找到跳跃出口":swimPlan.Landing?"找到步行出口":"水中可达");
                    entryLip=approach;
                    entryFirst=feet;
                    entryDirection=dir;
                    entryDepth=Math.Max(0,(leap?from:approach).Y-first.Y);
                    jumpEntry=leap;
                    entry=first;
                    yield break;
                }
                ReportBank(water.Audit,"此入口未连到目标或岸点");
                swimPlan=null;
                break;
            }
        }
    }
}
