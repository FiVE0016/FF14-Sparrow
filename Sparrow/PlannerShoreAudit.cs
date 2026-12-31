using System.Numerics;

namespace Sparrow;

// Keep one relative example per reason. A failed search can have thousands
// of probes, so there is no per-ray log traffic on the game thread.
internal sealed class ShoreAudit
{
    private readonly Dictionary<string,(int Count,Vector3 Point)> reasons=new();
    private Vector3 origin;
    private string context="";
    internal bool Active => context.Length!=0;
    internal void BeginEntry(Vector3 start)
    {
        origin=start;
        reasons.Clear();
        context="入水勘查";
    }
    internal void Begin(Vector3 start,string stage,bool land,bool jump)
    {
        origin=start;
        reasons.Clear();
        context=$"{stage} · {(land?"需要上岸":"水中目标，受阻可借岸")} · {(jump?"允许跳跃":"仅步行出口")}";
    }
    internal void Reject(string reason,Vector3 point)
    {
        if(!Active) return;
        if(reasons.TryGetValue(reason,out var prior)) reasons[reason]=(prior.Count+1,prior.Point);
        else reasons[reason]=(1,point-origin);
    }
    internal string Summary(string result)
    {
        if(!Active) return "";
        var items=string.Join("、",reasons.Select(pair=>$"{pair.Key}×{pair.Value.Count}"));
        return $"{context} · {result}"+(items.Length==0?"":" · 淘汰 "+items);
    }
    internal IEnumerable<string> Examples()
    {
        foreach(var (reason,(count,point)) in reasons)
            yield return $"{reason} ×{count}，首例相对起点 X {point.X:+0.0;-0.0;0} Z {point.Z:+0.0;-0.0;0} 高差 {point.Y:+0.00;-0.00;0} 米";
    }
    internal void Clear() { context=""; reasons.Clear(); }
}
