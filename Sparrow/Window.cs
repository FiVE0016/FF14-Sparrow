using System.Buffers;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace Sparrow;

public sealed partial class Plugin
{
    private static readonly Vector4 Amber = new(1f,.69f,.31f,1f);
    private static readonly Vector4 Muted = new(.69f,.72f,.76f,1f);
    private bool mapOnly, restoreWindow, manualView, guideMode;
    private Vector2 normalPos, normalSize, viewCenter, lastMapOrigin, lastMapSize;
    private float viewScale;

    private void ResetMapView() => manualView = false;

    private void ToggleMap()
    {
        mapOnly = !mapOnly;
        restoreWindow = !mapOnly;
        ResetMapView();
    }

    private void Draw()
    {
        drive.CaptureTyping(ImGui.GetIO().WantTextInput);
        if (guide?.TryAutoOpen() == true) OpenGuide();
        if (!open) return;
        var viewport = ImGui.GetMainViewport();
        if (mapOnly)
        {
            ImGui.SetNextWindowViewport(viewport.ID);
            ImGui.SetNextWindowPos(viewport.WorkPos);
            ImGui.SetNextWindowSize(viewport.WorkSize);
        }
        else
        {
            ImGui.SetNextWindowSizeConstraints(new(320, 290), new(float.MaxValue));
            if (restoreWindow && normalSize.X > 0)
            {
                ImGui.SetNextWindowPos(normalPos);
                ImGui.SetNextWindowSize(normalSize);
            }
            else ImGui.SetNextWindowSize(new Vector2(780, 610), ImGuiCond.FirstUseEver);
            restoreWindow = false;
        }
        ImGui.PushStyleColor(ImGuiCol.WindowBg, new Vector4(.055f,.059f,.069f,.985f));
        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(.16f,.17f,.195f,1));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(.47f,.29f,.12f,1));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(.59f,.35f,.12f,1));
        ImGui.PushStyleColor(ImGuiCol.CheckMark, Amber);
        ImGui.PushStyleColor(ImGuiCol.SliderGrab, Amber);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(9,6));
        try
        {
            var flags = mapOnly ? ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove |
                ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoCollapse : ImGuiWindowFlags.None;
            if (ImGui.Begin(mapOnly ? "SPARROW###SparrowMap" : "SPARROW###Sparrow", ref open, flags))
            {
                if (!mapOnly)
                {
                    normalPos = ImGui.GetWindowPos();
                    normalSize = ImGui.GetWindowSize();
                }
                if (guideMode && guide != null)
                {
                    if (guide.Draw()) guideMode = false;
                }
                else if(replayMode) ReplayPanel();
                else Content();
            }
            if(!open) { playAt=0; guideMode=replayMode=false; if(mapOnly) ToggleMap(); }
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
        var width = ImGui.GetContentRegionAvail().X;
        var gap = ImGui.GetStyle().ItemSpacing;
        var em = ImGui.GetFontSize();
        var roomy = width >= em * 54;
        if (roomy)
        {
            var draw = ImGui.GetWindowDrawList();
            var b = ImGui.GetCursorScreenPos() + new Vector2(0, 5);
            draw.AddTriangleFilled(b + new Vector2(0, 1), b + new Vector2(25, 5), b + new Vector2(13, 10), 0xff56baff);
            draw.AddTriangleFilled(b + new Vector2(7, 10), b + new Vector2(21, 10), b + new Vector2(15, 16), 0xff4987d9);
            ImGui.Dummy(new Vector2(28,18)); ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Amber, "SPARROW"); ImGui.SameLine();
            ImGui.TextColored(Muted, personal != null && !ActiveLeg ? "等待恢复" :
                Busy ? external ? "外部任务导航" : preview ? "计算预览" : "自主导航" : "路线与跨区导航");
            ImGui.SameLine();
        }
        var narrow = width < em * 24;
        // Keep the guide on the existing toolbar. Shorten map controls first.
        var available = ImGui.GetContentRegionAvail().X;
        var padding = ImGui.GetStyle().FramePadding;
        var compact = narrow || available < ImGui.CalcTextSize("新手教程最大化路线图适应路线设置故障回放").X +
            padding.X * 10 + gap.X * 4;
        var buttonsWidth = ImGui.CalcTextSize("新手教程大图全览设置回放").X;
        var pad = Math.Clamp((available - buttonsWidth - gap.X * 4) / 10, 1, padding.X);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(pad, padding.Y));
        try
        {
            ImGui.PushStyleColor(ImGuiCol.Text, Amber);
            try { if (ImGui.Button("新手教程")) OpenGuide(); }
            finally { ImGui.PopStyleColor(); }
            ImGui.SameLine();
            if (ImGui.Button(mapOnly ? "还原" : compact ? "大图" : "最大化路线图")) ToggleMap();
            ImGui.SameLine();
            if (ImGui.Button(compact ? "全览" : "适应路线")) ResetMapView();
            if (available >= buttonsWidth + 10 * pad + gap.X * 4 - 1) ImGui.SameLine();
            if (ImGui.Button("设置")) ImGui.OpenPopup("##SparrowOptions");
            ImGui.SameLine();
            if (ImGui.Button(compact ? "回放" : "故障回放")) OpenReplay();
        }
        finally { ImGui.PopStyleVar(); }
        bool ownFlag = personal is { FromFlag:true };
        if (Busy && (mapOnly || !ownFlag))
        {
            if (ImGui.Button(preview ? "停止预览###SparrowStop" :
                external ? "停止当前路段###SparrowStop" : "停止导航###SparrowStop")) RequestStop(true);
            ImGui.SameLine();
            ImGui.TextWrapped(external ? "外部行程可由发起插件续行" : "/sparrow stop");
        }
        if (ImGui.BeginPopup("##SparrowOptions"))
        {
            try { OptionsPopup(); }
            finally { ImGui.EndPopup(); }
        }
        if (pathfinderHold != null) ImGui.TextColored(Amber, pathfinderHold + "，仅可预览");
        ImGui.TextWrapped(message);
        if (drive is { Available: false }) ImGui.TextColored(Amber, drive.Status + "，仅提供预览");
        // Capture the mesh, route and metrics together, and only when visible.
        var atlas = AtlasDisplay();
        var plan = route is { State: Phase.Active } or { ReadyPreview: true } ? route : null;
        var here = route?.State == Phase.Active || trail.Count == 0 ? position : trail.Here;
        var distance = route == null ? default :
            RouteDistance.Measure(plan == null ? here : position, route.Goal,
                plan == null ? null : atlas.FullPath, atlas.Next);
        var cache = string.IsNullOrWhiteSpace(atlas.Status) ? "无数据" : atlas.Status;
        var speed = float.IsFinite(atlas.Speed) && atlas.Speed > 0 ? $"{atlas.Speed:F1} 米/秒" : "—";
        ImGui.PushTextWrapPos(0);
        try
        {
            if (!cache.StartsWith("网格缓存", StringComparison.Ordinal)) cache = "网格缓存 · " + cache;
            if (route != null && !narrow) cache += "   ·   " + (Busy ? risk.Summary : "上次威胁快照");
            ImGui.TextColored(Muted, cache);
            if (route != null)
            {
                var metric = distance.Planned ? "本区余程" : "终点直距";
                var remaining = $"{metric} {distance.Meters:F1} 米   ·   速度 {speed}";
                // Rejoining a later waypoint already counts as one Refresh.
                var timing = $"预计 {distance.Estimate(preview ? 0 : atlas.Speed)}   ·   重规划 {route.Replans} 次";
                if (atlas.Repairs > 0 && !narrow) timing += $"（接回原路 {atlas.Repairs} 次）";
                ImGui.TextUnformatted(remaining);
                if (ImGui.CalcTextSize(remaining).X + ImGui.CalcTextSize(timing).X + 2 * gap.X <= width)
                    ImGui.SameLine(0, 2 * gap.X);
                ImGui.TextUnformatted(timing);
            }
        }
        finally { ImGui.PopTextWrapPos(); }
        if (!mapOnly && (!Busy || ownFlag))
        {
            var across = width > Math.Max(590, em * 38);
            var cols = across ? 6 : 3;
            var button = new Vector2(Math.Min(144, (width - (cols - 1) * gap.X) / cols), ImGui.GetFrameHeight());
            void Action(string text, string command, int order)
            {
                if (order % cols != 0) ImGui.SameLine();
                bool toggle = command == "flag";
                if (toggle) text = ownFlag ? "停止前往###SparrowFlag" : "前往旗标###SparrowFlag";
                ImGui.BeginDisabled(ownFlag ? !toggle : pathfinderHold != null && !command.StartsWith("preview ", StringComparison.Ordinal));
                try
                {
                    if (ImGui.Button(text, button))
                    {
                        if (ownFlag) RequestStop(true);
                        else pending = new(command,true);
                    }
                }
                finally { ImGui.EndDisabled(); }
            }
            Action("预览目标", "preview target", 0); Action("前往目标", "target", 1); Action("飞往目标", "fly target", 2);
            Action("预览旗标", "preview flag", 3); Action("前往旗标", "flag", 4); Action("飞往旗标", "fly flag", 5);
        }
        Map(here, plan, atlas, distance.Planned);
    }

    private void OptionsPopup()
    {
        var room = ImGui.GetMainViewport().WorkSize;
        var em = ImGui.GetFontSize();
        var size = new Vector2(Math.Clamp(room.X - 48, 1, Math.Max(460, 29 * em)),
            Math.Clamp(room.Y - ImGui.GetFrameHeight() - 72, 1, 29 * em));
        ImGui.Dummy(new Vector2(size.X, 1));
        if (!ImGui.BeginTabBar("##SparrowOptionsTabs")) return;
        try
        {
            Page("导航设置", false);
            Page("插件推荐", true);
        }
        finally { ImGui.EndTabBar(); }

        void Page(string label, bool recommendations)
        {
            if (!ImGui.BeginTabItem(label)) return;
            try
            {
                var visible = ImGui.BeginChild("##optionsContent", size, false);
                try
                {
                    if (!visible) return;
                    if (recommendations) CompanionPlugins.Draw();
                    else Options();
                }
                finally { ImGui.EndChild(); }
            }
            finally { ImGui.EndTabItem(); }
        }
    }

    private void Options()
    {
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
        if(ImGui.Checkbox("在本机记录寻路与故障回放",ref settings.RecordRoutes))
            savedAt=Environment.TickCount64+350;
        ImGui.TextWrapped("仅记录导航期间的坐标、路线及移动事件。最多保留 16 段，关闭后停止采集，已有文件仍可回看。输入 /sparrow replay 打开。");
        if (changed || ipcChanged)
        {
            settings.Radius = Math.Clamp(settings.Radius, 3, 40);
            settings.Margin = Math.Clamp(settings.Margin, 0, 15);
            refresh |= changed;
            savedAt = Environment.TickCount64 + 350;
        }
        ImGui.TextWrapped("同区沿用当前移动方式，飞往需先骑乘，水下需先潜水。跨区只走免费地图出口。手动移动后自动续行。再次点击旗标按钮或使用 /sparrow stop 可停止自主导航并清除待恢复目标。外部行程请在发起插件中停止。");
        ImGui.TextWrapped("路线图仅显示本区行程。地面和障碍采样只反映附近楼层的大致通行情况。预计时间按剩余路线和当前速度估算，全程未确认时仅显示终点直距。");
        ImGui.TextColored(Muted, $"/sparrow map   ·   /sparrow stop   ·   v{typeof(Plugin).Assembly.GetName().Version}");
    }

    private void Map(Vector3 here, RouteSession? plan, in AtlasView atlas, bool full)
    {
        var draw = ImGui.GetWindowDrawList();
        var low = lastMapOrigin = ImGui.GetCursorScreenPos();
        var size = lastMapSize = Vector2.Max(new(120, 56), ImGui.GetContentRegionAvail());
        var high = low + size;
        ImGui.InvisibleButton("##SparrowRouteMap", size);

        // While following the global path only the immediate steering leg
        // is local. A temporary detour has its own path and stays visible.
        int localEnd = plan == null ? 0 : full && ReferenceEquals(plan.Path, atlas.FullPath)
            ? Math.Min(plan.Index + 1, plan.Path.Count) : plan.Path.Count;
        int localCount = plan == null ? 0 : localEnd - plan.Index;
        int fullCount = full ? atlas.FullPath.Count - atlas.Next : 0;
        const uint walked = 0xffe4d149, current = 0xff55baff, global = 0xffffa991, ink = 0xff171310;
        const uint ground = 0x797fc673, wall = 0xba638bff, destination = 0xff92eead;
        ReadOnlySpan<(bool Visible, uint Tint, string Text)> keys =
        [
            (full, global, "全程规划"),
            (localCount > 0, current, "当前段"),
            (trail.Count > 1, walked, "已走轨迹"),
            (route != null, destination, "终点"),
            (trail.Count > 0 || route != null, 0xffffffff, "自己"),
            (atlas.Floors is { Count: > 0 }, ground, "地面采样"),
            (atlas.Walls is { Count: > 0 }, wall, "障碍采样"),
            (route != null && risk.LiveCount > 0, 0xff5766ff, Busy ? "实时威胁" : "威胁快照"),
            (route != null && risk.StaticCount > 0, 0xff979a9e, "推测范围"),
        ];
        int keyCount = 0;
        foreach (var key in keys) if (key.Visible) keyCount++;
        var height = ImGui.GetTextLineHeight();
        var keyWidth = ImGui.CalcTextSize("全程规划").X + 24;
        int columns = Math.Max(1, (int)((size.X - 12) / keyWidth));
        // Leave room for wrapped legends. At the smallest window size,
        // prioritize the route and goal over the caption and secondary keys.
        bool compact = size.Y < 98;
        int rows = compact ? 0 : Math.Min((keyCount + columns - 1) / columns,
            1 + (int)((size.Y - 98) / (height + 4)));
        float inset = Math.Max(0, rows - 1) * (height + 4);
        var chartSize = size - new Vector2(0, inset);
        var middle = low + chartSize * .5f;
        if (!manualView)
        {
            var view = new RouteView(here);
            for (var i = 0; i < trail.Count; i++) view.Include(trail[i]);
            if (route != null) view.Include(route.Goal);
            if (full)
                for (var i = atlas.Next; i < atlas.FullPath.Count; ++i) view.Include(atlas.FullPath[i]);
            if (plan != null)
            {
                view.Include(position);
                for (var i = plan.Index; i < localEnd; ++i) view.Include(plan.Path[i]);
            }
            viewCenter = view.Center;
            viewScale = view.Scale(chartSize, compact ? 36 : 72);
        }
        if (ImGui.IsItemHovered())
        {
            var wheel = ImGui.GetIO().MouseWheel;
            if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) ToggleMap();
            else if (wheel != 0)
            {
                var next = Math.Clamp(viewScale * MathF.Pow(1.24f, wheel), .01f, 360);
                viewCenter += (ImGui.GetMousePos() - middle) * (1 / viewScale - 1 / next);
                viewScale = next;
                manualView = true;
            }
        }
        if (ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
        {
            viewCenter -= ImGui.GetIO().MouseDelta / viewScale;
            manualView = true;
        }

        Vector2 At(Vector3 p) => middle + (RouteView.Flat(p) - viewCenter) * viewScale;
        draw.AddRectFilled(low, high, 0xff201d19, 5);
        draw.PushClipRect(low, high, true);
        try
        {
            var grid = RouteView.Grid(viewScale);
            var step = grid * viewScale;
            var origin = At(Vector3.Zero) - low;
            for (var x = origin.X % step; x < size.X; x += step)
                draw.AddLine(low + new Vector2(x,0), low + new Vector2(x,size.Y), 0x12ffffff);
            for (var y = origin.Y % step; y < size.Y; y += step)
                draw.AddLine(low + new Vector2(0,y), low + new Vector2(size.X,y), 0x12ffffff);
            // These are sparse samples on the player's floor, not polygons.
            // Don't use them to set the zoom or imply terrain beyond the data.
            void Samples(IReadOnlyList<Vector3>? points, uint color)
            {
                if (points == null) return;
                var radius = new Vector2(Math.Clamp(viewScale * .4f, .85f, 3.5f));
                for (int i = 0; i < points.Count; ++i)
                {
                    var p = At(points[i]);
                    if (!(p.X >= low.X && p.X <= high.X && p.Y >= low.Y && p.Y <= high.Y)) continue;
                    draw.AddRectFilled(p - radius, p + radius, color);
                }
            }
            Samples(atlas.Floors, ground);
            Samples(atlas.Walls, wall);
            if (route != null)
            {
                foreach (var (center, radius, live) in risk.Markers())
                {
                    var p = At(center);
                    var r = radius * viewScale;
                    if (p.X+r < low.X || p.Y+r < low.Y || p.X-r > high.X || p.Y-r > high.Y) continue;
                    int segments = Math.Clamp((int)(r * .5f), 12, 64);
                    draw.AddCircleFilled(p, r, live ? 0x1c4248f5u : 0x077b817fu, segments);
                    draw.AddCircle(p, r, live ? 0x995766ffu : 0x555e6269u, segments);
                    draw.AddCircleFilled(p, 2.6f, live ? 0xff5766ffu : 0xff797d82u);
                }
            }

            // One projected polyline per layer. Retain the final point and
            // skip only subpixel steps. Never draw a line to a guessed goal.
            var line = ArrayPool<Vector2>.Shared.Rent(1 + Math.Max(trail.Count, Math.Max(localCount, fullCount)));
            try
            {
                int count = 0;
                void Append(Vector3 point, bool last = false)
                {
                    var p = At(point);
                    if (count == 0 || Vector2.DistanceSquared(line[count - 1], p) >= (last ? .01f : 1f))
                        line[count++] = p;
                }
                void Stroke(uint tint, float thickness)
                {
                    if (count >= 2)
                    {
                        draw.AddPolyline(ref line[0], count, ink, ImDrawFlags.None, thickness + 2);
                        draw.AddPolyline(ref line[0], count, tint, ImDrawFlags.None, thickness);
                    }
                    count = 0;
                }
                if (trail.Count > 0)
                {
                    for (int i = 0; i < trail.Count; ++i) Append(trail[i]);
                    Append(here, true);
                    Stroke(walked, 3);
                }
                if (full)
                {
                    Append(position);
                    for (int i = atlas.Next; i < atlas.FullPath.Count; ++i)
                        Append(atlas.FullPath[i], i == atlas.FullPath.Count - 1);
                    Stroke(global, 6);
                }
                if (plan != null && localCount > 0)
                {
                    Append(position);
                    for (int i = plan.Index; i < localEnd; ++i)
                        Append(plan.Path[i], i == localEnd - 1);
                    Stroke(current, 3);
                    draw.AddCircleFilled(At(plan.Path[localEnd - 1]), 4, current);
                }
            }
            finally { ArrayPool<Vector2>.Shared.Return(line); }
            if (route != null)
            {
                var goal = At(route.Goal);
                draw.AddCircle(goal, 10, ink, 28, 5);
                draw.AddCircle(goal, 10, destination, 28, 2.5f);
                var label = "终点";
                var text = ImGui.CalcTextSize(label);
                var offset = new Vector2(goal.X + text.X + 20 > high.X ? -text.X - 15 : 15, -text.Y / 2);
                draw.AddText(goal + offset + Vector2.One, ink, label);
                draw.AddText(goal + offset, destination, label);
            }
            if (trail.Count > 0 || route != null)
            {
                var at = At(here);
                draw.AddCircleFilled(at, 8, ink, 24);
                draw.AddCircleFilled(at, 5.5f, 0xffffffff, 24);
            }
            if (compact) return;
            var caption = $"北 ↑   ·   每格 {grid:0.##} 米";
            draw.AddText(low + new Vector2(10, 8), 0xffdfd9d4, caption);
            var help = "滚轮缩放   左键拖动   双击切换大图";
            var helpWidth = ImGui.CalcTextSize(help).X;
            if (size.X > helpWidth + ImGui.CalcTextSize(caption).X + 50)
                draw.AddText(new Vector2(high.X - helpWidth - 10, low.Y + 8), 0xffdfd9d4, help);
            int order = 0;
            foreach (var key in keys)
            {
                if (order >= rows * columns) break;
                if (!key.Visible) continue;
                var textAt = new Vector2(low.X + 10 + order % columns * keyWidth,
                    high.Y - height - 8 - (rows - 1 - order / columns) * (height + 4));
                ++order;
                if (textAt.Y < low.Y + height + 12) continue;
                draw.AddRectFilled(textAt - new Vector2(3, 1), textAt + new Vector2(keyWidth - 6, height + 1), 0xd0201d19);
                draw.AddCircleFilled(textAt + new Vector2(4, height / 2), 3.5f, key.Tint);
                draw.AddText(textAt + new Vector2(13, 0), 0xfff2ede7, key.Text);
            }
        }
        finally { draw.PopClipRect(); }
    }
}

