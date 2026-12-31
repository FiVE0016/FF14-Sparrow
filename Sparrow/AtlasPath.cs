using System.Numerics;

namespace Sparrow;

internal sealed partial class AtlasMesh
{
    private readonly record struct Visit(float Cost,int Parent,bool Closed);
    internal readonly record struct Connection(Vector3[] Path,string Reason,bool Join=false);

    // Spawn points and flag projections can lie on transient furniture or a
    // disconnected patch. Search BOTH ends for a common road. Never invent an
    // edge between components. A remote join needs a separate live approach.
    internal Connection PlanRoad(Vector3 from,Vector3 to,float tolerance,CancellationToken cancel,
        Func<Vector3,Vector3,float>? penalty=null)
    {
        int a=Snap(from,2.7f),b=Snap(to,Math.Max(tolerance,size*.82f));
        var direct=Route(from,to,tolerance,cancel,penalty);
        if(direct.Length>1) return new(direct,"");
        string reason=a<0?"起点不在静态地面":b<0?"终点未落在静态地面":
            Component(a)!=Component(b)?"两端分属不同路网":"整区搜索未连通";
        if(Vector3.DistanceSquared(from,to)<10*10) return new([],reason);
        var near=RoadEnds(from,13,3.5f,cancel);
        var far=RoadEnds(to,24,5.5f,cancel);
        float best=float.PositiveInfinity;
        int first=-1,last=-1;
        foreach(var (root,start) in near)
        {
            if(!far.TryGetValue(root,out int end) || start==end || -group[root]<16) continue;
            float score=Vector3.Distance(from,At(start))*1.35f+Vector3.Distance(to,At(end));
            if(score>=best || Vector3.DistanceSquared(from,At(end))<6*6) continue;
            best=score;first=start;last=end;
        }
        if(first<0) return new([],reason+"，附近没有共同道路");
        var way=Route(At(first),At(last),.01f,cancel,penalty);
        if(way.Length<2) return new([],reason+"，接入路段搜索未完成");
        return new(way,reason,Vector3.DistanceSquared(way[0],from)>1.4f*1.4f);
    }

    private Dictionary<int,int> RoadEnds(Vector3 p,float radius,float height,CancellationToken cancel)
    {
        Dictionary<int,int> result=[];
        int cx=(int)MathF.Round(p.X/size),cz=(int)MathF.Round(p.Z/size);
        int n=(int)MathF.Ceiling(radius/size);
        for(int z=cz-n;z<=cz+n;z++)
        {
            cancel.ThrowIfCancellationRequested();
            for(int x=cx-n;x<=cx+n;x++)
            for(int i=First(x,z);Same(i,x,z);i++)
            {
                if(links[i]==0 || Math.Abs(points[i].Height-p.Y)>height) continue;
                int root=Component(i);
                float distance=Vector3.DistanceSquared(p,At(i));
                if(distance<=radius*radius && (!result.TryGetValue(root,out int prior) ||
                    distance<Vector3.DistanceSquared(p,At(prior)))) result[root]=i;
            }
        }
        return result;
    }

    // A path is all-or-nothing. Projection does not confer permission to
    // move or mark arrival. The caller still checks the original destination.
    internal Vector3[] Route(Vector3 from,Vector3 to,float tolerance=2,CancellationToken cancel=default,
        Func<Vector3,Vector3,float>? penalty=null)
    {
        cancel.ThrowIfCancellationRequested();
        if(!(tolerance>=0 && tolerance<=50)) return [];
        int start=Snap(from,2.7f);
        if(start<0) return [];
        int component=Component(start);
        int goal=Snap(to,Math.Max(tolerance,size*.82f),component);
        if(goal<0) return [];
        if(goal==start) return [At(start)];
        var visits=new Dictionary<int,Visit>(512) { [start]=new(0,-1,false) };
        var queue=new PriorityQueue<int,float>();
        queue.Enqueue(start,0);
        Vector3 finish=At(goal);
        int iterations=0;
        int approach=-1;
        float approachCost=float.PositiveInfinity;
        float direct=Vector3.Distance(from,to);
        while(queue.TryDequeue(out int i,out _))
        {
            if((++iterations&255)==0) cancel.ThrowIfCancellationRequested();
            if(visits.Count>350_000) return [];
            var v=visits[i];
            if(v.Closed) continue;
            if(i==goal)
            {
                // An interaction radius can straddle a fence. Prefer the
                // precise target unless reaching the nearest grid centre
                // costs a significant detour over a valid same-floor stop.
                int stop=approach>=0 && v.Cost>Math.Max(approachCost*1.6f,approachCost+6)
                    ? approach : goal;
                return Simplify(visits,stop,cancel,penalty);
            }
            visits[i]=v with {Closed=true};
            Vector3 p=At(i);
            if(i!=start && tolerance<=5 && direct>tolerance && Math.Abs(p.Y-to.Y)<1 &&
                Vector3.DistanceSquared(p,to)<=tolerance*tolerance && v.Cost<approachCost)
            { approach=i; approachCost=v.Cost; }
            for(int d=0;d<8;d++)
            {
                int j=Move(i,d);
                if(j<0) continue;
                bool known=visits.TryGetValue(j,out var old);
                if(known && old.Closed) continue;
                Vector3 q=At(j);
                float cost=v.Cost+Vector3.Distance(p,q);
                // Prefer the middle of lanes, preserving narrow gates when
                // they are the only available passage.
                if(links[j]!=15) cost+=size*.63f;
                if(known && cost>=old.Cost) continue;
                if(penalty!=null) cost+=Math.Max(0,penalty(p,q));
                if(!float.IsFinite(cost) || known && cost>=old.Cost) continue;
                visits[j]=new(cost,i,false);
                queue.Enqueue(j,cost+Vector3.Distance(q,finish)*1.085f);
            }
        }
        return [];
    }

    private Vector3[] Simplify(Dictionary<int,Visit> visits,int end,CancellationToken cancel,
        Func<Vector3,Vector3,float>? penalty)
    {
        var ids=new List<int>();
        for(int at=end;at>=0;at=visits[at].Parent) ids.Add(at);
        ids.Reverse();
        var path=new List<Vector3>{At(ids[0])};
        int maxSteps=(int)(5.8f/size);
        for(int i=0;i<ids.Count-1;)
        {
            if(path.Count>=4096) return [];
            cancel.ThrowIfCancellationRequested();
            int next=i+1;
            for(int j=Math.Min(ids.Count-1,i+maxSteps);j>i+1;j--)
            {
                int a=ids[i],b=ids[j];
                if(Vector3.DistanceSquared(At(a),At(b))>5.8f*5.8f) continue;
                if(penalty!=null && penalty(At(a),At(b))>.001f) continue;
                if(Visible(a,b)){next=j;break;}
            }
            path.Add(At(ids[next]));
            i=next;
        }
        return path.ToArray();
    }

    // Walk every crossed grid edge, checking both neighbours when the line
    // touches a corner. Do not shortcut via an overlapping floor.
    private bool Visible(int from,int to)
    {
        var a=points[from];var b=points[to];
        int dx=Math.Abs(b.X-a.X),dz=Math.Abs(b.Z-a.Z);
        int sx=b.X>a.X?0:2,sz=b.Z>a.Z?1:3;
        int diagonal=sx==0?(sz==1?4:7):(sz==1?5:6);
        int i=from;
        for(int x=0,z=0;x<dx || z<dz;)
        {
            int diff=(2*x+1)*dz-(2*z+1)*dx;
            i=Move(i,diff==0?diagonal:diff<0?sx:sz);
            if(i<0) return false;
            if(diff<=0) x++;
            if(diff>=0) z++;
            if(i!=to && links[i]!=15 && dx>0 && dz>0) return false;
        }
        return i==to;
    }
}
