using System.Buffers;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using LocalToolkit.Styling;

namespace Sparrow;

public sealed partial class Plugin
{
    private bool mapOnly, restoreWindow, manualView;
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
        if (disposed) return;
        drive.CaptureTyping(ImGui.GetIO().WantTextInput);
        if (guide?.TryAutoOpen() == true) OpenGuide();
        radiusActive = marginActive = false;
        if (!open) { FinishDistanceEdits(); return; }
        var viewport = ImGui.GetMainViewport();
        float em = ImGui.GetFontSize();
        if (mapOnly)
        {
            ImGui.SetNextWindowViewport(viewport.ID);
            ImGui.SetNextWindowPos(viewport.WorkPos);
            ImGui.SetNextWindowSize(viewport.WorkSize);
        }
        else
        {
            var min=Vector2.Min(viewport.WorkSize,new Vector2(22*em,18*em));
            ImGui.SetNextWindowSizeConstraints(min, new(float.MaxValue));
            if (restoreWindow && normalSize.X > 0)
            {
                ImGui.SetNextWindowPos(normalPos);
                ImGui.SetNextWindowSize(normalSize);
            }
            else ImGui.SetNextWindowSize(Vector2.Min(new(65*em,42*em),viewport.WorkSize*.92f), ImGuiCond.FirstUseEver);
            restoreWindow=false;
        }
        using var appearance=new UiPaint.Scope(settings.UiColors,0,colors);
        foreach(var (slot,tint) in Palette) ImGui.PushStyleColor(slot,UiPaint.Tint(slot,tint));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding,0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding,Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding,em*.28f);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding,em*.21f);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding,new Vector2(.54f,.32f)*em);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing,new Vector2(.5f,.39f)*em);
        try
        {
            var flags=ImGuiWindowFlags.NoCollapse|ImGuiWindowFlags.NoTitleBar|ImGuiWindowFlags.NoScrollbar|
                ImGuiWindowFlags.NoScrollWithMouse;
            if(mapOnly) flags|=ImGuiWindowFlags.NoResize|ImGuiWindowFlags.NoMove|ImGuiWindowFlags.NoSavedSettings;
            bool visible=ImGui.Begin(mapOnly?"SPARROW###SparrowMap":"SPARROW###Sparrow",ref open,flags);
            try
            {
                if(visible)
                {
                    if(!mapOnly)
                    {
                        normalPos=ImGui.GetWindowPos();
                        normalSize=ImGui.GetWindowSize();
                    }
                    Shell(em);
                }
            }
            finally { ImGui.End(); }
            if(!open)
            {
                panel=Panel.Navigation;
                manualTab=0;
                playAt=0;
                if(mapOnly) ToggleMap();
            }
        }
        finally { ImGui.PopStyleVar(6); ImGui.PopStyleColor(Palette.Length); }
        FinishDistanceEdits();
    }

    private void Navigation(float em)
    {
        var width=ImGui.GetContentRegionAvail().X;
        var gap=ImGui.GetStyle().ItemSpacing;
        bool narrow=width<31*em;
        var atlas=AtlasDisplay();
        var plan=route is { State:Phase.Active } or { ReadyPreview:true }?route:null;
        var here=route?.State==Phase.Active || trail.Count==0 ? position : trail.Here;
        var distance=route==null?default:RouteDistance.Measure(plan==null?here:position,route.Goal,
            plan==null?null:atlas.FullPath,atlas.Next);
        var cache=string.IsNullOrWhiteSpace(atlas.Status)?"无数据":atlas.Status;
        if (!cache.StartsWith("网格缓存",StringComparison.Ordinal)) cache="网格缓存 · "+cache;
        if (route!=null && !narrow) cache+="   ·   "+(Busy?risk.Summary:"上次威胁快照");
        ImGui.PushTextWrapPos(0);
        try
        {
            if(pathfinderHold!=null) ImGui.TextColored(Amber,pathfinderHold+"，仅可预览");
            if(!drive.Available) ImGui.TextColored(Amber,drive.Status+"，仅提供预览");
            ImGui.TextUnformatted(message);
            ImGui.TextColored(Muted,cache);
            if(route!=null)
            {
                var speed=float.IsFinite(atlas.Speed) && atlas.Speed>0?$"{atlas.Speed:F1} 米/秒":"—";
                var metric=distance.Planned?"本区余程":"终点直距";
                var remaining=$"{metric} {distance.Meters:F1} 米   ·   速度 {speed}";
                var timing=$"预计 {distance.Estimate(preview?0:atlas.Speed)}   ·   重规划 {route.Replans} 次";
                if(atlas.Repairs>0 && !narrow) timing+=$"（接回原路 {atlas.Repairs} 次）";
                ImGui.TextColored(Amber,remaining);
                if(ImGui.CalcTextSize(remaining).X+ImGui.CalcTextSize(timing).X+2*gap.X<=width)
                    ImGui.SameLine(0,2*gap.X);
                ImGui.TextUnformatted(timing);
            }
        }
        finally { ImGui.PopTextWrapPos(); }
        if(!mapOnly)
        {
            if(!Busy || personal is {FromFlag:true}) Actions(width,em);
            else if(external) ImGui.TextWrapped("停止当前路段后，发起插件仍可续行。要结束整个行程，请在发起插件中停止。");
        }
        Map(here,plan,atlas,distance.Planned);
    }

    private void Actions(float width,float em)
    {
        var ownFlag=personal is {FromFlag:true};
        var gap=ImGui.GetStyle().ItemSpacing.X;
        var cols=width>=37*em?6:3;
        var size=new Vector2(Math.Max(1,MathF.Floor((width-(cols-1)*gap)/cols)),Math.Max(ImGui.GetFrameHeight(),1.96f*em));
        void Action(string text,string command,int order)
        {
            if(order%cols!=0) ImGui.SameLine();
            bool toggle=command=="flag";
            if(toggle) text=ownFlag?"停止前往###SparrowFlag":"前往旗标###SparrowFlag";
            bool primary=order%3==1;
            ImGui.BeginDisabled(ownFlag?!toggle:pathfinderHold!=null&&!command.StartsWith("preview ",StringComparison.Ordinal));
            if(primary) ImGui.PushStyleColor(ImGuiCol.Button,UiPaint.Color(UiPart.Selected,new(.36f,.225f,.103f,1)));
            try
            {
                if(!ImGui.Button(text,size)) return;
                if(ownFlag) RequestStop(true);
                else pending=new(command,true);
            }
            finally
            {
                if(primary) ImGui.PopStyleColor();
                ImGui.EndDisabled();
            }
        }
        Action("预览目标","preview target",0); Action("前往目标","target",1); Action("飞往目标","fly target",2);
        Action("预览旗标","preview flag",3); Action("前往旗标","flag",4); Action("飞往旗标","fly flag",5);
    }

    // Do not expose intermediate typed values to the live threat map or restart
    // a route search on every drag frame. Each field has its own edit lifetime.
    private float? radiusDraft, marginDraft;
    private bool radiusActive, marginActive;

    private static bool DistanceSlider(string label, float value, ref float? draft, float min, float max)
    {
        var preview = draft ?? value;
        if (ImGui.SliderFloat(label, ref preview, min, max, "%.1f 米", ImGuiSliderFlags.AlwaysClamp))
            draft = float.IsFinite(preview) ? Math.Clamp(preview, min, max) : null;
        if (draft == null) return false;
        if (ImGui.IsKeyPressed(ImGuiKey.Escape, false)) draft = null;
        return ImGui.IsItemActive() && !ImGui.IsKeyPressed(ImGuiKey.Enter, false) &&
            !ImGui.IsKeyPressed(ImGuiKey.KeypadEnter, false);
    }

    // Changing tabs or closing the window can skip a slider's deactivation frame.
    private void FinishDistanceEdits()
    {
        static bool Commit(bool active, ref float? draft, ref float value)
        {
            if (active || draft is not { } next) return false;
            draft = null;
            if (value == next) return false;
            value = next;
            return true;
        }

        if (Commit(radiusActive, ref radiusDraft, ref settings.Radius) |
            Commit(marginActive, ref marginDraft, ref settings.Margin))
        {
            refresh = true;
            savedAt = Environment.TickCount64 + 350;
        }
    }

    private void Options()
    {
        var em = ImGui.GetFontSize();
        Section("避怪策略");
        bool changed = Switch("自动避开怪物仇恨范围", ref settings.Avoid);
        if (settings.Avoid)
        {
            ImGui.SetNextItemWidth(Math.Max(4*em,ImGui.GetContentRegionAvail().X-7*em));
            radiusActive = DistanceSlider("估算半径", settings.Radius, ref radiusDraft, 3, 40);
            ImGui.SetNextItemWidth(Math.Max(4*em,ImGui.GetContentRegionAvail().X-7*em));
            marginActive = DistanceSlider("额外安全距离", settings.Margin, ref marginDraft, 0, 15);
            changed |= Switch("参考远处可能出现的怪物", ref settings.UseSites);
        }
        ImGui.TextWrapped("优先绕开敌人。终点在危险区或没有安全通道时，尽量缩短暴露路程。主动前往的目标自身不计入避怪。");
        int preference = Enum.IsDefined(settings.Preference) ? (int)settings.Preference : 0;
        ImGui.SetNextItemWidth(Math.Max(4*em,ImGui.GetContentRegionAvail().X-7*em));
        if (ImGui.Combo("路线偏好", ref preference, new[] { "优先省时", "优先省钱", "优先安全" }, 3))
        {
            settings.Preference = (RoutePreference)preference;
            changed = true;
        }
        ImGui.TextWrapped("SPARROW 自主跨区只走免费出口。费用相同时按全程耗时选路。优先安全会在开启避怪后进一步比较沿途威胁。");
        ImGui.Spacing();
        Section("联动与操作");
        bool ipcChanged = Switch("允许 WAYFINDER 等插件请求导航", ref settings.AllowIpc);
        if(Switch("在本机记录寻路与故障回放",ref settings.RecordRoutes))
            savedAt=Environment.TickCount64+350;
        ImGui.TextWrapped("仅记录导航期间的坐标、路线及移动事件。最多保留 16 段，关闭后停止采集，已有文件仍可回看。输入 /sparrow replay 打开。");
        if (changed || ipcChanged)
        {
            settings.Radius = Math.Clamp(settings.Radius, 3, 40);
            settings.Margin = Math.Clamp(settings.Margin, 0, 15);
            refresh |= changed;
            savedAt = Environment.TickCount64 + 350;
        }
        Section("外观");
        colors.Draw(settings.UiColors,0,value=>{ settings.UiColors=value; savedAt=Environment.TickCount64+350; });
        ImGui.TextWrapped("调整各处的配色与透明度。预览满意后点击「保存配色」。");

        ImGui.PushTextWrapPos(0);
        try { ImGui.TextColored(Muted,$"/sparrow map   ·   /sparrow stop   ·   {BuildLabel}"); }
        finally { ImGui.PopTextWrapPos(); }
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

