using System.Text.RegularExpressions;

namespace UnUPlayer.App.Library;

/// <summary>与 Android <c>LibraryExportSupport.kt</c> 一致的图片 zip 条目命名与解析。</summary>
internal static partial class LibraryTransferImageNaming
{
    internal const string ImagesPrefix = "images/";
    internal const string OnlineDir = "online";
    internal const string EpisodeDir = "ep";

    internal static string ImageExportKey(string cacheKey, string showId) => $"{cacheKey}-row{showId}";

    internal static string OnlineImageEntryName(string onlineKey, string role, string basename) =>
        $"{ImagesPrefix}{OnlineDir}/{onlineKey}/{role}-{basename}";

    internal static string EpisodeImageEntryName(string showKey, int seasonNumber, int episodeNumber) =>
        $"{ImagesPrefix}{EpisodeDir}/{showKey}/s{seasonNumber}e{episodeNumber}.jpg";

    internal static string OnlineEpisodeImageRole(int seasonNumber, int episodeNumber) =>
        $"season{seasonNumber}-episode{episodeNumber}";

    internal static (int SeasonNumber, int EpisodeNumber)? ParseOnlineEpisodeImageRole(string role)
    {
        var match = OnlineEpisodeRoleRegex().Match(role);
        if (!match.Success) return null;
        if (!int.TryParse(match.Groups[1].Value, out var season) ||
            !int.TryParse(match.Groups[2].Value, out var episode)) return null;
        return (season, episode);
    }

    internal static string OnlineImageRestoreBasename(OnlineImageEntry entry) => $"{entry.Role}-{entry.Basename}";

    internal static OnlineImageEntry? ParseOnlineImageEntry(string entryName)
    {
        var prefix = $"{ImagesPrefix}{OnlineDir}/";
        if (!entryName.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var rest = entryName[prefix.Length..];
        var slash = rest.LastIndexOf('/');
        if (slash <= 0) return null;
        var onlineKey = rest[..slash];
        var filePart = rest[(slash + 1)..];
        if (onlineKey.Length == 0 || filePart.Length == 0 || filePart.Contains('\\')) return null;
        if (filePart.StartsWith("fanart-", StringComparison.Ordinal))
            return new OnlineImageEntry(onlineKey, "fanart", filePart["fanart-".Length..]);
        if (filePart.StartsWith("poster-", StringComparison.Ordinal))
            return new OnlineImageEntry(onlineKey, "poster", filePart["poster-".Length..]);
        var seasonPoster = SeasonPosterRoleRegex().Match(filePart);
        if (seasonPoster.Success)
            return new OnlineImageEntry(onlineKey, $"season{seasonPoster.Groups[1].Value}-poster", seasonPoster.Groups[2].Value);
        var episodeRole = EpisodeRoleRegex().Match(filePart);
        if (episodeRole.Success)
            return new OnlineImageEntry(onlineKey, episodeRole.Groups[1].Value, episodeRole.Groups[2].Value);
        return null;
    }

    internal static EpisodeImageEntry? ParseEpisodeImageEntry(string entryName)
    {
        var prefix = $"{ImagesPrefix}{EpisodeDir}/";
        if (!entryName.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var rest = entryName[prefix.Length..];
        var slash = rest.LastIndexOf('/');
        if (slash <= 0) return null;
        var showKey = rest[..slash];
        var file = rest[(slash + 1)..];
        var match = EpisodeFileRegex().Match(file);
        if (!match.Success) return null;
        if (!int.TryParse(match.Groups[1].Value, out var season) ||
            !int.TryParse(match.Groups[2].Value, out var episode)) return null;
        return new EpisodeImageEntry(showKey, season, episode);
    }

    /// <summary>把任意源文件名归一到安全的 zip 条目基名（仅保留最后一段并限制长度）。</summary>
    internal static string SafeBasename(string? path, string fallback)
    {
        var name = (path ?? string.Empty).Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];
        if (name.Length == 0) name = fallback;
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(ch => ch == '/' || ch == '\\' || ch == '.' && name == ".." ||
            invalid.Contains(ch) || char.IsControl(ch) ? '_' : ch).ToArray();
        var safe = new string(chars).Trim();
        if (safe.Length == 0) safe = fallback;
        if (safe.Length > 120)
        {
            var extension = Path.GetExtension(safe);
            safe = safe[..(120 - extension.Length)] + extension;
        }
        return safe;
    }

    [GeneratedRegex(@"^season(\d+)-episode(\d+)$")]
    private static partial Regex OnlineEpisodeRoleRegex();

    [GeneratedRegex(@"^season(\d+)-poster-(.+)$")]
    private static partial Regex SeasonPosterRoleRegex();

    [GeneratedRegex(@"^(season\d+-episode\d+)-(.+)$")]
    private static partial Regex EpisodeRoleRegex();

    [GeneratedRegex(@"^s(\d+)e(\d+)\.jpg$")]
    private static partial Regex EpisodeFileRegex();
}

internal sealed record OnlineImageEntry(string OnlineCacheKey, string Role, string Basename);

internal sealed record EpisodeImageEntry(string ShowCacheKey, int SeasonNumber, int EpisodeNumber);
