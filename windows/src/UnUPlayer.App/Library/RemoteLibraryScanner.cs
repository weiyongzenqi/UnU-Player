using System.Diagnostics;
using System.Threading.Channels;
using UnUPlayer.App.Data;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using UnUPlayer.App.Smb;
using UnUPlayer.App.WebDav;

namespace UnUPlayer.App.Library;

/// <summary>按登记根扫描，整次扫描持有独立来源。远程读取未完成时不发布、不清理原有索引。</summary>
internal static class RemoteLibraryScanner
{
    private static readonly SemaphoreSlim ScanGate = new(1, 1);

    internal static async Task<LocalLibraryScanOutcome> ScanAsync(RemoteLibraryRoot root, CancellationToken ct,
        bool incremental, Action<LibraryScanProgress>? progress = null)
    {
        var watch = Stopwatch.StartNew();
        await ScanGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var source = Open(root);
            if (source is null) return Failure("远程来源不可用，请检查连接和凭据");
            return await ScanAndPublishAsync(root, source, AppPaths.LibraryPosterCacheDir, ct, incremental, progress)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return Failure("远程扫描超时，已保留原库"); }
        catch (Exception ex)
        {
            AppLog.Warn($"远程番剧库扫描失败: {ex.GetType().Name}");
            return Failure("远程扫描失败，请检查网络、来源权限或磁盘空间");
        }
        finally { ScanGate.Release(); }

        LocalLibraryScanOutcome Failure(string message) =>
            new(false, 0, 0, 0, 0, [message], watch.ElapsedMilliseconds);
    }

    internal static async Task<LocalLibraryScanOutcome> ScanSingleShowAsync(
        RemoteLibraryRoot root,
        string showPath,
        bool preserveScrapedOnline,
        bool forceRestoreNfo,
        CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        await ScanGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var source = Open(root);
            if (source is null) return Failure("远程来源不可用，请检查连接和凭据");
            if (!RemoteLibraryPath.Contains(root.Kind, root.RootPath, showPath))
                return Failure("番剧路径不在刮削库范围内");
            var policy = new RemoteScanPolicy(SettingsStore.Current.Library);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(policy.Timeout);
            var request = new LibraryScanRequest(root.SourceId, root.Kind, root.SourceId, showPath,
                root.Mode, root.Anchors.Split(',', StringSplitOptions.RemoveEmptyEntries),
                MaxDepth: policy.MaxDepth, MaxDirectories: 5000)
                { RemotePolicy = policy };
            var images = new RemoteLibraryArtwork(root, source, AppPaths.LibraryPosterCacheDir, scan: policy);
            var result = await ScanWithPostersAsync(source, request, images, null, timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            if (result.Stopped || result.Errors.Count != 0)
            {
                var reason = result.Errors.Count > 0
                    ? string.Join("、", result.Errors.Select(error => error.Message))
                    : "扫描已停止";
                return Failure(reason);
            }
            if (result.Shows.Count != 1 || !result.Shows[0].Complete)
                return Failure("番剧目录扫描不完整或未发现番剧");
            var scanned = result.Shows[0];
            if (!string.Equals(scanned.ShowPath.TrimEnd('/'), showPath.TrimEnd('/'), StringComparison.Ordinal))
                return Failure("扫描结果与番剧目录不匹配");
            var thumbnailBudget = root.Kind != MediaSourceKind.WebDav ? int.MaxValue :
                SettingsStore.Current.Library.ShowEpisodeThumbnails ? 24 : 0;
            var cached = await images.CacheAsync([scanned], timeout.Token, null, thumbnailBudget, retainReferences: true)
                .ConfigureAwait(false);
            if (cached.Count != 1) return Failure("未发现可播放剧集");
            timeout.Token.ThrowIfCancellationRequested();
            var storedId = SourcesStore.PublishRemoteLibraryShow(root, cached[0], timeout.Token,
                preserveScrapedOnline, forceRestoreNfo);
            if (storedId is null) return Failure("番剧已被屏蔽或索引已变更");
            var episodes = cached[0].Seasons.Sum(season => season.Episodes.Count);
            return new LocalLibraryScanOutcome(false, 1, episodes, 0, result.ScannedDirectories,
                images.Warning is { } warning ? [warning] : [], watch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return Failure("远程扫描超时，已保留原索引"); }
        catch (InvalidOperationException ex)
        {
            AppLog.Warn($"单番剧远程重扫前置校验失败（{ex.GetType().Name}）");
            return Failure("远程库已移除或来源已变更");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"单番剧远程重扫失败: {ex.GetType().Name}");
            return Failure("远程扫描失败，请检查网络、来源权限或磁盘空间");
        }
        finally { ScanGate.Release(); }

        LocalLibraryScanOutcome Failure(string message) =>
            new(false, 0, 0, 0, 0, [message], watch.ElapsedMilliseconds);
    }

    internal static MediaSource? Open(RemoteLibraryRoot root)
    {
        MediaSource? source = null;
        if (root.Kind == MediaSourceKind.WebDav &&
            SourcesStore.GetWebDavSourceCredentials(root.SourceId) is { CredentialUnavailable: false } web)
        {
            var record = web.Record;
            source = new WebDavSource(record.Id, record.DisplayName, record.Address, record.Username, web.Password,
                WebDavHttpTransport.Shared);
        }
        if (root.Kind == MediaSourceKind.Smb &&
            SourcesStore.GetSmbSourceCredentials(root.SourceId) is { CredentialUnavailable: false } smb)
        {
            var record = smb.Record;
            source = new SmbMediaSource(record.Id, record.DisplayName, record.Address, record.Username, smb.Password);
        }
        if (source is null) return null;
        // 先取连接快照，再确认库根仍存在，防止旧根被拿到刚改绑的服务器上访问。
        try
        {
            if (root.RootId is not null && SourcesStore.ListRemoteLibraryRoots().Contains(root)) return source;
        }
        catch { source.Dispose(); throw; }
        source.Dispose();
        return null;
    }

    internal static async Task<LocalLibraryScanOutcome> ScanAndPublishAsync(
        RemoteLibraryRoot root, MediaSource source, string cacheDir, CancellationToken ct, bool incremental = false,
        Action<LibraryScanProgress>? progress = null, RemoteScanPolicy? policy = null)
    {
        policy ??= new RemoteScanPolicy(SettingsStore.Current.Library);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(policy.Timeout);
        var started = Stopwatch.GetTimestamp();
        try
        {
            return await ScanCoreAsync(root, source, cacheDir, timeout.Token, incremental, progress, policy).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            return new(false, 0, 0, 0, 0, ["远程扫描超时，已保留原库"], (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    private static async Task<LibraryScanResult> ScanWithPostersAsync(MediaSource source, LibraryScanRequest request,
        RemoteLibraryArtwork images, LibraryScanReporter? reporter, CancellationToken ct)
    {
        if (reporter is null)
            return await LocalLibraryScanner.ScanAsync(source, request, ct).ConfigureAwait(false);

        ValueTask PreviewAsync(ScannedShow show, CancellationToken token) =>
            images.PreviewPosterAsync(show, reporter, token);

        // SMB 租约及串行扫描不允许并行访问同一个来源。
        if (source.Kind != MediaSourceKind.WebDav || request.RemotePolicy is not { Concurrency: > 1 })
            return await LocalLibraryScanner.ScanAsync(source, request with { PreviewPosterAsync = PreviewAsync },
                ct, reporter).ConfigureAwait(false);

        // 让出至少一个请求位置给元数据。拥塞时略过预取，遍历结束后由正常批量阶段接手。
        var queue = Channel.CreateBounded<ScannedShow>(32);
        ValueTask Enqueue(ScannedShow show, CancellationToken _)
        {
            queue.Writer.TryWrite(show);
            return ValueTask.CompletedTask;
        }
        async Task ConsumeAsync()
        {
            await foreach (var show in queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                await PreviewAsync(show, ct).ConfigureAwait(false);
            }
        }
        var worker = ConsumeAsync();
        try
        {
            return await LocalLibraryScanner.ScanAsync(source, request with { PreviewPosterAsync = Enqueue },
                ct, reporter).ConfigureAwait(false);
        }
        finally
        {
            // 仅等待已开始的下载，队列剩余项改由批量阶段并行读取。释放来源前必须收回预取任务。
            queue.Writer.TryComplete();
            while (queue.Reader.TryRead(out _)) { }
            await worker.ConfigureAwait(false);
        }
    }

    private static async Task<LocalLibraryScanOutcome> ScanCoreAsync(RemoteLibraryRoot root, MediaSource source,
        string cacheDir, CancellationToken ct, bool incremental, Action<LibraryScanProgress>? progress, RemoteScanPolicy policy)
    {
        var watch = Stopwatch.StartNew();
        if (root.Kind is not (MediaSourceKind.WebDav or MediaSourceKind.Smb) || source.Kind != root.Kind)
            throw new ArgumentException("远程来源类型不匹配");
        var request = new LibraryScanRequest(root.SourceId, root.Kind, root.SourceId, root.RootPath,
            root.Mode, root.Anchors.Split(',', StringSplitOptions.RemoveEmptyEntries), MaxDepth: policy.MaxDepth, MaxDirectories: 5000)
            { Increment = incremental ? SourcesStore.ReadLibraryIncrement(root.RootId, ct) : null, RemotePolicy = policy };
        var reporter = progress is null ? null : new LibraryScanReporter(request, progress);
        var thumbnailBudget = root.Kind != MediaSourceKind.WebDav ? int.MaxValue :
            SettingsStore.Current.Library.ShowEpisodeThumbnails ? 24 : 0;
        var images = new RemoteLibraryArtwork(root, source, cacheDir, scan: policy);
        var result = await ScanWithPostersAsync(source, request, images, reporter, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        // 远程扫描器仅输出去重后的固定阶段文案，不拼接路径或异常详情。
        var reason = string.Join("、", result.Errors.Select(error => error.Message));
        var anchors = new List<string>();
        if (!result.Stopped && result.OnlyMetadataErrors)
        {
            // 只追加其他完整节目及经确认的新增集。禁止覆盖旧节目或清理旧索引。
            // 真正的目录、网络、权限错误以及取消和超限均不能进入此分支。
            var known = incremental ? null : SourcesStore.GetKnownShowPaths(root.RootId, ct);
            var additions = result.Shows.Where(show => show.Complete &&
                show.Seasons.Any(season => season.Episodes.Count > 0) &&
                known?.Contains(show.ShowPath.TrimEnd('/')) != true).ToArray();
            var warnings = new List<string> { $"{reason}，已保留原库，仅追加其他完整节目的新内容" };
            var episodes = 0;
            if (additions.Length > 0)
            {
                var cached = await images.CacheAsync(additions, ct, reporter, thumbnailBudget, retainReferences: true)
                    .ConfigureAwait(false);
                SourcesStore.PublishRemoteLibrary(root, cached, ct, incremental: true, anchorIds: anchors);
                episodes = cached.Sum(show => show.Seasons.Sum(season => season.Episodes.Count));
                if (images.Warning is { } message) warnings.Add(message);
            }
            var supplemented = additions.Count(show => show.AppendTo is not null);
            return new(false, additions.Length - supplemented, episodes, 0, result.ScannedDirectories, warnings, watch.ElapsedMilliseconds)
                { AnchorShowIds = anchors, UpdatedShows = supplemented, CanBackfillAfterWarnings = true };
        }
        if (result.Stopped || result.Errors.Count != 0 || result.Shows.Any(show => !show.Complete))
        {
            if (result.Stopped) reason = result.DepthExceeded ? "目录超过最大递归深度，请调高扫描深度" : "远程目录超过扫描上限";
            else if (reason.Length == 0) reason = "远程节目扫描不完整";
            return new(result.Stopped, 0, 0, 0, result.ScannedDirectories,
                [$"{reason}，已保留原库"], watch.ElapsedMilliseconds);
        }
        if (incremental && result.Shows.Count == 0)
            return new(false, 0, 0, 0, result.ScannedDirectories, [], watch.ElapsedMilliseconds);
        if (result.FoundEpisodes == 0)
            return new(false, 0, 0, 0, result.ScannedDirectories, ["未发现可播放剧集，已保留原库"], watch.ElapsedMilliseconds)
                { CanBackfillAfterWarnings = true };
        var shows = await images.CacheAsync(result.Shows, ct, reporter, thumbnailBudget, retainReferences: true)
            .ConfigureAwait(false);
        var removed = SourcesStore.PublishRemoteLibrary(root, shows, ct, incremental, anchors);
        var updated = shows.Count(show => show.AppendTo is not null);
        return new(false, shows.Count - updated, result.FoundEpisodes, removed, result.ScannedDirectories,
            images.Warning is { } warning ? [warning] : [], watch.ElapsedMilliseconds)
            { AnchorShowIds = anchors, UpdatedShows = updated, CanBackfillAfterWarnings = true };
    }
}
