using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace Sparrow;

public sealed partial class Plugin
{
    private ReplayTape? replay;
    private ReplayTape[] historyTapes=[];
    private int replayIndex;
    private bool focusedReplay=true;
    private int playMs;

    private void SelectReplay(ReplayTape? tape)
    {
        replay=tape;
        playAt=0;
        replayIndex=0;
        if(tape==null) return;
        int index=Array.FindIndex(tape.Frames,f=>f.Event.Contains("进入水中"));
        if(index<0) index=tape.Find(0,1,true);
        replayIndex=Math.Max(0,index);
        focusedReplay=index>=0;
    }

    private static string Title(ReplayTape t)=>
        $"{DateTimeOffset.FromUnixTimeMilliseconds(t.UtcMs).LocalDateTime:MM-dd HH:mm:ss}   {t.Zone} · {t.Source} · {t.Result}"+(t.Fault?"  !":"");

    private void ReplayPanel()
    {
        bool narrow=ImGui.GetContentRegionAvail().X<ImGui.GetFontSize()*35;
        if(ImGui.Button("返回导航")) { replayMode=false;playAt=0;return; }
        ImGui.SameLine();
        if(ImGui.Button(mapOnly?"还原":"大图")) ToggleMap();
        ImGui.SameLine();
        if(ImGui.Button("刷新记录")) OpenReplay();
        if(!narrow) ImGui.SameLine();
        ImGui.TextColored(Amber,settings.RecordRoutes?"故障回放 · 只读":"只读回放 · 记录已关闭");
        if(historyTapes.FirstOrDefault(t=>t.Fault) is {} recent)
        {
            ImGui.SameLine();
            if(ImGui.Button("最近异常")) SelectReplay(recent);
        }
        if(reading is { IsCompleted:true } task)
        {
            reading=null;
            if(task.IsCompletedSuccessfully)
            {
                historyTapes=task.Result;
                SelectReplay(historyTapes.FirstOrDefault());
            }
            else { _=task.Exception; recorderWarning="历史记录读取失败"; }
        }
        if((archive?.Error??recorderWarning) is {} warning) ImGui.TextColored(Amber,warning);
        if(reading!=null) ImGui.TextColored(Muted,"正在读取本机记录…");
        if(replay is not {} tape)
        {
            if(reading==null) ImGui.TextWrapped("还没有记录。开始导航后可刷新查看当前片段。预览和 PvP 不记录。");
            return;
        }
        ImGui.SetNextItemWidth(-1);
        if(ImGui.BeginCombo("##replayList",Title(tape)))
        {
            try
            {
                foreach(var row in historyTapes)
                    if(ImGui.Selectable(Title(row)+"##"+row.Id,row.Id==tape.Id))
                        SelectReplay(row);
            }
            finally { ImGui.EndCombo(); }
        }
        if(replay!=tape) return;
        long now=Environment.TickCount64;
        var frames=tape.Frames;
        int end=frames[^1].Ms;
        void Seek(int i)
        {
            if(i<0) return;
            replayIndex=Math.Clamp(i,0,frames.Length-1);
            playAt=0;
        }
        if(playAt!=0)
        {
            long elapsed=playMs+Math.Max(0,now-playAt);
            replayIndex=tape.At((int)Math.Min(end,elapsed));
            if(elapsed>=end) playAt=0;
        }
        if(ImGui.Button(playAt==0?"播放":"暂停"))
        {
            if(playAt==0)
            {
                if(replayIndex==frames.Length-1) replayIndex=0;
                playMs=frames[replayIndex].Ms;
                playAt=now;
            }
            else playAt=0;
        }
        ImGui.SameLine();
        if(ImGui.Button("上一帧")) Seek(replayIndex-1);
        ImGui.SameLine();
        if(ImGui.Button("下一帧")) Seek(replayIndex+1);
        if(!narrow) ImGui.SameLine();
        if(ImGui.Button("上个异常")) Seek(tape.Find(replayIndex-1,-1,true));
        ImGui.SameLine();
        if(ImGui.Button("下个异常")) Seek(tape.Find(replayIndex+1,1,true));
        if(narrow || ImGui.GetContentRegionAvail().X>112) ImGui.SameLine();
        if(ImGui.Button(focusedReplay?"看全程":"看局部")) focusedReplay=!focusedReplay;

        int ms=frames[replayIndex].Ms;
        ImGui.SetNextItemWidth(-1);
        if(ImGui.SliderInt("##replayTime",ref ms,0,Math.Max(1,end),$"{ms/1000f:F2} / {end/1000f:F2} 秒"))
            Seek(tape.At(ms));
        var draw=ImGui.GetWindowDrawList();
        Vector2 bar=ImGui.GetCursorScreenPos();
        float w=ImGui.GetContentRegionAvail().X;
        foreach(var item in frames)
        {
            if(item.Event.Length==0) continue;
            float dx=w*item.Ms/Math.Max(1,end);
            draw.AddLine(bar+new Vector2(dx,0),bar+new Vector2(dx,item.Alert?7:3),
                item.Alert?0xff7372ff:0xff80928e,item.Alert?2:1);
        }
        ImGui.Dummy(new(w,8));
        var f=frames[replayIndex];
        int last=tape.Find(replayIndex,-1,false);
        if(last>=0)
        {
            var entry=frames[last];
            ImGui.TextColored(entry.Alert?new(1,.5f,.42f,1):Amber,$"{entry.Ms/1000f:F2} 秒");
            ImGui.SameLine();
            ImGui.TextWrapped(entry.Event);
        }
        var state=f.Flags;
        string condition=state.HasFlag(Motion.Dive)?"潜水":state.HasFlag(Motion.Swim)?"水中":
            state.HasFlag(Motion.Fly)?"飞行":state.HasFlag(Motion.Jump)?"离地":"地面";
        string extra=(state.HasFlag(Motion.Mount)?" · 骑乘":"")+(state.HasFlag(Motion.Combat)?" · 战斗":"")+
            (state.HasFlag(Motion.Loading)?" · 加载":"")+(state.HasFlag(Motion.Risk)?" · 沿途威胁":"");
        string steer=state.HasFlag(Motion.Steering)?"引导中":"无引导";
        string input=string.IsNullOrEmpty(f.Source)?"旧记录未区分":f.Source;
        ImGui.TextWrapped($"{f.Mode}路线 · {condition} · {steer}{extra} · 输入 {input} · 重规划 {f.Replans} 次 · {f.Status}");
        var p=f.Position;
        string floor=f.GroundY is {} y?$"{y:F2}":"未知";
        ImGui.TextWrapped($"位置  X {p.X:F2}   Y {p.Y:F2}   Z {p.Z:F2}   ·   网格地高 {floor}   ·   实时威胁 {f.Threats}");
        if(f.Landing is {} landing)
            ImGui.TextWrapped($"预计落点  X {landing.X:F2}   Y {landing.Y:F2}   Z {landing.Z:F2}");
        ImGui.TextColored(Muted,"紫线 规划   青线 实际   黄线 引导   红点 异常");
        ReplayMap(tape,f);
    }

    private void ReplayMap(ReplayTape tape,ReplayFrame f)
    {
        var draw=ImGui.GetWindowDrawList();
        var low=ImGui.GetCursorScreenPos();
        var size=Vector2.Max(new(100,105),ImGui.GetContentRegionAvail());
        ImGui.InvisibleButton("##replayChart",size);
        if(ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) focusedReplay=!focusedReplay;
        var high=low+size;
        var view=new RouteView(f.Position);
        Vector3[] plan=f.Plan<0?[]:tape.Plans[f.Plan];
        if(focusedReplay)
        {
            view.Include(f.Position+new Vector3(8,0,8));
            view.Include(f.Position-new Vector3(8,0,8));
        }
        else
        {
            foreach(var frame in tape.Frames) view.Include(frame.Position);
            foreach(var point in plan) view.Include(point);
            view.Include(f.Goal);
        }
        var center=view.Center;
        float scale=view.Scale(size,38);
        Vector2 At(Vector3 p)=>low+size*.5f+(RouteView.Flat(p)-center)*scale;
        draw.AddRectFilled(low,high,0xff201d19,5);
        draw.PushClipRect(low,high,true);
        try
        {
            float step=RouteView.Grid(scale)*scale;
            var origin=At(Vector3.Zero)-low;
            for(float x=origin.X%step;x<size.X;x+=step) draw.AddLine(low+new Vector2(x,0),low+new Vector2(x,size.Y),0x16ffffff);
            for(float y=origin.Y%step;y<size.Y;y+=step) draw.AddLine(low+new Vector2(0,y),low+new Vector2(size.X,y),0x16ffffff);
            for(int i=1;i<plan.Length;i++) draw.AddLine(At(plan[i-1]),At(plan[i]),0xffffa991,2);
            if(f.Next<plan.Length) draw.AddLine(At(f.Position),At(plan[f.Next]),0xaaffaa91,2);
            for(int i=1;i<tape.Frames.Length;i++)
            {
                var a=tape.Frames[i-1]; var b=tape.Frames[i];
                if(b.Ms-a.Ms<850 && Vector3.DistanceSquared(a.Position,b.Position)<15*15)
                    draw.AddLine(At(a.Position),At(b.Position),i<=replayIndex?0xffe4d149:0x44e4d149,2.6f);
            }
            foreach(var item in tape.Frames)
                if(item.Alert) draw.AddCircleFilled(At(item.Position),3.5f,0xff6164ff);
            var here=At(f.Position);
            if(f.Aim is {} aim)
            {
                draw.AddLine(here,At(aim),0xff55baff,2.8f);
                draw.AddCircleFilled(At(aim),3.5f,0xff55baff);
            }
            if(f.Block is {} block) { draw.AddCircle(At(block),7,0xff6164ff,16,2);draw.AddText(At(block)+new Vector2(9,0),0xff9496ff,"末个支撑点"); }
            if(f.Landing is {} jump) { draw.AddCircle(At(jump),6,0xff55baff,16,2);draw.AddText(At(jump)+new Vector2(9,0),0xff55baff,"预计落点"); }
            draw.AddCircle(At(f.Goal),6,0xff92eead,16,2);
            draw.AddCircleFilled(here,6,0xff191919);
            draw.AddCircleFilled(here,4,0xffffffff);
            draw.AddText(low+new Vector2(9,7),0xffddd9d2,$"北 ↑   每格 {RouteView.Grid(scale):G3} 米");
        }
        finally { draw.PopClipRect(); }
    }
}
