using System.Numerics;
using System.Reflection;
using System.Runtime.Loader;
using Result=JumpEvidence.Result;

namespace Sparrow;

internal static class EntryChecks
{
    private sealed class Pool(float height,bool ceiling=false,bool decorative=false): IProbe
    {
        public bool Support(Vector3 p,float depth,out Vector3? hit,out bool water)
        {
            // A brief steep section separates the walkable lip from open water.
            water=p.X is >=.68f and <17;
            float y=p.X<.32f ? height : p.X<.68f ? height-1.25f :
                p.X>=17 ? 1.26f : p.Y>=.60f ? .60f : decorative ? -99 : 0;
            hit=p.Y>=y && p.Y-depth<=y?p with {Y=y}:null;
            return true;
        }
        public bool Cast(Vector3 p,Vector3 dir,float length,out Vector3? hit)
        {
            hit=ceiling && dir.Y>.9f && p.Y<2 && p.Y+dir.Y*length>2?p:null;
            return true;
        }
    }

    internal static void Run(Action<bool,string> check,string[] files)
    {
        foreach(float height in new[]{3.07f,4.45f})
        {
            var lip=Vector3.UnitY*height;
            var route=new RouteSession(new Terrain(new Pool(height)),lip,new(20,1.26f,0),1,
                TravelMode.Ground,ThreatMap.Empty,0){AllowWaterEntry=true};
            for(int i=0;i<180 && route.State==Phase.Active && !route.EnteringWater;i++)
                route.Tick(lip,ThreatMap.Empty,330+i*16);
            check(route.EnteringWater && route.Aim is {Y:0,X:>1},$"paired water and exit below {height:F2} m lip");
        }
        var roof=new Terrain(new Pool(3.8f,ceiling:true));
        check(!roof.EntryLane(new(0,3.8f,0),Vector3.UnitX,Vector3.UnitX,new(),out _) &&
              !new Terrain(new Pool(4,decorative:true)).Inlet(new(1,4,0),out _,out bool lone) && lone,
            "overhead obstruction and lone sheet cannot authorize an entry");
        var e=new JumpEvidence();
        check(e.Read(100,false,0,1)==Result.None && e.Read(130,true,1,1)==Result.Confirmed &&
              e.Read(200,true,1,1)==Result.None,"device first, binding next frame, no repeats while held");
        e.Read(225,false,0,0);
        check(e.Read(255,true,4,0)==Result.None && e.Read(294,false,0,4)==Result.Confirmed,
            "game before device matches same gamepad slot after release");
        e.Read(310,false,0,0);
        check(e.Read(360,true,1,2)==Result.None && e.Read(490,false,0,0)==Result.GameOnly,
            "different slots cannot establish a manual jump");
        e.Block();
        check(e.Read(520,true,1,1)==Result.None && e.Read(536,false,0,0)==Result.None &&
            e.Read(560,true,0,0)==Result.None && e.Flush()==Result.GameOnly,
            "focus protection and game-only jump at ticket release");
        // Read only the managed origin matcher from isolated release assemblies.
        // No plugin instance, action manager or game callback is created.
        var contexts=new List<AssemblyLoadContext>();
        try
        {
            foreach(var file in files)
            {
                var context=new AssemblyLoadContext(null,true);
                contexts.Add(context);
                var lib=context.LoadFromAssemblyPath(Path.GetFullPath(file));
                var type=lib.GetType("PluginActionScope",true)!;
                const BindingFlags flags=BindingFlags.Static|BindingFlags.NonPublic;
                var match=type.GetMethod("Match",flags)!.CreateDelegate<Func<uint,uint,string?>>();
                var owner=(string)type.GetField("Owner",flags)!.GetValue(null)!;
                using(new PluginActionScope.Submission("Sparrow",5,2))
                {
                    check(match(5,2)=="Sparrow" && match(1,2)==null && match(5,3)==null,
                        owner+" reads only the matching action and type");
                    using(new PluginActionScope.Submission(owner,1,5))
                        check(match(1,5)==owner && match(5,2)==null,owner+" nested send has its own origin");
                    check(match(5,2)=="Sparrow" && Task.Run(()=>match(5,2)).Result==null,
                        owner+" restores outer origin without flowing to a worker");
                }
                check(match(5,2)==null,owner+" immediate next input remains independent");
            }
        }
        finally { foreach(var context in contexts) context.Unload(); }
    }
}
