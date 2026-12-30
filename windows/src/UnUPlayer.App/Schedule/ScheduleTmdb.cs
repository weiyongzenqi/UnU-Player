using System.Globalization;
using System.Text.RegularExpressions;

namespace UnUPlayer.App.Schedule;

/// <summary>
/// 时间表详情的 TMDB 季号/集号映射与身份核对。
/// 规则与 Android 端 ScheduleModels 保持一致：纯在线条目只认正整数集号，
/// 已确认本地季按 bangumi_offset 还原本地集号，身份需经发行窗口或标题交叉确认。
/// </summary>
public static class ScheduleTmdb
{
    private const int MinIdentityTitleLength = 4;
    private const int MaxMergedSeriesMonthDistance = 10 * 12;
    private static readonly TimeSpan RegexBudget = TimeSpan.FromMilliseconds(100);

    private static readonly Regex SeasonCnIdentity = new(
        @"第\s*(?:\d{1,2}|[一二三四五六七八九十两]{1,3})\s*[季期部]",
        RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexBudget);
    private static readonly Regex SeasonEnIdentity = new(
        @"(?:season|series)\s*[-:_]?\s*(?:\d{1,2}|[ivx]{1,5})|(?:\d{1,2})(?:st|nd|rd|th)\s+season",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexBudget);
    private static readonly Regex SeasonCn = new(
        @"第\s*(\d{1,2})\s*[季期部]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexBudget);
    private static readonly Regex SeasonEnNumeric = new(
        @"(?:season|series)\s*[-:_]?\s*(\d{1,2})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexBudget);
    private static readonly Regex SeasonEnOrdinal = new(
        @"(\d{1,2})(?:st|nd|rd|th)\s+season",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexBudget);
    private static readonly Regex SeasonEnRoman = new(
        @"(?:season|series)\s*[-:_]?\s*([IVX]{1,5})(?:\b|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexBudget);
    private static readonly Regex YearMonthPrefix = new(
        @"^(\d{4})-(\d{2})",
        RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexBudget);

    /// <summary>把 Bangumi sort 按本地偏移换算为 1 起始的本地集号。</summary>
    public static long? ScheduleLocalEpisodeNumber(double bangumiSort, long bangumiOffset)
    {
        if (!double.IsFinite(bangumiSort) || bangumiSort <= 0.0 || bangumiSort >= (double)long.MaxValue) return null;
        var episodeNumber = (long)bangumiSort;
        if ((double)episodeNumber != bangumiSort) return null;
        if (bangumiOffset > 0 && episodeNumber > long.MaxValue - bangumiOffset) return null;
        if (bangumiOffset < 0 && episodeNumber < long.MinValue - bangumiOffset) return null;
        var result = episodeNumber + bangumiOffset;
        return result > 0 ? result : null;
    }

    /// <summary>纯在线条目没有本地偏移时，只把 Bangumi 正整数正片序号映射到 TMDB 集号。</summary>
    public static int? ScheduleTmdbEpisodeNumber(double bangumiSort)
    {
        if (!double.IsFinite(bangumiSort) || bangumiSort <= 0.0 || bangumiSort > int.MaxValue) return null;
        var episodeNumber = (int)bangumiSort;
        return (double)episodeNumber == bangumiSort ? episodeNumber : null;
    }

    /// <summary>
    /// 已确认本地季度存在独立偏移时，先把 Bangumi 坐标还原为本地集号，再映射到 TMDB 集号。
    /// bangumiEpisode 与 sort 同时存在时，必须等于还原后的本地集号或原始 sort，否则拒绝。
    /// </summary>
    public static int? ScheduleMappedTmdbEpisodeNumber(
        double bangumiSort,
        double? bangumiEpisode,
        long bangumiOffset,
        int tmdbEpisodeOffset)
    {
        var localFromSort = ScheduleLocalEpisodeNumber(bangumiSort, bangumiOffset);
        var episodeCoordinate = bangumiEpisode is double episode
            ? ScheduleTmdbEpisodeNumber(episode) is int value ? (long?)value : null
            : null;
        var sortCoordinate = ScheduleTmdbEpisodeNumber(bangumiSort) is int sortValue ? (long?)sortValue : null;
        long localEpisode;
        if (localFromSort is long localSort && episodeCoordinate is long episodeValue)
        {
            if (episodeValue != localSort && episodeValue != sortCoordinate) return null;
            localEpisode = localSort;
        }
        else if (localFromSort is long onlySort)
        {
            localEpisode = onlySort;
        }
        else if (episodeCoordinate is long onlyEpisode)
        {
            localEpisode = onlyEpisode;
        }
        else
        {
            return null;
        }
        if (tmdbEpisodeOffset < 0 && localEpisode > long.MaxValue + tmdbEpisodeOffset) return null;
        var remoteEpisode = localEpisode - tmdbEpisodeOffset;
        return remoteEpisode is >= 1 and <= int.MaxValue ? (int)remoteEpisode : null;
    }

    /// <summary>
    /// 时间表补充源给出的 TMDB 身份在覆盖 Bangumi 海报/简介前必须通过最小交叉校验。
    /// 已确认的本地库身份直接信任；纯在线身份接受同发行窗口，或中/日/英任一标题去掉季度标记后的明确包含关系。
    /// </summary>
    public static bool IsIdentityCompatible(
        bool confirmedLocalIdentity,
        string bangumiTitle,
        string? bangumiOriginalTitle,
        string? bangumiAirDate,
        string tmdbTitle,
        string? tmdbOriginalTitle,
        string? tmdbFirstAirDate)
    {
        if (confirmedLocalIdentity) return true;
        if (DatesShareReleaseWindow(bangumiAirDate, tmdbFirstAirDate)) return true;
        var bangumiTitles = new List<string>();
        AddNormalized(bangumiTitles, bangumiTitle);
        AddNormalized(bangumiTitles, bangumiOriginalTitle);
        var tmdbTitles = new List<string>();
        AddNormalized(tmdbTitles, tmdbTitle);
        AddNormalized(tmdbTitles, tmdbOriginalTitle);
        var titleMatches = bangumiTitles.Any(bangumi => tmdbTitles.Any(tmdb =>
            bangumi == tmdb || bangumi.Contains(tmdb, StringComparison.Ordinal) ||
            tmdb.Contains(bangumi, StringComparison.Ordinal)));
        if (!titleMatches) return false;
        var monthDistance = ReleaseMonthDistance(bangumiAirDate, tmdbFirstAirDate);
        return monthDistance is null || monthDistance <= MaxMergedSeriesMonthDistance;
    }

    /// <summary>
    /// 为在线详情推断可安全请求的 TMDB 季号：已确认本地季优先；否则接受标题中的明确季号，
    /// 或当 Bangumi/TMDB 首播日期处于同一发行窗口(±2 个月)时认定为独立 TMDB 条目的第 1 季。
    /// </summary>
    public static int? InferSeasonNumber(
        int? confirmedSeasonNumber,
        string title,
        string? originalTitle,
        string? bangumiAirDate,
        string? tmdbFirstAirDate)
    {
        if (confirmedSeasonNumber is int confirmed and >= 0) return confirmed;
        var explicitNumbers = new List<int>();
        if (ExplicitSeasonNumber(title) is int titleSeason) explicitNumbers.Add(titleSeason);
        if (!string.IsNullOrEmpty(originalTitle) && ExplicitSeasonNumber(originalTitle!) is int originalSeason)
            explicitNumbers.Add(originalSeason);
        var distinct = explicitNumbers.Distinct().ToList();
        var explicitNumber = distinct.Count == 1 ? distinct[0] : (int?)null;
        if (DatesShareReleaseWindow(bangumiAirDate, tmdbFirstAirDate)) return 1;
        return explicitNumber;
    }

    internal static int? ReleaseMonthDistance(string? left, string? right)
    {
        var leftMonth = MonthIndex(left);
        var rightMonth = MonthIndex(right);
        return leftMonth is int leftValue && rightMonth is int rightValue
            ? Math.Abs(leftValue - rightValue)
            : null;
    }

    private static bool DatesShareReleaseWindow(string? left, string? right) =>
        ReleaseMonthDistance(left, right) is int distance && distance <= 2;

    private static int? MonthIndex(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        Match match;
        try
        {
            match = YearMonthPrefix.Match(value);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
        if (!match.Success) return null;
        if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var year) ||
            !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var month) ||
            month is < 1 or > 12) return null;
        return year * 12 + month;
    }

    private static void AddNormalized(List<string> target, string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        var normalized = NormalizeIdentityTitle(value);
        if (normalized.Length < MinIdentityTitleLength) return;
        if (!target.Contains(normalized, StringComparer.Ordinal)) target.Add(normalized);
    }

    private static string NormalizeIdentityTitle(string value)
    {
        string stripped;
        try
        {
            stripped = SeasonCnIdentity.Replace(value.ToLowerInvariant(), " ");
            stripped = SeasonEnIdentity.Replace(stripped, " ");
        }
        catch (RegexMatchTimeoutException)
        {
            stripped = value.ToLowerInvariant();
        }
        return new string(stripped.Where(char.IsLetterOrDigit).ToArray());
    }

    private static int? ExplicitSeasonNumber(string value)
    {
        var normalized = value.Trim();
        if (normalized.Length == 0) return null;
        foreach (var pattern in new[] { SeasonCn, SeasonEnNumeric, SeasonEnOrdinal })
        {
            try
            {
                var match = pattern.Match(normalized);
                if (match.Success &&
                    int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
                    number is >= 1 and <= 99)
                {
                    return number;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                return null;
            }
        }
        try
        {
            var roman = SeasonEnRoman.Match(normalized);
            if (!roman.Success) return null;
            var number = RomanToInt(roman.Groups[1].Value.ToUpperInvariant());
            return number is >= 1 and <= 99 ? number : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static int? RomanToInt(string value)
    {
        var digits = new int[value.Length];
        for (var i = 0; i < value.Length; i++)
        {
            digits[i] = value[i] switch
            {
                'I' => 1,
                'V' => 5,
                'X' => 10,
                _ => -1,
            };
            if (digits[i] < 0) return null;
        }
        var result = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            result += i < digits.Length - 1 && digits[i] < digits[i + 1] ? -digits[i] : digits[i];
        }
        return result;
    }
}
