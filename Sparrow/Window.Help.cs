using Dalamud.Bindings.ImGui;

namespace Sparrow;

public sealed partial class Plugin
{
    private static void Features()
    {
        Section("开始导航");
        ImGui.TextWrapped("选中角色或物品，或在游戏地图上按 Ctrl 加鼠标右键插旗。在「路线导航」先预览，再按需选择前往或飞往。飞行需先骑乘，水下导航需先潜水。");
        ImGui.TextWrapped("跨区旗标会经已核实的免费步行出口前往。飞行中请先着陆。由其他插件安排的传送和任务，请在发起插件中设置。");
        Section("看懂路线图");
        ImGui.TextWrapped("地图上方为北。白点是你，浅绿色是终点，青色是已走轨迹，蓝紫色是本区全程规划，黄色是当前路段。红圈表示现场威胁，灰圈表示远处推测范围。绿色和橙色散点表示近处地面与网格边界。");
        ImGui.TextWrapped("拖动平移，滚轮缩放，双击放大或还原。点击「适应路线」重置视野。只有完整路线才显示预计余程，否则显示终点直距。预计时间不含交互、战斗和换区。");
        Section("暂停和结束");
        ImGui.TextWrapped("手动移动时会暂让控制。松开按键并站稳后，自主导航会继续。关闭窗口不会停止移动。点击停止按钮或输入 /sparrow stop 可结束自主导航。要结束外部行程，请在发起插件中停止。");
        Section("常用命令");
        ImGui.TextWrapped("/sparrow map   打开大图\n/sparrow preview flag   预览旗标\n/sparrow target   前往选中目标\n/sparrow fly flag   飞往旗标\n/sparrow go X Y Z   按世界坐标前往\n/sparrow travel 区域号 X Y Z   跨区步行\n/sparrow replay   只读回放\n/sparrow settings   打开设置\n/sparrow guide   重新阅读教程");
    }

    private static void Changes()
    {
        Section("0.2.0.25   避怪距离编辑");
        ImGui.TextWrapped("调整估算半径和额外安全距离时，滑块即时显示数值。松开滑块、按回车或移开焦点后才应用新值，避免输入时反复重算路线。");
        Section("0.2.0.24   窗口与使用说明");
        ImGui.TextWrapped("路线导航、故障回放和设置有独立页面。宽窗口在左侧选页，窄窗口在顶部切换。设置中可自定义界面配色与透明度。");
        ImGui.TextWrapped("新手教程移入「使用说明」。首次使用和更新后自动打开一次，同一版本重新加载时不会重复打开。");
        Section("0.2.0.23   飞行接续");
        ImGui.TextWrapped("长途飞行先查近处通路。在飞行和潜水时提前计算下一段，衔接前按照实际位置复核碰撞和威胁。");
        Section("0.2.0.22   绕行与跨区");
        ImGui.TextWrapped("增加坡缘、墙壁和头顶净空检查。根据地面连通情况调整起降点，跟进原选中目标的移动，按偏好比较跨区免费出口。");
        Section("0.2.0.21   近距离接近");
        ImGui.TextWrapped("飞行转弯前复核前方遮挡，改善上下层目标和临近终点的路线选择。");
    }
}
