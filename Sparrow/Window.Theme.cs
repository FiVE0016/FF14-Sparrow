using System.Numerics;
using Dalamud.Bindings.ImGui;
using LocalToolkit.Styling;

namespace Sparrow;

public sealed partial class Plugin
{
    private readonly UiColorEditor colors = new();
    private static Vector4 Amber => UiPaint.Color(UiPart.Accent,new(1,.72f,.33f,1));
    private static Vector4 Muted => UiPaint.Color(UiPart.Muted,new(.68f,.7f,.76f,1));
    private static uint AccentInk => UiPaint.Pack(Amber);
    private static uint MutedInk => UiPaint.Pack(Muted);
    private static uint TitleInk => UiPaint.Ink(UiPart.Title,0xfff2f5fc);
    private static uint EdgeInk => UiPaint.Ink(UiPart.Border,0xad615b55);
    private static uint TextInk => UiPaint.Ink(UiPart.Text,0xffdedde1);
    private static readonly string BuildLabel="v"+typeof(Plugin).Assembly.GetName().Version;
    private static readonly (ImGuiCol Slot,Vector4 Tint)[] Palette=
    [
        (ImGuiCol.WindowBg,new(.032f,.038f,.049f,.975f)),
        (ImGuiCol.ChildBg,new(.059f,.065f,.078f,.98f)),
        (ImGuiCol.PopupBg,new(.066f,.070f,.085f,.99f)),
        (ImGuiCol.Text,new(.92f,.91f,.89f,1)),
        (ImGuiCol.TextDisabled,new(.68f,.70f,.76f,1)),
        (ImGuiCol.Border,new(.32f,.32f,.35f,.65f)),
        (ImGuiCol.Separator,new(.32f,.32f,.35f,.65f)),
        (ImGuiCol.Header,new(.33f,.20f,.10f,.95f)),
        (ImGuiCol.HeaderHovered,new(.40f,.25f,.12f,.96f)),
        (ImGuiCol.HeaderActive,new(.50f,.29f,.11f,1)),
        (ImGuiCol.Button,new(.15f,.16f,.19f,1)),
        (ImGuiCol.ButtonHovered,new(.43f,.27f,.13f,1)),
        (ImGuiCol.ButtonActive,new(.58f,.35f,.12f,1)),
        (ImGuiCol.FrameBg,new(.10f,.11f,.135f,1)),
        (ImGuiCol.FrameBgHovered,new(.27f,.20f,.15f,1)),
        (ImGuiCol.FrameBgActive,new(.36f,.23f,.13f,1)),
        (ImGuiCol.ScrollbarBg,new(.023f,.023f,.03f,.8f)),
        (ImGuiCol.ScrollbarGrab,new(.39f,.35f,.30f,.90f)),
        (ImGuiCol.ScrollbarGrabHovered,new(.55f,.46f,.36f,1)),
        (ImGuiCol.ScrollbarGrabActive,new(.70f,.54f,.35f,1)),
        (ImGuiCol.CheckMark,new(1,.72f,.33f,1)),
        (ImGuiCol.SliderGrab,new(.95f,.64f,.32f,1)),
        (ImGuiCol.SliderGrabActive,new(1,.79f,.43f,1)),
        (ImGuiCol.TextSelectedBg,new(.71f,.42f,.20f,.5f)),
        (ImGuiCol.NavHighlight,new(1,.75f,.45f,1)),
        (ImGuiCol.ResizeGrip,new(.85f,.57f,.27f,.45f)),
        (ImGuiCol.ResizeGripHovered,new(.93f,.62f,.29f,.92f)),
        (ImGuiCol.ResizeGripActive,new(1,.74f,.38f,1))
    ];

    private static Vector2 Pixel(Vector2 p) => new(MathF.Round(p.X),MathF.Round(p.Y));
    private static void Label(Vector2 p,string text,uint ink,float align=0)
    {
        var size=ImGui.CalcTextSize(text);
        ImGui.GetWindowDrawList().AddText(Pixel(p-new Vector2(size.X*align,size.Y*.5f)),ink,text);
    }

    private static void Emblem(Vector2 c,float r)
    {
        var d=ImGui.GetWindowDrawList();
        d.AddCircleFilled(c,r,0xff191512,40);
        d.AddCircle(c,r,AccentInk,40,Math.Max(1,r*.065f));
        d.AddTriangleFilled(c+new Vector2(-.83f,-.13f)*r,c+new Vector2(.62f,-.53f)*r,
            c+new Vector2(.06f,.04f)*r,AccentInk);
        d.AddTriangleFilled(c+new Vector2(-.28f,.20f)*r,c+new Vector2(.62f,-.17f)*r,
            c+new Vector2(.24f,.47f)*r,UiPaint.Ink(UiPart.Decoration,0xff428cdd));
    }

    private static void Glyph(Panel item,Vector2 c,float em,uint ink)
    {
        var d=ImGui.GetWindowDrawList();
        var width=Math.Max(1.2f,em*.078f);
        Vector2 P(float x,float y)=>c+new Vector2(x,y)*em;
        void Stroke(float x,float y,float u,float v)=>d.AddLine(P(x,y),P(u,v),ink,width);
        switch(item)
        {
            case Panel.Navigation:
                d.AddCircle(P(-.35f,.32f),.12f*em,ink,16,width);
                d.AddCircle(P(.35f,-.32f),.12f*em,ink,16,width);
                d.AddBezierCubic(P(-.35f,.2f),P(-.32f,-.49f),P(.32f,.49f),P(.35f,-.2f),ink,width);
                break;
            case Panel.Review:
                d.AddCircle(c,.47f*em,ink,32,width);
                d.AddTriangleFilled(P(-.1f,-.19f),P(.21f,0),P(-.1f,.19f),ink);
                break;
            case Panel.Settings:
                for(int i=-1;i<=1;i++)
                {
                    var x=i==0?-.18f:.16f;
                    var y=i*.35f;
                    Stroke(-.46f,y,x-.10f,y);
                    Stroke(x+.10f,y,.46f,y);
                    d.AddCircle(P(x,y),em*.10f,ink,14,width);
                }
                break;
            case Panel.Manual:
                for(int side=-1;side<=1;side+=2)
                {
                    Stroke(0,-.32f,side*.45f,-.43f); Stroke(0,.43f,side*.45f,.32f);
                    Stroke(side*.45f,-.43f,side*.45f,.32f);
                }
                Stroke(0,-.32f,0,.43f);
                break;
        }
    }

    private static void Section(string text)
    {
        var d=ImGui.GetWindowDrawList();
        var em=ImGui.GetFontSize();
        ImGui.Spacing();
        var start=ImGui.GetCursorScreenPos();
        var end=start.X+ImGui.GetContentRegionAvail().X;
        d.AddRectFilled(start,start+new Vector2(.17f,1)*em,AccentInk);
        ImGui.SetCursorPosX(ImGui.GetCursorPosX()+.65f*em);
        ImGui.TextColored(Amber,text);
        float x=ImGui.GetItemRectMax().X+.6f*em;
        if(x<end) d.AddLine(new(x,start.Y+.5f*em),new(end,start.Y+.5f*em),EdgeInk);
        ImGui.Spacing();
    }

    private static bool Switch(string text,ref bool value)
    {
        var em=ImGui.GetFontSize();
        var start=ImGui.GetCursorScreenPos();
        var len=ImGui.CalcTextSize(text).X;
        var available=ImGui.GetContentRegionAvail().X;
        if(available<len+2.7f*em)
        {
            var toggled=ImGui.Checkbox("##small"+text,ref value);
            ImGui.SameLine();
            ImGui.TextWrapped(text);
            return toggled;
        }
        var size=new Vector2(len+2.65f*em,1.5f*em);
        bool click;
        ImGui.PushStyleColor(ImGuiCol.Button,Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered,Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive,Vector4.Zero);
        try { click=ImGui.Button("##toggle"+text,size); }
        finally { ImGui.PopStyleColor(3); }
        if(click) value=!value;
        var hover=ImGui.IsItemHovered()||ImGui.IsItemFocused();
        var d=ImGui.GetWindowDrawList();
        var r=.53f*em;
        var a=start+new Vector2(0,size.Y*.5f-r);
        var b=a+new Vector2(2.05f*em,2*r);
        d.AddRectFilled(a,b,value?UiPaint.Ink(UiPart.ToggleOn,0xff3289d1):UiPaint.Ink(UiPart.ToggleOff,0xff302b28),r);
        d.AddRect(a,b,hover?AccentInk:EdgeInk,r);
        d.AddCircleFilled(new(value?b.X-r:a.X+r,a.Y+r),.7f*r,UiPaint.Ink(UiPart.Knob,0xfff0f2f7),24);
        Label(start+new Vector2(2.65f*em,size.Y*.5f),text,hover?TitleInk:TextInk);
        return click;
    }
}
