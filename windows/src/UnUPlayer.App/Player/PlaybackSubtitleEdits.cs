namespace UnUPlayer.App.Player;

/// <summary>临时字幕样式只覆盖本次加载中实际修改的字段。换片或重播时重新跟随全局设置。</summary>
internal sealed class PlaybackSubtitleEdits
{
    private long _generation;
    public double? Scale { get; set; }
    public double? BorderSize { get; set; }
    public bool? Bold { get; set; }
    public bool HasChanges => Scale.HasValue || BorderSize.HasValue || Bold.HasValue;

    public void Clear()
    {
        Scale = null;
        BorderSize = null;
        Bold = null;
    }

    public SubtitleStyleSnapshot Resolve(long generation, SubtitleStyleSnapshot defaults)
    {
        if (_generation != generation)
        {
            _generation = generation;
            Clear();
        }
        if (!HasChanges) return defaults;
        return defaults with
        {
            Scale = Scale is double scale ? SubtitleStyle.NormalizeScale(scale) : defaults.Scale,
            BorderSize = BorderSize is double border ? SubtitleStyle.NormalizeBorderSize(border) : defaults.BorderSize,
            Bold = Bold ?? defaults.Bold,
        };
    }
}
