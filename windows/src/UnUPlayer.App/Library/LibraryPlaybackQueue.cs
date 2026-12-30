using UnUPlayer.App.Data;
using UnUPlayer.App.Media;

namespace UnUPlayer.App.Library;

/// <summary>番剧库与时间表详情共用的季度选择和剧集队列。</summary>
public static class LibraryPlaybackQueue
{
    /// <summary>选择初始季度：指定季号优先，其次匹配 Bangumi subject 的季级绑定，最后回退季号最小的季（通常为第 1 季）。</summary>
    public static LibrarySeasonRecord? ResolveInitialSeason(
        LibraryShowRecord show,
        int? preferredSeasonNumber = null,
        long bangumiSubjectId = 0)
    {
        ArgumentNullException.ThrowIfNull(show);
        if (show.Seasons.Count == 0) return null;
        if (preferredSeasonNumber is int number)
        {
            var preferred = show.Seasons.FirstOrDefault(season => season.SeasonNumber == number);
            if (preferred is not null) return preferred;
        }
        if (bangumiSubjectId > 0)
        {
            var linked = show.Seasons.FirstOrDefault(season => season.Bangumi?.Id == bangumiSubjectId);
            if (linked is not null) return linked;
        }
        return show.Seasons.MinBy(season => season.SeasonNumber);
    }

    /// <summary>同步入口仅适用于本地文件，远程条目必须先异步准备。</summary>
    public static PlayableMedia BuildCurrent(LibraryShowRecord show, LibraryEpisodeRecord episode)
    {
        ArgumentNullException.ThrowIfNull(show);
        ArgumentNullException.ThrowIfNull(episode);
        if (show.SourceKind != "local") throw new InvalidOperationException("远程剧集必须先准备播放地址");
        var season = !string.IsNullOrEmpty(episode.SeasonId)
            ? show.Seasons.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, episode.SeasonId, StringComparison.Ordinal))
            : null;
        season ??= show.Seasons.FirstOrDefault(candidate => candidate.SeasonNumber == episode.SeasonNumber);
        var episodes = season?.Episodes ?? [episode];
        var ordered = new List<PlayableMedia>(episodes.Count);
        var currentIndex = -1;
        foreach (var candidate in episodes)
        {
            var playable = BuildPlayable(show, candidate);
            if (ReferenceEquals(candidate, episode) ||
                (!string.IsNullOrEmpty(episode.Id) &&
                 string.Equals(candidate.Id, episode.Id, StringComparison.Ordinal)))
            {
                currentIndex = ordered.Count;
            }
            ordered.Add(playable);
        }
        if (currentIndex < 0)
        {
            currentIndex = ordered.Count;
            ordered.Add(BuildPlayable(show, episode));
        }
        var queue = PlaybackQueue.CreateWindow(ordered, currentIndex);
        return queue.Current with { Queue = queue };
    }

    /// <summary>首次播放和切集走同一条校验路径；队列项不保留凭据、临时地址或完整的节目对象。</summary>
    internal static async Task<PlayableMedia> PrepareCurrentAsync(
        LibraryShowRecord show, LibraryEpisodeRecord episode, CancellationToken ct,
        Func<MediaSourceRecord, PlayableMedia, CancellationToken, Task<PlayableMedia>>? resolve = null)
    {
        ct.ThrowIfCancellationRequested();
        if (show.SourceKind == "local") return BuildCurrent(show, episode);
        var queue = await Task.Run(() =>
        {
            var source = SourcesStore.GetSource(show.LibraryId) ?? throw new InvalidOperationException("来源已移除");
            return BuildRemoteQueue(show, episode, source, resolve ?? PlaybackQueueBuilder.PrepareRemoteLibraryItemAsync, ct);
        }, ct).ConfigureAwait(false);
        var prepared = await queue.PrepareItemAsync!(queue.Current, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return prepared with { Queue = queue };
    }

    internal static PlaybackQueue BuildRemoteQueue(
        LibraryShowRecord show, LibraryEpisodeRecord episode, MediaSourceRecord source,
        Func<MediaSourceRecord, PlayableMedia, CancellationToken, Task<PlayableMedia>> resolve,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (source.Id != show.LibraryId || source.Kind is not (MediaSourceKind.WebDav or MediaSourceKind.Smb) ||
            show.SourceKind != (source.Kind == MediaSourceKind.WebDav ? "webdav" : "smb"))
            throw new InvalidOperationException("远程番剧来源已变更");
        var season = show.Seasons.FirstOrDefault(s => s.Id == episode.SeasonId && s.ShowId == show.Id &&
            s.SeasonNumber == episode.SeasonNumber);
        if (season is null || !RemoteLibraryPath.Contains(source.Kind, show.ShowPath, season.SeasonPath))
            throw new InvalidOperationException("远程番剧季度已变更");
        var episodes = season.Episodes;
        var index = 0;
        while (index < episodes.Count && episodes[index].Id != episode.Id) index++;
        if (index == episodes.Count || episodes[index] != episode)
            throw new InvalidOperationException("剧集已失效，请重新打开详情");

        // 只保留当前集附近的身份索引，避免队列委托捕获整季或数据源密文。
        var start = Math.Clamp(index - PlaybackQueue.MaxItems / 2, 0, Math.Max(0, episodes.Count - PlaybackQueue.MaxItems));
        var end = Math.Min(episodes.Count, start + PlaybackQueue.MaxItems);
        var items = new List<PlayableMedia>(end - start);
        var preparer = new RemotePreparer(source with { SecretProtected = string.Empty }, show.Id, resolve);
        var selected = -1;
        for (var i = start; i < end; i++)
        {
            ct.ThrowIfCancellationRequested();
            var entry = episodes[i];
            var path = entry.VideoPath;
            if (entry.SeasonId != season.Id || entry.SeasonNumber != season.SeasonNumber ||
                !RemoteLibraryPath.Contains(source.Kind, season.SeasonPath, path) || path.EndsWith('/') ||
                entry.MediaKey is not { Length: > 0 } key ||
                LibraryScanRules.ComputeMediaKey(source.Kind, source.Id, path) != key) continue;
            if (i == index) selected = items.Count;
            preparer.Bindings.Add(key, (entry.Id, path));
            items.Add(BuildPlayable(show, entry, source.Kind));
        }
        if (selected < 0) throw new InvalidOperationException("远程剧集路径或媒体键无效");
        return new PlaybackQueue(items, selected, preparer.PrepareAsync);
    }

    private sealed class RemotePreparer(MediaSourceRecord source, string showId,
        Func<MediaSourceRecord, PlayableMedia, CancellationToken, Task<PlayableMedia>> resolve)
    {
        internal readonly Dictionary<string, (string Id, string Path)> Bindings = new(StringComparer.Ordinal);

        internal async Task<PlayableMedia> PrepareAsync(PlayableMedia item, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (item.SourceKind != source.Kind || item.MediaKey is not { } key || !Bindings.TryGetValue(key, out var entry))
                throw new InvalidOperationException("远程队列已失效");

            async Task VerifyAsync()
            {
                var current = await Task.Run(() => SourcesStore.IsRemoteLibraryEpisodeCurrent(
                    source, showId, entry.Id, entry.Path, key), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!current) throw new InvalidOperationException("来源、番剧库或剧集已变更，请重新打开详情");
            }

            await VerifyAsync().ConfigureAwait(false);
            var prepared = await resolve(source, item, ct).ConfigureAwait(false);
            await VerifyAsync().ConfigureAwait(false);
            if (prepared.SourceKind != item.SourceKind || prepared.MediaKey != key || string.IsNullOrWhiteSpace(prepared.Url))
                throw new InvalidOperationException("播放地址与剧集不匹配");
            return prepared;
        }
    }

    private static PlayableMedia BuildPlayable(LibraryShowRecord show, LibraryEpisodeRecord episode,
        MediaSourceKind kind = MediaSourceKind.Local)
    {
        if (kind == MediaSourceKind.Local && (!Path.IsPathFullyQualified(episode.VideoPath) ||
            episode.MediaKey is { Length: > 0 } localKey && !localKey.StartsWith("local:", StringComparison.Ordinal)))
            throw new InvalidOperationException("本地剧集路径或媒体键无效");
        var label = $"S{episode.SeasonNumber:00}E{episode.EpisodeNumber:00}";
        var title = string.IsNullOrWhiteSpace(episode.Title)
            ? $"{show.Title} · {label}"
            : $"{show.Title} · {label} · {episode.Title}";
        var local = kind == MediaSourceKind.Local;
        var mediaKey = local && string.IsNullOrWhiteSpace(episode.MediaKey)
            ? MediaKeys.Local(episode.VideoPath) : episode.MediaKey;
        return new PlayableMedia(
            Url: local ? episode.VideoPath : string.Empty,
            Title: title,
            SourceKind: kind,
            MediaKey: mediaKey,
            DanmakuFileName: local ? null : episode.VideoName,
            TmdbId: show.TmdbId,
            SeasonNumber: episode.SeasonNumber,
            EpisodeNumber: episode.EpisodeNumber,
            ShowOverrideKey: ShowOverrideIdentity.KeyFor(show.TmdbId, show.LibraryId, show.ShowPath));
    }
}
