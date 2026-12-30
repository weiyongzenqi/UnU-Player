using System.Diagnostics;
using System.Text.RegularExpressions;

namespace UnUPlayer.App.Player;

/// <summary>
/// 默认音轨/字幕轨匹配规则（与 Android 语义一致）：
/// 对轨道的 title + language 做忽略大小写正则匹配；空 pattern 不自动选轨；
/// 非法正则或超长 pattern 退化为忽略大小写的字面子串匹配，并限制正则执行超时避免 ReDoS。
/// </summary>
public static class PlayerTrackPattern
{
    public const int MaxPatternLength = 256;
    public const string DefaultAudioPattern =
        @"ja-Jpan-JP|Japanese|日本語|日语|日文|\bja\b|\bjpn\b";
    public const string DefaultSubtitlePattern =
        @"zh-Hans-cn|zh-Hans|Simplified Chinese|简体|简中|中文字幕|\bchs\b|\bsc\b|zh_CN|zho|chi";

    private const int TotalMatchBudgetMs = 200;
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);

    public static bool Matches(PlayerTrackInfo track, string? pattern)
    {
        ArgumentNullException.ThrowIfNull(track);
        if (string.IsNullOrWhiteSpace(pattern)) return false;
        var trimmed = pattern.Trim();
        if (trimmed.Length == 0) return false;
        var matcher = Prepare(trimmed);
        return matcher.IsMatch(SearchableText(track));
    }

    /// <summary>在轨道列表中按顺序返回首个匹配的非专辑封面轨道；无匹配返回 null。</summary>
    public static PlayerTrackInfo? FindFirstMatch(
        IReadOnlyList<PlayerTrackInfo> tracks,
        string type,
        string? pattern)
    {
        if (tracks is null || string.IsNullOrWhiteSpace(pattern)) return null;
        var trimmed = pattern.Trim();
        if (trimmed.Length == 0) return null;
        var matcher = Prepare(trimmed);
        var stopwatch = Stopwatch.StartNew();
        foreach (var track in tracks)
        {
            if (!string.Equals(track.Type, type, StringComparison.Ordinal)) continue;
            if (track.IsAlbumArt) continue;
            if (stopwatch.ElapsedMilliseconds > TotalMatchBudgetMs) return null;
            if (matcher.IsMatch(SearchableText(track))) return track;
        }
        return null;
    }

    private static string SearchableText(PlayerTrackInfo track) =>
        string.IsNullOrEmpty(track.Language)
            ? track.Title ?? string.Empty
            : $"{track.Title} {track.Language}";

    private static PatternMatcher Prepare(string trimmed)
    {
        if (trimmed.Length > MaxPatternLength) return new PatternMatcher(trimmed, regex: null, literalOnly: true);
        try
        {
            return new PatternMatcher(
                trimmed,
                new Regex(trimmed, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout),
                literalOnly: false);
        }
        catch (ArgumentException)
        {
            return new PatternMatcher(trimmed, regex: null, literalOnly: true);
        }
    }

    private sealed class PatternMatcher
    {
        private readonly string _literal;
        private readonly Regex? _regex;
        private readonly bool _literalOnly;

        public PatternMatcher(string literal, Regex? regex, bool literalOnly)
        {
            _literal = literal;
            _regex = regex;
            _literalOnly = literalOnly;
        }

        public bool IsMatch(string input)
        {
            if (_literalOnly || _regex is null)
            {
                return input.Contains(_literal, StringComparison.OrdinalIgnoreCase);
            }
            try
            {
                return _regex.IsMatch(input);
            }
            catch (RegexMatchTimeoutException)
            {
                return input.Contains(_literal, StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
