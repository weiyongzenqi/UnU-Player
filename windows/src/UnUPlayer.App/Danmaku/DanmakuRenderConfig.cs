namespace UnUPlayer.App.Danmaku;

/// <summary>
/// 弹幕渲染配置，语义与 Android 端 DanmakuConfig 对齐。
/// 默认值用于全局设置回退；调用方负责在写入设置时做范围归一。
/// Enabled 为总开关：关闭时引擎清空活跃项并停止激活，宿主同时跳过弹幕叠层绘制。
/// </summary>
public sealed record DanmakuRenderConfig(
    bool Enabled = true,
    float Opacity = 1.0f,
    float FontSize = 0f,
    float DisplayArea = 1.0f,
    float SpeedMultiplier = 1.0f,
    float StrokeWidth = 2.0f,
    bool HideScroll = false,
    bool HideTop = false,
    bool HideBottom = false,
    double TimeOffsetSec = 0.0,
    int MaxOnScreen = 0);
