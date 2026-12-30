using Microsoft.UI.Xaml;
using System.Collections.ObjectModel;
using UnUPlayer.App.Library;
using UnUPlayer.App.Data;
using UnUPlayer.App.Media;
using UnUPlayer.App.MediaServer;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private StoredMediaServerCatalogSource? _activeCatalog;
    private MediaServerConnectionSummary? _activeMediaServerSummary;
    private readonly List<(string ParentId, string Title, string? Search)> _mediaServerPath = [];
    private readonly ObservableCollection<MediaEntry> _mediaServerLoadedEntries = [];
    private readonly Dictionary<string, MediaServerItem> _mediaServerItemsById = new(StringComparer.Ordinal);
    private MediaServerItem? _mediaServerDetailItem;
    private double? _mediaServerDetailResumeSeconds;
    private long? _mediaServerDetailTmdbId;
    private CancellationTokenSource? _mediaServerDetailCts;
    private int _mediaServerDetailGeneration;
    private bool _mediaServerHasMore;
    private int _mediaServerNextStartIndex;
    private int? _mediaServerTotalCount;
    private SeasonPageProgress _mediaServerPaging;
    private MediaServerConnectionService? _mediaServerService;

    // ---------------- Jellyfin / Emby 媒体服务器 ----------------

    private MediaServerConnectionService GetMediaServerService() =>
        _mediaServerService ??= new MediaServerConnectionService(
            new SourcesStoreMediaServerConnectionStore(),
            MediaServerClientIdentityProvider.GetOrCreate);

    private async Task OpenMediaServerSourceAsync(MediaSourceRecord record)
    {
        CloseActiveSource(preserveSourceList: true);
        var removeVersion = GetSourceRemoveVersion(record.Id);
        using var request = _sourceBrowser.BeginConnection();
        if (request is null) return;
        SourcesStatusText.Text = $"正在连接：{record.DisplayName}…";
        StoredMediaServerCatalogSource? catalog = null;
        try
        {
            var service = GetMediaServerService();
            var summaries = await service.ListConnectionsAsync(request.Token);
            if (!request.IsCurrent || !CanBrowseSources) return;
            var summary = summaries.FirstOrDefault(item => string.Equals(item.Id, record.Id, StringComparison.Ordinal));
            if (summary is null)
            {
                SourcesStatusText.Text = "来源已被移除，请重新选择";
                _ = RefreshSourcesAsync();
                return;
            }
            if (summary.CredentialUnavailable)
            {
                SourcesStatusText.Text = "凭据已失效，请移除后重新添加";
                return;
            }
            catalog = new StoredMediaServerCatalogSource(
                summary,
                service,
                MediaServerApiFactory.Create(summary.Vendor, MediaServerHttpTransport.Shared),
                MediaServerHttpTransport.Shared,
                // 播放器会在后台按播放代次补取弹幕提示，直放不等待详情和系列接口。
                shouldBuildDanmakuHint: static () => false);
            await catalog.TestConnectionAsync(request.Token);
            if (!request.IsCurrent || !CanBrowseSources) return;

            var verified = await Task.Run(() => SourcesStore.GetSource(record.Id), request.Token);
            if (!request.IsCurrent || !CanBrowseSources) return;
            if (verified is null || !IsSourceStillCurrent(record, verified) || !SameSourceTarget(record, verified))
            {
                SourcesStatusText.Text = verified is null || !IsSourceStillCurrent(record, verified)
                    ? "来源已被移除，请重新选择"
                    : "来源配置已变更，请重新打开";
                _ = RefreshSourcesAsync();
                return;
            }
            if (removeVersion != GetSourceRemoveVersion(record.Id))
            {
                SourcesStatusText.Text = "来源已被移除，请重新选择";
                _ = RefreshSourcesAsync();
                return;
            }
            _activeCatalog = catalog;
            _activeMediaServerSummary = summary;
            _activeSourceRecord = verified;
            catalog = null;
            _mediaServerPath.Clear();
            SourcesListView.Visibility = Visibility.Collapsed;
            SourceBrowserView.Visibility = Visibility.Visible;
            BrowserSourceNameText.Text = verified.DisplayName;
            BrowserPathText.Text = "媒体库";
            BrowserUpButton.IsEnabled = false;
            SourcesStatusText.Text = string.Empty;
            var recordId = verified.Id;
            _ = Task.Run(() =>
            {
                try
                {
                    SourcesStore.TouchSource(recordId);
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"更新来源访问时间失败: {ex.Message}");
                }
            });
            await LoadMediaServerLibrariesAsync();
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
            // 已被新的打开操作、来源关闭或退出取消。
        }
        catch (Exception ex)
        {
            if (request.IsCurrent && CanBrowseSources)
            {
                AppLog.Error("打开媒体服务器失败", ex);
                CloseActiveSource(preserveSourceList: true);
                SourcesStatusText.Text = "打开失败，请检查服务器地址、网络与凭据";
            }
        }
        finally
        {
            catalog?.Dispose();
        }
    }

    private string MediaServerBreadcrumb() =>
        _mediaServerPath.Count == 0
            ? "媒体库"
            : "媒体库 / " + string.Join(" / ", _mediaServerPath.Select(item => item.Title));

    private void CatalogSearch_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        SearchCatalog(CatalogSearch.Text);
    }

    private void CatalogSearch_Click(object sender, RoutedEventArgs e) => SearchCatalog(CatalogSearch.Text);

    private void CatalogClearSearch_Click(object sender, RoutedEventArgs e) => SearchCatalog(null);

    private void SearchCatalog(string? value)
    {
        if (!CanBrowseSources || _activeCatalog is null || _mediaServerPath.Count == 0 ||
            _sourceBrowser.IsProbing || MediaServerDetailOverlay.Visibility == Visibility.Visible) return;
        var current = _mediaServerPath[^1];
        var term = LibraryWallQuery.NormalizeQuery(value);
        // 搜索词跟随所在目录。由服务器递归查找所有分页，返回上级时恢复原搜索。
        _mediaServerPath[^1] = (current.ParentId, current.Title, term.Length == 0 ? null : term);
        _ = LoadMediaServerItemsAsync(current.ParentId);
    }

    private void ResetMediaServerPaging()
    {
        SuspendCatalogCovers();
        _catalogImageTags.Clear();
        CatalogEntriesList.ItemsSource = null;
        CatalogEntriesList.Visibility = _activeCatalog is null ? Visibility.Collapsed : Visibility.Visible;
        BrowserEntriesList.Visibility = _activeCatalog is null ? Visibility.Visible : Visibility.Collapsed;
        BrowserEmptyText.Visibility = Visibility.Collapsed;
        BrowserUpButton.IsEnabled = _mediaServerPath.Count > 0;
        var term = _mediaServerPath.Count == 0 ? null : _mediaServerPath[^1].Search;
        CatalogSearchTools.Visibility = _mediaServerPath.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        CatalogClearSearch.Visibility = term is null ? Visibility.Collapsed : Visibility.Visible;
        CatalogSearch.Text = term ?? string.Empty;
        _mediaServerLoadedEntries.Clear();
        _mediaServerItemsById.Clear();
        _mediaServerHasMore = false;
        _mediaServerNextStartIndex = 0;
        _mediaServerTotalCount = null;
        _mediaServerPaging = default;
        BrowserLoadMoreButton.Visibility = Visibility.Collapsed;
        BrowserLoadMoreButton.IsEnabled = false;
    }

    private async Task LoadMediaServerLibrariesAsync()
    {
        var catalog = _activeCatalog;
        if (catalog is null) return;
        using var request = _sourceBrowser.BeginLoad();
        if (request is null) return;
        CancelPendingRecentWebDavOpen();
        ResetMediaServerPaging();
        BrowserStatusText.Text = "正在读取媒体库…";
        try
        {
            var libraries = await catalog.ListLibrariesAsync(request.Token);
            if (!request.IsCurrent || !CanBrowseSources || !ReferenceEquals(catalog, _activeCatalog)) return;
            var entries = libraries.Select(library => new MediaEntry(library.Name, library.Id, IsDirectory: true)
            {
                KindLabelOverride = "媒体库",
                DetailOverride = MediaServerLibraryLabel(library.CollectionType),
            }).ToList();
            for (var i = 0; i < entries.Count; i++)
                _catalogImageTags[entries[i]] = (libraries[i].PrimaryImageTag, true);
            BrowserEmptyText.Text = "服务器未返回媒体库";
            _browserCurrentPath = null;
            BrowserPathText.Text = MediaServerBreadcrumb();
            SetBrowserEntries(request, entries);
            BrowserEmptyText.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            BrowserUpButton.IsEnabled = _mediaServerPath.Count > 0;
            BrowserStatusText.Text = entries.Count == 0 ? "服务器未返回媒体库" : $"共 {entries.Count} 个媒体库";
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
            // 已被新的加载或来源关闭取消。
        }
        catch (Exception ex)
        {
            if (!request.IsCurrent || !CanBrowseSources) return;
            AppLog.Error("读取媒体服务器媒体库失败", ex);
            SetBrowserEntries(request, null);
            BrowserEmptyText.Visibility = Visibility.Collapsed;
            BrowserStatusText.Text = "读取媒体库失败，请检查服务器连接与凭据";
        }
    }

    private async Task LoadMediaServerItemsAsync(string parentId, bool append = false)
    {
        var catalog = _activeCatalog;
        if (catalog is null) return;
        if (append &&
            (!_mediaServerHasMore || !string.Equals(_browserCurrentPath, parentId, StringComparison.Ordinal)))
        {
            return;
        }
        if (!append)
        {
            ResetMediaServerPaging();
        }
        using var request = _sourceBrowser.BeginLoad();
        if (request is null) return;
        CancelPendingRecentWebDavOpen();
        var startIndex = append ? _mediaServerNextStartIndex : 0;
        var term = _mediaServerPath[^1].Search;
        BrowserPathText.Text = MediaServerBreadcrumb();
        BrowserLoadMoreButton.IsEnabled = false;
        BrowserStatusText.Text = append ? "正在加载更多…" : term is null ? "正在读取条目…" : "正在搜索当前媒体库…";
        try
        {
            var page = await catalog.ListItemsAsync(
                new MediaServerItemsQuery(ParentId: parentId, StartIndex: startIndex, Recursive: term is not null, SearchTerm: term),
                request.Token);
            if (!request.IsCurrent || !CanBrowseSources || !ReferenceEquals(catalog, _activeCatalog)) return;
            var items = page.Items.Where(item => !string.IsNullOrWhiteSpace(item.Id) &&
                !_mediaServerItemsById.ContainsKey(item.Id)).DistinctBy(item => item.Id, StringComparer.Ordinal).ToList();
            // 某些服务器忽略分页参数且省略起始下标，一直返回同一页。保留已加载条目并中止追加。
            var repeatedPage = append && page.Items.Count > 0 && items.Count == 0;
            var entries = items.Select(item =>
            {
                var resume = MediaServerResumePosition(item);
                return new MediaEntry(item.Name, item.Id, IsDirectory: IsMediaServerContainer(item),
                    SeasonNumber: item.ParentIndexNumber, EpisodeNumber: item.IndexNumber)
                {
                    KindLabelOverride = MediaServerItemKindLabel(item),
                    DetailOverride = MediaServerItemDetail(item, resume),
                    ResumePositionSeconds = resume,
                };
            }).ToList();
            for (var i = 0; i < entries.Count; i++)
            {
                var item = items[i];
                _mediaServerItemsById.Add(item.Id, item);
                _catalogImageTags[entries[i]] = (item.PrimaryImageTag, UsesLandscapeImage(item));
                _mediaServerLoadedEntries.Add(entries[i]);
            }
            _mediaServerNextStartIndex = page.NextStartIndex;
            _mediaServerPaging = _mediaServerPaging.Observe(page, startIndex, _mediaServerItemsById.Count);
            _mediaServerTotalCount = _mediaServerPaging.Inconsistent ? null : _mediaServerPaging.Total;
            _mediaServerHasMore = !repeatedPage && page.HasMore && page.NextStartIndex > startIndex;
            _browserCurrentPath = parentId;
            BrowserPathText.Text = MediaServerBreadcrumb();
            SetBrowserEntries(request, _mediaServerLoadedEntries);
            BrowserEmptyText.Text = term is null ? "此目录没有可显示条目" : "没有找到匹配的影片或剧集";
            BrowserEmptyText.Visibility = _mediaServerLoadedEntries.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            BrowserUpButton.IsEnabled = _mediaServerPath.Count > 0;
            BrowserLoadMoreButton.Visibility = _mediaServerHasMore ? Visibility.Visible : Visibility.Collapsed;
            if (repeatedPage)
            {
                BrowserStatusText.Text = $"服务器返回重复页面，已保留 {_mediaServerLoadedEntries.Count} 项";
            }
            else if (_mediaServerLoadedEntries.Count == 0)
            {
                BrowserStatusText.Text = term is null ? "此目录没有可显示条目" : "换个关键词，或返回目录";
            }
            else if (_mediaServerTotalCount is int total)
            {
                BrowserStatusText.Text = $"已显示 {_mediaServerLoadedEntries.Count} / {total} 项";
            }
            else if (_mediaServerHasMore)
            {
                BrowserStatusText.Text = $"已显示 {_mediaServerLoadedEntries.Count} 项";
            }
            else
            {
                BrowserStatusText.Text = $"共 {_mediaServerLoadedEntries.Count} 项";
            }
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
            // 已被新的加载或来源关闭取消。
        }
        catch (Exception ex)
        {
            if (!request.IsCurrent || !CanBrowseSources) return;
            AppLog.Error("读取媒体服务器条目失败", ex);
            if (append)
            {
                BrowserStatusText.Text = "加载更多失败，请检查服务器连接与凭据";
                BrowserLoadMoreButton.Visibility = _mediaServerHasMore ? Visibility.Visible : Visibility.Collapsed;
            }
            else
            {
                ResetMediaServerPaging();
                SetBrowserEntries(request, null);
                BrowserEmptyText.Visibility = Visibility.Collapsed;
                BrowserStatusText.Text = "读取条目失败，请检查服务器连接与凭据";
            }
        }
        finally
        {
            if (request.IsCurrent && CanBrowseSources && ReferenceEquals(catalog, _activeCatalog))
            {
                BrowserLoadMoreButton.IsEnabled = _mediaServerHasMore;
            }
        }
    }

    private void BrowserLoadMoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CanBrowseSources || _activeCatalog is null || _sourceBrowser.IsLoading || !_mediaServerHasMore ||
            MediaServerDetailOverlay.Visibility == Visibility.Visible) return;
        var parentId = _browserCurrentPath;
        if (string.IsNullOrEmpty(parentId)) return;
        _ = LoadMediaServerItemsAsync(parentId, append: true);
    }

    private async Task HandleMediaServerEntryClickAsync(MediaEntry entry)
    {
        var catalog = _activeCatalog;
        if (catalog is null) return;
        if (_sourceBrowser.IsLoading || _sourceBrowser.IsProbing ||
            MediaServerDetailOverlay.Visibility == Visibility.Visible) return;
        if (entry.IsDirectory)
        {
            if (_mediaServerPath.Count > 0 &&
                string.Equals(_mediaServerPath[^1].ParentId, entry.Path, StringComparison.Ordinal))
            {
                return;
            }
            _mediaServerPath.Add((entry.Path, entry.Name, null));
            await LoadMediaServerItemsAsync(entry.Path);
            return;
        }
        if (!_mediaServerItemsById.TryGetValue(entry.Path, out var item))
        {
            BrowserStatusText.Text = "条目信息已失效，请重新加载";
            return;
        }
        OpenMediaServerDetail(item);
    }

    private string? TryBuildMediaServerHistoryKey(MediaServerItem item)
    {
        if (_activeMediaServerSummary is not { } activeSummary) return null;
        try
        {
            return MediaServerHistoryKeys.MediaKey(
                activeSummary.Vendor,
                activeSummary.ServerId,
                activeSummary.UserId,
                item.Id);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private double? ResolveMediaServerResumeSeconds(MediaServerItem item)
    {
        var resumeKey = TryBuildMediaServerHistoryKey(item);
        if (resumeKey is not null)
        {
            var historyEntry = PlaybackHistoryStore.Find(resumeKey);
            if (historyEntry is not null)
            {
                var historySeconds = PlaybackHistoryStore.ComputeResumeSeconds(historyEntry);
                return historySeconds > 0.5 ? historySeconds : null;
            }
        }
        return MediaServerResumePosition(item);
    }

    private void OpenMediaServerDetail(MediaServerItem item)
    {
        var catalog = _activeCatalog;
        if (catalog is null || !CanBrowseSources) return;
        CloseMediaServerDetail();
        CancelPendingRecentWebDavOpen();
        _sourceBrowser.CancelProbe();
        var resumeSeconds = ResolveMediaServerResumeSeconds(item);
        _mediaServerDetailItem = item;
        LayoutCatalogDetail(CatalogDetailBody.ActualWidth);
        CatalogDetailScroll.ChangeView(null, 0, null, true);
        _mediaServerDetailResumeSeconds = resumeSeconds;
        _mediaServerDetailTmdbId = null;
        ApplyMediaServerDetail(MediaServerDetailPresenter.Present(item, null, resumeSeconds));
        MediaServerDetailPlayButton.IsEnabled = true;
        MediaServerDetailStatusText.Text = string.Empty;
        MediaServerDetailPoster.Source = null;
        CatalogPosterAction.Visibility = Visibility.Collapsed;
        MediaServerDetailPosterPlaceholder.Visibility = Visibility.Visible;
        MediaServerDetailOverlay.Visibility = Visibility.Visible;
        var generation = ++_mediaServerDetailGeneration;
        var cts = new CancellationTokenSource();
        _mediaServerDetailCts = cts;
        _ = LoadMediaServerDetailAsync(catalog, item, generation, cts);
    }

    private void ApplyMediaServerDetail(MediaServerDetailPresentation view)
    {
        MediaServerDetailTitle.Text = view.Title;
        MediaServerDetailMeta.Text = view.MetadataLine;
        MediaServerDetailOverview.Text = view.Overview;
        MediaServerDetailProvider.Text = view.ProviderLine;
        MediaServerDetailProvider.Visibility = string.IsNullOrEmpty(view.ProviderLine)
            ? Visibility.Collapsed
            : Visibility.Visible;
        MediaServerDetailPlayButton.Content = view.PlayLabel;
    }

    private void CloseMediaServerDetail()
    {
        _mediaServerDetailGeneration++;
        var cts = _mediaServerDetailCts;
        _mediaServerDetailCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                AppLog.Warn($"取消媒体服务器条目详情加载失败: {ex.Message}");
            }
        }
        _mediaServerDetailItem = null;
        _mediaServerDetailResumeSeconds = null;
        _mediaServerDetailTmdbId = null;
        MediaServerDetailOverlay.Visibility = Visibility.Collapsed;
        MediaServerDetailPlayButton.IsEnabled = true;
        MediaServerDetailStatusText.Text = string.Empty;
        MediaServerDetailPoster.Source = null;
        CatalogPosterAction.Visibility = Visibility.Collapsed;
        MediaServerDetailPosterPlaceholder.Visibility = Visibility.Visible;
    }

    private bool IsMediaServerDetailCurrent(
        MediaCatalogSource catalog,
        MediaServerItem item,
        int generation) =>
        CanBrowseSources && generation == _mediaServerDetailGeneration &&
        ReferenceEquals(catalog, _activeCatalog) &&
        _mediaServerDetailItem?.Id == item.Id &&
        MediaServerDetailOverlay.Visibility == Visibility.Visible;

    private async Task LoadMediaServerDetailAsync(
        MediaCatalogSource catalog,
        MediaServerItem item,
        int generation,
        CancellationTokenSource cts)
    {
        var token = cts.Token;
        var poster = LoadCatalogDetailCoverAsync(catalog, item, generation, token);
        try
        {
            MediaServerItemDetail? detail = null;
            try
            {
                detail = await catalog.GetItemDetailAsync(item.Id, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"读取媒体服务器条目详情失败: {ex.Message}");
            }
            if (!IsMediaServerDetailCurrent(catalog, item, generation)) return;
            if (detail is not null)
            {
                // 单集 ProviderIds 的 Tmdb 通常是集级 id，不能当作系列级 id 用于弹幕匹配；
                // 系列级 TMDB 由播放器后台读取剧集条目获取。
                if (item.Kind == MediaServerItemKind.Episode && detail.Kind == item.Kind && detail.Id == item.Id)
                    _mediaServerDetailItem = item with
                    {
                        SeasonId = detail.SeasonId ?? item.SeasonId,
                        SeriesId = detail.SeriesId ?? item.SeriesId,
                        ParentIndexNumber = detail.ParentIndexNumber ?? item.ParentIndexNumber,
                        IndexNumber = detail.IndexNumber ?? item.IndexNumber,
                    };
                _mediaServerDetailTmdbId = detail.Kind == MediaServerItemKind.Episode
                    ? null
                    : MediaServerDetailPresenter.ExtractTmdbId(detail.ProviderIds);
                ApplyMediaServerDetail(MediaServerDetailPresenter.Present(item, detail, _mediaServerDetailResumeSeconds));
            }
        }
        finally
        {
            await poster;
            if (ReferenceEquals(_mediaServerDetailCts, cts))
            {
                _mediaServerDetailCts = null;
            }
            cts.Dispose();
        }
    }

    private void MediaServerDetailCloseButton_Click(object sender, RoutedEventArgs e)
    {
        _sourceBrowser.CancelProbe();
        CloseMediaServerDetail();
    }

    private async void MediaServerDetailPlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_mediaServerDetailItem is not { } item || _activeCatalog is not { } catalog) return;
        await PlayMediaServerItemAsync(catalog, item, item.Name);
    }

    private bool IsMediaServerDetailItem(string itemId) =>
        MediaServerDetailOverlay.Visibility == Visibility.Visible &&
        _mediaServerDetailItem?.Id == itemId;

    private async Task PlayMediaServerItemAsync(
        MediaCatalogSource catalog,
        MediaServerItem item,
        string displayTitle)
    {
        if (!CanBrowseSources || !ReferenceEquals(catalog, _activeCatalog) || _sourceBrowser.IsProbing ||
            _activeMediaServerSummary is not { } summary) return;
        using var request = _sourceBrowser.BeginProbe();
        if (request is null) return;
        var fromDetail = IsMediaServerDetailItem(item.Id);
        var detailGeneration = _mediaServerDetailGeneration;
        bool IsCurrent() => request.IsCurrent && CanBrowseSources && ReferenceEquals(catalog, _activeCatalog) &&
            (!fromDetail || detailGeneration == _mediaServerDetailGeneration && IsMediaServerDetailItem(item.Id));
        var statusTarget = fromDetail ? MediaServerDetailStatusText : BrowserStatusText;
        statusTarget.Text = $"正在准备播放：{displayTitle}…";
        if (fromDetail) MediaServerDetailPlayButton.IsEnabled = false;
        try
        {
            double? initialSeconds = null;
            var hasLocalHistory = false;
            var resumeKey = TryBuildMediaServerHistoryKey(item);
            if (resumeKey is not null)
            {
                var historyEntry = PlaybackHistoryStore.Find(resumeKey);
                if (historyEntry is not null)
                {
                    hasLocalHistory = true;
                    var historySeconds = PlaybackHistoryStore.ComputeResumeSeconds(historyEntry);
                    if (historySeconds > 0.5) initialSeconds = historySeconds;
                }
            }
            if (!hasLocalHistory &&
                initialSeconds is null &&
                MediaServerResumePosition(item) is double serverSeconds &&
                double.IsFinite(serverSeconds) &&
                serverSeconds > 0.5)
            {
                initialSeconds = serverSeconds;
            }
            var plan = await catalog.PreparePlaybackAsync(
                new MediaServerPlaybackRequest(
                    item.Id,
                    StartPositionMs: initialSeconds is double startSeconds
                        ? PlaybackHistoryStore.ToMilliseconds(startSeconds)
                        : 0),
                request.Token);
            if (!IsCurrent()) return;
            if (fromDetail) item = _mediaServerDetailItem!;
            var mediaKey = MediaServerHistoryKeys.MediaKey(summary.Vendor, summary.ServerId, summary.UserId, item.Id);
            var playable = MediaServerPlayableFactory.CreatePlaybackMedia(
                plan,
                displayTitle,
                catalog.Kind,
                mediaKey,
                tmdbId: fromDetail ? _mediaServerDetailTmdbId : null,
                seasonNumber: item.ParentIndexNumber,
                episodeNumber: item.IndexNumber,
                initialPositionSeconds: initialSeconds);
            var queue = new MediaServerEpisodeQueue(summary, GetMediaServerService());
            playable = await queue.PrepareAsync(plan, playable, request.Token);
            if (!IsCurrent()) return;
            // 重复页也会关闭“加载更多”，只有条目数与服务器报告的总数一致才视为完整季。
            var fullSeason = !_mediaServerHasMore && _mediaServerPaging.Complete &&
                _mediaServerNextStartIndex == _mediaServerItemsById.Count && _mediaServerPath.Count > 0 &&
                _mediaServerPath[^1].Search is null && _mediaServerPath[^1].ParentId == item.SeasonId;
            playable = playable with
            {
                Queue = queue.Create(playable, item, _mediaServerItemsById.Values, fullSeason),
                ServerOverview = MediaServerDetailPresenter.NormalizeMultiline(item.Overview) is { Length: > 0 } overview ? overview : null,
            };
            CloseMediaServerDetail();
            BrowserStatusText.Text = string.Empty;
            App.Instance.OpenPlayable(playable);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
            // 切来源、返回或退出时取消。
        }
        catch (Exception ex)
        {
            if (IsCurrent())
            {
                AppLog.Error("准备媒体服务器播放失败", ex);
                var message = ex is MediaServerException or MediaServerUrlException or ArgumentException
                    ? "无法播放：" + ex.Message
                    : "无法播放，请检查服务器连接与凭据";
                if (fromDetail && IsMediaServerDetailItem(item.Id))
                {
                    MediaServerDetailStatusText.Text = message;
                }
                else
                {
                    BrowserStatusText.Text = message;
                }
            }
        }
        finally
        {
            if (IsCurrent() && IsMediaServerDetailItem(item.Id))
            {
                MediaServerDetailPlayButton.IsEnabled = true;
            }
        }
    }

    private static bool IsMediaServerContainer(MediaServerItem item) =>
        item.IsFolder || item.Kind is MediaServerItemKind.Folder or MediaServerItemKind.Series or MediaServerItemKind.Season;

    private static string MediaServerLibraryLabel(string? collectionType) => collectionType?.ToLowerInvariant() switch
    {
        "tvshows" => "剧集库",
        "movies" => "电影库",
        "music" => "音乐库",
        "boxsets" => "合集库",
        _ => "媒体库",
    };

    private static string MediaServerItemKindLabel(MediaServerItem item) => item.Kind switch
    {
        MediaServerItemKind.Movie => "电影",
        MediaServerItemKind.Series => "剧集",
        MediaServerItemKind.Season => "季",
        MediaServerItemKind.Episode => "集",
        MediaServerItemKind.Video => "视频",
        MediaServerItemKind.Folder => "目录",
        _ => item.IsFolder ? "目录" : "视频",
    };

    private static double? MediaServerResumePosition(MediaServerItem item) => MediaServerEpisodeQueue.ServerResume(item);

    private static string MediaServerItemDetail(MediaServerItem item, double? resume)
    {
        var parts = new List<string>();
        if (item.Kind is MediaServerItemKind.Episode or MediaServerItemKind.Season &&
            !string.IsNullOrWhiteSpace(item.SeriesName)) parts.Add(item.SeriesName);
        if (item.Kind == MediaServerItemKind.Episode &&
            item.ParentIndexNumber is int season &&
            item.IndexNumber is int episode)
        {
            parts.Add($"S{season:00}E{episode:00}");
        }
        if (item.RunTimeMs is > 0) parts.Add(MediaServerConversions.FormatDuration(item.RunTimeMs));
        if (item.ProductionYear is > 0) parts.Add(item.ProductionYear.Value.ToString());
        if (item.UserData is not null)
        {
            if (item.UserData.Played) parts.Add("已看完");
            else if (resume is { } resumeSeconds)
            {
                parts.Add("看到 " + MediaServerConversions.FormatDuration(PlaybackHistoryStore.ToMilliseconds(resumeSeconds)));
            }
        }
        if (parts.Count == 0) parts.Add(IsMediaServerContainer(item) ? "文件夹" : "媒体条目");
        return string.Join(" · ", parts);
    }
}
