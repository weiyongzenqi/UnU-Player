using System.Globalization;
using System.Text;

namespace UnUPlayer.App.Library;

/// <summary>本地番剧海报墙排序方式。</summary>
public enum LibraryWallSort
{
    ReleaseMonth,
    Title,
    TitlePinyin,
    YearDescending,
    Recent,
}

/// <summary>本地番剧海报墙的纯逻辑搜索与排序，不访问数据库。</summary>
public static class LibraryWallQuery
{
    public const int MaxQueryChars = 100;
    private static readonly CompareInfo PinyinCompareInfo = CultureInfo.GetCultureInfo("zh-CN").CompareInfo;
    private static readonly IComparer<string> PinyinComparer = Comparer<string>.Create((left, right) =>
        PinyinCompareInfo.Compare(
            left ?? string.Empty,
            right ?? string.Empty,
            CompareOptions.IgnoreCase | CompareOptions.IgnoreWidth));

    // 与 Android 一样优先取最早季日期。无季日期时再看节目与首播集，不用扫描日期伪造档期。
    internal static int Month(string? date)
    {
        if (date is not { Length: >= 7 } || date[4] != '-' ||
            date.AsSpan(0, 4).ContainsAnyExceptInRange('0', '9') || date.AsSpan(5, 2).ContainsAnyExceptInRange('0', '9') ||
            !int.TryParse(date.AsSpan(0, 4), out var year) || year < 1 ||
            !int.TryParse(date.AsSpan(5, 2), out var month) || month is < 1 or > 12) return 0;
        return year * 100 + month;
    }

    internal static int Month(ScannedShow show)
    {
        var earliest = show.Seasons.Select(s => Month(s.ReleaseDate)).Where(m => m > 0).DefaultIfEmpty().Min();
        if (earliest != 0) return earliest;
        if (Month(show.ReleaseDate) is > 0 and var premiere) return premiere;
        return show.Seasons.SelectMany(s => s.Episodes).Select(e => Month(e.Aired))
            .Where(m => m > 0).DefaultIfEmpty().Min();
    }

    public static string NormalizeQuery(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return string.Empty;
        var builder = new StringBuilder(query.Length);
        for (var index = 0; index < query.Length; index++)
        {
            var ch = query[index];
            if (char.IsHighSurrogate(ch))
            {
                if (index + 1 < query.Length && char.IsLowSurrogate(query[index + 1]))
                {
                    builder.Append(ch).Append(query[index + 1]);
                    index++;
                }
                continue;
            }
            if (char.IsLowSurrogate(ch)) continue;
            if (!char.IsControl(ch)) builder.Append(ch);
        }
        var result = builder.ToString().Trim();
        if (result.Length > MaxQueryChars)
        {
            var cut = MaxQueryChars;
            if (cut > 1 && char.IsHighSurrogate(result[cut - 1])) cut--;
            result = result[..cut];
        }
        return result.TrimEnd();
    }

    public static IReadOnlyList<LibraryShowSummary> Apply(
        IReadOnlyList<LibraryShowSummary>? summaries,
        string? query,
        LibraryWallSort sort)
    {
        if (summaries is null || summaries.Count == 0) return [];
        var keyword = NormalizeQuery(query);
        IEnumerable<LibraryShowSummary> filtered = summaries;
        if (keyword.Length > 0)
        {
            filtered = filtered.Where(summary => Matches(summary, keyword));
        }
        return Order(filtered, sort, summary => summary);
    }

    internal static bool Matches(LibraryShowSummary summary, string keyword) =>
        Contains(summary.Title, keyword) || Contains(summary.OriginalTitle, keyword);

    internal static List<T> Order<T>(IEnumerable<T> filtered, LibraryWallSort sort, Func<T, LibraryShowSummary> show) =>
        sort switch
        {
            LibraryWallSort.ReleaseMonth => filtered
                .OrderByDescending(item => show(item).ReleaseMonth)
                .ThenBy(item => show(item).Title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => show(item).Id, StringComparer.Ordinal)
                .ToList(),
            LibraryWallSort.TitlePinyin => filtered
                .OrderBy(item => show(item).Title ?? string.Empty, PinyinComparer)
                .ThenBy(item => show(item).Id, StringComparer.Ordinal)
                .ToList(),
            LibraryWallSort.YearDescending => filtered
                .OrderByDescending(item => show(item).Year ?? int.MinValue)
                .ThenBy(item => show(item).Title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => show(item).Id, StringComparer.Ordinal)
                .ToList(),
            LibraryWallSort.Recent => filtered
                .OrderByDescending(item => show(item).ScannedAtMs)
                .ThenBy(item => show(item).Title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => show(item).Id, StringComparer.Ordinal)
                .ToList(),
            _ => filtered
                .OrderBy(item => show(item).Title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => show(item).Id, StringComparer.Ordinal)
                .ToList(),
        };

    private static bool Contains(string? value, string keyword) =>
        !string.IsNullOrEmpty(value) &&
        value.Contains(keyword, StringComparison.OrdinalIgnoreCase);
}
