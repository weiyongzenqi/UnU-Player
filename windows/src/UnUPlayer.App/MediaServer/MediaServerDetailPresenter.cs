using System.Text;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.MediaServer;

/// <summary>媒体服务器条目详情纯展示模型，便于在详情覆盖层呈现并单测。</summary>
public sealed record MediaServerDetailPresentation(
    string Title,
    string MetadataLine,
    string Overview,
    string ProviderLine,
    string PlayLabel,
    double? ResumeSeconds);

public static class MediaServerDetailPresenter
{
    public const int MaxOverviewChars = 4000;
    public const int MaxProviderEntries = 64;
    public const int MaxProviderParts = 8;

    private static readonly (string Key, string Label)[] KnownProviders =
    [
        ("Tmdb", "TMDB"),
        ("Imdb", "IMDb"),
        ("Tvdb", "TVDB"),
        ("Anidb", "AniDB"),
    ];

    public static MediaServerDetailPresentation Present(
        MediaServerItem item,
        MediaServerItemDetail? detail,
        double? resumeSeconds)
    {
        ArgumentNullException.ThrowIfNull(item);
        var title = SanitizeText(item.Name, 256);
        if (title.Length == 0) title = SanitizeText(item.Id, 256);
        var parts = new List<string> { ItemKindLabel(item) };
        var seriesName = SanitizeText(detail?.SeriesName ?? item.SeriesName, 128);
        if (seriesName.Length > 0) parts.Add(seriesName);
        var season = detail?.ParentIndexNumber ?? item.ParentIndexNumber;
        var episode = detail?.IndexNumber ?? item.IndexNumber;
        if (item.Kind == MediaServerItemKind.Episode && season is int seasonNumber && episode is int episodeNumber)
        {
            parts.Add($"S{seasonNumber:00}E{episodeNumber:00}");
        }
        if (item.RunTimeMs is > 0)
        {
            var duration = MediaServerConversions.FormatDuration(item.RunTimeMs);
            if (duration.Length > 0) parts.Add(duration);
        }
        if (item.ProductionYear is > 0) parts.Add(item.ProductionYear.Value.ToString());
        if (item.UserData?.Played == true) parts.Add("已看完");

        var overview = NormalizeMultiline(item.Overview);
        if (overview.Length == 0) overview = "暂无简介";
        var effectiveResume = resumeSeconds is double value && double.IsFinite(value) && value > 0.5
            ? value
            : (double?)null;
        var playLabel = effectiveResume is double resume && !double.IsInfinity(resume)
            ? "继续观看 " + MediaServerConversions.FormatDuration(PlaybackHistoryStore.ToMilliseconds(resume))
            : "播放";
        return new MediaServerDetailPresentation(
            title,
            string.Join(" · ", parts),
            overview,
            BuildProviderLine(detail?.ProviderIds),
            string.IsNullOrWhiteSpace(playLabel) ? "播放" : playLabel,
            effectiveResume);
    }

    private static string ItemKindLabel(MediaServerItem item) => item.Kind switch
    {
        MediaServerItemKind.Movie => "电影",
        MediaServerItemKind.Series => "剧集",
        MediaServerItemKind.Season => "季",
        MediaServerItemKind.Episode => "集",
        MediaServerItemKind.Video => "视频",
        MediaServerItemKind.Folder => "目录",
        _ => item.IsFolder ? "目录" : "视频",
    };

    /// <summary>从 ProviderIds 提取正整数 TMDB id；只做纯数字解析，非法值返回 null。</summary>
    public static long? ExtractTmdbId(IReadOnlyDictionary<string, string>? providerIds)
    {
        if (providerIds is null || providerIds.Count == 0) return null;
        var scanned = 0;
        foreach (var (key, value) in providerIds)
        {
            if (scanned++ >= MaxProviderEntries) break;
            if (!string.Equals(key, "Tmdb", StringComparison.OrdinalIgnoreCase)) continue;
            var trimmed = value?.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 18) continue;
            var allDigits = true;
            foreach (var ch in trimmed)
            {
                if (!char.IsAsciiDigit(ch))
                {
                    allDigits = false;
                    break;
                }
            }
            if (allDigits && long.TryParse(trimmed, out var id) && id > 0) return id;
        }
        return null;
    }

    private static string BuildProviderLine(IReadOnlyDictionary<string, string>? providerIds)
    {
        if (providerIds is null || providerIds.Count == 0) return string.Empty;
        // 限制实际遍历条数（而非仅限制成功写入条目数），避免大量非法键在 UI 线程造成无界扫描。
        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var scanned = 0;
        foreach (var (key, value) in providerIds)
        {
            if (scanned++ >= MaxProviderEntries) break;
            var safeKey = SanitizeText(key, 32);
            var safeValue = SanitizeText(value, 64);
            if (safeKey.Length == 0 || safeValue.Length == 0) continue;
            entries[safeKey] = safeValue;
        }
        if (entries.Count == 0) return string.Empty;
        var parts = new List<string>();
        var consumed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, label) in KnownProviders)
        {
            if (parts.Count >= MaxProviderParts) break;
            if (!entries.TryGetValue(key, out var value)) continue;
            parts.Add($"{label} {value}");
            consumed.Add(key);
        }
        foreach (var (key, value) in entries.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (parts.Count >= MaxProviderParts) break;
            if (consumed.Contains(key)) continue;
            parts.Add($"{key} {value}");
        }
        return string.Join(" · ", parts);
    }

    private static string SanitizeText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var builder = new StringBuilder(Math.Min(value.Length, maxLength + 1));
        foreach (var ch in value)
        {
            if (!char.IsControl(ch))
            {
                builder.Append(ch);
                if (builder.Length > maxLength) break;
            }
        }
        var trimmed = builder.ToString().Trim();
        return TruncateWithoutSplittingSurrogate(trimmed, maxLength);
    }

    internal static string NormalizeMultiline(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var source = value.Trim();
        var builder = new StringBuilder(Math.Min(source.Length, MaxOverviewChars));
        var truncated = false;
        foreach (var ch in source)
        {
            if (builder.Length >= MaxOverviewChars)
            {
                truncated = true;
                break;
            }
            if (ch == '\n')
            {
                if (builder.Length == 0 || builder[^1] != '\n') builder.Append('\n');
            }
            else if (ch == '\r')
            {
                // 统一换行，避免混合换行造成显示异常。
                if (builder.Length == 0 || builder[^1] != '\n') builder.Append('\n');
            }
            else if (ch == '\t')
            {
                builder.Append(' ');
            }
            else if (!char.IsControl(ch))
            {
                builder.Append(ch);
            }
        }
        var result = builder.ToString().Trim();
        if (!truncated) return result;
        return TruncateWithoutSplittingSurrogate(result, MaxOverviewChars - 1) + "…";
    }

    private static string TruncateWithoutSplittingSurrogate(string value, int maxLength)
    {
        if (value.Length <= maxLength) return value;
        var length = Math.Max(0, maxLength);
        if (length > 0 && char.IsHighSurrogate(value[length - 1])) length--;
        return value[..length];
    }
}
