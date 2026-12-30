using System.Globalization;
using System.Text.RegularExpressions;

namespace UnUPlayer.App.Media;

/// <summary>
/// 从文件名提取季号/集号（与 Android EpisodeNumberExtractor 规则一致）：
/// SxxExx 优先；否则依次尝试“第 N 话/集”、EP/E N、方括号数字、横线/下划线数字。
/// </summary>
public static class EpisodeNumberExtractor
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);

    private static readonly Regex SxxExxRegex = new(
        @"S(\d{1,2})\s*E(\d{1,3})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        MatchTimeout);

    private static readonly Regex ChineseEpisodeRegex = new(
        @"第\s*(\d{1,3})\s*[话話集]",
        RegexOptions.CultureInvariant,
        MatchTimeout);

    private static readonly Regex EpRegex = new(
        @"\bEP?\s*(\d{1,3})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        MatchTimeout);

    private static readonly Regex BracketRegex = new(
        @"[\[【]\s*(\d{1,3})\s*[\]】]",
        RegexOptions.CultureInvariant,
        MatchTimeout);

    private static readonly Regex DashRegex = new(
        @"[\-_]\s*(\d{1,3})\s*(?![A-Za-z\d])",
        RegexOptions.CultureInvariant,
        MatchTimeout);

    private static readonly Regex[] Patterns =
    [
        ChineseEpisodeRegex,
        EpRegex,
        BracketRegex,
        DashRegex,
    ];

    public static int? ExtractEpisode(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var sxxexx = SafeMatch(SxxExxRegex, name);
        if (sxxexx is not null) return ParseInt(sxxexx.Groups[2].Value);
        foreach (var pattern in Patterns)
        {
            var match = SafeMatch(pattern, name);
            if (match is not null) return ParseInt(match.Groups[1].Value);
        }
        return null;
    }

    public static int? ExtractSeason(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var match = SafeMatch(SxxExxRegex, name);
        return match is null ? null : ParseInt(match.Groups[1].Value);
    }

    /// <summary>返回保留原始位宽的 "S{season}E{episode}"，仅匹配 SxxExx 时返回非空。</summary>
    public static string? FormatSxxExx(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var match = SafeMatch(SxxExxRegex, name);
        return match is null ? null : $"S{match.Groups[1].Value}E{match.Groups[2].Value}";
    }

    private static Match? SafeMatch(Regex regex, string input)
    {
        try
        {
            var match = regex.Match(input);
            return match.Success ? match : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static int? ParseInt(string value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var result) ? result : null;
}
