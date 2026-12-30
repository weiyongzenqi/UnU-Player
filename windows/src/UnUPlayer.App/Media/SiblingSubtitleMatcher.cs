namespace UnUPlayer.App.Media;

/// <summary>同目录字幕的纯匹配与排序算法（与 Android SiblingSubtitleMatcher 语义一致）。</summary>
public static class SiblingSubtitleMatcher
{
    /// <summary>支持的字幕后缀，顺序同时表示同级候选的优先级（idx 优先于 sub，idx 需配套同名 sub）。</summary>
    public static readonly IReadOnlyList<string> Extensions = ["ass", "ssa", "srt", "idx", "sub", "vtt", "sup"];

    private static readonly Dictionary<string, int> ExtensionOrder = Extensions
        .Select((extension, index) => (extension, index))
        .ToDictionary(item => item.extension, item => item.index, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> SubtitleExtensions = new(Extensions, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ScLangs = new(StringComparer.OrdinalIgnoreCase)
    {
        "zc", "sc", "chs", "zh-hans", "zh-cn", "gb",
    };

    private static readonly HashSet<string> TcLangs = new(StringComparer.OrdinalIgnoreCase)
    {
        "tc", "cht", "zh-hant", "zh-tw", "big5", "zh",
    };

    /// <summary>
    /// 选出可自动加载的同名字幕并排序：偏好语言 &gt; 另一中文 &gt; 严格同名；同级按扩展名顺序与文件名稳定排序。
    /// preference 非 sc/tc 时只接受严格同名。
    /// </summary>
    public static IReadOnlyList<MediaEntry> AutomaticCandidates(
        IEnumerable<MediaEntry> entries,
        string videoTitle,
        string? preference)
    {
        if (string.IsNullOrWhiteSpace(videoTitle)) return [];
        var baseName = BeforeLastDot(videoTitle).Trim();
        if (baseName.Length == 0) return [];
        var normalizedPreference = preference?.ToLowerInvariant() switch
        {
            "sc" => "sc",
            "tc" => "tc",
            _ => "none",
        };

        var ranked = new List<RankedEntry>();
        foreach (var entry in entries)
        {
            if (entry.IsDirectory) continue;
            var language = MatchLanguage(entry.Name, baseName, normalizedPreference);
            if (language is null) continue;
            var ext = AfterLastDot(entry.Name).ToLowerInvariant();
            ranked.Add(new RankedEntry(
                entry,
                LanguageOrder(language, normalizedPreference),
                ExtensionOrder[ext]));
        }
        var ordered = ranked
            .OrderBy(item => item.LanguageOrder)
            .ThenBy(item => item.ExtensionOrder)
            .ThenBy(item => item.Entry.Name, StringComparer.OrdinalIgnoreCase)
            .Select(item => item.Entry)
            .ToList();
        return ordered;
    }

    /// <summary>列出全部字幕文件（不限同名），排除目录并按文件名稳定排序。</summary>
    public static IReadOnlyList<MediaEntry> AllSubtitles(IEnumerable<MediaEntry> entries)
    {
        return entries
            .Where(entry => !entry.IsDirectory && SubtitleExtensions.Contains(AfterLastDot(entry.Name)))
            .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string? MatchLanguage(string name, string baseName, string preference)
    {
        var extension = AfterLastDot(name);
        if (!SubtitleExtensions.Contains(extension)) return null;
        var stem = BeforeLastDot(name).Trim();
        if (stem.Equals(baseName, StringComparison.OrdinalIgnoreCase)) return "none";
        if (preference == "none") return null;

        var languageSegment = AfterLastDot(stem).ToLowerInvariant();
        var candidateBaseName = BeforeLastDot(stem);
        if (!candidateBaseName.Equals(baseName, StringComparison.OrdinalIgnoreCase)) return null;
        if (ScLangs.Contains(languageSegment)) return "sc";
        if (TcLangs.Contains(languageSegment)) return "tc";
        return null;
    }

    private static int LanguageOrder(string language, string preference)
    {
        if (preference == "none") return 0;
        if (language == preference) return 0;
        if (language == "none") return 2;
        return 1;
    }

    private static string BeforeLastDot(string value)
    {
        var index = value.LastIndexOf('.');
        return index < 0 ? value : value[..index];
    }

    private static string AfterLastDot(string value)
    {
        var index = value.LastIndexOf('.');
        return index < 0 ? value : value[(index + 1)..];
    }

    private sealed record RankedEntry(MediaEntry Entry, int LanguageOrder, int ExtensionOrder);
}
