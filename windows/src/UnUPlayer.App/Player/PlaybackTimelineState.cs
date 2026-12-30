namespace UnUPlayer.App.Player;

/// <summary>播放位置始终接收内核更新。拖动预览独立保存，取消后回到最新播放位置。</summary>
internal sealed class PlaybackTimelineState
{
    private double _position;
    private double? _previewFraction;
    public double Duration { get; private set; }
    public bool IsSeeking => _previewFraction.HasValue;
    public double Position => _previewFraction * Duration ?? _position;

    public void Update(double position, double duration)
    {
        var timeline = MediaControlPolicy.ResolveTimeline(position, duration);
        Duration = timeline.DurationSeconds;
        _position = timeline.PositionSeconds;
        if (Duration <= 0) _previewFraction = null;
    }

    public static double Fraction(double x, double width) =>
        width > 0 && double.IsFinite(width) && double.IsFinite(x) ? Math.Clamp(x / width, 0, 1) : 0;

    public static double BubbleLeft(double x, double width, double bubbleWidth) =>
        Math.Clamp(x - bubbleWidth / 2, 0, Math.Max(0, width - bubbleWidth));

    public void Preview(double x, double width)
    {
        if (Duration > 0) _previewFraction = Fraction(x, width);
    }

    public double? Finish(bool commit)
    {
        if (!IsSeeking) return null;
        if (commit) _position = Position;
        _previewFraction = null;
        return commit ? _position : null;
    }

    public static string FormatTime(long seconds) => seconds >= 3600
        ? $"{seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}"
        : $"{seconds / 60:00}:{seconds % 60:00}";
}
