using Microsoft.UI.Xaml;
using UnUPlayer.App.Library;
using UnUPlayer.App.Data;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private LibraryScanBuffer? _scanBuffer;
    private LibraryShowSummary? _publishedPreview;
    private string? _pendingScanNotice;
    private string? _scanSourceId;
    private long _scanStartedAt;

    private string ScanElapsed()
    {
        var elapsed = TimeSpan.FromMilliseconds(Environment.TickCount64 - _scanStartedAt);
        return elapsed.TotalMinutes >= 1
            ? $"{(int)elapsed.TotalMinutes} 分 {elapsed.Seconds:D2} 秒"
            : $"{elapsed.TotalSeconds:0.0} 秒";
    }

    private string _scanScopeLabel = string.Empty;
    private IReadOnlyList<LibraryShowSummary>? _presentedPreviews;

    internal Task LibraryScanCompletion => _libraryScanCompletion?.Task ?? Task.CompletedTask;

    private void StopScanForChangedSource(string sourceId)
    {
        if (_libraryScanning && (_scanSourceId is null || _scanSourceId == sourceId))
            CancelLibraryScan();
    }

    private async Task PresentScanProgressAsync(LibraryScanBuffer buffer, bool force)
    {
        if (!ReferenceEquals(_scanBuffer, buffer) || _disposed || _libraryScanCts?.IsCancellationRequested == true) return;
        var (progress, previews) = buffer.Read(LibraryListVisible);
        var posters = progress.CachedPosters > 0 ? $" · 海报就绪 {progress.CachedPosters} 张" : "";
        _libraryScanStatusText = $"{_scanScopeLabel} · {progress.Directories} 个目录 · 识别 {progress.Shows} 部 / {progress.Episodes} 集{posters} · {ScanElapsed()}";
        UpdateLibraryWallState();
        if (previews is null)
        {
            if (_currentPage == "library" && LibraryDetailView.Visibility == Visibility.Visible &&
                _activeLibraryShow is { IsScanPreview: true } active && _libraryDetailShowId == active.Id)
            {
                var updated = buffer.WithLatestPoster(active);
                if (ReferenceEquals(active, updated)) return;
                _activeLibraryShow = updated;
                // 托盘唤醒时统一恢复图片。可见时只更新图片，避免重新绑定整页和重置选季。
                if (!_hiddenToTray) LoadLibraryDetailArtwork(updated,
                    updated.Seasons.FirstOrDefault(season => season.SeasonNumber == _libraryEpisodeSeasonNumber));
            }
            return;
        }
        if (!force && ReferenceEquals(_presentedPreviews, previews)) return;
        await LibraryWall.SetScanPreviewsAsync(previews);
        if (LibraryListVisible && ReferenceEquals(_scanBuffer, buffer)) _presentedPreviews = previews;
    }

    // 整次扫描属于主窗口，页面只订阅当前批次。休眠时等待新结果，快速连续上报时合并成一次刷新。
    private async Task<LocalLibraryScanOutcome> ObserveLibraryScanAsync(
        Func<Action<LibraryScanProgress>, Task<LocalLibraryScanOutcome>> start, CancellationToken token,
        LibraryScanTarget? target = null, bool incremental = false)
    {
        if (_scanStartedAt == 0) _scanStartedAt = Environment.TickCount64;
        var buffer = _scanBuffer = new LibraryScanBuffer();
        UpdateLibraryWallState();
        var scan = start(buffer.Report);
        try
        {
            while (!scan.IsCompleted && !token.IsCancellationRequested)
            {
                await Task.WhenAny(scan, buffer.Changed);
                if (scan.IsCompleted || token.IsCancellationRequested) break;
                var waitingForFirst = !buffer.FirstPreview.IsCompleted;
                try { await PresentScanProgressAsync(buffer, force: false); }
                catch (Exception ex)
                {
                    // 单次刷新失败后仍接收下一批，预览异常不能影响后台扫描及来源寿命。
                    AppLog.Warn($"刷新扫描预览失败（{ex.GetType().Name}）");
                }
                // 目录计数可以合并，但第一部不等节流周期。小库及时补图，大库限制重排频率。
                if (waitingForFirst) await Task.WhenAny(scan, buffer.FirstPreview, Task.Delay(400, token));
                else await Task.WhenAny(scan, Task.Delay(_presentedPreviews is { Count: < 200 } ? 140 : 320, token));
            }
            var outcome = await scan;
            // 在预览转正前区分原有条目，避免刚转正的详情又被整页重新绑定。
            if (target is not null && !outcome.Stopped && !token.IsCancellationRequested &&
                (outcome.UpdatedShows > 0 || !incremental && outcome.StoredShows > 0) &&
                _currentPage == "library" && _activeLibraryShow is { IsScanPreview: false } viewed && target.Contains(viewed))
            {
                if (_hiddenToTray) _libraryRefreshPendingOnShow = true;
                else if (_pendingDetail is null && !_libraryScrapeBusy && LibraryCommunityOverlay.Visibility != Visibility.Visible)
                    await OpenLibraryShowAsync(viewed.Id, _libraryEpisodeSeasonNumber);
            }
            return outcome;
        }
        finally
        {
            _scanBuffer = null;
            UpdateLibraryWallState();
            _presentedPreviews = null;
            if (_libraryDetailShowId is { } id && buffer.Find(id) is { } preview)
            {
                // 托盘期间可以继续扫描其他根。只保留当前打开的摘要，不延长整批详情的寿命。
                _publishedPreview = scan.IsCompletedSuccessfully && !scan.Result.Stopped &&
                    !token.IsCancellationRequested ? preview : null;
                await CompletePreviewAsync(id);
            }
            if (LibraryListVisible)
            {
                try
                {
                    // 新库先加载正式记录，再撤下对应的临时卡片。失败、停止时同样移除全部预览。
                    if (scan.IsCompletedSuccessfully && !token.IsCancellationRequested)
                        await RefreshLibraryAsync();
                }
                finally { await LibraryWall.SetScanPreviewsAsync([]); }
            }
        }
    }

    private async Task CompletePreviewAsync(string previewId)
    {
        if (_disposed || _hiddenToTray || _currentPage != "library") return;
        var generation = _libraryDetailGeneration;
        string? storedId = null;
        if (_publishedPreview is { } preview && preview.Id == previewId)
        {
            try
            {
                storedId = await Task.Run(() => SourcesStore.FindPublishedShowId(preview));
            }
            catch (Exception ex) { AppLog.Warn($"读取扫描后的详情失败（{ex.GetType().Name}）"); }
        }
        if (_disposed || _hiddenToTray || _currentPage != "library" ||
            _libraryDetailShowId != previewId || generation != _libraryDetailGeneration) return;
        if (storedId is not null)
        {
            await OpenLibraryShowAsync(storedId, _libraryEpisodeSeasonNumber ?? _libraryRequestedSeason);
            return;
        }
        ++_libraryDetailGeneration;
        ShowLibraryList();
        await RefreshLibraryAsync();
    }
}
