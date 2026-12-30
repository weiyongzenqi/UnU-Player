namespace UnUPlayer.App.Player;

// 尺寸和 DPI 作为同一份快照发布，不能把新屏幕的缩放应用到暂停时保留的旧画布。
internal sealed record VideoPanelLayout(int Width, int Height, float Scale)
{
    // 弹幕字号可限幅，组合矩阵必须使用面板的真实缩放比例。
    // 拖动时先用合成矩阵缩放上一帧。尺寸稳定后由下一帧视频重建缓冲，暂停时无需定时唤醒。
    internal const int ResizeDelayMs = 120;
    internal long? RequestedAtMs { get; init; }

    internal bool ReadyToResize(long nowMs) =>
        RequestedAtMs is not { } changed || nowMs - changed >= ResizeDelayMs;

    public float OverlayScale => Math.Clamp(Scale, 1f, 4f);

    public float ScaleFor(int appliedWidth, int appliedHeight, float previousScale) =>
        Width == appliedWidth && Height == appliedHeight ? OverlayScale : previousScale;

    // 交换链以物理像素渲染，SwapChainPanel 以逻辑像素合成。暂停时旧页继续等比居中。
    public System.Numerics.Matrix3x2 TransformFor(int bufferWidth, int bufferHeight)
    {
        var displayWidth = (PanelWidth ?? Width) / Scale;
        var displayHeight = (PanelHeight ?? Height) / Scale;
        var factor = Math.Min(displayWidth / bufferWidth, displayHeight / bufferHeight);
        return new(factor, 0, 0, factor,
            Math.Max(0, (displayWidth - bufferWidth * factor) * 0.5f),
            Math.Max(0, (displayHeight - bufferHeight * factor) * 0.5f));
    }

    public int? PanelWidth { get; init; }
    public int? PanelHeight { get; init; }
}

/// <summary>已呈现的纯视频可从双缓冲的上一页取回。已合成的画面只能复用独立的纯视频纹理。</summary>
internal enum VideoFrameSource { Empty, Presented, Cached, Hidden }

internal enum VideoFrameAction { Idle, Direct, Composite, CacheHidden, CapturePresented, Replay, RefreshPresented }

internal static class VideoFramePolicy
{
    // 隐藏时也需要为当前代次的首帧翻转一次，否则带视频的下一集会一直静音等待门控超时。
    public static bool NeedsFirstPresent(PauseGate.FrameToken frame, long generation) =>
        frame.Armed && frame.Generation == generation;

    public static VideoFrameAction Select(VideoFrameSource source, bool newFrame, bool visible,
        bool overlay, bool dirty, bool canReadPrevious, bool layoutChanged = false)
    {
        if (!visible) return newFrame ? VideoFrameAction.CacheHidden : VideoFrameAction.Idle;
        if (newFrame) return overlay || !canReadPrevious ? VideoFrameAction.Composite : VideoFrameAction.Direct;
        return source switch
        {
            VideoFrameSource.Hidden => VideoFrameAction.Replay,
            VideoFrameSource.Cached when dirty || layoutChanged => VideoFrameAction.Replay,
            VideoFrameSource.Presented when overlay && (dirty || layoutChanged) => VideoFrameAction.CapturePresented,
            VideoFrameSource.Presented when layoutChanged && canReadPrevious => VideoFrameAction.RefreshPresented,
            _ => VideoFrameAction.Idle,
        };
    }
}
