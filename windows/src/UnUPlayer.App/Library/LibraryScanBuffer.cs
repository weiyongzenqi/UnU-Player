namespace UnUPlayer.App.Library;

/// <summary>每个目录根有一个独立缓冲区。后台只更新计数和节目摘要，不把每个目录排入 UI 队列。</summary>
internal sealed class LibraryScanBuffer
{
    private readonly object _gate = new();
    private readonly Dictionary<string, LibraryShowSummary> _shows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ScannedShow> _details = new(StringComparer.Ordinal);
    private LibraryScanProgress _latest = new(0, 0, 0, null);
    private TaskCompletionSource _changed = NewSignal();
    private readonly TaskCompletionSource _firstPreview = NewSignal();
    private IReadOnlyList<LibraryShowSummary>? _snapshot;

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Changed { get { lock (_gate) return _changed.Task; } }
    public Task FirstPreview => _firstPreview.Task;

    public void Report(LibraryScanProgress update)
    {
        lock (_gate)
        {
            _latest = update;
            if (update.Preview is { IsScanPreview: true } preview)
            {
                _shows[preview.Id] = preview;
                if (update.Detail is { Complete: true } detail && preview.ShowPath == detail.ShowPath.Trim())
                    _details[preview.Id] = detail;
                _snapshot = null;
                _firstPreview.TrySetResult();
            }
            _changed.TrySetResult();
        }
    }

    internal LibraryShowSummary? Find(string id)
    {
        lock (_gate) return _shows.GetValueOrDefault(id);
    }

    // 详情可能先于远端海报抵达。只替换本次预览的总海报，保留季、集对象和当前选择。
    internal LibraryShowRecord WithLatestPoster(LibraryShowRecord show)
    {
        if (!show.IsScanPreview || Find(show.Id) is not { PosterPath: { Length: > 0 } path } summary ||
            summary.LibraryId != show.LibraryId || summary.SourceKind != show.SourceKind ||
            summary.ShowPath != show.ShowPath || summary.ScannedAtMs != show.ScannedAtMs ||
            path == show.PosterPath) return show;
        return show with { PosterPath = path };
    }

    // 预览只展示元数据，不提供未提交的媒体键或来自远端列表的裸路径。
    internal (LibraryShowRecord? Show, string? Root) ReadPreview(string id)
    {
        LibraryShowSummary? summary;
        ScannedShow? show;
        lock (_gate)
        {
            summary = _shows.GetValueOrDefault(id);
            show = _details.GetValueOrDefault(id);
        }
        if (summary is null || show is null) return (null, null);
        var seasons = show.Seasons.Select(s =>
        {
            var key = $"{id}/{s.SeasonNumber}";
            var episodes = s.Episodes.Select(e => new LibraryEpisodeRecord($"{key}/{e.EpisodeNumber}", key,
                s.SeasonNumber, e.EpisodeNumber, "", "", null, null, e.FileSize, e.Title, e.Plot,
                e.Rating, e.Year, e.Aired, e.Runtime)).ToArray();
            return new LibrarySeasonRecord(key, id, s.SeasonNumber, s.Title, s.Year, s.ReleaseDate,
                "", null, null, episodes);
        }).ToArray();
        return (new LibraryShowRecord(id, summary.LibraryId, summary.SourceKind, show.FolderName,
            summary.ShowPath!, summary.Title, summary.OriginalTitle, summary.Year, show.Plot, show.Rating,
            show.ReleaseDate, show.TmdbId, summary.PosterPath, null, null, summary.Genres, show.Studios,
            seasons, show.ScannedAtMs, null, null, null, 0, false) { IsScanPreview = true }, summary.LocalRoot);
    }

    // 只有可见页面需要构造预览快照。纯目录计数变化时复用上一次的列表。
    public (LibraryScanProgress Progress, IReadOnlyList<LibraryShowSummary>? Previews) Read(bool visible)
    {
        lock (_gate)
        {
            if (_changed.Task.IsCompleted) _changed = NewSignal();
            return (_latest, visible ? _snapshot ??= _shows.Values.ToArray() : null);
        }
    }
}
