using System.Globalization;

namespace UnUPlayer.App.Player;

/// <summary>事件线程独占。只接受加载命令、START_FILE 与最新请求三者一致的进度。</summary>
internal sealed class PlaybackProgressState
{
    private long _generation;
    private long? _lastPublishedMs;

    public double Position { get; private set; }
    public double Duration { get; private set; }

    public void Reset(long generation, double startSeconds)
    {
        _generation = generation;
        // duration 可能早于首次 time-pos，先用本次续播位置。
        Position = double.IsFinite(startSeconds) && startSeconds > 0 ? startSeconds : 0;
        Duration = 0;
        _lastPublishedMs = null;
    }

    public bool IsCurrent(long startedGeneration, long latestGeneration) =>
        _generation != 0 && _generation == startedGeneration && _generation == latestGeneration;

    /// <summary>始终保存最新位置，返回是否应通知界面。每次加载首个位置立即通知，随后限频 5 Hz。</summary>
    public bool UpdatePosition(double seconds, long nowMs)
    {
        Position = seconds;
        if (_lastPublishedMs is long last && nowMs - last < 200) return false;
        _lastPublishedMs = nowMs;
        return true;
    }

    public void UpdateDuration(double seconds) =>
        Duration = double.IsFinite(seconds) && seconds > 0 ? seconds : 0;

    /// <summary>连续等时长文件可能没有属性变化通知。查询失败时保留本代已经观察到的有效值。</summary>
    public bool RefreshDurationOnLoad(string value)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ||
            !double.IsFinite(seconds) || seconds <= 0 || seconds == Duration) return false;
        Duration = seconds;
        return true;
    }
}
