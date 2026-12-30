using UnUPlayer.App.Media;

namespace UnUPlayer.App.MediaServer;

/// <summary>媒体服务器资源与本地缓存的默认上限。</summary>
public static class MediaServerLimits
{
    public const long DefaultMaxImageBytes = 16 * 1024 * 1024;
}

/// <summary>媒体服务器目录源抽象：库/分页条目/条目详情/图片与播放计划，独立于 WebDAV 文件夹型 MediaSource。</summary>
public interface MediaCatalogSource : IDisposable
{
    MediaSourceKind Kind { get; }
    string DisplayName { get; }

    Task<MediaServerPublicInfo> TestConnectionAsync(CancellationToken ct = default);
    Task<IReadOnlyList<MediaServerLibrary>> ListLibrariesAsync(CancellationToken ct = default);
    Task<MediaServerPage<MediaServerItem>> ListItemsAsync(MediaServerItemsQuery query, CancellationToken ct = default);
    Task<MediaServerItemDetail> GetItemDetailAsync(string itemId, CancellationToken ct = default);

    MediaServerImageReference ImageReference(
        string itemId,
        MediaServerImageType imageType = MediaServerImageType.Primary,
        int? imageIndex = null,
        string? imageTag = null,
        int? maxWidth = null,
        int? maxHeight = null);

    Task<bool> DownloadImageAsync(
        MediaServerImageReference reference,
        string destinationPath,
        long maxBytes = MediaServerLimits.DefaultMaxImageBytes,
        CancellationToken ct = default);

    Task<MediaServerPlaybackPlan> PreparePlaybackAsync(MediaServerPlaybackRequest request, CancellationToken ct = default);
}

/// <summary>
/// 已保存媒体服务器连接的目录源：懒加载会话（匿名探测复核身份后释放 token），
/// 401 时丢弃缓存会话并重建一次，图片请求按引用缓存键校验并用有界下载写入目标路径。
/// </summary>
public sealed class StoredMediaServerCatalogSource : MediaCatalogSource
{
    private readonly MediaServerConnectionSummary _connection;
    private readonly MediaServerConnectionService _service;
    private readonly MediaServerApi _api;
    private readonly IMediaServerTransport _transport;
    private readonly Func<bool> _shouldBuildDanmakuHint;
    private readonly TimeSpan _danmakuHintTimeout;
    private readonly SemaphoreSlim _sessionMutex = new(1, 1);
    private MediaServerSession? _session;
    private int _disposed;

    public StoredMediaServerCatalogSource(
        MediaServerConnectionSummary connection,
        MediaServerConnectionService service,
        MediaServerApi api,
        IMediaServerTransport transport,
        Func<bool>? shouldBuildDanmakuHint = null,
        TimeSpan? danmakuHintTimeout = null)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        if (_api.Vendor != _connection.Vendor) throw new ArgumentException("媒体服务器 API 类型不匹配", nameof(api));
        _shouldBuildDanmakuHint = shouldBuildDanmakuHint ?? (() => true);
        _danmakuHintTimeout = danmakuHintTimeout ?? TimeSpan.FromMilliseconds(1200);
        if (_danmakuHintTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(danmakuHintTimeout));
        }
    }

    public MediaSourceKind Kind => _connection.Vendor.SourceKind();

    public string DisplayName => _connection.Name;

    public async Task<MediaServerPublicInfo> TestConnectionAsync(CancellationToken ct = default)
    {
        EnsureNotDisposed();
        var publicInfo = await _api.GetPublicInfoAsync(
            _connection.BaseUrl,
            IsHttp(_connection.BaseUrl),
            ct).ConfigureAwait(false);
        if (publicInfo.Vendor != _connection.Vendor ||
            !string.Equals(publicInfo.ServerId, _connection.ServerId, StringComparison.Ordinal) ||
            !MediaServerUrlPolicy.BaseUrlsMatch(publicInfo.ApiBaseUrl, _connection.BaseUrl, _connection.Vendor))
        {
            throw new MediaServerException("媒体服务器身份与保存记录不匹配");
        }
        var session = await EnsureSessionAsync(ct).ConfigureAwait(false);
        return publicInfo with { Version = session.ServerVersion ?? publicInfo.Version };
    }

    public Task<IReadOnlyList<MediaServerLibrary>> ListLibrariesAsync(CancellationToken ct = default) =>
        WithSessionRetryAsync((api, session, token) => api.ListLibrariesAsync(session, token), ct);

    public Task<MediaServerPage<MediaServerItem>> ListItemsAsync(MediaServerItemsQuery query, CancellationToken ct = default)
    {
        query.Validate();
        return WithSessionRetryAsync((api, session, token) => api.ListItemsAsync(session, query, token), ct);
    }

    public Task<MediaServerItemDetail> GetItemDetailAsync(string itemId, CancellationToken ct = default) =>
        WithSessionRetryAsync((api, session, token) => api.GetItemDetailAsync(session, itemId, token), ct);

    public MediaServerImageReference ImageReference(
        string itemId,
        MediaServerImageType imageType = MediaServerImageType.Primary,
        int? imageIndex = null,
        string? imageTag = null,
        int? maxWidth = null,
        int? maxHeight = null) =>
        MediaServerResources.BuildImageReference(
            _connection.Vendor,
            _connection.ServerId,
            itemId,
            imageType,
            imageIndex,
            imageTag,
            maxWidth,
            maxHeight);

    public async Task<bool> DownloadImageAsync(
        MediaServerImageReference reference,
        string destinationPath,
        long maxBytes = MediaServerLimits.DefaultMaxImageBytes,
        CancellationToken ct = default)
    {
        EnsureNotDisposed();
        ArgumentNullException.ThrowIfNull(reference);
        var expected = ImageReference(
            reference.ItemId,
            reference.ImageType,
            reference.ImageIndex,
            reference.ImageTag,
            reference.MaxWidth,
            reference.MaxHeight);
        if (reference != expected) throw new ArgumentException("图片引用不属于当前媒体服务器", nameof(reference));
        if (string.IsNullOrWhiteSpace(destinationPath)) throw new ArgumentException("目标路径不能为空", nameof(destinationPath));
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));

        var session = await EnsureSessionAsync(ct).ConfigureAwait(false);
        try
        {
            return await DownloadImageOnceAsync(session, reference, destinationPath, maxBytes, ct).ConfigureAwait(false);
        }
        catch (MediaServerHttpException ex) when (ex.StatusCode == MediaServerSessionReporter.UnauthorizedStatus)
        {
            await ClearSessionIfSameAsync(session, ct).ConfigureAwait(false);
            var refreshed = await EnsureSessionAsync(ct).ConfigureAwait(false);
            return await DownloadImageOnceAsync(refreshed, reference, destinationPath, maxBytes, ct).ConfigureAwait(false);
        }
    }

    private async Task<bool> DownloadImageOnceAsync(
        MediaServerSession session,
        MediaServerImageReference reference,
        string destinationPath,
        long maxBytes,
        CancellationToken ct)
    {
        EnsureNotDisposed();
        var request = BuildImageRequest(session, reference);
        try
        {
            await _transport.DownloadToFileAsync(request, destinationPath, maxBytes, ct).ConfigureAwait(false);
            return true;
        }
        catch (MediaServerEmptyResponseException)
        {
            // 空图片响应不发布缓存文件，由调用方视为下载失败并可重试。
            return false;
        }
    }

    public async Task<MediaServerPlaybackPlan> PreparePlaybackAsync(
        MediaServerPlaybackRequest request,
        CancellationToken ct = default)
    {
        request.Validate();
        var plan = await WithSessionRetryAsync(
            (api, session, token) => api.PreparePlaybackAsync(session, request, token),
            ct).ConfigureAwait(false);
        if (!_shouldBuildDanmakuHint()) return plan;
        // 弹幕提示获取失败（含 detail 401/网络/解析/超时）静默降级为 null，
        // 不重跑 PreparePlayback，避免生成新的 PlaySessionId 或破坏播放计划。
        var hint = await TryBuildDanmakuHintAsync(request.ItemId, ct).ConfigureAwait(false);
        return hint is null ? plan : plan with { DanmakuHint = hint };
    }

    private async Task<MediaServerDanmakuHint?> TryBuildDanmakuHintAsync(string itemId, CancellationToken ct)
    {
        // detail 请求独立短超时，避免慢/挂起的 detail 接口无限期拖住播放计划返回。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_danmakuHintTimeout);
        var token = timeout.Token;
        try
        {
            var session = await EnsureSessionAsync(token).ConfigureAwait(false);
            return await MediaServerDanmakuHintBuilder.TryBuildAsync(_api, session, itemId, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        // SemaphoreSlim 无内核句柄，不 Dispose 以允许并发在途请求安全退出；
        // 释放缓存会话后，新的调用会在 EnsureSessionAsync/EnsureNotDisposed 立即失败。
        Interlocked.Exchange(ref _session, null);
    }

    private MediaServerHttpRequest BuildImageRequest(MediaServerSession session, MediaServerImageReference reference)
    {
        var request = _api.ImageRequest(
            session,
            reference.ItemId,
            reference.ImageType,
            reference.ImageIndex,
            reference.ImageTag,
            reference.MaxWidth,
            reference.MaxHeight);
        if (!string.Equals(request.CacheKey, reference.CacheKey, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("媒体服务器图片缓存键不一致");
        }
        return new MediaServerHttpRequest(
            "media-server.image",
            MediaServerHttpMethod.Get,
            request.Url,
            request.Headers) { ApiBaseUrl = session.ApiBaseUrl };
    }

    private async Task<T> WithSessionRetryAsync<T>(
        Func<MediaServerApi, MediaServerSession, CancellationToken, Task<T>> block,
        CancellationToken ct)
    {
        EnsureNotDisposed();
        var first = await EnsureSessionAsync(ct).ConfigureAwait(false);
        try
        {
            return await block(_api, first, ct).ConfigureAwait(false);
        }
        catch (MediaServerHttpException ex) when (ex.StatusCode == MediaServerSessionReporter.UnauthorizedStatus)
        {
            await ClearSessionIfSameAsync(first, ct).ConfigureAwait(false);
            var second = await EnsureSessionAsync(ct).ConfigureAwait(false);
            return await block(_api, second, ct).ConfigureAwait(false);
        }
    }

    private async Task<MediaServerSession> EnsureSessionAsync(CancellationToken ct)
    {
        var cached = Volatile.Read(ref _session);
        if (cached is not null)
        {
            EnsureNotDisposed();
            return cached;
        }
        await _sessionMutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureNotDisposed();
            // 等待锁时，其他封面请求可能已经完成了鉴权。
            if (_session is { } initialized) return initialized;
            var created = await _service.CreateSessionAsync(_connection.Id, ct).ConfigureAwait(false);
            if (created.Vendor != _connection.Vendor || created.ServerId != _connection.ServerId ||
                created.UserId != _connection.UserId || created.ConnectionId != _connection.Id ||
                !MediaServerUrlPolicy.BaseUrlsMatch(created.ApiBaseUrl, _connection.BaseUrl, created.Vendor))
                throw new MediaServerException("媒体服务器配置已变更，请重新打开");
            if (Volatile.Read(ref _disposed) != 0) return created;
            var session = _session ??= created;
            if (Volatile.Read(ref _disposed) != 0)
            {
                Interlocked.CompareExchange(ref _session, null, session);
            }
            return session;
        }
        finally
        {
            _sessionMutex.Release();
        }
    }

    private async Task ClearSessionIfSameAsync(MediaServerSession failed, CancellationToken ct)
    {
        await _sessionMutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(_session, failed)) _session = null;
        }
        finally
        {
            _sessionMutex.Release();
        }
    }

    private void EnsureNotDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(StoredMediaServerCatalogSource));
    }

    private static bool IsHttp(string baseUrl) =>
        baseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
}
