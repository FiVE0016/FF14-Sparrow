using System.Numerics;
using Dalamud.Bindings.ImGui;
using LocalToolkit.Styling;

namespace Sparrow;

public sealed partial class Plugin
{
    private static readonly (Panel Page,string Title,string Short,string Tip)[] Pages=
    [
        (Panel.Navigation,"路线导航","导航","地图、预览与出发"),
        (Panel.Review,"故障回放","回放","查看本机行程记录"),
        (Panel.Settings,"设置","设置","避怪、联动与配色"),
        (Panel.Manual,"使用说明","说明","教程、历史与推荐")
    ];

    private void Shell(float em)
    {
        var origin=ImGui.GetCursorScreenPos();
        var area=ImGui.GetContentRegionAvail();
        if(area.X<1 || area.Y<1) return;
        var expanded=mapOnly;
        bool rail=!expanded && area.X>=46*em && area.Y>=25*em;
        var railWidth=rail?MathF.Round(Math.Clamp(area.X*.208f,12.8f*em,15.8f*em)):0;
        if(rail) SideBar(origin,new(railWidth,area.Y),em);
        var start=origin+new Vector2(railWidth,0);
        var width=area.X-railWidth;
        var header=(rail?3.5f:2.7f)*em;
        TopBar(start,width,header,em,rail);
        if(!open) return;
        var top=start.Y+header;
        if(!expanded && !rail)
        {
            var slot=(width-em)/Pages.Length;
            for(int i=0;i<Pages.Length;i++)
                NavItem(i,new(start.X+.5f*em+i*slot,top+.3f*em),new(slot,2.15f*em),em,true);
            top+=2.5f*em;
        }

        var margin=(expanded?.37f:rail?.85f:.55f)*em;
        var contents=new Vector2(width-margin*2,origin.Y+area.Y-top-margin*2);
        if(contents.X<1 || contents.Y<1) return;
        ImGui.SetCursorScreenPos(Pixel(new(start.X+margin,top+margin)));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding,new Vector2(rail?.9f:.58f)*em);
        try
        {
            var visible=ImGui.BeginChild("##SparrowPanel"+panel,contents,true,
                panel==Panel.Manual?ImGuiWindowFlags.NoScrollbar|ImGuiWindowFlags.NoScrollWithMouse:ImGuiWindowFlags.None);
            try
            {
                if(!visible) return;
                switch(panel)
                {
                    case Panel.Navigation: Navigation(em); break;
                    case Panel.Review: ReplayPanel(); break;
                    case Panel.Settings: Options(); break;
                    case Panel.Manual: GuideTabs.Draw(ref manualTab,guide,Features,Changes); break;
                }
            }
            finally { ImGui.EndChild(); }
        }
        finally { ImGui.PopStyleVar(); }
    }

    private void SideBar(Vector2 origin, Vector2 size,float em)
    {
        var d=ImGui.GetWindowDrawList();
        var bottom=origin+size;
        var brand=Math.Clamp(size.Y*.135f,3.7f*em,5.2f*em);
        var left=origin.X+.62f*em;
        var right=bottom.X-.62f*em;
        d.AddRectFilled(origin,bottom,UiPaint.Ink(UiPart.Rail,0xf4080706));
        var glow=UiPaint.Ink(UiPart.Decoration,0xff4896e9);
        glow=(glow&0x00ffffff)|((glow>>24)/6<<24);
        d.AddRectFilledMultiColor(origin,origin+new Vector2(size.X,brand),glow,0,0,0);
        d.AddLine(new(bottom.X-1,origin.Y),bottom-Vector2.UnitX,EdgeInk);
        var mid=origin.Y+brand*.5f;
        var r=Math.Min(brand*.35f,1.58f*em);
        Emblem(new(left+r,mid),r);
        var x=left+2*r+.58f*em;
        Label(new(x,mid-.61f*em),"SPARROW",TitleInk);
        Label(new(x,mid+.62f*em),"路线与跨区导航",MutedInk);
        var top=origin.Y+brand;
        var h=Math.Min(4.18f*em,(size.Y-brand-7.8f*em)*.25f);
        for(int i=0;i<Pages.Length;i++)
        {
            if(i is 0 or 2)
            {
                var group=i==0?"行程":"工具与帮助";
                var y=top+.95f*em;
                Label(new(left+.54f*em,y),group,MutedInk);
                d.AddLine(new(left+1.18f*em+ImGui.CalcTextSize(group).X,y),new(right-.46f*em,y),EdgeInk);
                top+=2*em;
            }
            NavItem(i,new(left,top),new(right-left,h-.23f*em),em,false);
            top+=h;
        }
        d.AddLine(new(left,bottom.Y-2.47f*em),new(right,bottom.Y-2.47f*em),EdgeInk);
        Label(new(left+.52f*em,bottom.Y-1.24f*em),BuildLabel,MutedInk);
    }

    private void NavItem(int index,Vector2 pos,Vector2 extent,float em,bool compact)
    {
        var item=Pages[index];
        var d=ImGui.GetWindowDrawList();
        ImGui.SetCursorScreenPos(Pixel(pos));
        if(ImGui.InvisibleButton("##SparrowNav"+index,extent) && panel!=item.Page)
        {
            if(item.Page==Panel.Manual) manualTab=0;
            SelectPanel(item.Page);
        }
        bool active=panel==item.Page;
        bool hover=ImGui.IsItemHovered() || ImGui.IsItemFocused();
        var end=pos+extent;
        var center=(pos+end)*.5f;
        if(active || hover) d.AddRectFilled(pos,end,active?UiPaint.Ink(UiPart.Selected,0xeb193652):
            UiPaint.Ink(UiPart.Hover,0xd7213144),em*.24f);
        if(compact)
        {
            Label(center,extent.X<5.1f*em?item.Short:item.Title,active?AccentInk:TextInk,.5f);
            if(active) d.AddLine(new(pos.X,end.Y),end,AccentInk,2);
            return;
        }
        if(active) d.AddRectFilled(new(pos.X,center.Y-.72f*em),new(pos.X+.18f*em,center.Y+.72f*em),AccentInk);
        Glyph(item.Page,new(pos.X+1.38f*em,center.Y),1.1f*em,active?AccentInk:TextInk);
        bool detail=extent.Y>=3.15f*em;
        Label(new(pos.X+2.7f*em,center.Y-(detail?.62f:0)*em),item.Title,active||hover?TitleInk:TextInk);
        if(detail) Label(new(pos.X+2.7f*em,center.Y+.64f*em),item.Tip,MutedInk);
        Label(new(end.X-.66f*em,center.Y-(detail?.62f:0)*em),$"{index+1:00}",active?AccentInk:MutedInk,1);
    }

    private void TopBar(Vector2 start,float width,float height,float em,bool rail)
    {
        var d=ImGui.GetWindowDrawList();
        var end=start+new Vector2(width,height);
        var left=start.X+.82f*em;
        var right=end.X-.5f*em;
        var mid=start.Y+height*.5f;
        d.AddRectFilled(start,end,UiPaint.Ink(UiPart.Header,0xf5191715));
        DrawFlightLines(start,end);
        d.AddLine(new(start.X,end.Y-1),end-Vector2.UnitY,EdgeInk);

        var close=new Vector2(right-em,mid);
        ImGui.SetCursorScreenPos(close-new Vector2(em));
        if(ImGui.InvisibleButton("##SparrowClose",new Vector2(2*em))) open=false;
        var hover=ImGui.IsItemHovered()||ImGui.IsItemFocused();
        if(hover) d.AddRectFilled(close-new Vector2(.91f*em),close+new Vector2(.91f*em),UiPaint.Ink(UiPart.Hover,0xd7213144),em*.2f);
        var line=new Vector2(.31f*em);
        d.AddLine(close-line,close+line,hover?AccentInk:TitleInk,1.6f);
        line.Y=-line.Y;
        d.AddLine(close-line,close+line,hover?AccentInk:TitleInk,1.6f);
        right-=2.4f*em;
        bool compact=width<34*em;
        bool Tool(string text)
        {
            var size=new Vector2(ImGui.CalcTextSize(text).X+1.22f*em,ImGui.GetFrameHeight());
            right-=size.X;
            ImGui.SetCursorScreenPos(Pixel(new(right,mid-size.Y*.5f)));
            right-=.45f*em;
            return ImGui.Button(text,size);
        }
        if(panel is Panel.Navigation or Panel.Review)
        {
            if(Tool(mapOnly?"还原":compact?"大图":"放大地图")) ToggleMap();
            if(panel==Panel.Navigation && Tool(compact?"全览":"适应路线")) ResetMapView();
        }
        if(Busy && Tool(compact?"停止":preview?"停止预览":external?"停止路段":"停止导航")) RequestStop(true);

        if(rail) Glyph(panel,new(left+.84f*em,mid),1.17f*em,AccentInk);
        else Emblem(new(left+.84f*em,mid),.83f*em);
        left+=2.12f*em;
        string title=rail?Pages[(int)panel].Title:"SPARROW";
        float titleWidth=ImGui.CalcTextSize(title).X;
        if(left+titleWidth<=right)
        {
            Label(new(left,mid),title,TitleInk);
            left+=titleWidth+1.1f*em;
        }
        var state=personal!=null && !ActiveLeg?"等待恢复":Busy?external?"外部导航":preview?"计算预览":"自主导航":"空闲";
        if(left+.94f*em+ImGui.CalcTextSize(state).X<right)
        {
            d.AddCircleFilled(new(left,mid),.16f*em,Busy?AccentInk:MutedInk,16);
            Label(new(left+.55f*em,mid),state,Busy?AccentInk:MutedInk);
        }
        var root=ImGuiP.GetCurrentWindow();
        if((root.Flags&ImGuiWindowFlags.NoMove)==0 && ImGui.IsWindowHovered() &&
            ImGui.IsMouseHoveringRect(start,end) && !ImGui.IsAnyItemHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            ImGuiP.StartMouseMovingWindow(root);
    }

    // Modulate the line vertices themselves so the header underneath stays
    // untouched, including custom transparent or tinted backgrounds.
    private static void DrawFlightLines(Vector2 start,Vector2 end)
    {
        var d=ImGui.GetWindowDrawList();
        var width=(end.X-start.X)*.58f;
        var x=end.X-width;
        float h=end.Y-start.Y;
        var color=UiPaint.Ink(UiPart.Decoration,0xff519ff1);
        var first=d.VtxBuffer.Size;
        d.PushClipRect(start,end,true);
        try
        {
            for(int i=0;i<15;i++)
            {
                float v=i/14f;
                var ink=(color&0x00ffffffu)|(uint)((color>>24)*(i%4==0?.23f:.113f))<<24;
                d.AddBezierCubic(new(x,start.Y+h*(.08f+v*.8f)),new(x+width*.34f,start.Y+h*(.9f+v*.35f)),
                    new(x+width*.58f,start.Y+h*(v*.54f-.39f)),new(end.X,start.Y+h*(v*.91f+.03f)),ink,1f,28);
            }
            GuideArt.FadeLeft(d,first,x,width*.48f);
        }
        finally { d.PopClipRect(); }
    }
}
