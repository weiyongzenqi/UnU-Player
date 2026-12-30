using System.IO;
using System.Text.RegularExpressions;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;

namespace UnUPlayer.App.Services;

/// <summary>
/// 仅在番剧库的 TMDB 剧集身份与文件名明确相符时跨文件续播。
/// 不能把扫描时递补的序号、媒体服务器单集 ID 或同名剧集作为全剧 ID。
/// </summary>
public readonly partial record struct LocalEpisodeKey(long TmdbId, int Season, int Episode)
{
    [GeneratedRegex(@"(?<![a-z0-9])s([0-9]{1,2})\s*e([0-9]{1,3})(?![a-z0-9]|(?:\s*[._+~&、–—-]\s*e?|\s+e?)\s*[0-9]{1,3}(?![a-z0-9]))",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 100)]
    private static partial Regex EpisodePattern();

    public static LocalEpisodeKey? Confirm(string path, string? showKey, long? tmdbId, long? season, long? episode)
    {
        if (tmdbId is not > 0 || season is not (> 0 and <= 99) || episode is not (> 0 and <= 999) ||
            showKey != ShowOverrideIdentity.Tmdb(tmdbId.Value) || !Path.IsPathFullyQualified(path)) return null;
        var name = Path.GetFileNameWithoutExtension(path);
        if (name.Length > 512) return null;
        try
        {
            var match = EpisodePattern().Match(name);
            if (match.Success && !match.NextMatch().Success &&
                int.TryParse(match.Groups[1].Value, out var s) && s == season &&
                int.TryParse(match.Groups[2].Value, out var e) && e == episode)
                return new(tmdbId.Value, s, e);
        }
        catch (RegexMatchTimeoutException) { }
        return null;
    }

    internal static LocalEpisodeKey? From(PlayableMedia media) =>
        media.SourceKind == MediaSourceKind.Local
            ? Confirm(media.Url, media.ShowOverrideKey, media.TmdbId, media.SeasonNumber, media.EpisodeNumber)
            : null;

    internal bool CanUseFile(PlaybackHistoryEntry entry) =>
        entry.EpisodeKey is { } old ? old == this :
        entry.ShowOverrideKey?.StartsWith("tmdb:", StringComparison.Ordinal) != true ||
        entry.ShowOverrideKey == ShowOverrideIdentity.Tmdb(TmdbId);

    internal bool Matches(string path, string? showKey) => Confirm(path, showKey, TmdbId, Season, Episode) == this;
}

/// <summary>按最近播放顺序建立一次只读索引，未命中时查询同一时刻的长期进度。</summary>
internal sealed class LocalEpisodeProgress
{
    private readonly EpisodeProgressIndex? _archive;
    private readonly Dictionary<string, PlaybackHistoryEntry> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<LocalEpisodeKey, PlaybackHistoryEntry> _episodes = [];

    internal LocalEpisodeProgress(IEnumerable<PlaybackHistoryEntry> ordered, EpisodeProgressIndex? archive = null)
    {
        _archive = archive;
        foreach (var item in ordered)
        {
            if (item.SourceKind is not null) continue;
            _files.TryAdd(item.Path, item);
            if (item.EpisodeKey is { } key) _episodes.TryAdd(key, item);
        }
    }

    internal PlaybackHistoryEntry? Find(string path, LocalEpisodeKey? key)
    {
        _files.TryGetValue(path, out var file);
        if (key is not { } id) return file ?? _archive?.Find(path);
        if (file is not null && !id.CanUseFile(file)) file = null;
        if (!_episodes.TryGetValue(id, out var latest)) return file ?? _archive?.Find(path, id);
        return file is null || file.UpdatedAtMs <= latest.UpdatedAtMs ? latest : file;
    }

    internal string Label(long? tmdb, LibraryEpisodeRecord episode)
    {
        var key = ConfirmLibraryIdentity(tmdb, episode);
        return Label(Find(episode.VideoPath, key));
    }

    internal static string Label(PlaybackHistoryEntry? record)
    {
        if (record is null || record.Position <= 5) return "";
        if (PlaybackHistoryStore.ComputeResumeSeconds(record) <= 0) return "已看完";
        return RecentHistoryPage.ProgressPercent(record.Position, record.Duration) is double percent
            ? $"已看 {percent:0}%" : $"已看 {TimeSpan.FromSeconds(Math.Min(record.Position, PlaybackHistoryStore.MaxResumeSeconds)):h\\:mm\\:ss}";
    }

    private static LocalEpisodeKey? ConfirmLibraryIdentity(long? tmdb, LibraryEpisodeRecord episode) =>
        tmdb is > 0 ? LocalEpisodeKey.Confirm(episode.VideoPath, ShowOverrideIdentity.Tmdb(tmdb.Value), tmdb,
            episode.SeasonNumber, episode.EpisodeNumber) : null;
}
