namespace UnUPlayer.App.Danmaku;

public enum DanmakuSource
{
    Dandanplay,
    Bilibili,
    Local,
    Custom,
}

public enum DanmakuMode
{
    Scroll = 1,
    Bottom = 4,
    Top = 5,
    Reverse = 6,
    Special = 7,
}

public static class DanmakuModeExtensions
{
    /// <summary>未知模式码按最常见滚动弹幕兜底，对齐 Android 端语义。</summary>
    public static DanmakuMode FromCode(int code) => code switch
    {
        4 => DanmakuMode.Bottom,
        5 => DanmakuMode.Top,
        6 => DanmakuMode.Reverse,
        7 => DanmakuMode.Special,
        _ => DanmakuMode.Scroll,
    };
}

/// <summary>归一化后的单条弹幕；timeSec 为相对视频开头的秒数，color 为 0xRRGGBB。</summary>
public sealed record DanmakuEntry(
    double TimeSec,
    DanmakuMode Mode,
    int Color,
    string Text,
    DanmakuSource Source,
    int? FontSize = null);
