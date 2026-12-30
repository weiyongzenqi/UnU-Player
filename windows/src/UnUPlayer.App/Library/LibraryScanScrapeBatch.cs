using UnUPlayer.App.Services;

namespace UnUPlayer.App.Library;

/// <summary>批量识别只处理本次成功提交的锚点节目，独立于详情页的手动匹配。</summary>
internal sealed class LibraryScanScrapeBatch : IDisposable
{
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    private readonly List<LibraryScanTarget> _scanAllTargets = [];
    private readonly CancellationTokenSource? _cts;
    private readonly bool _scanAll;

    internal LibraryScanScrapeBatch(LibrarySettings settings, CancellationToken scanToken)
    {
        var mode = LibraryScrapeTrigger.Normalize(settings.ScrapeTriggerMode, settings.ScrapeAnchorsAfterScan);
        if (settings.RecognizeAnime && LibraryScrapeTrigger.RunsAfterScan(mode))
        {
            _cts = CancellationTokenSource.CreateLinkedTokenSource(scanToken);
            _scanAll = LibraryScrapeTrigger.IsScanAll(mode);
        }
    }

    internal bool HasCandidates => _cts is { IsCancellationRequested: false } &&
        (_scanAll ? _scanAllTargets.Count > 0 : _ids.Count > 0);
    internal bool ScanAll => _scanAll;
    internal CancellationToken Token => _cts?.Token ?? new CancellationToken(canceled: true);

    internal void Include(LibraryScanTarget target, LocalLibraryScanOutcome outcome)
    {
        if (_cts is not { IsCancellationRequested: false } || target.Mode == LibraryScanMode.Nfo ||
            outcome.Stopped) return;
        if (_scanAll)
        {
            // 无错误成功或仅带不影响原库的警告时允许回补；真实读取硬失败不触发在线刮削。
            if (outcome.Errors.Count == 0 || outcome.CanBackfillAfterWarnings)
                _scanAllTargets.Add(target);
            return;
        }
        if (outcome.StoredShows == 0) return;
        _ids.UnionWith(outcome.AnchorShowIds);
    }

    internal bool Accepts(LibraryShowSummary item) =>
        Accepts(item.IsAnchorScan, item.MatchLocked, item.Id, item.LibraryId, item.ShowPath);

    internal bool Accepts(LibraryShowRecord item) =>
        Accepts(item.IsAnchorScan, item.MatchLocked, item.Id, item.LibraryId, item.ShowPath);

    private bool Accepts(bool anchorScan, bool matchLocked, string id, string libraryId, string? path)
    {
        if (!HasCandidates || matchLocked || !anchorScan) return false;
        if (_scanAll) return _scanAllTargets.Any(target => target.Contains(libraryId, path));
        return _ids.Contains(id);
    }

    // 只撤销本轮在线阶段。用户在扫描途中重新打开设置，也不会追溯授权已开始的扫描。
    internal void Revoke() => _cts?.Cancel();
    public void Dispose() => _cts?.Dispose();
}
