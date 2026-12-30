using System.Globalization;

namespace UnUPlayer.App.Player;

internal enum TechnicalSampling { None, Snapshot, Overlay, Details }

internal static class PlaybackViewPolicy
{
    public const int HideDelayMs = 1400;
    public const int BufferDelayMs = 400;
    public const int MinZoom = 50;
    public const int MaxZoom = 400;
    public const int DefaultZoom = 100;
    public const int MinBrightness = -100;
    public const int MaxBrightness = 100;

    public static string BrightnessArgument(int value) =>
        Math.Clamp(value, MinBrightness, MaxBrightness).ToString(CultureInfo.InvariantCulture);

    public static TechnicalSampling Sampling(bool visible, bool running, bool details, bool overlay)
    {
        if (!visible) return TechnicalSampling.None;
        if (details) return running ? TechnicalSampling.Details : TechnicalSampling.Snapshot;
        return running && overlay ? TechnicalSampling.Overlay : TechnicalSampling.None;
    }

    // 暂停时仍应能看清画面，静止的鼠标无需长时间占用控制栏。
    public static bool CanHide(bool ended, bool interacting, bool panelOpen, bool keyboardFocus) =>
        !ended && !interacting && !panelOpen && !keyboardFocus;

    public static bool HideCursor(bool controlsHidden, bool running, bool active, bool pointerInside) =>
        controlsHidden && running && active && pointerInside;

    public static double? RetryPosition(string reason, double position) =>
        reason.StartsWith("ERROR", StringComparison.Ordinal)
            ? double.IsFinite(position) && position > 0 ? position : 0d
            : null;

    public static bool IsPendingRetry((long Generation, int Index)? pending, long generation, int index, double? retryAt) =>
        retryAt.HasValue && pending is { } active && active.Generation == generation && active.Index == index;

    // mpv 使用以 2 为底的指数，基准是适应窗口的画面尺寸。
    public static string ZoomArgument(int percent) =>
        Math.Log2(Math.Clamp(percent, MinZoom, MaxZoom) / 100d).ToString("0.######", CultureInfo.InvariantCulture);
}
