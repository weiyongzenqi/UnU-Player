using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using UnUPlayer.App.Data;
using UnUPlayer.App.Danmaku;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using UnUPlayer.App.MediaServer;
using UnUPlayer.App.Player;
using UnUPlayer.App.Schedule;
using UnUPlayer.App.Services;
using UnUPlayer.App.Smb;
using UnUPlayer.App.WebDav;
using Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _libraryScanCts;
    private CancellationTokenSource? _libraryScrapeCts;
    private bool _libraryScanning;
    private bool _libraryScrapeBusy;
    private int _libraryDetailGeneration;
    private readonly LibraryDetailArtwork<DetailImage> _libraryArtwork;
    private bool _libraryArtworkReleased;
    private string? _libraryDetailRoot;
    private bool _librarySyncingUi;
    private LibraryShowRecord? _activeLibraryShow;
    private string? _libraryDetailShowId;
    private int? _libraryRequestedSeason;
    private sealed record DetailRequest(string Id, long? Series, bool SwitchingPart);
    private DetailRequest? _pendingDetail;
    private ContentDialog? _libraryMatchDialog;
    private bool _libraryRefreshPendingOnShow;
    private string _libraryScanStatusText = string.Empty;
    private TaskCompletionSource? _libraryScanCompletion;
    private int _libraryLocalRemoving;
    private const int EpisodeThumbnailConcurrency = 2;
    private readonly SemaphoreSlim _episodeThumbSemaphore = new(EpisodeThumbnailConcurrency, EpisodeThumbnailConcurrency);
    private readonly List<Task> _episodeThumbRunTasks = [];
    private CancellationTokenSource? _episodeThumbCts;
    private int _episodeThumbSerial;
    private bool _episodeThumbBusy;
    private List<LibraryEpisodeItem> _libraryEpisodeItems = [];
    private RemoteSeasonThumbnails? _libraryRemoteThumbnails;
    private RemoteSeasonThumbnails? _scheduleRemoteThumbnails;

    private void ClearLibraryArtwork()
    {
        _libraryArtworkReleased = true;
        ReleaseLibraryEpisodes();
        _libraryArtwork.Clear();
    }

    private void ReleaseLibraryEpisodes()
    {
        foreach (var item in _libraryEpisodeItems)
        {
            item.ReleaseThumbnail();
            item.RemoteThumbnails = null;
        }
        _libraryRemoteThumbnails?.Dispose();
        _libraryRemoteThumbnails = null;
    }
    private int? _libraryEpisodeSeasonNumber;
    private bool _libraryThumbSettingsReady;

    private sealed class EpisodeThumbnailCounters
    {
        public int Generated;
        public int Skipped;
        public int Unavailable;
        public int Failed;
        public int Processed;
    }
    // ---------------- 番剧海报墙 ----------------

    internal async Task ExerciseLibraryAsync()
    {
        var posters = await Task.Run(() => CreateSmokePosters("海报墙"));
        Navigate("library");
        await LibraryWall.ExerciseAsync(posters);
    }

    private void ShowLibraryList()
    {
        CloseArtworkViewer();
        CloseLibraryCommunity(restoreFocus: false);
        CancelEpisodeThumbnailGeneration();
        ClearLibraryArtwork();
        _libraryDetailRoot = null;
        LibraryEpisodesList.ItemsSource = null;
        _libraryEpisodeItems = [];
        _libraryEpisodeSeasonNumber = null;
        _activeLibraryShow = null;
        _activeLibraryScanMode = null;
        CancelLibraryMaintenance();
        LibrarySeasonCombo.Items.Clear();
        _libraryDetailShowId = null;
        _pendingDetail = null;
        _libraryPresentation = null;
        _publishedPreview = null;
        _libraryRequestedSeason = null;
        LibraryWall.ShowList();
        LibraryDetailView.Visibility = Visibility.Collapsed;
        UpdateLibraryWallState();
    }

    private void CancelLibraryScan()
    {
        var cts = _libraryScanCts;
        if (cts is null || cts.IsCancellationRequested) return;
        _libraryScanStatusText = "正在停止扫描…";
        UpdateLibraryWallState();
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn($"停止番剧库扫描失败: {ex.GetType().Name}");
        }
    }

    private void CancelLibraryScrape()
    {
        _libraryFolderDialog?.Hide();
        CloseLibraryMatchDialog();
        CancelEpisodeThumbnailGeneration();
        var cts = _libraryScrapeCts;
        _libraryScrapeCts = null;
        if (cts is null) return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn($"停止在线刮削失败: {ex.Message}");
        }
    }

    private void CloseLibraryMatchDialog()
    {
        var dialog = _libraryMatchDialog;
        if (dialog is null) return;
        try
        {
            dialog.Hide();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"关闭手动匹配对话框失败: {ex.GetType().Name}");
        }
    }

    private void InvalidateLibraryWallLoad()
    {
        _presentedPreviews = null;
        LibraryWall.Suspend();
    }

    private bool LibraryListVisible => !_disposed && !_hiddenToTray && _currentPage == "library" &&
        LibraryDetailView.Visibility != Visibility.Visible;

    private async Task RefreshLibraryAsync(string? completionMessage = null)
    {
        if (!LibraryListVisible) return;
        var pending = _pendingScanNotice;
        var committed = await LibraryWall.RefreshAsync(completionMessage ?? pending);
        if (!LibraryListVisible) return;
        if (committed && completionMessage is null && pending == _pendingScanNotice) _pendingScanNotice = null;
        // 排序或搜索可在读库成功后接管重建。切页已撤下临时卡片，此时仍要回放当前扫描。
        if (_scanBuffer is not null) await PresentScanProgressAsync(_scanBuffer, force: true);
    }

    private void UpdateLibraryWallState()
    {
        if (_disposed) return;
        AddLibraryFolderButton.Content = _libraryScanning ? "查看扫描" : "加入番剧库";
        ToolTipService.SetToolTip(AddLibraryFolderButton, _libraryScanning
            ? "当前有扫描任务，点击返回番剧库查看进度" : "从本目录开始扫描，不下载视频文件");
        if (LibraryListVisible)
        {
            LibraryWall.CanScan = !_libraryScanning && _libraryLocalRemoving == 0 &&
                (LibraryCommunityOverlay.Visibility != Visibility.Visible || _libraryCommunityHost != BangumiCommunityHost.Library);
            LibraryWall.SetScanState(_libraryScanning, _libraryScanStatusText, _scanBuffer is not null);
        }
    }

    private void ScanLibraryRequested(LibraryScanTarget? target, bool incremental) =>
        _ = ScanLibraryAsync(target, incremental);

    private async Task ScanLibraryAsync(LibraryScanTarget? selected = null, bool incremental = false)
    {
        if (_libraryScanning || _libraryLocalRemoving > 0) return;
        if (_disposed) return;
        _libraryScanning = true;
        _scanStartedAt = Environment.TickCount64;
        _pendingScanNotice = null;
        _scanSourceId = selected?.SourceId;
        LibraryWall.ClearNotice();
        _libraryScanStatusText = "正在读取番剧目录…";
        var scanCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _libraryScanCompletion = scanCompletion;
        LibraryWall.CanScan = false;
        UpdateLibraryWallState();
        var cts = new CancellationTokenSource();
        _libraryScanCts = cts;
        var token = cts.Token;
        using var batch = new LibraryScanScrapeBatch(SettingsStore.Current.Library, token);
        _activeLibraryOnlineBatch = batch;
        string? completionMessage = null;
        try
        {
            // 添加后先应用新的库范围，首个预览不必等整个远程目录完成。
            if (LibraryWall.RefreshPending || selected is not null && selected.RootId != LibraryWall.SelectedRootId)
                await RefreshLibraryAsync();
            token.ThrowIfCancellationRequested();
            var targets = await Task.Run<IReadOnlyList<LibraryScanTarget>>(() =>
                selected is null ? LibraryScanTarget.Load() : selected.IsCurrent() ? [selected] : [], token);
            if (targets.Count == 0)
            {
                completionMessage = selected is null ? "请先添加刮削库，选择 NFO、锚点或自动识别。" : "库配置已变更，请重新选择。";
            }
            else
            {
                var totalStored = 0;
                var totalUpdated = 0;
                var totalEpisodes = 0;
                var totalRemoved = 0;
                var scannedSources = 0;
                var totalErrors = 0;
                var errors = new List<string>();
                var stopped = false;
                foreach (var record in targets)
                {
                    token.ThrowIfCancellationRequested();
                    _scanScopeLabel = targets.Count > 1 ? $"扫描中 · 库 {scannedSources + 1}/{targets.Count}" : "扫描中";
                    _libraryScanStatusText = $"{_scanScopeLabel} · 正在读取目录…";
                    UpdateLibraryWallState();
                    var outcome = await ObserveLibraryScanAsync(
                        progress => record.ScanAsync(token, incremental, progress), token, record, incremental);
                    token.ThrowIfCancellationRequested();
                    totalStored += outcome.StoredShows;
                    totalUpdated += outcome.UpdatedShows;
                    batch.Include(record, outcome);
                    totalEpisodes += outcome.Episodes;
                    totalRemoved += outcome.RemovedShows;
                    scannedSources++;
                    foreach (var error in outcome.Errors)
                    {
                        totalErrors++;
                        if (errors.Count < 5) errors.Add(error);
                    }
                    if (outcome.Stopped)
                    {
                        stopped = true;
                        break;
                    }
                }
                token.ThrowIfCancellationRequested();
                var scrapeSettings = SettingsStore.Current.Library;
                var scrapeConcurrency = Math.Clamp(scrapeSettings.ScrapeConcurrency, 1, 4);
                var uniqueAutoApply = scrapeSettings.ScrapeUniqueAutoApply;
                var scrapeApplied = 0;
                var scrapeNoMatch = 0;
                var scrapeFailed = 0;
                var scrapeRefreshNeeded = false;
                var acceptedShows = new List<LibraryShowSummary>();
                if (!stopped && batch.HasCandidates)
                {
                    var scanAll = batch.ScanAll;
                    acceptedShows = await Task.Run(() => SourcesStore.ListLibraryShows(scanAll ? null : selected?.SourceId)
                        .Where(batch.Accepts).ToList(), batch.Token);
                    var pending = acceptedShows
                        .Where(item => LibraryScrapePending.NeedsBangumiScrape(item, scanAll)).ToList();
                    if (pending.Count > 0)
                    {
                        using var api = new BangumiScrapeClient();
                        using var posterCache = new LibraryPosterCache(AppPaths.LibraryPosterCacheDir);
                        var started = 0;
                        await RunBoundedAsync(pending, scrapeConcurrency, async pendingShow =>
                        {
                            batch.Token.ThrowIfCancellationRequested();
                            var position = Interlocked.Increment(ref started);
                            _libraryScanStatusText = $"正在在线刮削（{position}/{pending.Count}）：{pendingShow.Title}";
                            UpdateLibraryWallState();
                            var fullShow = await Task.Run(() => SourcesStore.GetLibraryShow(pendingShow.Id), batch.Token);
                            if (fullShow is null || !batch.Accepts(fullShow) ||
                                !LibraryScrapePending.NeedsBangumiScrape(fullShow, scanAll)) return;
                            var outcome = await LibraryScrapeService.ScrapeShowAsync(
                                fullShow,
                                api,
                                posterCache,
                                manual: false,
                                ct: batch.Token,
                                uniqueAutoApply: uniqueAutoApply);
                            switch (outcome.Kind)
                            {
                                case LibraryScrapeOutcomeKind.Applied:
                                    Interlocked.Increment(ref scrapeApplied);
                                    scrapeRefreshNeeded = true;
                                    break;
                                case LibraryScrapeOutcomeKind.NoMatch:
                                    Interlocked.Increment(ref scrapeNoMatch);
                                    break;
                                case LibraryScrapeOutcomeKind.Failed:
                                case LibraryScrapeOutcomeKind.NotFound:
                                    Interlocked.Increment(ref scrapeFailed);
                                    break;
                            }
                        }, batch.Token);
                        if (scrapeRefreshNeeded && LibraryListVisible) await RefreshLibraryAsync();
                    }
                }
                var tmdbApplied = 0;
                var tmdbNoMatch = 0;
                var tmdbFailed = 0;
                var tmdbRefreshNeeded = false;
                if (!stopped && batch.HasCandidates)
                {
                    var acceptedIds = acceptedShows.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
                    List<string> pendingTmdb = [];
                    if (acceptedIds.Count > 0)
                    {
                        pendingTmdb = await Task.Run(
                            () => SourcesStore.ListLibraryShowsPendingTmdbScrape(
                                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                                LibraryTmdbScrapeService.AutoMatchFailureRetryMs)
                                .Where(acceptedIds.Contains).ToList(),
                            batch.Token);
                    }
                    if (pendingTmdb.Count > 0)
                    {
                        using var tmdbApi = new TmdbGatewayClient();
                        using var posterCache = new LibraryPosterCache(AppPaths.LibraryPosterCacheDir);
                        var started = 0;
                        await RunBoundedAsync(pendingTmdb, scrapeConcurrency, async showId =>
                        {
                            batch.Token.ThrowIfCancellationRequested();
                            var position = Interlocked.Increment(ref started);
                            var fullShow = await Task.Run(() => SourcesStore.GetLibraryShow(showId), batch.Token);
                            if (fullShow is null || !batch.Accepts(fullShow)) return;
                            _libraryScanStatusText = $"正在补全 TMDB（{position}/{pendingTmdb.Count}）：{fullShow.Title}";
                            UpdateLibraryWallState();
                            var outcome = await LibraryTmdbScrapeService.EnrichShowAsync(
                                fullShow,
                                tmdbApi,
                                posterCache,
                                batch.Token,
                                uniqueAutoApply: uniqueAutoApply);
                            switch (outcome.Kind)
                            {
                                case LibraryScrapeOutcomeKind.Applied:
                                    Interlocked.Increment(ref tmdbApplied);
                                    tmdbRefreshNeeded = true;
                                    break;
                                case LibraryScrapeOutcomeKind.NoMatch:
                                case LibraryScrapeOutcomeKind.NotFound:
                                    Interlocked.Increment(ref tmdbNoMatch);
                                    break;
                                case LibraryScrapeOutcomeKind.Failed:
                                    Interlocked.Increment(ref tmdbFailed);
                                    break;
                            }
                        }, batch.Token);
                        if (tmdbRefreshNeeded && LibraryListVisible) await RefreshLibraryAsync();
                    }
                }
                if (!stopped && totalErrors == 0 && SettingsStore.Current.Library.WalAutoCheckpoint)
                {
                    try
                    {
                        if (!await Task.Run(() => SourcesStore.CheckpointTruncate(), token))
                            AppLog.Warn("扫描后 WAL 截断未完成");

                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warn($"扫描后 WAL 截断失败: {ex.GetType().Name}");
                    }
                }
                var summary = stopped
                    ? $"扫描已中断：已保存 {totalStored} 部番剧，{totalEpisodes} 集"
                    : incremental ? $"增量扫描完成：新番剧 {totalStored} 部，补集 {totalUpdated} 部，共新增 {totalEpisodes} 集"
                    : $"扫描完成：{totalStored} 部番剧，{totalEpisodes} 集";
                summary += $" · 用时 {ScanElapsed()}";
                if (totalRemoved > 0) summary += $"，移除 {totalRemoved} 条已消失记录";
                if (totalErrors > 0) summary += $"；{totalErrors} 个问题（{errors[0]}）";
                if (scrapeApplied + scrapeNoMatch + scrapeFailed > 0)
                {
                    var scrapeParts = new List<string> { $"在线刮削 {scrapeApplied} 部" };
                    if (scrapeNoMatch > 0) scrapeParts.Add($"未匹配 {scrapeNoMatch} 部");
                    if (scrapeFailed > 0) scrapeParts.Add($"失败 {scrapeFailed} 部");
                    summary += "；" + string.Join("，", scrapeParts);
                }
                if (tmdbApplied + tmdbNoMatch + tmdbFailed > 0)
                {
                    var tmdbParts = new List<string> { $"TMDB 补全 {tmdbApplied} 部" };
                    if (tmdbNoMatch > 0) tmdbParts.Add($"未匹配 {tmdbNoMatch} 部");
                    if (tmdbFailed > 0) tmdbParts.Add($"失败 {tmdbFailed} 部");
                    summary += "；" + string.Join("，", tmdbParts);
                }
                AppLog.Info(summary);
                completionMessage = summary;
            }
        }
        catch (OperationCanceledException)
        {
            completionMessage = !token.IsCancellationRequested && batch.Token.IsCancellationRequested
                ? "目录扫描已完成，已停止在线识别" : "已停止扫描";
        }
        catch (Exception ex)
        {
            AppLog.Warn($"扫描番剧库失败（{ex.GetType().Name}）");
            completionMessage = "扫描未完成，请检查目录和连接后重试。";
        }
        finally
        {
            if (ReferenceEquals(_libraryScanCts, cts)) _libraryScanCts = null;
            if (ReferenceEquals(_activeLibraryOnlineBatch, batch)) _activeLibraryOnlineBatch = null;
            cts.Dispose();
            _libraryScanning = false;
            _scanSourceId = null;
            _libraryScanStatusText = string.Empty;
            if (ReferenceEquals(_libraryScanCompletion, scanCompletion)) _libraryScanCompletion = null;
            scanCompletion.TrySetResult();
            if (!_disposed)
            {
                UpdateLibraryWallState();
            }
        }
        _pendingScanNotice = completionMessage;
        await RefreshLibraryAsync();
    }

    private async Task OpenLibraryShowAsync(string showId, int? preferredSeasonNumber = null, long? fromSeries = null)
    {
        var buffer = showId.StartsWith("scan:", StringComparison.Ordinal) ? _scanBuffer : null;
        if (showId.StartsWith("scan:", StringComparison.Ordinal) && buffer?.Find(showId) is null)
        {
            if (_libraryDetailShowId == showId)
            {
                await CompletePreviewAsync(showId);
                return;
            }
            ShowLibraryList();
            await RefreshLibraryAsync();
            return;
        }
        CloseLibraryCommunity(restoreFocus: false);
        CancelLibraryScrape();
        CancelLibraryMaintenance();
        var generation = ++_libraryDetailGeneration;
        var previous = _activeLibraryShow;
        var keepLayout = previous is not null && LibraryDetailView.Visibility == Visibility.Visible &&
            (previous.Id == showId || fromSeries is not null || previous.IsScanPreview);
        _pendingDetail = new(showId, fromSeries, previous is { IsScanPreview: false } && previous.Id != showId);
        _libraryDetailShowId = showId;
        _publishedPreview = null;
        _libraryRequestedSeason = preferredSeasonNumber;
        LibraryWall.HideList();
        LibraryDetailView.Visibility = Visibility.Visible;
        if (!keepLayout)
        {
            ResetLibraryDetail("正在读取详情…");
            LibraryDetailScroll.ChangeView(null, 0, null, true);
        }
        // 切换分段时让现有布局保持稳定，读取完成后在同一次 UI 调度中替换。
        LibraryDetailActions.IsHitTestVisible = LibraryDetailEpisodesCard.IsHitTestVisible = false;
        LibraryShowRecord? show;
        string? localRoot;
        LibraryPresentation? presentation;
        LibraryScanMode? scanMode;
        try
        {
            (show, localRoot, presentation, scanMode) = await Task.Run(() =>
            {
                if (buffer is not null)
                {
                    var (preview, previewRoot) = buffer.ReadPreview(showId);
                    return (preview, previewRoot, (LibraryPresentation?)null, (LibraryScanMode?)null);
                }
                var (record, root, metadata) = SourcesStore.ReadLibraryDetail(showId, fromSeries);
                var mode = record is { IsScanPreview: false }
                    ? LibraryScanTarget.Load()
                        .FirstOrDefault(item => item.Contains(record.LibraryId, record.ShowPath))?.Mode
                    : null;
                if (record is { SourceKind: "webdav" or "smb" })
                    record = RemoteLibraryArtwork.FilterThumbnailReferences(record, AppPaths.LibraryPosterCacheDir);
                return (record, root, metadata, mode);
            });
        }
        catch (Exception ex)
        {
            if (_currentPage == "library" && generation == _libraryDetailGeneration)
            {
                AppLog.Error("读取番剧详情失败", ex);
                _pendingDetail = null;
                ResetLibraryDetail("读取番剧详情失败");
                LibraryDetailStatusText.Text = ex.Message;
            }
            return;
        }
        if (_currentPage != "library" || generation != _libraryDetailGeneration) return;
        _pendingDetail = null;
        preferredSeasonNumber = _libraryRequestedSeason;
        if (show is null)
        {
            ResetLibraryDetail("番剧记录不存在");
            LibraryDetailStatusText.Text = "该番剧可能已被移除，请返回海报墙重新扫描。";
            return;
        }
        if (buffer is not null && ReferenceEquals(_scanBuffer, buffer)) show = buffer.WithLatestPoster(show);
        LibraryDetailActions.IsHitTestVisible = LibraryDetailEpisodesCard.IsHitTestVisible = true;
        _activeLibraryShow = show;
        _libraryPresentation = presentation;
        _activeLibraryScanMode = scanMode;
        UpdateLibraryPreferenceButtons();
        UpdateLibraryMaintenanceMenuState();
        LibraryDetailActions.Visibility = show.IsScanPreview ? Visibility.Collapsed : Visibility.Visible;
        LibraryPreviewNotice.Visibility = show.IsScanPreview ? Visibility.Visible : Visibility.Collapsed;
        LibraryPreviewNotice.Text = "正在扫描 · 入库后可播放";
        _libraryDetailRoot = localRoot;
        SetLibraryScrapeButtonsEnabled(!_libraryScrapeBusy);
        LibraryDetailTitle.Text = show.Title;
        var choices = presentation is { Parts.Count: > 0 } ? presentation.Parts :
            show.Seasons.Select(season => new LibraryPart(show.Id, season.SeasonNumber, show.FolderName, season.Title,
                season.Episodes.Count, season.ReleaseDate)).ToArray();
        var partCounts = choices.GroupBy(part => part.Number).ToDictionary(g => g.Key, g => g.Count());
        var metaParts = new List<string>();
        if (show.Year is int year) metaParts.Add(year.ToString());
        if (show.Rating is double rating) metaParts.Add($"{rating:0.0} 分");
        // 切换跨目录季度时，概要与选季菜单必须使用同一份去重后的季度和分段。
        var seasons = partCounts.Keys.Count(number => number > 0);
        if (seasons > 0) metaParts.Add($"{seasons} 季");
        if (partCounts.ContainsKey(0)) metaParts.Add("特别篇");
        metaParts.Add($"共 {choices.Sum(part => part.EpisodeCount)} 集");
        if (show.Genres.Count > 0) metaParts.Add(string.Join(" / ", show.Genres));
        LibraryDetailMeta.Text = string.Join(" · ", metaParts);
        LibraryDetailOriginalTitle.Text = show.OriginalTitle ?? string.Empty;
        LibraryDetailOriginalTitle.Visibility = string.IsNullOrWhiteSpace(show.OriginalTitle) ? Visibility.Collapsed : Visibility.Visible;
        var infoParts = new List<string>();
        if (show.Studios.Count > 0) infoParts.Add("制作：" + string.Join(" / ", show.Studios));
        if (show.TmdbId is long tmdbId) infoParts.Add($"TMDB {tmdbId}");
        if (show.BangumiSubjectId is long bangumiId) infoParts.Add($"Bangumi {bangumiId}");
        if (!string.IsNullOrWhiteSpace(show.ReleaseDate)) infoParts.Add("首播 " + show.ReleaseDate);
        LibraryDetailInfo.Text = string.Join(" · ", infoParts);
        ResetDetailSummary(LibraryDetailOverview, LibrarySummaryToggle,
            string.IsNullOrWhiteSpace(show.Plot) ? "暂无简介" : show.Plot);
        var selectedSeason = show.Seasons.FirstOrDefault(season => season.SeasonNumber == preferredSeasonNumber)
            ?? show.Seasons.FirstOrDefault();
        var segments = new Dictionary<int, int>();
        var selectedSeasonIndex = -1;
        _librarySyncingUi = true;
        try
        {
            LibrarySeasonCombo.Items.Clear();
            foreach (var part in choices)
            {
                var label = part.Number == 0 ? "特别篇" : $"第 {part.Number} 季";
                if (partCounts[part.Number] > 1)
                {
                    var order = segments[part.Number] = segments.GetValueOrDefault(part.Number) + 1;
                    label += $" · 分段 {order}";
                }
                var suffix = partCounts[part.Number] > 1 ? part.Folder : part.Title;
                if (!string.IsNullOrWhiteSpace(suffix) &&
                    !string.Equals(label.Replace(" ", ""), suffix.Replace(" ", ""), StringComparison.Ordinal))
                    label += $" · {suffix}";
                if (part.ShowId == show.Id && part.Number == selectedSeason?.SeasonNumber)
                    selectedSeasonIndex = LibrarySeasonCombo.Items.Count;
                LibrarySeasonCombo.Items.Add(new ComboBoxItem
                {
                    Content = $"{label}（{part.EpisodeCount} 集）",
                    Tag = part.ShowId == show.Id ? part.Number : part,
                });
            }
            LibrarySeasonCombo.SelectedIndex = selectedSeasonIndex;
        }
        finally
        {
            _librarySyncingUi = false;
        }
        UpdateLibraryEpisodes(selectedSeason, resetPosition: previous?.Id != show.Id || selectedSeason?.SeasonNumber != _libraryEpisodeSeasonNumber);
        UpdateLibraryCommunityButtonState();
        LoadLibraryDetailArtwork(show, selectedSeason);
        if (!show.IsScanPreview) StartAutoEpisodeThumbnailGeneration(show, selectedSeason);
        if (!show.IsScanPreview) MaybeStartLazyLibraryScrape(show, scanMode);
    }

    private void LibrarySeasonCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_librarySyncingUi || _activeLibraryShow is null || _disposed || _hiddenToTray || _currentPage != "library") return;
        if (LibrarySeasonCombo.SelectedItem is ComboBoxItem { Tag: LibraryPart part })
        {
            // 先登记目标，紧接着隐藏到托盘也能还原。离开选择回调后再重建下拉框。
            var generation = ++_libraryDetailGeneration;
            var series = _activeLibraryShow.TmdbId;
            _pendingDetail = new(part.ShowId, series, true);
            _libraryDetailShowId = part.ShowId;
            _libraryRequestedSeason = part.Number;
            _uiQueue.TryEnqueue(() =>
            {
                if (generation == _libraryDetailGeneration && !_disposed && !_hiddenToTray &&
                    LibrarySeasonCombo.SelectedItem is ComboBoxItem { Tag: LibraryPart choice } && part == choice)
                    _ = OpenLibraryShowAsync(part.ShowId, part.Number, series);
            });
            return;
        }
        if (LibrarySeasonCombo.SelectedItem is ComboBoxItem { Tag: int seasonNumber })
        {
            var season = _activeLibraryShow.Seasons.FirstOrDefault(candidate =>
                candidate.SeasonNumber == seasonNumber);
            if (_pendingDetail is { SwitchingPart: true })
            {
                // 快速切回原季时，阻止先前的异步分段读取覆盖当前选择。
                _libraryDetailGeneration++;
                _pendingDetail = null;
                _libraryDetailShowId = _activeLibraryShow.Id;
                LibraryDetailActions.IsHitTestVisible = LibraryDetailEpisodesCard.IsHitTestVisible = true;
            }
            _libraryRequestedSeason = seasonNumber;
            var changed = _libraryEpisodeSeasonNumber != seasonNumber;
            if (!changed && !_libraryArtworkReleased) return;
            CancelEpisodeThumbnailGeneration();
            UpdateLibraryEpisodes(season, resetPosition: changed);
            // 托盘唤醒时目标分段还在读取，用户又切回原季，需连同已释放的背景一起恢复。
            if (_libraryArtworkReleased) LoadLibraryDetailArtwork(_activeLibraryShow, season);
            else UpdateLibraryDetailPoster(_activeLibraryShow, season);
            UpdateLibraryCommunityButtonState();
            if (!_activeLibraryShow.IsScanPreview) StartAutoEpisodeThumbnailGeneration(_activeLibraryShow, season);
        }
    }

    private void LoadLibraryDetailArtwork(LibraryShowRecord show, LibrarySeasonRecord? season)
    {
        _libraryArtworkReleased = false;
        var root = _libraryDetailRoot;
        _ = _libraryArtwork.LoadBackdropAsync(show.FanartPath,
            (path, ct) => LoadLibraryDetailBitmapAsync(path, show, null, root, backdrop: true, ct));
        UpdateLibraryDetailPoster(show, season);
    }

    private void UpdateLibraryDetailPoster(LibraryShowRecord show, LibrarySeasonRecord? season)
    {
        var badge = LibraryPosterCard.Badge(season?.SeasonNumber, SettingsStore.Current.Library.BadgeShowSeason1);
        LibrarySeasonBadge.Text = badge;
        LibrarySeasonBadgeFrame.Visibility = badge.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var root = _libraryDetailRoot;
        var paths = LibraryDetailPosterResolver.ResolvePaths(show.PosterPath,
            SettingsStore.Current.Library.PreferSeasonPoster ? season?.SeasonPosterPath : null);
        _ = _libraryArtwork.LoadPosterAsync(paths,
            (path, ct) => LoadLibraryDetailBitmapAsync(path, show, season, root, backdrop: false, ct));
    }

    private void RefreshLibraryProgress()
    {
        if (_disposed || _currentPage != "library" || _activeLibraryShow is not { } show || _libraryEpisodeItems.Count == 0) return;
        ApplyDetailProgress(show, _libraryEpisodeItems);
    }

    private static void ApplyDetailProgress(LibraryShowRecord show, List<LibraryEpisodeItem> items)
    {
        var (snapshot, archive) = PlaybackHistoryStore.ProgressSnapshot();
        if (show.SourceKind == "local")
        {
            var progress = new LocalEpisodeProgress(snapshot, archive);
            foreach (var item in items) item.UpdateProgress(progress.Label(show.TmdbId, item.Episode));
        }
        else
        {
            var progress = new Dictionary<string, PlaybackHistoryEntry>(StringComparer.Ordinal);
            foreach (var entry in snapshot)
                if (entry.ConnectionId == show.LibraryId) progress.TryAdd(entry.Path, entry);
            foreach (var item in items)
                item.UpdateProgress(LocalEpisodeProgress.Label(item.Episode.MediaKey is { } key
                    ? progress.GetValueOrDefault(key) ?? archive.FindRemote(key, show.SourceKind, show.LibraryId) : null));
        }
    }

    private void ResetLibraryDetail(string title)
    {
        ClearLibraryArtwork();
        _libraryDetailRoot = null;
        _activeLibraryShow = null;
        _libraryPresentation = null;
        _activeLibraryScanMode = null;
        _libraryEpisodeItems = [];
        _libraryEpisodeSeasonNumber = null;
        LibraryEpisodesList.ItemsSource = null;
        LibrarySeasonCombo.Items.Clear();
        UpdateLibraryMaintenanceMenuState();
        UpdateLibraryCommunityButtonState();
        LibraryDetailTitle.Text = title;
        LibrarySeasonBadgeFrame.Visibility = LibraryPreviewNotice.Visibility =
            LibraryDetailActions.Visibility = LibraryDetailOriginalTitle.Visibility = Visibility.Collapsed;
        LibraryDetailMeta.Text = LibraryDetailOriginalTitle.Text = LibraryDetailInfo.Text = string.Empty;
        ResetDetailSummary(LibraryDetailOverview, LibrarySummaryToggle, string.Empty);
        LibraryDetailStatusText.Text = string.Empty;
        LibraryEpisodeHeading.Text = "剧集";
        UpdateLibraryThumbnailButtonState();
    }

    private void UpdateLibraryEpisodes(LibrarySeasonRecord? season, bool resetPosition = true)
    {
        ReleaseLibraryEpisodes();
        LibraryEpisodeHeading.Text = season is null ? "剧集" : $"剧集  ·  {season.Episodes.Count}";
        if (season is null)
        {
            _libraryEpisodeItems = [];
            _libraryEpisodeSeasonNumber = null;
            LibraryEpisodesList.ItemsSource = null;
            LibraryDetailStatusText.Text = "该番剧暂无剧集";
            UpdateLibraryThumbnailButtonState();
            return;
        }
        _libraryEpisodeItems = CreateDetailEpisodes(_activeLibraryShow, _libraryDetailRoot, season, out _libraryRemoteThumbnails);
        RefreshLibraryProgress();
        _libraryEpisodeSeasonNumber = season.SeasonNumber;
        BindEpisodeRail(LibraryRail, LibraryEpisodesList, _libraryEpisodeItems, resetPosition);
        LibraryDetailStatusText.Text = _activeLibraryShow?.IsScanPreview == true
            ? $"{season.Episodes.Count} 集 · 扫描完成后自动更新" : season.Episodes.Count == 0
            ? "该季暂无剧集"
            : SettingsStore.Current.Library.ShowEpisodeThumbnails ? "点击标题或集照播放 · 右键集照查看大图或保存" : "点击标题播放";
        UpdateLibraryThumbnailButtonState();
    }

    private static List<LibraryEpisodeItem> CreateDetailEpisodes(LibraryShowRecord? show, string? root, LibrarySeasonRecord season,
        out RemoteSeasonThumbnails? remote)
    {
        remote = show is { SourceKind: "webdav", IsScanPreview: false } ? new(show, season) : null;
        var librarySettings = SettingsStore.Current.Library;
        var showThumbnails = librarySettings.ShowEpisodeThumbnails;
        Func<LibraryEpisodeRecord, string, string?>? resolve = show is { IsScanPreview: false }
            ? (episode, path) => ResolveEpisodeArtwork(show, root, episode, path) : null;
        var items = new List<LibraryEpisodeItem>(season.Episodes.Count);
        foreach (var episode in season.Episodes)
        {
            string? localGeneratedPath = null;
            if (show?.SourceKind == "local" && !string.IsNullOrWhiteSpace(episode.VideoPath))
            {
                try
                {
                    localGeneratedPath = EpisodeThumbnailPolicy.BuildCachePath(
                        AppPaths.DataRoot,
                        episode.VideoPath,
                        episode.FileSize,
                        librarySettings.EpisodeThumbnailPositionMode,
                        librarySettings.EpisodeThumbnailPercent,
                        librarySettings.EpisodeThumbnailSeconds);
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"构造集照缓存路径失败: {ex.GetType().Name}");
                }
            }
            var tmdbStill = string.IsNullOrWhiteSpace(episode.TmdbStillPath) ? null : episode.TmdbStillPath;
            string? initialPath;
            if (!string.IsNullOrWhiteSpace(episode.ThumbPath)) initialPath = episode.ThumbPath;
            else if (show?.SourceKind == "local") initialPath = tmdbStill ?? localGeneratedPath;
            // 远程来源先保留给目录内同目录集照回查，再回退 TMDB 在线剧照。
            else initialPath = null;
            var item = new LibraryEpisodeItem
            {
                Episode = episode,
                ShowThumbnail = showThumbnails && show?.IsScanPreview != true,
                RemoteThumbnails = remote,
                ResolveThumbnail = resolve,
                TmdbStillPath = tmdbStill,
                FallbackThumbnailPath = localGeneratedPath,
            };
            item.SetInitialThumbnailPath(initialPath);
            items.Add(item);
        }
        return items;
    }

    private static async Task<DetailImage?> LoadLibraryDetailBitmapAsync(
        string path, LibraryShowRecord show, LibrarySeasonRecord? season, string? root, bool backdrop, CancellationToken ct)
    {
        var safePath = await Task.Run(async () =>
        {
            var directory = AppPaths.LibraryPosterCacheDir;
            var found = LibraryDetailPosterResolver.ResolveFile(path, show, season, backdrop, root, AppPaths.DataRoot, directory);
            if (found is not null || show.IsScanPreview || show.SourceKind != "webdav") return found;
            var slot = backdrop ? "backdrop" : season is not null && season.SeasonPosterPath == path
                ? $"s{season.SeasonNumber}" : "poster";
            return await WebDavArtworkRepair.RecoverAsync(directory, path, show.Id, show.LibraryId, show.ShowPath, slot, ct)
                .ConfigureAwait(false);
        }, ct);
        if (safePath is null) return null;
        var bitmap = await LibraryWallPosters.DecodeAsync(safePath, backdrop, ct);
        return bitmap is null ? null : new DetailImage(bitmap, safePath, show.Title);
    }

    private void LibraryDetailContent_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 窄窗优先留出标题、简介和选季空间；头图仍可复用已加载的海报。
        var compact = e.NewSize.Height < 550;
        var contentWidth = Math.Max(0, e.NewSize.Width - 18);
        LibraryDetailContent.Margin = compact ? new Thickness(16, 4, 16, 8) : new Thickness(20, 12, 20, 18);
        LibraryDetailDescription.Spacing = compact ? 4 : 7;
        LibraryDetailTitle.FontSize = compact ? 22 : 27;
        var width = contentWidth - (compact ? 32 : 40);
        LibraryDetailPosterFrame.Visibility = width < 360 ? Visibility.Collapsed : Visibility.Visible;
        var poster = compact || width < 540 ? 104 : width < 930 ? 140 : 166;
        LibraryDetailPosterFrame.Width = poster;
        LibraryDetailPosterFrame.Height = poster * 1.5;
        LibraryDetailDescription.MaxWidth = Math.Max(120, Math.Min(670, width - (width < 360 ? 0 : poster + 20) - 40));
    }

    private void LibraryBackButton_Click(object sender, RoutedEventArgs e) => ReturnToLibraryWall();

    private void ReturnToLibraryWall()
    {
        CancelLibraryScrape();
        _libraryDetailGeneration++;
        ShowLibraryList();
        _ = RefreshLibraryAsync();
    }

    private void DetailEpisode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: LibraryEpisodeItem item }) return;
        if (ScheduleDetailOverlay.Visibility == Visibility.Visible)
        {
            if (_scheduleDetailLocalSeason?.Episodes.Contains(item.Episode) == true)
                PlayScheduleDetailLocalEpisode(item.Episode);
            return;
        }
        if (_activeLibraryShow is { IsScanPreview: false } show && show.Id == _libraryDetailShowId && _libraryEpisodeItems.Contains(item))
            _ = OpenLibraryEpisodeAsync(show, item.Episode, fromSchedule: false);
    }

    private void MaybeStartLazyLibraryScrape(LibraryShowRecord show, LibraryScanMode? scanMode)
    {
        if (AppPaths.Options.Smoke || show.IsScanPreview || _libraryScrapeBusy || _libraryMaintenanceBusy) return;
        var library = SettingsStore.Current.Library;
        if (!library.RecognizeAnime) return;
        var mode = LibraryScrapeTrigger.Normalize(library.ScrapeTriggerMode, library.ScrapeAnchorsAfterScan);
        if (mode != LibraryScrapeTrigger.Lazy || scanMode == LibraryScanMode.Nfo ||
            !show.IsAnchorScan || show.ScrapedAtMs != 0 || show.MatchLocked) return;
        _ = RunLibraryScrapeAsync(show, manual: false, subjectId: null);
    }

    private static async Task RunBoundedAsync<T>(
        IReadOnlyList<T> items, int concurrency, Func<T, Task> action, CancellationToken ct)
    {
        if (items.Count == 0) return;
        var next = -1;
        async Task Worker()
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var index = Interlocked.Increment(ref next);
                if (index >= items.Count) return;
                await action(items[index]);
            }
        }
        var workers = Enumerable.Range(0, Math.Clamp(concurrency, 1, Math.Min(4, items.Count)))
            .Select(_ => Worker()).ToArray();
        await Task.WhenAll(workers);
    }
}
