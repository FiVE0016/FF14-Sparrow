using System.Numerics;
using Sparrow;

internal static class AtlasChecks
{
    internal static void Run(Action<bool,string> check)
    {
        List<AtlasTriangle> faces=[];
        void Quad(Vector3 a,Vector3 b,Vector3 c,Vector3 d)
        {
            faces.Add(new(a,b,c));faces.Add(new(a,c,d));
        }
        void Ground(float x0,float x1,float z0,float z1,float y)
            =>Quad(new(x0,y,z0),new(x0,y,z1),new(x1,y,z1),new(x1,y,z0));
        void Wall(float x,float a,float b)
            =>Quad(new(x,0,a),new(x,2,a),new(x,2,b),new(x,0,b));
        var from=new Vector3(-110,0,0);var goal=new Vector3(110,0,0);
        Ground(-115,115,-80,80,0);
        Ground(-20,20,-10,10,5);
        Wall(.23f,-80,56);
        var mesh=AtlasMesh.Bake(faces);
        var path=mesh.Route(from,goal);
        check(path.Length>20 && path.Any(p=>p.Z>56) && path[^1]==goal && path.All(p=>p.Y==0),"whole area 220m with 136m barrier");
        check(path.Zip(path.Skip(1)).All(x=>Vector3.Distance(x.First,x.Second)<=5.81f),"steps fit real-time terrain checks");
        check(mesh.Route(new(-10,5,0),new(10,5,0)).All(p=>p.Y==5) &&
            mesh.Project(new(-8,5,0))?.Y==5 && mesh.Route(new(-8,5,0),goal).Length==0,"separate overpass and street");
        check(mesh.Route(new(900,0,0),goal).Length==0 && mesh.Project(new(float.NaN,0,0))==null,"unknown ground stays unknown");
        check(mesh.Route(from,goal,2,default,(a,b)=>a.X<0&&b.X>=0&&b.Z<64?500:0).Any(p=>p.Z>=64),"reroute using temporary obstruction cost");
        check(mesh.Pin(from,new(12,60,0),out var projected) && projected.Y==0 &&
            !mesh.Pin(from,new(300,200,300),out _),"remote flag projects on reachable floor only");
        var terrain=new Terrain(new StreetTests.Road(wall:56,edge:.23f));
        var risk=ThreatMap.Empty;
        var proposal=new GroundSearch(terrain,risk,from,goal,.65f,mesh);
        for(int n=0;n<1000 && !proposal.Advance();n++) Thread.Sleep(1);
        check(proposal.Result.Count>20 && GroundSearch.Accept(from,proposal.Result,proposal.Result,false) &&
            proposal.Result.Any(p=>p.Z>56),"global NPC path validates and can be followed through IPC");
        RouteSession New(bool preview=false)=>new(terrain,from,goal,1,TravelMode.Ground,risk,0,preview);
        var guided=New();
        var here=from;
        int stops=0;
        bool started=false;
        for(int frame=0;frame<7000 && guided.State==Phase.Active;frame++)
        {
            long now=frame*16;
            guided.Offer(mesh,here,risk,now);
            guided.Tick(here,risk,now);
            if(guided.Aim is not {} next)
            {
                if(!started) Thread.Sleep(2);
                else if(guided.State==Phase.Active) stops++;
                continue;
            }
            started|=guided.CompletePath.Count>0;
            var delta=next-here;
            here+=delta*MathF.Min(1,.096f/delta.Length());
        }
        Console.WriteLine($"Guidance detour {guided.State} {guided.Status} stops {stops} replans {guided.AtlasReplans} at {here}");
        check(started && guided.State==Phase.Arrived && stops==0 && Vector3.Distance(here,goal)<=1,
            "220m global navigation around wall without segment pauses");
        var aborted=New();
        aborted.Offer(mesh,from,risk,1);
        aborted.End(Phase.Cancelled,"stop");
        aborted.Tick(from,risk,100);
        check(aborted.State==Phase.Cancelled && aborted.Aim==null && aborted.CompletePath.Count==0,"stop defeats delayed global route");
        var preview=New(true);
        for(int i=0;i<100 && !preview.ReadyPreview;i++)
        {
            preview.Offer(mesh,from,risk,i*16);
            preview.Tick(from,risk,i*16);
            Thread.Sleep(2);
        }
        check(preview.ReadyPreview && preview.CompletePath.Count>20 && preview.Aim==null,"global preview has no steering");
        foreach(var mode in new[]{TravelMode.Dive,TravelMode.Flight})
        {
            var line=new Planner(new(0,10,0),new(350,10,0),mode,1,new Terrain(new StreetTests.Road()),risk);
            for(int n=0;n<1000&&!line.Advance(40);n++){}
            check(line.Reached && line.Path.Count>40, $"open {mode} corridor continues beyond initial horizon");
        }
        string temp=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N")+".sparrow");
        try
        {
            var key=AtlasMesh.CacheKey("test","one");
            mesh.Save(temp,key);
            var copy=AtlasMesh.Load(temp,key);
            check(copy.Count==mesh.Count && path.SequenceEqual(copy.Route(from,goal)),"cache preserves connectivity");
            bool bad=false;
            try{AtlasMesh.Load(temp,AtlasMesh.CacheKey("test","two"));} catch(InvalidDataException){bad=true;}
            check(bad,"version change invalidates cache");
            var bytes=File.ReadAllBytes(temp);bytes[19]^=11;File.WriteAllBytes(temp,bytes);
            bad=false;
            try{AtlasMesh.Load(temp,key);}catch(InvalidDataException){bad=true;}
            check(bad,"damaged cache detected");
            bad=false;
            try{mesh.Save(temp,key,new CancellationToken(true));}catch(OperationCanceledException){bad=true;}
            check(bad&&File.ReadAllBytes(temp).SequenceEqual(bytes),"cancelled bake leaves original intact");
        }
        finally{File.Delete(temp);}
        Wall(.23f,55,80);
        check(AtlasMesh.Bake(faces).Route(from,goal).Length==0,"never cross sealed wall or change floors");
        faces.Clear();
        Ground(-6,6,-6,6,0);Ground(-1,1,-6,6,1.3f);
        check(AtlasMesh.Bake(faces).Route(new(-5,0,0),new(5,0,0)).Length==0,"low ceiling blocks traversal");
        faces.Clear();
        Ground(-2,0,-2,0,0);Ground(.5f,2,.5f,2,0);
        check(AtlasMesh.Bake(faces).Route(new(-1,0,-1),new(1,0,1),.5f).Length==0,"no diagonal across unsupported corner");
        faces.Clear();
        Ground(-15,-10,-3,3,0);Ground(-4,45,-6,6,0);
        var street=AtlasMesh.Bake(faces);
        Vector3 yard=new(-12,0,0), target=new(40,0,0);
        check(street.Route(yard,target).Length==0 &&
            street.PlanRoad(yard,target,1,default) is { Join:true, Path.Length:>2 } &&
            street.PlanRoad(yard,target+Vector3.UnitY*25,1,default).Path.Length==0,
            "isolated garden finds shared road but does not invent a floor");
        foreach(bool wall in new[]{false,true})
        {
            var live=new Terrain(new StreetTests.Road(wall:wall?500:0,edge:-7));
            var moving=new RouteSession(live,yard,target,1,TravelMode.Ground,risk,0);
            var p=yard;
            bool bridge=false;
            for(int frame=0;frame<3600 && moving.State==Phase.Active;frame++)
            {
                moving.Offer(street,p,risk,frame*16);
                moving.Tick(p,risk,frame*16);
                bridge|=moving.CompletePath.Count>0;
                if(moving.Aim is not {} next)
                {
                    if(frame<35) Thread.Sleep(2);
                    continue;
                }
                Vector3 delta=next-p;
                if(delta.LengthSquared()>0) p+=delta*MathF.Min(1,.096f/delta.Length());
            }
            check(wall?p.X< -7&&!bridge&&moving.State!=Phase.Arrived:bridge&&moving.State==Phase.Arrived,
                wall?"enclosed courtyard cannot be bridged by a static snap":"live approach joins road and continues to original destination");
        }

        faces.Clear();
        Ground(-15,-10,-3,3,0);Ground(-4,45,-6,6,2.5f);
        var raised=AtlasMesh.Bake(faces);
        var flatLive=new Terrain(new StreetTests.Road());
        var actual=new RouteSession(flatLive,yard,target,1,TravelMode.Ground,risk,0);
        bool joined=false;
        for(int frame=0;frame<80 && actual.Aim==null;frame++)
        {
            actual.Offer(raised,yard,risk,frame*16);
            actual.Tick(yard,risk,frame*16);
            joined|=actual.TakeNotice()?.Contains("现场接入")==true;
            if(!joined) Thread.Sleep(2);
        }
        check(joined && actual.Aim is {Y:0} && actual.CompletePath.Count>1,
            "verified live street departs before unreachable elevated road approach times out");
    }
}
