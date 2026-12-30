namespace UnUPlayer.App.Library;

/// <summary>只在界面上下文提交状态。查询与读库各自失效，旧任务不能覆盖新条件或离页后的状态。</summary>
internal sealed class LibraryWallState
{
    private IReadOnlyList<LibraryShowSummary> _snapshot = [];
    private IReadOnlyList<LibraryShowSummary> _previews = [];
    private IReadOnlyList<LibraryPosterCard>? _withoutScanFilter;
    internal bool CurrentScanOnly { get; private set; }
    private IReadOnlySet<string>? _missingArtwork;
    private bool _cardsChanged;
    // 一个快照只保留一种当前排序，搜索不重新排序或创建展示文本。
    private List<LibraryPosterCard>? _ordered;
    private LibraryWallSort _orderedSort;
    private int _loadVersion;
    private int _queryVersion;
    private CancellationTokenSource? _pendingFilter;
    private bool _hasSnapshot;
    private string? _pendingRootId;
    public IReadOnlyList<LibraryScanTarget> Targets { get; private set; } = [];
    public LibraryScanTarget? Selected { get; private set; }
    // 只有一个库时不显示选择器，扫描和默认库按钮都明确指向这一库。
    public LibraryScanTarget? ScopedTarget => Targets.Count == 1 ? Targets[0] : Selected;
    public bool ScopeReady => !Loading && !Failed && _pendingRootId is null && Targets.Count > 0;
    private string _query = "";
    // 搜索防抖期间旧卡片仍能点击，使用最后实际呈现的过滤条件。
    private string _visibleQuery = "";
    private LibraryShelf _visibleShelf;
    public string? OpenId(LibraryPosterCard card) => card.MatchPart(_visibleQuery, _visibleShelf)?.Id;
    private LibraryWallSort _sort;
    public LibraryShelf Shelf { get; private set; }
    public int HiddenCount { get; private set; }
    public int FavoriteCount { get; private set; }
    public bool GroupByMonth { get; private set; } = true;
    internal sealed record MonthBatch(int Month, LibraryPosterCard[] Cards, IReadOnlyList<CardEdit>? Edits);
    internal IReadOnlyList<MonthBatch> Months { get; private set; } = [];

    public bool Loading { get; private set; }
    public bool RefreshPending => Loading || _pendingFilter is not null || _pendingRootId is not null;
    public int Count => _ordered?.Count ?? _snapshot.Count;
    public IReadOnlyList<LibraryPosterCard> Items { get; private set; } = [];
    public int ItemsVersion { get; private set; }
    public IReadOnlyList<CardEdit>? Edits { get; private set; }
    public string? Notice { get; set; }
    public bool Failed { get; private set; }

    public int BeginLoad()
    {
        Loading = true;
        Notice = null;
        Failed = false;
        return ++_loadVersion;
    }

    public bool Fail(int version)
    {
        if (version != _loadVersion || !Loading) return false;
        Loading = false;
        Failed = true;
        return true;
    }

    public void FocusOnNextLoad(string rootId)
    {
        // 保存库规则前发起的读取可能不含新库，不能让它消费本次选择。
        Invalidate();
        _pendingRootId = rootId;
        Shelf = LibraryShelf.All;
    }

    public Task<bool> CompleteAsync(int version, IReadOnlyList<LibraryShowSummary> shows, string? notice,
        IReadOnlyList<LibraryScanTarget>? targets = null, string? defaultRootId = null)
    {
        if (version != _loadVersion || !Loading) return Task.FromResult(false);
        Loading = false;
        _snapshot = shows;
        Targets = targets ?? [];
        // 只有通过版本检查的首份快照可使用启动默认值，排序、搜索和失败重试都不能提前消费。
        var selectRootId = _pendingRootId ?? (_hasSnapshot ? null : defaultRootId);
        _hasSnapshot = true;
        _pendingRootId = null;
        if (selectRootId is not null)
            Selected = Targets.FirstOrDefault(item => item.RootId == selectRootId);
        else if (Selected is { } old)
            Selected = Targets.FirstOrDefault(item => item.SourceId == old.SourceId && item.RootPath == old.RootPath);
        _cardsChanged = true;
        Notice = notice;
        return RebuildAsync(false);
    }

    public Task<bool> SetScanPreviewsAsync(IReadOnlyList<LibraryShowSummary> previews, IReadOnlySet<string>? missingArtwork = null)
    {
        if (previews.Count == 0 && _previews.Count == 0) return Task.FromResult(false);
        _previews = previews;
        _missingArtwork = missingArtwork;
        _cardsChanged = true;
        // 新库或首次启动的选择由读库结果确定，预览不能提前消费默认库。
        if (!_hasSnapshot || _pendingRootId is not null) return Task.FromResult(false);
        return RebuildAsync(false);
    }

    internal Task<bool> SetCurrentScanOnlyAsync(bool enabled)
    {
        if (CurrentScanOnly == enabled) return Task.FromResult(false);
        CurrentScanOnly = enabled;
        return _hasSnapshot && _pendingRootId is null ? RebuildAsync(false) : Task.FromResult(false);
    }

    public Task<bool> SelectAsync(LibraryScanTarget? target)
    {
        if (!ScopeReady || target == Selected || (target is not null && !Targets.Contains(target))) return Task.FromResult(false);
        Selected = target;
        Notice = null;
        return RebuildAsync(false);
    }

    public Task<bool> ChangeShelfAsync(LibraryShelf shelf)
    {
        if (shelf == Shelf) return Task.FromResult(false);
        Shelf = shelf;
        Notice = null;
        return _hasSnapshot && _pendingRootId is null ? RebuildAsync(false) : Task.FromResult(false);
    }

    public Task<bool> FilterAsync(string? keyword, LibraryWallSort sort)
    {
        var query = LibraryWallQuery.NormalizeQuery(keyword);
        if (query == _query && sort == _sort) return Task.FromResult(false);
        var debounce = query.Length > 0 && query != _query;
        _query = query;
        _sort = sort;
        Notice = null;
        if (!_hasSnapshot || _pendingRootId is not null) return Task.FromResult(false);
        return RebuildAsync(debounce);
    }

    public void Invalidate(bool keepScanFilter = false)
    {
        ++_loadVersion;
        ++_queryVersion;
        Loading = false;
        _pendingFilter?.Cancel();
        // 清空请求也可能尚在计算中，离页时一并丢弃已上屏的临时项。
        _previews = [];
        _missingArtwork = null;
        if (!keepScanFilter) CurrentScanOnly = false;
        if (_ordered is not null && (_withoutScanFilter is not null || _ordered.Any(card => card.ArtworkOwner.IsScanPreview)))
        {
            static List<LibraryPosterCard> Committed(IEnumerable<LibraryPosterCard> cards) =>
                cards.Where(card => !card.Summary.IsScanPreview).Select(card => card.BeforeScanArtwork ?? card).ToList();
            _ordered = Committed(_ordered);
            var all = Committed(_withoutScanFilter ?? Items);
            Items = CurrentScanOnly ? Committed(Items) : all;
            _withoutScanFilter = CurrentScanOnly ? all : null;
            Months = GroupByMonth ? BuildMonths(Items, [], default) : [];
            ItemsVersion++;
            Edits = null;
        }
    }

    private async Task<bool> RebuildAsync(bool debounce)
    {
        var version = ++_queryVersion;
        _pendingFilter?.Cancel();
        using var pending = _pendingFilter = new CancellationTokenSource();
        var token = pending.Token;
        var (snapshot, query, sort) = (_snapshot, _query, _sort);
        var previews = _previews;
        var scanOnly = CurrentScanOnly;
        var missingArtwork = _missingArtwork;
        var changed = _cardsChanged;
        var selected = Selected;
        var targets = Targets;
        var shelf = Shelf;
        var cached = _ordered;
        var cachedSort = _orderedSort;
        var previous = Items;
        var previousMonths = Months;
        try
        {
            if (debounce) await Task.Delay(80, token);
            var (ordered, cards, edits, hidden, favorites, months, unfiltered) = await Task.Run(() =>
            {
                var sorted = cached;
                if (changed || sorted is null || cachedSort != sort)
                {
                    var source = changed || cached is null ? BuildCards(snapshot, previews, targets, cached, missingArtwork, token) : cached;
                    sorted = LibraryWallQuery.Order(source, sort, card => card.Summary);
                }
                token.ThrowIfCancellationRequested();
                var visible = sorted;
                List<LibraryPosterCard>? all = null;
                bool InScope(LibraryPosterCard card) => selected is null || selected.Contains(card.Summary);
                bool Accept(LibraryPosterCard card) => card.Summary.IsHidden == (shelf == LibraryShelf.Hidden) &&
                    (shelf != LibraryShelf.Favorites || card.Summary.IsFavorite) &&
                    (query.Length == 0 || card.MatchPart(query, shelf) is not null);
                if (scanOnly)
                {
                    // 先在物理目录层匹配，再分组。仅命中下篇时，不得误开上篇或显示上篇海报。
                    var scanned = new ScanPaths();
                    all = new(sorted.Count);
                    foreach (var preview in previews)
                    {
                        token.ThrowIfCancellationRequested();
                        if (preview.IsScanPreview) scanned.Add(preview);
                    }
                    var hits = new List<LibraryShowSummary>(previews.Count);
                    foreach (var saved in snapshot)
                    {
                        token.ThrowIfCancellationRequested();
                        if (scanned.Matches(saved)) hits.Add(saved);
                    }
                    // 同目录换剧时旧记录不参与去重，新预览才可搜索、打开。普通墙仍保留原快照。
                    var current = BuildCards(hits, previews, targets, sorted, missingArtwork, token, previous);
                    visible = LibraryWallQuery.Order(current, sort, card => card.Summary);
                    foreach (var card in sorted)
                    {
                        token.ThrowIfCancellationRequested();
                        if (InScope(card) && Accept(card)) all.Add(card);
                    }
                }
                var matches = new List<LibraryPosterCard>(visible.Count);
                int hiddenCount = 0, favoriteCount = 0;
                foreach (var card in visible)
                {
                    token.ThrowIfCancellationRequested();
                    if (!InScope(card)) continue;
                    if (card.Summary.IsHidden) hiddenCount++;
                    else if (card.Summary.IsFavorite) favoriteCount++;
                    if (Accept(card)) matches.Add(card);
                }
                // 连续输入可能命中完全相同的结果，保留原容器、滚动位置和海报请求。
                var result = matches.Count == previous.Count && matches.SequenceEqual(previous) ? previous : matches;
                var batches = sort == LibraryWallSort.ReleaseMonth ? BuildMonths(result, previousMonths, token) : [];
                return (sorted, result, Diff(previous, result), hiddenCount, favoriteCount, batches, all);
            }, token);
            if (version != _queryVersion) return false;
            _ordered = ordered;
            _visibleQuery = query;
            _visibleShelf = shelf;
            HiddenCount = hidden;
            FavoriteCount = favorites;
            _orderedSort = sort;
            _cardsChanged = false;
            Items = cards;
            _withoutScanFilter = unfiltered;
            Months = months;
            GroupByMonth = sort == LibraryWallSort.ReleaseMonth;
            ItemsVersion++;
            Edits = edits;
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            if (_pendingFilter == pending) _pendingFilter = null;
        }
    }

    private sealed class ScanPaths
    {
        private readonly Dictionary<(string Library, string Kind), Dictionary<string, LibraryShowSummary>> _paths = [];

        internal bool Add(LibraryShowSummary show)
        {
            if (string.IsNullOrEmpty(show.ShowPath)) return false;
            var source = (show.LibraryId, show.SourceKind);
            if (!_paths.TryGetValue(source, out var seen))
                _paths[source] = seen = new(show.SourceKind == "local"
                    ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            return seen.TryAdd(show.ShowPath, show);
        }

        internal bool Matches(LibraryShowSummary show) => show.ShowPath is { Length: > 0 } path &&
            _paths.TryGetValue((show.LibraryId, show.SourceKind), out var seen) &&
            seen.TryGetValue(path, out var preview) && !Replaced(show, preview);
    }

    private static long? SourceId(LibraryShowSummary show) =>
        (show.SourceNfoTmdbId ?? show.TmdbId) is > 0 and var id ? id : null;

    private static bool Replaced(LibraryShowSummary saved, LibraryShowSummary preview) =>
        SourceId(saved) is { } before && SourceId(preview) is { } after && before != after;

    private static List<LibraryPosterCard> BuildCards(IReadOnlyList<LibraryShowSummary> snapshot,
        IReadOnlyList<LibraryShowSummary> previews, IReadOnlyList<LibraryScanTarget> targets,
        List<LibraryPosterCard>? cached, IReadOnlySet<string>? missingArtwork, CancellationToken token,
        IReadOnlyList<LibraryPosterCard>? previousItems = null)
    {
        var existing = cached?.ToDictionary(card => card.Summary.Id, StringComparer.Ordinal);
        if (existing is not null && previousItems is not null)
            foreach (var item in previousItems) existing[item.Summary.Id] = item;
        var cards = new List<LibraryPosterCard>(snapshot.Count + previews.Count);
        var paths = new ScanPaths();
        var artwork = new Dictionary<(string Library, string Kind, string Path), LibraryShowSummary>();
        foreach (var preview in previews)
        {
            token.ThrowIfCancellationRequested();
            if (preview.IsScanPreview && preview.PosterPath is { Length: > 0 } && preview.ShowPath is { Length: > 0 } path)
                artwork.TryAdd((preview.LibraryId, preview.SourceKind, path), preview);
        }
        LibraryShowSummary? BorrowArtwork(LibraryShowSummary saved)
        {
            if (saved.ShowPath is not { Length: > 0 } path ||
                !artwork.TryGetValue((saved.LibraryId, saved.SourceKind, path), out var preview)) return null;
            // 本地根不能由预览单独提供。远程路径区分大小写，后续还会校验缓存键和文件。
            if (saved.SourceKind == "local" && (string.IsNullOrEmpty(saved.LocalRoot) ||
                !string.Equals(saved.LocalRoot, preview.LocalRoot, StringComparison.OrdinalIgnoreCase))) return null;
            // 全量重扫时同一目录可能已换剧。沿用增量扫描的身份规则，避免把新剧海报贴到旧播放入口。
            static SourceNfoIdentity Identity(LibraryShowSummary item) =>
                new(SourceId(item), item.Title.Trim(), item.Year);
            if (!Identity(saved).Matches(Identity(preview))) return null;
            return preview;
        }
        static bool Same(LibraryShowSummary old, LibraryShowSummary show) =>
            old == show || (old with { Genres = show.Genres }) == show && old.Genres.SequenceEqual(show.Genres);
        void Add(LibraryShowSummary show, LibraryShowSummary[]? parts = null)
        {
            // 数据库重读时类型列表会重新分配，其余字段（含封面来源、时间和库根）都必须相同。
            var previous = existing?.GetValueOrDefault(show.Id);
            var card = previous?.BeforeScanArtwork ?? previous;
            if (card is null ||
                card.SeasonBadge != LibraryPosterCard.Badge(show.SingleSeason, Services.SettingsStore.Current.Library.BadgeShowSeason1) ||
                !Same(card.Summary, show) || !(parts is null ? card.Parts is null :
                    card.Parts is { } old && old.Count == parts.Length && old.Zip(parts, Same).All(equal => equal)))
                card = new LibraryPosterCard(show, parts);
            if (artwork.Count > 0 && !show.IsScanPreview)
            {
                var owner = card.ArtworkOwner;
                LibraryShowSummary? preview = null;
                if (string.IsNullOrEmpty(owner.PosterPath))
                    preview = parts is null ? BorrowArtwork(show) : parts.Select(BorrowArtwork).FirstOrDefault(p => p is not null);
                // WebDAV 预算不足时只入库候选键。仅对当前空白卡片复核同一资源，
                // 下载后缀可能随真实格式改变。已补图的卡片沿用至本次扫描结束。
                else if (owner.SourceKind == "webdav" &&
                    (previous?.BeforeScanArtwork == card || missingArtwork?.Contains(owner.Id) == true) &&
                    BorrowArtwork(owner) is { PosterPath: { } file } ready &&
                    (owner.PosterSeasonNumber.HasValue ? owner.DefaultPosterPath : owner.PosterPath) is { } poster &&
                    Path.GetDirectoryName(poster) is { Length: > 0 } directory &&
                    Path.GetFileNameWithoutExtension(poster) == Path.GetFileNameWithoutExtension(file) &&
                    RemoteLibraryArtwork.Owns(directory, poster, owner.LibraryId, owner.ShowPath!, "poster") &&
                    RemoteLibraryArtwork.Owns(directory, file, owner.LibraryId, owner.ShowPath!, "poster"))
                    preview = ready;
                if (preview is not null)
                    card = previous is not null && previous.BeforeScanArtwork == card && Same(previous.ArtworkOwner, preview)
                        ? previous : card.WithScanArtwork(preview);
            }
            cards.Add(card);
        }
        if (previews.Count > 0)
            foreach (var show in snapshot) paths.Add(show);
        foreach (var (show, parts) in LibraryWallGrouping.Group(snapshot, targets, token)) Add(show, parts);
        foreach (var show in previews)
        {
            token.ThrowIfCancellationRequested();
            if (show.IsScanPreview && paths.Add(show)) Add(show);
        }
        return cards;
    }

    internal readonly record struct CardEdit(int Index, LibraryPosterCard? Card, bool Replace = false);

    // 月份排序已保证同月连续。在后台按段比较两个快照，界面线程只更新有变动的月份。
    private static List<MonthBatch> BuildMonths(IReadOnlyList<LibraryPosterCard> items,
        IReadOnlyList<MonthBatch> previous, CancellationToken token)
    {
        var result = new List<MonthBatch>(previous.Count);
        int start = 0, old = 0;
        while (start < items.Count)
        {
            token.ThrowIfCancellationRequested();
            var month = items[start].Summary.ReleaseMonth;
            var end = start + 1;
            while (end < items.Count && items[end].Summary.ReleaseMonth == month) end++;
            while (old < previous.Count && previous[old].Month > month) old++;
            var before = old < previous.Count && previous[old].Month == month ? previous[old].Cards : null;
            var unchanged = before?.Length == end - start;
            for (var i = start; unchanged && i < end; i++)
                unchanged = ReferenceEquals(items[i], before![i - start]);
            if (unchanged) result.Add(new(month, before!, []));
            else
            {
                var cards = new LibraryPosterCard[end - start];
                for (var i = start; i < end; i++) cards[i - start] = items[i];
                result.Add(new(month, cards, before is null ? null : Diff(before, cards)));
            }
            start = end;
        }
        return result;
    }

    // 少量插入、删除及标题补齐只触碰变化的容器。大批量变动或重排一次更换数据源。
    internal static IReadOnlyList<CardEdit>? Diff(IReadOnlyList<LibraryPosterCard> before, IReadOnlyList<LibraryPosterCard> after)
    {
        const int limit = 64;
        if (ReferenceEquals(before, after)) return [];
        if (Math.Abs(before.Count - after.Count) > limit) return null;
        var edits = new List<CardEdit>();
        HashSet<LibraryPosterCard>? previous = null, current = null;
        int i = 0, j = 0;
        while (i < before.Count || j < after.Count)
        {
            var old = i < before.Count ? before[i] : null;
            var next = j < after.Count ? after[j] : null;
            if (ReferenceEquals(old, next)) { i++; j++; continue; }
            if (edits.Count == limit) return null;
            if (old is not null && next is not null && old.Summary.Id == next.Summary.Id)
            {
                edits.Add(new(j, next, Replace: true));
                i++;
                j++;
            }
            else if (old is not null && (next is null || !(current ??= after.ToHashSet()).Contains(old)))
            {
                edits.Add(new(j, null));
                i++;
            }
            else if (next is not null && (old is null || !(previous ??= before.ToHashSet()).Contains(next)))
            {
                edits.Add(new(j, next));
                j++;
            }
            else return null;
        }
        return edits;
    }

    public static (double Width, double Height) TileSize(double available, int desired)
    {
        // 两侧各留 6 像素卡间距，封面按 2:3 排版。向下取整防止末列被挤到下一行。
        var width = Math.Max(1, available - 18);
        var columns = Math.Max(1, Math.Round(width / desired, MidpointRounding.AwayFromZero));
        var tileWidth = Math.Floor(width / columns);
        return (tileWidth, Math.Max(60, Math.Round((tileWidth - 12) * 1.5) + 74));
    }

    // 返回时只根据节目定位，不能用海报路径或展示标题。预览转正会更换 ID，扫描也可能合并分段。
    internal static int FindReturnAnchor(IReadOnlyList<LibraryPosterCard> cards, LibraryShowSummary anchor, int hint = -1)
    {
        bool Matches(LibraryShowSummary candidate) =>
            anchor.LibraryId == candidate.LibraryId && anchor.SourceKind == candidate.SourceKind &&
            anchor.ShowPath == candidate.ShowPath && !Replaced(anchor, candidate) && (anchor.Id == candidate.Id ||
                anchor.IsScanPreview && !candidate.IsScanPreview && !string.IsNullOrEmpty(anchor.ShowPath));
        bool Contains(LibraryPosterCard card)
        {
            if (Matches(card.Summary)) return true;
            if (card.Parts is { } parts)
                foreach (var part in parts)
                    if (Matches(part)) return true;
            return false;
        }

        if (hint >= 0 && hint < cards.Count && Contains(cards[hint])) return hint;
        for (var index = 0; index < cards.Count; index++)
            if (Contains(cards[index])) return index;
        return -1;
    }

    // 预览转正会分配正式 ID，此时必须有相同的节目路径。始终比较实际提供图片的分段。
    internal static bool SameArtwork(LibraryShowSummary previous, LibraryShowSummary current) =>
        current.PosterPath is { Length: > 0 } && previous.PosterPath == current.PosterPath &&
        previous.PosterSeasonNumber == current.PosterSeasonNumber && previous.SeasonFolderPath == current.SeasonFolderPath &&
        previous.DefaultPosterPath == current.DefaultPosterPath && previous.FanartPath == current.FanartPath &&
        (previous.Id == current.Id || previous.IsScanPreview && !current.IsScanPreview && !string.IsNullOrEmpty(current.ShowPath)) &&
        previous.LibraryId == current.LibraryId &&
        previous.SourceKind == current.SourceKind && previous.ShowPath == current.ShowPath &&
        previous.LocalRoot == current.LocalRoot && previous.BangumiSubjectId == current.BangumiSubjectId &&
        previous.SourceNfoTmdbId == current.SourceNfoTmdbId &&
        previous.TmdbId == current.TmdbId && previous.PosterUrl == current.PosterUrl;
}
