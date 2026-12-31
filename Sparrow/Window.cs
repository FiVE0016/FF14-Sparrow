using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace Sparrow;

public sealed partial class Plugin
{
    private static readonly Vector4 Amber = new(1f,.69f,.31f,1f);
    private static readonly Vector4 Muted = new(.69f,.72f,.76f,1f);
    private void Draw()
    {
        drive.CaptureTyping(ImGui.GetIO().WantTextInput);
        if (!open) return;
        ImGui.SetNextWindowSize(new Vector2(510, 610), ImGuiCond.FirstUseEver);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, new Vector4(.055f,.059f,.069f,.985f));
        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(.16f,.17f,.195f,1));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(.47f,.29f,.12f,1));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(.59f,.35f,.12f,1));
        ImGui.PushStyleColor(ImGuiCol.CheckMark, Amber);
        ImGui.PushStyleColor(ImGuiCol.SliderGrab, Amber);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(9,6));
        try
        {
            if (ImGui.Begin("SPARROW###Sparrow", ref open))
                Content();
        }
        finally
        {
            ImGui.End();
            ImGui.PopStyleVar();
            ImGui.PopStyleColor(6);
        }
    }

    private void Content()
    {
        var draw = ImGui.GetWindowDrawList();
        var b = ImGui.GetCursorScreenPos();
        draw.AddTriangleFilled(b + new Vector2(0, 1), b + new Vector2(25, 5), b + new Vector2(13, 10), 0xff56baff);
        draw.AddTriangleFilled(b + new Vector2(7, 10), b + new Vector2(21, 10), b + new Vector2(15, 16), 0xff4987d9);
        ImGui.Dummy(new Vector2(28,18)); ImGui.SameLine();
        ImGui.TextColored(Amber, "SPARROW"); ImGui.SameLine();
        ImGui.TextColored(Muted, Busy ? external ? "外部任务导航" : preview ? "计算预览" : "自主导航" : "同区域导航");
        ImGui.Separator();
        ImGui.TextWrapped(message);
        if (!drive.Available) ImGui.TextColored(Amber, drive.Status + "，仅提供预览");
        if (route != null)
        {
            ImGui.TextColored(Muted, $"{risk.Summary}  ·  重选 {route.Replans} 次");
            Map(route);
            ImGui.TextColored(Muted, $"距终点 {Vector3.Distance(position, route.Goal):F1} 米   ·   黄线为本段路线，红圈为实时威胁，灰圈为推测");
        }
        else ImGui.TextColored(Muted, "预览仅计算路线，不会移动角色。");
        if (Busy)
        {
            if (ImGui.Button("停止导航    /sparrow stop", new(-1, 34))) pending = "stop";
        }
        else
        {
            float width = Math.Max(100, (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X * 2) / 3);
            void Action(string text, string command, bool last = false)
            {
                if (ImGui.Button(text, new(width, 31))) pending = command;
                if (!last) ImGui.SameLine();
            }
            Action("预览目标", "preview target"); Action("前往目标", "target"); Action("飞往目标", "fly target", true);
            Action("预览旗标", "preview flag"); Action("前往旗标", "flag"); Action("飞往旗标", "fly flag", true);
        }
        ImGui.Spacing();
        ImGui.TextColored(Amber, "避怪策略");
        ImGui.Separator();
        bool changed = ImGui.Checkbox("自动避开怪物仇恨范围", ref settings.Avoid);
        if (settings.Avoid)
        {
            ImGui.SetNextItemWidth(-135);
            changed |= ImGui.SliderFloat("估算半径", ref settings.Radius, 3, 40, "%.1f 米");
            ImGui.SetNextItemWidth(-135);
            changed |= ImGui.SliderFloat("额外安全距离", ref settings.Margin, 0, 15, "%.1f 米");
            changed |= ImGui.Checkbox("参考远处可能出现的怪物", ref settings.UseSites);
        }
        ImGui.TextWrapped("优先绕开敌人。终点在危险区或没有安全通道时，尽量缩短暴露路程。主动前往的目标自身不计入避怪。");
        ImGui.Spacing();
        ImGui.TextColored(Amber, "联动与操作");
        ImGui.Separator();
        bool ipcChanged = ImGui.Checkbox("允许 WAYFINDER 等插件请求导航", ref settings.AllowIpc);
        if (changed || ipcChanged)
        {
            settings.Radius = Math.Clamp(settings.Radius, 3, 40);
            settings.Margin = Math.Clamp(settings.Margin, 0, 15);
            refresh |= changed;
            savedAt = Environment.TickCount64 + 350;
        }
        ImGui.TextWrapped("前往时沿用当前移动方式。飞往需先骑乘，水下需先潜水。旗标按附近地形推断楼层。手动移动会让出控制，关闭窗口不会停止。");
        ImGui.TextColored(Muted, "/sparrow go X Y Z    ·    /sparrow stop    ·    v0.1.0.0");
    }

    private void Map(RouteSession active)
    {
        var draw = ImGui.GetWindowDrawList();
        var low = ImGui.GetCursorScreenPos();
        var size = new Vector2(Math.Max(120, ImGui.GetContentRegionAvail().X), 165);
        var high = low + size;
        ImGui.Dummy(size);
        draw.AddRectFilled(low, high, 0xff191613, 5);
        draw.PushClipRect(low, high, true);
        try
        {
            Vector2 Flat(Vector3 p) => new(p.X, p.Z);
            var min = Flat(position);
            var max = min;
            for (int i = active.Index; i < active.Path.Count; i++)
            {
                var p = Flat(active.Path[i]);
                min = Vector2.Min(min, p); max = Vector2.Max(max, p);
            }
            var extent = max - min;
            float scale = Math.Min((size.X - 40) / (extent.X + 15), (size.Y - 24) / (extent.Y + 15));
            Vector2 At(Vector3 p) => low + size / 2 + (Flat(p) - (max + min) / 2) * scale;
            for (float x = 0; x < size.X; x += 28) draw.AddLine(low + new Vector2(x,0), low + new Vector2(x,size.Y), 0x0fffffff);
            for (float y = 0; y < size.Y; y += 28) draw.AddLine(low + new Vector2(0,y), low + new Vector2(size.X,y), 0x0fffffff);
            foreach (var (center, radius, live) in risk.Markers())
            {
                var p = At(center);
                var r = radius * scale;
                if (p.X+r < low.X || p.Y+r < low.Y || p.X-r > high.X || p.Y-r > high.Y) continue;
                draw.AddCircleFilled(p, r, live ? 0x1c4248f5u : 0x077b817fu, 40);
                draw.AddCircle(p, r, live ? 0x995766ffu : 0x555e6269u, 40);
                draw.AddCircleFilled(p, 2.6f, live ? 0xff5766ffu : 0xff797d82u);
            }
            var last = At(position);
            for (int i = active.Index; i < active.Path.Count; ++i)
            {
                var p = At(active.Path[i]);
                draw.AddLine(last, p, 0xff55baff, 2.4f);
                last = p;
            }
            draw.AddCircle(last, 5, 0xff55baff, 18, 2);
            draw.AddCircleFilled(At(position), 4.5f, 0xffffffff);
            draw.AddText(low + new Vector2(8, 6), 0xffc7c1bd, "北");
        }
        finally { draw.PopClipRect(); }
    }
}

