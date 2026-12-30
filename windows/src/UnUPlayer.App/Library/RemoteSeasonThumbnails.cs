using UnUPlayer.App.Data;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using UnUPlayer.App.WebDav;

namespace UnUPlayer.App.Library;

/// <summary>一个详情季共享一次列表请求。只读取实际存在的同目录集照，不向远端逐个猜测文件名。</summary>
internal sealed class RemoteSeasonThumbnails : IDisposable
{
    private const int Width = 3;
    private readonly SemaphoreSlim _slots = new(Width, Width);
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _lifetime;
    private Lazy<Task<Index?>>? _index;
    private readonly LibraryShowRecord _show;
    private readonly LibrarySeasonRecord _season;
    private readonly List<Pending> _pending = [];
    private volatile bool _noMatchingThumbnails;
    private int _closed;

    internal bool NoMatchingThumbnails => _noMatchingThumbnails;

    internal RemoteSeasonThumbnails(LibraryShowRecord show, LibrarySeasonRecord season,
        Func<RemoteLibraryRoot, MediaSource?>? open = null, string? directory = null)
    {
        _show = show;
        _season = season;
        _lifetime = _stop.Token;
        _index = new(() => Task.Run(() => ReadIndexAsync(open ?? RemoteLibraryScanner.Open,
            directory ?? AppPaths.LibraryPosterCacheDir, _lifetime)));
    }

    private sealed record Index(RemoteLibraryRoot Root, MediaSource Source, RemoteLibraryArtwork Artwork,
        string Directory, Dictionary<string, MediaEntry> Files, Dictionary<string, LibraryEpisodeRecord> Episodes);

    private sealed record Pending(LibraryEpisodeRecord Episode, string Path, TaskCompletionSource<bool> Completion);

    private static bool SameVideo(LibraryEpisodeRecord a, LibraryEpisodeRecord b) =>
        a.Id == b.Id && a.SeasonId == b.SeasonId && a.SeasonNumber == b.SeasonNumber &&
        a.EpisodeNumber == b.EpisodeNumber && a.MediaKey == b.MediaKey && a.VideoPath == b.VideoPath &&
        a.VideoName == b.VideoName && a.FileSize == b.FileSize;

    private async Task<Index?> ReadIndexAsync(Func<RemoteLibraryRoot, MediaSource?> open,
        string directory, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_show.SourceKind != "webdav" || _show.Id != _season.ShowId ||
            !RemoteLibraryPath.Contains(MediaSourceKind.WebDav, _show.ShowPath, _season.SeasonPath)) return null;
        var root = SourcesStore.ListRemoteLibraryRoots().SingleOrDefault(r =>
            r.SourceId == _show.LibraryId && r.Kind == MediaSourceKind.WebDav &&
            RemoteLibraryPath.Contains(r.Kind, r.RootPath, _show.ShowPath));
        if (root is null || SourcesStore.ReadThumbnailSeason(root, _show, _season, ct) is not { Count: > 0 } current)
            return null;
        var episodes = current.ToDictionary(e => e.Id, StringComparer.Ordinal);
        if (_season.Episodes.Count != episodes.Count || !_season.Episodes.All(episode =>
            episodes.TryGetValue(episode.Id, out var stored) && SameVideo(episode, stored))) return null;
        var source = open(root);
        if (source is null) return null;
        try
        {
            if (source.Kind != MediaSourceKind.WebDav) { source.Dispose(); return null; }
            var entries = source is WebDavSource web
                ? await web.ListForScanAsync(_season.SeasonPath, ct).ConfigureAwait(false)
                : await source.ListFolderAllAsync(_season.SeasonPath, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var files = new Dictionary<string, MediaEntry>(StringComparer.OrdinalIgnoreCase);
            var prefix = _season.SeasonPath.TrimEnd('/') + "/";
            var complete = true;
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.IsDirectory) continue;
                if (!entry.Path.StartsWith(prefix, StringComparison.Ordinal) ||
                    entry.Path.AsSpan(prefix.Length).Contains('/') ||
                    !RemoteLibraryPath.Contains(root.Kind, _season.SeasonPath, entry.Path) ||
                    !Uri.UnescapeDataString(entry.Path[prefix.Length..]).Equals(entry.Name, StringComparison.Ordinal) ||
                    !files.TryAdd(entry.Name, entry)) complete = false;
            }
            // 无图提示是整季结论，必须见到每集的原视频。仅查询属性不会启动列表读取。
            _noMatchingThumbnails = complete && current.All(episode =>
                files.TryGetValue(episode.VideoName, out var video) && video.Path == episode.VideoPath &&
                LocalLibraryScanner.FindEpisodeThumbnail(files, video.Name) is null);
            return new(root, source, new(root, source, directory, onDemand: true), directory, files, episodes);
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    internal async Task<string?> LoadAsync(LibraryEpisodeRecord episode, CancellationToken ct)
    {
        if (Volatile.Read(ref _closed) != 0 || episode.SeasonId != _season.Id ||
            episode.SeasonNumber != _season.SeasonNumber || episode.MediaKey is null || episode.MediaKey !=
                LibraryScanRules.ComputeMediaKey(MediaSourceKind.WebDav, _show.LibraryId, episode.VideoPath))
            return null;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime);
        var token = wait.Token;
        await _slots.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            var index = await _index!.Value.WaitAsync(token).ConfigureAwait(false);
            if (index is null || !index.Episodes.TryGetValue(episode.Id, out var stored) || !SameVideo(stored, episode) ||
                !index.Files.TryGetValue(episode.VideoName, out var video) ||
                video.Path != episode.VideoPath ||
                LocalLibraryScanner.FindEpisodeThumbnail(index.Files, video.Name) is not { } thumb) return null;
            return await Task.Run(async () =>
            {
                var slot = $"s{episode.SeasonNumber}e{episode.EpisodeNumber}";
                var path = await index.Artwork.GetAsync(_show.ShowPath, slot, thumb.Path, token, _show.SourceNfoTmdbId)
                    .ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (path is null || RemoteLibraryArtwork.Resolve(index.Directory, path, _show.LibraryId,
                    _show.ShowPath, slot) is null) return null;
                var saved = await RememberAsync(index, stored, path).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return saved ? path : null;
            }, token).ConfigureAwait(false);
        }
        finally { _slots.Release(); }
    }

    // SQLite 连接未启用池化。合并同一批卡片的完成通知，关季时由请求槽一同等待收尾。
    private Task<bool> RememberAsync(Index index, LibraryEpisodeRecord episode, string path)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pending)
        {
            _pending.Add(new(episode, path, completion));
            if (_pending.Count == 1) _ = FlushAsync(index);
        }
        return completion.Task;
    }

    private async Task FlushAsync(Index index)
    {
        await Task.Delay(15).ConfigureAwait(false);
        Pending[] batch;
        lock (_pending)
        {
            batch = _pending.ToArray();
            _pending.Clear();
        }
        try
        {
            var updates = batch.Select(item => (item.Episode, item.Path)).Distinct().ToArray();
            var saved = SourcesStore.RememberEpisodeThumbnails(index.Root, _show, _season, index.Directory,
                updates, _lifetime);
            foreach (var item in batch) item.Completion.TrySetResult(saved.Contains(item.Episode.Id));
        }
        catch (Exception)
        {
            // 数据库不可用或季已关闭时不发布未经复核的图片，剧集仍可播放。
            foreach (var item in batch) item.Completion.TrySetResult(false);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0) _ = DrainAsync();
    }

    private async Task DrainAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        for (var i = 0; i < Width; i++) await _slots.WaitAsync().ConfigureAwait(false);
        var index = Interlocked.Exchange(ref _index, null);
        if (index is { IsValueCreated: true })
        {
            try { (await index.Value.ConfigureAwait(false))?.Source.Dispose(); }
            catch (Exception) { /* 已取消或列表请求失败，来源由读取方释放。 */ }
        }
        _stop.Dispose();
    }
}
