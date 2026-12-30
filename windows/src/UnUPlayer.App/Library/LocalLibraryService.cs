using UnUPlayer.App.Data;
using UnUPlayer.App.Media;

namespace UnUPlayer.App.Library;

public sealed record LocalLibraryScanOutcome(
    bool Stopped,
    int StoredShows,
    int Episodes,
    int RemovedShows,
    int ScannedDirectories,
    IReadOnlyList<string> Errors,
    long ElapsedMs)
{
    internal IReadOnlyList<string> AnchorShowIds { get; init; } = [];
    internal int UpdatedShows { get; init; }

    /// <summary>无破坏性失败的成功扫描，或保留原库且仅存在不影响既有索引的警告（如仅元数据错误、图片预算或未发现可播放剧集）。</summary>
    internal bool CanBackfillAfterWarnings { get; init; }
}

/// <summary>本地目录番剧库扫描编排：统一执行扫描、持久化与安全清理（仅在无错误完整扫描后移除已消失番剧）。</summary>
public static class LocalLibraryService
{
    public static Task<LocalLibraryScanOutcome> ScanRemoteFolderAsync(
        RemoteLibraryRoot root, CancellationToken ct = default, bool incremental = false) =>
        ScanRemoteFolderAsync(root, ct, incremental, null);

    internal static Task<LocalLibraryScanOutcome> ScanRemoteFolderAsync(RemoteLibraryRoot root,
        CancellationToken ct, bool incremental, Action<LibraryScanProgress>? progress) =>
        Task.Run(() => RemoteLibraryScanner.ScanAsync(root, ct, incremental, progress), ct);

    internal static async Task<LocalLibraryScanOutcome> ScanLocalShowAsync(
        LibraryScanTarget target,
        string showPath,
        bool preserveScrapedOnline,
        bool forceRestoreNfo,
        CancellationToken ct,
        Action<LibraryScanProgress>? progress = null)
    {
        ct.ThrowIfCancellationRequested();
        if (target.Kind != MediaSourceKind.Local || target.Remote is not null)
            throw new InvalidOperationException("仅本地刮削库支持单番剧重扫");
        if (!target.IsCurrent())
            throw new InvalidOperationException("本地库已移除或配置已变更");
        if (!Path.IsPathFullyQualified(showPath) || !LocalPathUtil.IsWithinRoot(target.RootPath, showPath))
            return new(false, 0, 0, 0, 0, ["番剧目录不在刮削库范围内"], 0);
        using var source = new LocalMediaSource(target.RootPath, target.Name, strictListing: true);
        var request = new LibraryScanRequest(target.SourceId, target.Kind, null, showPath,
            target.Mode, target.AnchorFilenames);
        var reporter = progress is null ? null : new LibraryScanReporter(request, progress);
        var scan = await LocalLibraryScanner.ScanAsync(source, request, ct, reporter).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (scan.Stopped || scan.Errors.Count != 0 || scan.Shows.Count != 1 || !scan.Shows[0].Complete)
        {
            var errors = scan.Errors.Count > 0
                ? scan.Errors.Select(error => error.Message).ToArray()
                : [scan.Stopped ? "扫描已停止" : "番剧目录扫描不完整"];
            return new(scan.Stopped, 0, scan.FoundEpisodes, 0, scan.ScannedDirectories, errors, scan.ElapsedMs);
        }
        if (!string.Equals(LocalPathUtil.Normalize(scan.Shows[0].ShowPath), LocalPathUtil.Normalize(showPath),
                StringComparison.OrdinalIgnoreCase))
            return new(false, 0, 0, 0, scan.ScannedDirectories, ["扫描结果与番剧目录不匹配"], scan.ElapsedMs);
        var storedId = SourcesStore.PublishLocalLibraryShow(target, scan, showPath, ct,
            preserveScrapedOnline, forceRestoreNfo);
        if (storedId is null)
            return new(false, 0, 0, 0, scan.ScannedDirectories, ["番剧已被屏蔽或索引已变更"], scan.ElapsedMs);
        return new(false, 1, scan.FoundEpisodes, 0, scan.ScannedDirectories, [], scan.ElapsedMs);
    }

    internal static async Task<LocalLibraryScanOutcome> ScanLocalFolderAsync(
        LibraryScanTarget target, CancellationToken ct, bool incremental, Action<LibraryScanProgress>? progress = null)
    {
        ct.ThrowIfCancellationRequested();
        if (target.Kind != MediaSourceKind.Local || !target.IsCurrent())
            throw new InvalidOperationException("本地库已移除或配置已变更");
        using var source = new LocalMediaSource(target.RootPath, target.Name, strictListing: true);
        var request = new LibraryScanRequest(target.SourceId, target.Kind, null, target.RootPath,
            target.Mode, target.AnchorFilenames)
            { Increment = incremental ? SourcesStore.ReadLibraryIncrement(target.RootId, ct) : null };
        var reporter = progress is null ? null : new LibraryScanReporter(request, progress);
        var scan = await LocalLibraryScanner.ScanAsync(source, request, ct, reporter).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var anchors = new List<string>();
        var (stored, removed) = SourcesStore.PublishLocalLibrary(target, scan, ct, incremental, anchors);
        var updated = scan.Shows.Count(show => show.AppendTo is not null);
        return new LocalLibraryScanOutcome(scan.Stopped, stored - updated, scan.FoundEpisodes, removed,
            scan.ScannedDirectories, scan.Errors.Select(error => error.Message).ToArray(), scan.ElapsedMs)
            { AnchorShowIds = anchors, UpdatedShows = updated, CanBackfillAfterWarnings = !scan.Stopped && scan.OnlyMetadataErrors };
    }
}
