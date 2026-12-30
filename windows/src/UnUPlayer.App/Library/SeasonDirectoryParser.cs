using System.Globalization;
using System.Text.RegularExpressions;

namespace UnUPlayer.App.Library;

/// <summary>季目录名解析结果：显式季号、可向下继承的季号（自然季度分组为空）与去掉季标记后的标题提示。</summary>
public sealed record SeasonDirectoryMarker(
    int SeasonNumber,
    int? InheritedSeasonNumber,
    string TitleHint);

/// <summary>
/// 从目录名任意位置提取显式季标记（与 Android parseSeasonDirectoryMarker/SeasonDirectoryMarker 语义一致）：
/// 支持 `Season 02`、`S02`、`第2季/季度` 与中文数字；同一名称出现冲突季号时拒绝识别；
/// 带年份或“新番”的“季度”视为自然季度分组，不向下继承季号。
/// </summary>
public static class SeasonDirectoryParser
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);

    private static readonly Regex ChineseArabicSeasonRegex = new(
        @"(第[ \t]*([0-9]{1,3})[ \t]*(季度|季))",
        RegexOptions.CultureInvariant,
        MatchTimeout);

    private static readonly Regex ChineseNumeralSeasonRegex = new(
        @"(第[ \t]*([零〇一二两三四五六七八九十百]+)[ \t]*(季度|季))",
        RegexOptions.CultureInvariant,
        MatchTimeout);

    private static readonly Regex NumericSeasonTitleHintRegex = new(
        @"^([0-9]{1,3}|[零〇一二两三四五六七八九十]{1,3})$",
        RegexOptions.CultureInvariant,
        MatchTimeout);

    private static readonly Regex EnglishSeasonRegex = new(
        @"(^|[^A-Za-z])(season[ \t._-]*([0-9]{1,3}))(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        MatchTimeout);

    private static readonly Regex ShortSeasonRegex = new(
        @"(^|[^A-Za-z0-9])(s[ \t._-]*([0-9]{1,3}))(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        MatchTimeout);

    private static readonly Regex CalendarYearRegex = new(
        @"(?:19|20)[0-9]{2}[ \t]*年?",
        RegexOptions.CultureInvariant,
        MatchTimeout);

    private static readonly Regex BracketDecorationRegex = new(
        @"\[[^]]*]|【[^】]*】|\([^)]*\)|（[^）]*）",
        RegexOptions.CultureInvariant,
        MatchTimeout);

    private static readonly Regex QualityDecorationRegex = new(
        @"(?i)\b(?:bd|bdrip|bluray|web-?dl|webrip|1080p|2160p|4k|hevc|x26[45]|chs|cht|complete)\b",
        RegexOptions.CultureInvariant,
        MatchTimeout);

    private static readonly Regex NonLetterDigitRegex = new(
        @"[^\p{L}\p{N}]+",
        RegexOptions.CultureInvariant,
        MatchTimeout);

    private static readonly string[] SeasonDecorationWords =
    [
        "完结", "全集", "合集", "正片", "蓝光", "修复版", "简中", "繁中", "字幕版", "新番",
    ];

    private enum SeasonMarkerKind
    {
        Season,
        Quarter,
    }

    private readonly record struct SeasonMarkerCandidate(
        int SeasonNumber,
        SeasonMarkerKind Kind,
        int RangeStart,
        int RangeLength);

    public static SeasonDirectoryMarker? Parse(string? dirName)
    {
        if (string.IsNullOrEmpty(dirName)) return null;
        var candidates = new List<SeasonMarkerCandidate>();
        try
        {
            foreach (Match match in ChineseArabicSeasonRegex.Matches(dirName))
            {
                if (!int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)) continue;
                if (number is < 0 or > 999) continue;
                AddCandidate(candidates, match, groupIndex: 1, number, match.Groups[3].Value == "季度");
            }
            foreach (Match match in ChineseNumeralSeasonRegex.Matches(dirName))
            {
                var number = ParseChineseSeasonNumber(match.Groups[2].Value);
                if (number is null or < 0 or > 999) continue;
                AddCandidate(candidates, match, groupIndex: 1, number.Value, match.Groups[3].Value == "季度");
            }
            foreach (Match match in EnglishSeasonRegex.Matches(dirName))
            {
                if (!int.TryParse(match.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)) continue;
                AddCandidate(candidates, match, groupIndex: 2, number, isQuarter: false);
            }
            foreach (Match match in ShortSeasonRegex.Matches(dirName))
            {
                if (!int.TryParse(match.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)) continue;
                AddCandidate(candidates, match, groupIndex: 2, number, isQuarter: false);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }

        var seasonNumbers = candidates.Select(item => item.SeasonNumber).Distinct().ToList();
        if (seasonNumbers.Count != 1) return null;
        var seasonNumber = seasonNumbers[0];
        var titleRemainder = dirName;
        var ranges = candidates
            .Select(item => (item.RangeStart, item.RangeLength))
            .Distinct()
            .OrderByDescending(range => range.RangeStart)
            .ToList();
        foreach (var (start, length) in ranges)
        {
            if (start < 0 || length < 0 || start + length > titleRemainder.Length) continue;
            titleRemainder = titleRemainder.Remove(start, length);
        }
        var isCalendarGrouping = candidates.Any(item => item.Kind == SeasonMarkerKind.Quarter) &&
            (CalendarYearRegex.IsMatch(dirName) || dirName.Contains("新番", StringComparison.OrdinalIgnoreCase));
        return new SeasonDirectoryMarker(
            seasonNumber,
            isCalendarGrouping ? null : seasonNumber,
            NormalizeTitleHint(titleRemainder));
    }

    public static bool IsSeasonDirectory(string? dirName) => Parse(dirName) is not null;

    public static int? ExtractSeasonNumber(string? dirName) => Parse(dirName)?.SeasonNumber;

    public static int? SeasonNumberHint(string? dirName) => Parse(dirName)?.InheritedSeasonNumber;

    /// <summary>
    /// 带番剧名的“某番 第2季”既可能是当前番剧的季目录，也可能本身是叶子番剧目录。
    /// 去掉季标记与发布装饰后无标题、剩余标题与父目录一致，或剩余为纯数字/中文数字排序前缀时，归为当前番剧的季。
    /// </summary>
    public static bool IsLikelySeasonOfShow(string? parentTitleHint, SeasonDirectoryMarker? marker)
    {
        if (marker is null) return false;
        if (marker.InheritedSeasonNumber is null) return false;
        if (string.IsNullOrWhiteSpace(marker.TitleHint)) return true;
        if (NumericSeasonTitleHintRegex.IsMatch(marker.TitleHint)) return true;
        var parent = parentTitleHint ?? string.Empty;
        return parent.Length > 0 &&
            (marker.TitleHint.Contains(parent, StringComparison.Ordinal) ||
             parent.Contains(marker.TitleHint, StringComparison.Ordinal));
    }

    public static string NormalizeTitleHint(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        try
        {
            var normalized = value.ToLowerInvariant();
            normalized = BracketDecorationRegex.Replace(normalized, " ");
            normalized = QualityDecorationRegex.Replace(normalized, " ");
            normalized = CalendarYearRegex.Replace(normalized, " ");
            foreach (var word in SeasonDecorationWords)
            {
                normalized = normalized.Replace(word, " ", StringComparison.Ordinal);
            }
            return NonLetterDigitRegex.Replace(normalized, string.Empty);
        }
        catch (RegexMatchTimeoutException)
        {
            return string.Empty;
        }
    }

    private static void AddCandidate(
        List<SeasonMarkerCandidate> candidates,
        Match match,
        int groupIndex,
        int number,
        bool isQuarter)
    {
        var group = match.Groups[groupIndex];
        if (!group.Success) return;
        candidates.Add(new SeasonMarkerCandidate(
            number,
            isQuarter ? SeasonMarkerKind.Quarter : SeasonMarkerKind.Season,
            group.Index,
            group.Length));
    }

    private static int? ParseChineseSeasonNumber(string value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var digits = new Dictionary<char, int>
        {
            ['零'] = 0,
            ['〇'] = 0,
            ['一'] = 1,
            ['二'] = 2,
            ['两'] = 2,
            ['三'] = 3,
            ['四'] = 4,
            ['五'] = 5,
            ['六'] = 6,
            ['七'] = 7,
            ['八'] = 8,
            ['九'] = 9,
        };
        if (!value.Any(ch => ch is '十' or '百'))
        {
            var total = 0;
            foreach (var ch in value)
            {
                if (!digits.TryGetValue(ch, out var digit)) return null;
                total = total * 10 + digit;
            }
            return total;
        }
        var sum = 0;
        var currentDigit = 0;
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '十':
                    sum += (currentDigit == 0 ? 1 : currentDigit) * 10;
                    currentDigit = 0;
                    break;
                case '百':
                    sum += (currentDigit == 0 ? 1 : currentDigit) * 100;
                    currentDigit = 0;
                    break;
                default:
                    if (!digits.TryGetValue(ch, out currentDigit)) return null;
                    break;
            }
        }
        return sum + currentDigit;
    }
}
