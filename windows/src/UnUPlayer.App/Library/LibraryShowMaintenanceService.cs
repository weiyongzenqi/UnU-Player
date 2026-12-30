using UnUPlayer.App.Data;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Library;

internal enum LibraryShowRefreshMode
{
    Refresh,
    ClearCache,
    RestoreNfo,
}

internal sealed record LibraryShowMaintenanceResult(
    bool Success,
    string Message,
    int Episodes = 0,
    int RemovedCacheFiles = 0);

/// <summary>
/// 单番剧维护：刷新番剧（仅重扫当前节目，保留在线身份与文本）、刷新并清除缓存
/// （清空图片引用与缓存、重置隐藏状态后重扫）、恢复 NFO 刮削（强制按 NFO 重写并清除在线刮削字段与锁定）。
/// </summary>
internal static class LibraryShowMaintenanceService
{
    /// <summary>尝试删除番剧目录（本地/WebDAV 可用，SMB 当前不支持删除）；路径必须位于对应刮削库内。</summary>
    internal static async Task<bool> DeleteShowFolderAsync(LibraryShowRecord show, CancellationToken ct = default)
    {
        try
        {
            var target = LibraryScanTarget.Load().FirstOrDefault(item => item.Contains(show.LibraryId, show.ShowPath));
            if (target is null) return false;
            if (target.Remote is null)
            {
                if (!Path.IsPathFullyQualified(show.ShowPath) ||
                    !LocalPathUtil.IsWithinRoot(target.RootPath, show.ShowPath) ||
                    string.Equals(LocalPathUtil.Normalize(show.ShowPath), LocalPathUtil.Normalize(target.RootPath),
                        StringComparison.OrdinalIgnoreCase)) return false;
                using var source = new LocalMediaSource(target.RootPath, target.Name, strictListing: true);
                return await source.DeleteFileAsync(show.ShowPath, ct).ConfigureAwait(false);
            }
            if (!RemoteLibraryPath.Contains(target.Kind, target.RootPath, show.ShowPath) ||
                string.Equals(show.ShowPath.TrimEnd('/'), target.RootPath.TrimEnd('/'), StringComparison.Ordinal)) return false;
            using var remote = RemoteLibraryScanner.Open(target.Remote);
            if (remote is null) return false;
            return await remote.DeleteFileAsync(show.ShowPath, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"删除番剧目录失败（{ex.GetType().Name}）");
            return false;
        }
    }

    internal static async Task<LibraryShowMaintenanceResult> RefreshAsync(
        string showId,
        LibraryShowRefreshMode mode,
        CancellationToken ct = default)
    {
        var show = SourcesStore.GetLibraryShow(showId);
        if (show is null) return new(false, "番剧记录不存在，请返回海报墙刷新");
        var target = LibraryScanTarget.Load().FirstOrDefault(item => item.Contains(show.LibraryId, show.ShowPath));
        if (target is null) return new(false, "刮削库已移除或配置已变更，请重新扫描");
        if (mode == LibraryShowRefreshMode.RestoreNfo && target.Mode != LibraryScanMode.Nfo)
            return new(false, "只有 NFO 刮削库支持恢复 NFO 刮削");

        var dataRoot = AppPaths.DataRoot;
        var cacheDir = AppPaths.LibraryPosterCacheDir;
        var removedCacheFiles = 0;
        if (mode == LibraryShowRefreshMode.ClearCache)
        {
            var snapshot = SourcesStore.ClearShowCache(show.Id, cacheDir);
            if (snapshot is null) return new(false, "番剧记录不存在，请返回海报墙刷新");
            var cleared = LibraryShowCacheCleaner.ClearShowFiles(snapshot, cacheDir, dataRoot);
            removedCacheFiles = cleared.RemovedFiles;
        }

        var preserveScrapedOnline = mode != LibraryShowRefreshMode.RestoreNfo;
        var forceRestoreNfo = mode == LibraryShowRefreshMode.RestoreNfo;
        LocalLibraryScanOutcome outcome;
        try
        {
            outcome = target.Remote is null
                ? await LocalLibraryService.ScanLocalShowAsync(target, show.ShowPath, preserveScrapedOnline,
                    forceRestoreNfo, ct).ConfigureAwait(false)
                : await RemoteLibraryScanner.ScanSingleShowAsync(target.Remote, show.ShowPath, preserveScrapedOnline,
                    forceRestoreNfo, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"单番剧重扫失败（{ex.GetType().Name}）");
            return new(false, "刷新失败，请检查目录和连接后重试");
        }

        if (outcome.Stopped || outcome.Errors.Count != 0 || outcome.StoredShows == 0)
        {
            var reason = outcome.Errors.FirstOrDefault();
            return new(false, string.IsNullOrWhiteSpace(reason) ? "刷新失败" : $"刷新失败：{reason}");
        }
        var refreshed = SourcesStore.GetLibraryShow(show.Id) ?? SourcesStore.ListLibraryShows(show.LibraryId)
            .Where(item => string.Equals(item.ShowPath, show.ShowPath,
                target.Remote is null ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            .Select(item => SourcesStore.GetLibraryShow(item.Id))
            .FirstOrDefault(item => item is not null) ?? show;
        if (mode == LibraryShowRefreshMode.ClearCache)
        {
            // 扫描成功后重置隐藏状态，让刷新后的条目重新出现在海报墙。
            SourcesStore.SetLibraryPreference(
                [new LibraryEntryKey(refreshed.Id, refreshed.LibraryId, refreshed.ShowPath)],
                LibraryPreference.Hidden,
                false);
        }
        else if (mode == LibraryShowRefreshMode.RestoreNfo)
        {
            // 恢复 NFO 后清除旧的在线刮削缓存，但保留新 NFO 扫描仍引用的本地/远程图片。
            var cleared = LibraryShowCacheCleaner.ClearShowFiles(show, cacheDir, dataRoot, keepShow: refreshed);
            removedCacheFiles += cleared.RemovedFiles;
        }

        var episodes = mode == LibraryShowRefreshMode.RestoreNfo ? 0 : outcome.Episodes;
        var message = mode switch
        {
            LibraryShowRefreshMode.ClearCache => $"已清除缓存并刷新「{refreshed.Title}」，共 {episodes} 集。",
            LibraryShowRefreshMode.RestoreNfo => "已恢复 NFO 刮削内容。",
            _ => $"已刷新「{refreshed.Title}」，共 {episodes} 集。",
        };
        return new(true, message, episodes, removedCacheFiles);
    }
}
