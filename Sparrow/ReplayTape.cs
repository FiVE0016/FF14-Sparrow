using System.Numerics;

namespace Sparrow;

[Flags]
internal enum Motion
{
    None=0, Steering=1, Jump=2, Swim=4, Dive=8, Fly=16, Mount=32,
    Combat=64, Loading=128, Risk=256, Slide=512, Fixed=1024
}

internal sealed record ReplayFrame(int Ms,Vector3 Position,Vector3 Goal,Vector3? Aim,
    int Plan,int Next,string Mode,Motion Flags,string Status,string Event,bool Alert,
    Vector3? Landing,Vector3? Block,float? GroundY,int Replans,int Threats,string Source="");

internal sealed record ReplayTape(string Id,long UtcMs,uint Zone,string Source,string Result,bool Fault,
    ReplayFrame[] Frames,Vector3[][] Plans,int Format=1)
{
    internal bool Usable()
    {
        static bool Point(Vector3 p)=>p.LengthSquared()<1_000_000_000f;
        if(Format!=1 || Id==null || !Guid.TryParseExact(Id,"N",out _) || UtcMs is <0 or >253402300799999 ||
            Source is not { Length: <=64 } || Result is not { Length: <=300 } ||
            Frames is not {Length: >0 and <=3100} || Plans is not {Length: <=3100}) return false;
        int last=-1,points=0;
        foreach(var path in Plans)
        {
            if(path==null || (points+=path.Length)>40000 || !path.All(Point)) return false;
        }
        foreach(var f in Frames)
        {
            if(f==null || f.Ms<last || f.Ms<0 || f.Ms>86400000 || !Point(f.Position) || !Point(f.Goal) ||
                f.Aim is {} a && !Point(a) || f.Landing is {} l && !Point(l) || f.Block is {} b && !Point(b) ||
                f.Plan< -1 || f.Plan>=Plans.Length || f.Next<0 || f.Plan>=0 && f.Next>Plans[f.Plan].Length ||
                f.Mode is not {Length: <=32} || f.Status is not {Length: <=300} || f.Event is not {Length: <=512} ||
                f.Source is {Length: >32})
                return false;
            last=f.Ms;
        }
        return true;
    }

    internal int At(int ms)
    {
        int lo=0,hi=Frames.Length;
        while(lo+1<hi)
        {
            int mid=(lo+hi)/2;
            if(Frames[mid].Ms<=ms) lo=mid; else hi=mid;
        }
        return lo;
    }

    internal int Find(int start,int step,bool alertsOnly)
    {
        if(step is not (1 or -1)) return -1;
        for(int i=start;i>=0 && i<Frames.Length;i+=step)
            if(alertsOnly?Frames[i].Alert:Frames[i].Event.Length!=0) return i;
        return -1;
    }
}

// No input, terrain queries or game references. Immutable snapshots can
// be saved in the background even while the next frame is collected.
internal sealed class ReplayRecorder(uint zone,string source,long start)
{
    private readonly string id=Guid.NewGuid().ToString("N");
    private readonly long utc=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private readonly List<ReplayFrame> frames=[];
    private readonly List<Vector3[]> plans=[];
    private IReadOnlyList<Vector3>? previousPlan;
    private Vector3? expected;
    private Vector3 lastMove;
    private int points,stationarySince,checkpoint;
    private bool stalled,fault;
    private int path=-1;
    internal bool Full=>frames.Count>=3000 || points>=32000;
    internal bool Any=>frames.Count>0;
    internal string Id=>id;
    internal ReplayFrame Latest=>frames[^1];
    internal string InputSource="";
#if JOURNAL
    internal string Inputs="";
    internal string Footing="";
#endif
    internal bool Due(long now)=>now-start>=checkpoint+15000;
    internal bool Sample(long now,Vector3 position,Vector3 goal,Vector3? aim,
        IReadOnlyList<Vector3> plan,int next,string mode,Motion flags,string status,string note,
        bool alert,Vector3? landing,Vector3? block,float? groundY,int replans,int threats,bool force=false)
    {
        if(!float.IsFinite(position.LengthSquared()) || !float.IsFinite(goal.LengthSquared())) return false;
        var prior=Any?frames[^1]:null;
        int ms=(int)Math.Clamp(now-start,prior?.Ms??0,86400000);
        bool changed=!ReferenceEquals(plan,previousPlan);
        if(!force && prior!=null && ms-prior.Ms<100 && !changed && prior.Flags==flags && prior.Source==InputSource &&
           note.Length==0 && replans==prior.Replans && prior.Landing==landing && prior.Next==next) return false;

        string text="";
        void Mark(string entry,bool important=false)
        {
            if(entry.Length==0) return;
            text=text.Length==0?entry:text+" · "+entry;
            alert|=important;
        }
        if(changed)
        {
            previousPlan=plan;
            path=-1;
            if(plan.Count>0 && plan.Count<=4096)
            {
                path=plans.Count;
                plans.Add(plan.ToArray());
                points+=plan.Count;
                Mark($"规划 {plan.Count} 点");
            }
        }
        if(prior==null) Mark("开始记录");
        else
        {
            bool Enter(Motion m)=>(flags&m)!=0 && (prior.Flags&m)==0;
            bool Leave(Motion m)=>(flags&m)==0 && (prior.Flags&m)!=0;
            if(Enter(Motion.Loading)) Mark("等待地形加载");
            if(Leave(Motion.Loading)) Mark("地形恢复");
            if(Enter(Motion.Swim|Motion.Dive)) Mark("进入水中",true);
            if(Leave(Motion.Swim|Motion.Dive)) Mark("离开水面或潜水层");
            if(Enter(Motion.Jump)) Mark("角色离地");
            if(Leave(Motion.Jump))
            {
                if(expected is {} to)
                    Mark($"跳跃状态结束，距预计落点 {Vector3.Distance(to,position):F1} 米");
                else Mark("跳跃状态结束");
            }
            if(Enter(Motion.Fly)) Mark("进入飞行");
            if(Leave(Motion.Fly)) Mark("退出飞行");
            if(Enter(Motion.Steering)) Mark("开始引导");
            if(Leave(Motion.Steering)) Mark("暂停引导");
            if(prior.Replans!=replans) Mark($"重规划 {replans} 次",true);
            if(prior.Next!=next && !changed && aim!=null) Mark("切换路点");
            if((flags&(Motion.Dive|Motion.Fly|Motion.Slide))==0)
            {
                for(int i=frames.Count-1;i>=0 && ms-frames[i].Ms<=400;i--)
                {
                    var old=frames[i];
                    if(old.Alert && old.Event.Contains("快速下降")) break;
                    if(old.Position.Y-position.Y>1.65f) {Mark("高度快速下降",true);break;}
                }
            }
        }
        if(prior==null || (flags&Motion.Steering)==0 || Vector3.DistanceSquared(position,lastMove)>.25f)
        { lastMove=position;stationarySince=ms;stalled=false; }
        else if(!stalled && ms-stationarySince>=2200) { Mark("引导中持续无位移",true);stalled=true; }
        if(landing!=null) expected=landing;
        Mark(note);
#if JOURNAL
        if(Inputs.Length>0)
        {
            string kinetics="";
            if(prior!=null && ms-prior.Ms is >=12 and <=600)
            {
                var v=(position-prior.Position)*(1000f/(ms-prior.Ms));
                kinetics=$" · 水平 {new Vector2(v.X,v.Z).Length():F1} 竖直 {v.Y:F1} 米/秒";
            }
            var evidence=$" · {Inputs}{kinetics}";
            var context=$"{status} · {Footing}";
            status=context[..Math.Min(context.Length, Math.Max(0, 300-evidence.Length))] +
                evidence[..Math.Min(300, evidence.Length)];
        }
#endif
        if(text.Length>500) text=text[..500];
        frames.Add(new(ms,position,goal,aim,path,path<0?0:Math.Clamp(next,0,plans[path].Length),
            mode,flags,status,text,alert,expected,block,groundY,replans,threats,InputSource));
        if(landing==null && (flags&Motion.Jump)==0) expected=null;
        fault|=alert;
        return true;
    }

    internal ReplayTape Snapshot(string result)
    {
        checkpoint=frames[^1].Ms;
        return new(id,utc,zone,source,result,fault,frames.ToArray(),plans.ToArray());
    }
}
