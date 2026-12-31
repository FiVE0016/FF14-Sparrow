using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace Sparrow;

public sealed partial class Plugin
{
    internal void Attach(ReplayArchive store) => archive=store;
    internal void SetRecording(bool on) => settings.RecordRoutes=on;
    internal bool IsReviewing => replayMode && playAt==0 && recorderWarning==null;
}

internal static class RecordingChecks
{
    internal static async Task<int> Run(string output,bool signalsOnly=false)
    {
        string dir=Path.Combine(output,Guid.NewGuid().ToString("N"));
        var api=new IDalamudPluginInterface();
        var frames=new IFramework();
        var client=new IClientState();
        var objects=new IObjectTable();
        var flags=new ICondition();
        var commands=new ICommandManager();
        using var store=new ReplayArchive(dir);
        using var plugin=new Plugin(api,frames,client,objects,flags,new(null!),commands,new(),new(),new(),new(),new());
        plugin.Attach(store);
        var start=api.Get<Func<Vector3,float,int,ulong>>("Start");
        var busy=api.Get<Func<bool>>("Busy");
        int count=0;
        void Check(bool ok,string name)
        {
            if(!ok) throw new Exception(name);
            Console.WriteLine("PASS "+name);
            count++;
        }
        Drive.ReplaySpeed=6;
        Scene.RailWidth=2.6f;
        Check(start(new(7,0,0),.45f,0)!=0,"started synthetic walk");
        for(int i=0;i<200 && plugin.Jumps==0;i++) frames.Run();
        Check(plugin.Jumps==1,"jump command");
        flags[ConditionFlag.Jumping]=true;
        for(int i=0;i<12;i++) frames.Run();
        flags[ConditionFlag.Jumping]=false;
        flags[ConditionFlag.Swimming]=true;
        objects.LocalPlayer!.Position-=new Vector3(0,2,0);
        frames.Run();
        int writes=Drive.Writes;
        commands.Command.Run("/sparrow","replay");
        Check(plugin.IsReviewing && Drive.Writes==writes && busy(),"review has no movement or cancellation");
        commands.Command.Run("/sparrow","stop");
        frames.Run();
        Check(!busy() && plugin.Jumps==1,"stop defeats playback");
        ReplayTape[] saved=await store.LoadAsync();
        Check(saved.Length==1 && saved[0].Fault && saved[0].Usable(),"one final tape replaces open snapshot");
        var tape=saved.Single();
#if JOURNAL
        if(signalsOnly)
        {
            Check(tape.Frames.Any(f=>f.Status.Contains("模拟轴输出")),"input samples");
            Check(tape.Frames.Any(f=>f.Status.Contains("竖直") && f.Status.Contains("水平")),"observed velocity");
            Check(tape.Frames.Any(f=>f.Event.Contains("局部探测")),"planner observations");
            Check(tape.Frames.Any(f=>f.Event.Contains("进入水中") && f.Status.Contains("竖直")),"water transition");
            return 0;
        }
#endif
        int index=Array.FindIndex(tape.Frames,f=>f.Event.Contains("进入水中"));
        Check(index>0 && tape.Frames[index].Alert && tape.Frames[index].Position.Y<0,"water entry and altitude retained");
        Check(tape.Frames.Any(f=>f.Event.Contains("已发出徒步跳跃") && f.Landing!=null) &&
              tape.Frames.Any(f=>f.Event.Contains("角色离地")),"issued action separate from observed takeoff");
        Check(tape.Frames[index].Landing!=null && tape.Frames[index].Event.Contains("距预计落点"),
            "expected versus observed landing");
        Check(tape.Plans.Length>0 && tape.Plans[0].Length>0 && tape.Frames.Any(f=>f.Aim!=null),"planned line and movement aim");
        Check(tape.At(-1)==0 && tape.At(int.MaxValue)==tape.Frames.Length-1 &&
              tape.Find(0,1,true)>=0 && tape.Find(tape.Frames.Length-1,-1,true)>=0,"timeline and incident seeking");
        Check(tape.Frames[^1].Event.Contains("停止") && tape.Result=="取消或让出","stop reason saved");
        flags[ConditionFlag.Swimming]=false;
        Scene.RailWidth=0;
        objects.LocalPlayer.Position=Vector3.Zero;
        plugin.SetRecording(false);
        start(new(7,0,0),.45f,0);
        for(int i=0;i<150 && busy();i++) frames.Run();
        Check(!busy() && (await store.LoadAsync()).Length==1,"disabled recording leaves history intact");
        var invalid=tape with { Frames=[tape.Frames[0] with {Plan=654321}] };
        Check(!invalid.Usable(),"reject out of bounds route indices");
        var path=Path.Combine(dir,"sparrow-replay-"+Guid.NewGuid().ToString("N")+".sgr");
        File.WriteAllText(path,"bad");
        Check((await store.LoadAsync()).Length==1 && store.Error!=null,"corrupt file does not hide usable history");
        File.Delete(path);
        File.WriteAllText(Path.Combine(dir,"keep.sgr"),"unrelated");
        for(int i=1;i<=17;i++)
        {
            store.Save(tape with {Id=Guid.NewGuid().ToString("N"),UtcMs=tape.UtcMs+i,Fault=false});
            if(i==8) await store.LoadAsync();
        }
        saved=await store.LoadAsync();
        Check(saved.Length==16 && saved.Any(t=>t.Id==tape.Id) && saved[0].UtcMs==tape.UtcMs+17 &&
            File.Exists(Path.Combine(dir,"keep.sgr")),"rotation retains incidents, newest first, ignores unrelated files");
        Console.WriteLine($"PASS {count} recording checks");
        return 0;
    }
}
