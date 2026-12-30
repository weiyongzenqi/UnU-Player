namespace UnUPlayer.App.Services;

internal static class SettingsLayoutPolicy
{
    // 使用卡片内实际可用宽度，避免侧栏、滚动条和内边距挤掉控件文字。
    internal static int Columns(string? kind, double width) => kind switch
    {
        "presets" => width >= 560 ? 3 : width >= 350 ? 2 : 1,
        "colors" => width >= 760 ? 2 : 1,
        "sliders" => width >= 360 ? 2 : 1,
        "danmaku" => width >= 460 ? 2 : 1,
        "thumbs" => width >= 630 ? 3 : 1,
        "options" => width >= 760 ? 4 : width >= 370 ? 2 : 1,
        _ => 1,
    };
}
