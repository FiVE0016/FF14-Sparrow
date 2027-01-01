using System.Numerics;
using Dalamud.Game.ClientState.Conditions;

namespace Sparrow;

public sealed partial class Plugin
{
    private ReplayArchive? archive;
    private RouteSession? recordedLeg;
    private ReplayRecorder? recording;
    private SceneState recordedScene;
    private int recordedFlights;
    private float? recordedFloor;
    private long floorDue;
#if JOURNAL
    private long axesDue;
    partial void FlushDriveMotion(bool recording);
#endif
    private bool replayMode => panel == Panel.Review;
    private bool archiveUnavailable;
    private string? recorderWarning;
    private Task<ReplayTape[]>? reading;
    private long playAt;

    private ReplayArchive? OpenArchive()
    {
        if(archiveUnavailable) return null;
        try
        {
            return archive??=new ReplayArchive(Path.Combine(pi.GetPluginConfigDirectory(),"Replay"));
        }
        catch
        {
            archiveUnavailable=true;
            recorderWarning="回放目录不可用";
            return null;
        }
    }

    private void OpenReplay()
    {
        panel=Panel.Review;
        playAt=0;
        try
        {
            var store=OpenArchive();
            if(store==null) return;
            if(recording is {Any:true}) store.Save(recording.Snapshot("记录中"));
            reading=store.LoadAsync();
        }
        catch { recorderWarning="暂时无法打开回放"; }
    }

    // An observer must never send movement, restart a ticket or let a
    // recording error propagate to Update / Finish.
    private void RecordRoute(Phase? end=null,string reason="")
    {
        try
        {
#if JOURNAL
            // Keep drive evidence independent of the replay archive. In particular
            // PvP short legs carry a navigation ticket but have no position tape.
            FlushDriveMotion(settings.RecordRoutes && !preview && (JourneyJournal.Active || personal != null) &&
                JourneyJournal.Enabled);
#endif
            if(!settings.RecordRoutes || archiveUnavailable || preview || shortPvp || route is not {} leg ||
                end==null && leg.State!=Phase.Active) return;
            var now=Environment.TickCount64;
            var store=OpenArchive();
            if(store==null) return;
            if(!ReferenceEquals(recordedLeg,leg) || recording is {Full:true})
            {
                if(recording is {Any:true}) store.Save(recording.Snapshot("分段保存"));
                recordedLeg=leg;
                recording=null;
                floorDue=0;
                recordedFloor=null;
            }
#if JOURNAL
            if(recording==null && !JourneyJournal.Active)
                JourneyJournal.Navigation(ticket,"记录中途开启");
#endif
            recording??=new ReplayRecorder(zone,(external?"联动":"自主")+
                (directSlide?"滑道":boundGround?"指定路段":trip is {Crossing:true}?"跨区出口":
                 trip is {Flag:true}?"旗标":"导航"),now);
            Motion state=Motion.None;
            if(drive.Driving) state|=Motion.Steering;
            if(leg.Exposed) state|=Motion.Risk;
            if(directSlide) state|=Motion.Slide;
            if(boundGround) state|=Motion.Fixed;
            if(recordedScene!=SceneState.Ready || waitingForScene) state|=Motion.Loading;
            if(flags[ConditionFlag.Jumping] || flags[ConditionFlag.Jumping61]) state|=Motion.Jump;
            if(flags[ConditionFlag.Swimming]) state|=Motion.Swim;
            if(flags[ConditionFlag.Diving]) state|=Motion.Dive;
            if(flags[ConditionFlag.InFlight]) state|=Motion.Fly;
            if(flags[ConditionFlag.Mounted]) state|=Motion.Mount;
            if(flags[ConditionFlag.InCombat]) state|=Motion.Combat;
            if(drive.FlightJumpCount!=recordedFlights)
            {
                recordedFlights=drive.FlightJumpCount;
                if(leg.Mode==TravelMode.Flight) leg.Observe("骑乘起飞指令已发出");
            }
            if(now>=floorDue)
            {
                // A lookup in the existing mesh only. Never repeat a live raycast.
                recordedFloor=atlasZone==zone?atlas?.Project(position,1.5f)?.Y:null;
                floorDue=now+200;
            }
            if(end!=null)
            {
                leg.Observe(reason,end==Phase.Failed);
                leg.CloseBankReport(reason);
            }
            var plan=leg.CompletePath.Count!=0?leg.CompletePath:leg.Path;
            string mode=leg.Mode switch { TravelMode.Flight=>"飞行",TravelMode.Dive=>"潜水",
                _ when surface=>flags[ConditionFlag.Swimming]?"游泳":"水面（地形推断）",_=>"地面" };
            recording.InputSource=drive.ConsumeSource(out bool manualJump,end!=null);
            // A physical press is evidence of intent, not proof of lift-off.
            var note=leg.Observation;
            if(manualJump) note=note.Length==0?"玩家按下跳跃键":"玩家按下跳跃键 · "+note;
#if JOURNAL
            if(now>=axesDue || !recording.Any || leg.Issue || recording.Latest.Flags!=state ||
                recording.Latest.Source!=recording.InputSource || end!=null)
            {
                recording.Inputs=drive.AxisObservation(now);
                axesDue=now+90;
            }
            recording.Footing=leg.Footing;
#endif
            bool sampled=recording.Sample(now,position,leg.Goal,directSlide?leg.Goal:leg.Aim,plan,
                leg.CompletePath.Count!=0?leg.CompleteIndex:leg.Index,mode,state,
                waitingForScene?"等待地形":leg.Status,note,leg.Issue,
                leg.ExpectedLanding,leg.BlockedAt,recordedFloor,leg.Replans,risk.LiveCount,end!=null);
#if JOURNAL
            if(sampled && JourneyJournal.Enabled)
            {
                var frame=recording.Latest;
                if(frame.Ms==0) JourneyJournal.Tape(recording.Id);
                while(leg.NextBankNote() is {} bank)
                    JourneyJournal.Note("岸点复核",bank,source:"SPARROW");
                JourneyJournal.Frame(zone,position,frame.Status,frame.Aim,source:frame.Source);
                if(frame.Event.Length!=0 && frame.Event!="切换路点")
                    JourneyJournal.Note(frame.Alert?"导航异常":"导航事件",frame.Event,frame.Alert,
                        source:frame.Source is "玩家输入" or "混合输入" || frame.Event.Contains("来源未明") ? frame.Source : "SPARROW");
            }
#endif
            leg.Observation="";
            leg.Issue=false;
            leg.BlockedAt=null;
            if(recording.Any && (end!=null || recording.Due(now)))
            {
                var tape=recording.Snapshot(end switch
                {
                    Phase.Cancelled=>"取消或让出", Phase.Arrived=>"到达",Phase.Failed=>"受阻",_=>"记录中"
                });
                store.Save(tape);
            }
        }
        catch
        {
            recorderWarning="本段记录不完整，导航继续";
        }
        finally
        {
            if(end!=null || !settings.RecordRoutes)
            {
                recordedLeg=null;
                recording=null;
            }
            if(!settings.RecordRoutes && route is {} off)
            {
                off.Observation="";
                off.Issue=false;
                off.BlockedAt=null;
                recordedFlights=drive.FlightJumpCount;
            }
        }
    }
}
