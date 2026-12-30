using UnUPlayer.App.Media;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.MediaServer;

// 浏览页和播放器补页共用判定。末页省略总数不能抹去早先的缺口，总数发生变化则不推断相邻关系。
internal readonly record struct SeasonPageProgress(int? Total, bool Inconsistent, bool Complete)
{
    internal SeasonPageProgress Observe(MediaServerPage<MediaServerItem> page, int start, int uniqueItems)
    {
        var total = Total ?? page.TotalRecordCount;
        var invalid = Inconsistent || page.StartIndex != start || page.NextStartIndex != uniqueItems ||
            total < uniqueItems || (page.TotalRecordCount is int reported && reported != total);
        var complete = !invalid && (total.HasValue ? uniqueItems == total : page.ReturnedItemCount == 0);
        return new(total, invalid, complete);
    }
}

/// <summary>队列只保存展示信息、集号与稳定媒体键。切页后不再借用浏览器的会话或已释放的目录源。</summary>
internal sealed class MediaServerEpisodeQueue
{
    private readonly MediaServerConnectionSummary _connection;
    private readonly MediaServerConnectionService _service;

    internal MediaServerEpisodeQueue(MediaServerConnectionSummary connection, MediaServerConnectionService service)
    {
        _connection = connection with { Name = "", Username = "" };
        _service = service;
    }

    // 用于浏览器首播、最近记录重开和切集。已登录的服务端连接可能在等待文件跳转时被移除或换密。
    internal async Task<PlayableMedia> PrepareAsync(MediaServerPlaybackPlan plan, PlayableMedia item, CancellationToken ct)
    {
        if (plan.ConnectionId != _connection.Id || plan.Vendor != _connection.Vendor ||
            plan.UserId != _connection.UserId || plan.ServerId != _connection.ServerId ||
            plan.FileOrigin is not { } origin ||
            !MediaServerUrlPolicy.BaseUrlsMatch(_connection.BaseUrl, origin.Resource.ApiBaseUrl, plan.Vendor) ||
            !await Task.Run(origin.IsCurrent, ct).ConfigureAwait(false))
            throw new MediaServerException("媒体服务器配置已变更，请重新打开");
        var playable = await MediaServerPlayableFactory.PrepareAsync(plan, item, ct).ConfigureAwait(false);
        if (!await Task.Run(origin.IsCurrent, ct).ConfigureAwait(false))
            throw new MediaServerException("媒体服务器配置已变更，请重新打开");
        ct.ThrowIfCancellationRequested();
        return playable;
    }

    private string Key(string id) =>
        MediaServerHistoryKeys.MediaKey(_connection.Vendor, _connection.ServerId, _connection.UserId, id);

    private StoredMediaServerCatalogSource OpenCatalog() => new(
        _connection, _service, MediaServerApiFactory.Create(_connection.Vendor, MediaServerHttpTransport.Shared),
        MediaServerHttpTransport.Shared, shouldBuildDanmakuHint: static () => false);

    internal static double? ServerResume(MediaServerItem item)
    {
        if (item.UserData is not { Played: false, PlaybackPositionMs: > 0 } userData) return null;
        var seconds = PlaybackHistoryStore.ComputeResumeSeconds(userData.PlaybackPositionMs / 1000.0,
            item.RunTimeMs is > 0 ? item.RunTimeMs / 1000.0 : null);
        return seconds > 0.5 ? seconds : null;
    }

    private PlayableMedia Snapshot(MediaServerItem item)
    {
        var title = item.Name.Trim();
        if (item.IndexNumber is >= 0 and var index)
        {
            var label = item.ParentIndexNumber is >= 0 and var season ? $"S{season:00}E{index:00}" : $"第 {index} 集";
            if (!title.Contains(label, StringComparison.OrdinalIgnoreCase))
                title = title.Length == 0 ? label : $"{label} · {title}";
        }
        return new PlayableMedia("", title, _connection.Vendor.SourceKind(), Key(item.Id),
            SeasonNumber: item.ParentIndexNumber, EpisodeNumber: item.IndexNumber, InitialPositionSeconds: ServerResume(item))
            { ServerOverview = Overview(item.Overview) };
    }

    // 复用服务端已返回的字符串。超长值才单独分配一份有界副本，布局前再清理控制字符。
    private static string? Overview(string? text) =>
        text is { Length: > MediaServerDetailPresenter.MaxOverviewChars }
            ? MediaServerDetailPresenter.NormalizeMultiline(text) : text;

    internal PlaybackQueue Create(PlayableMedia prepared, MediaServerItem? current = null,
        IEnumerable<MediaServerItem>? loaded = null, bool completeSeason = false)
    {
        var id = prepared.MediaServerPlayback!.ItemId;
        var first = new PlayableMedia("", prepared.Title, _connection.Vendor.SourceKind(), Key(id),
            TmdbId: prepared.TmdbId, SeasonNumber: prepared.SeasonNumber, EpisodeNumber: prepared.EpisodeNumber,
            InitialPositionSeconds: prepared.InitialPositionSeconds) { ServerOverview = Overview(current?.Overview) };
        if (current is { Kind: not MediaServerItemKind.Episode }) return new([first], 0, PrepareSelectedAsync);

        // 目录/搜索可能包含不同系列的同名节目。已显示条目必须有相同季 ID，不能只按名称或季号推断。
        var season = new Season(current?.SeasonId, current?.SeriesId, current?.ParentIndexNumber);
        var known = current is not null && season.Valid && loaded is not null
            ? Build(loaded, id, season, fromSeason: completeSeason) : null;
        if (completeSeason && known is not null) return known;
        return Pending(known?.Items ?? [first], known?.CurrentIndex ?? 0, season);
    }

    private PlaybackQueue Pending(IReadOnlyList<PlayableMedia> items, int index, Season season) =>
        new(items, index, PrepareSelectedAsync)
        {
            CompleteSeasonAsync = (current, ct) => CompleteAsync(SelectedItemId(current), season, ct),
        };

    private sealed record Season(string? Id, string? SeriesId, int? Number)
    {
        internal bool Valid => !string.IsNullOrWhiteSpace(Id) && !Id.Any(char.IsControl);
        internal bool Includes(MediaServerItem item, bool fromSeason) =>
            item.Kind == MediaServerItemKind.Episode && !item.IsFolder &&
            !string.IsNullOrWhiteSpace(item.Id) && !item.Id.Any(char.IsControl) &&
            (fromSeason && string.IsNullOrWhiteSpace(item.SeasonId) || Id == item.SeasonId) &&
            (string.IsNullOrWhiteSpace(SeriesId) || string.IsNullOrWhiteSpace(item.SeriesId) || SeriesId == item.SeriesId) &&
            (Number is null || item.ParentIndexNumber is null || Number == item.ParentIndexNumber);
    }

    private PlaybackQueue? Build(IEnumerable<MediaServerItem> entries, string currentId, Season season, bool fromSeason)
    {
        var ordered = entries.Where(item => season.Includes(item, fromSeason))
            .DistinctBy(item => item.Id, StringComparer.Ordinal)
            .OrderBy(item => item.IndexNumber ?? int.MaxValue)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ToList();
        var selected = ordered.FindIndex(item => item.Id == currentId);
        if (selected < 0) return null;
        var start = Math.Clamp(selected - PlaybackQueue.MaxItems / 2, 0, Math.Max(0, ordered.Count - PlaybackQueue.MaxItems));
        var items = ordered.Skip(start).Take(PlaybackQueue.MaxItems).Select(Snapshot).ToArray();
        return new(items, selected - start, PrepareSelectedAsync);
    }

    private async Task<PlaybackQueue?> CompleteAsync(string id, Season season, CancellationToken ct)
    {
        using var catalog = OpenCatalog();
        if (!season.Valid)
        {
            var detail = await catalog.GetItemDetailAsync(id, ct).ConfigureAwait(false);
            if (detail.Id != id || detail.Kind != MediaServerItemKind.Episode) return null;
            season = new(detail.SeasonId, detail.SeriesId, detail.ParentIndexNumber);
            if (!season.Valid) return null;
        }
        var (items, complete) = await ReadPagesAsync(season.Id!, catalog.ListItemsAsync, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var queue = Build(items, id, season, fromSeason: true);
        return complete || queue is null ? queue : Pending(queue.Items, queue.CurrentIndex, season);
    }

    // 限定页数与记录数。兼容服务端限制每页大小或忽略起始游标的情况。
    internal static async Task<(IReadOnlyList<MediaServerItem> Items, bool Complete)> ReadPagesAsync(string seasonId,
        Func<MediaServerItemsQuery, CancellationToken, Task<MediaServerPage<MediaServerItem>>> list,
        CancellationToken ct)
    {
        var items = new Dictionary<string, MediaServerItem>(StringComparer.Ordinal);
        var progress = new SeasonPageProgress();
        var start = 0;
        const int limit = PlaybackQueue.MaxItems * 2;
        for (var i = 0; i < 10 && start < limit; i++)
        {
            ct.ThrowIfCancellationRequested();
            var page = await list(new(ParentId: seasonId, StartIndex: start, Limit: Math.Min(200, limit - start),
                IncludeItemTypes: new HashSet<MediaServerItemKind> { MediaServerItemKind.Episode }), ct).ConfigureAwait(false);
            var count = items.Count;
            foreach (var item in page.Items.Take(limit - items.Count)) items.TryAdd(item.Id, item);
            // 达到页数上限、重复页、缺项均保留选集能力，但不可据此推断相邻关系。
            // 不返回总数的服务端可能限制每页条数，继续探测到首个空页才算完整。
            progress = progress.Observe(page, start, items.Count);
            if (progress.Inconsistent) break;
            if (progress.Complete) return (items.Values.ToArray(), true);
            if (page.NextStartIndex <= start || count == items.Count) break;
            start = page.NextStartIndex;
        }
        return (items.Values.ToArray(), false);
    }

    private string SelectedItemId(PlayableMedia item)
    {
        if (item.SourceKind != _connection.Vendor.SourceKind() ||
            MediaServerHistoryKeys.Parse(item.MediaKey) is not { } key || Key(key.ItemId) != item.MediaKey)
            throw new MediaServerException("选集不属于当前媒体服务器");
        return key.ItemId;
    }

    private async Task<PlayableMedia> PrepareSelectedAsync(PlayableMedia item, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var itemId = SelectedItemId(item);
        using var catalog = OpenCatalog();
        var mediaKey = Key(itemId);
        var start = PlaybackHistoryStore.Find(mediaKey) is { } history
            ? PlaybackHistoryStore.ComputeResumeSeconds(history) : item.InitialPositionSeconds ?? 0;
        var plan = await catalog.PreparePlaybackAsync(
            new(itemId, StartPositionMs: PlaybackHistoryStore.ToMilliseconds(start)), ct).ConfigureAwait(false);
        var playable = MediaServerPlayableFactory.CreatePlaybackMedia(plan, item.Title, item.SourceKind,
            mediaKey, item.TmdbId, item.SeasonNumber, item.EpisodeNumber, start);
        return await PrepareAsync(plan, playable with { ServerOverview = item.ServerOverview }, ct).ConfigureAwait(false);
    }
}
