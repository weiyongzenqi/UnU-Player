using System.Net;
using System.Net.Security;
using System.Text;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.MediaServer;

public enum MediaServerHttpMethod
{
    Get,
    Post,
}

public sealed record MediaServerHttpRequest(
    string Operation,
    MediaServerHttpMethod Method,
    string Url,
    IReadOnlyDictionary<string, string> Headers,
    string? Body = null)
{
    internal string? ApiBaseUrl { get; init; }

    public override string ToString() =>
        $"MediaServerHttpRequest(Operation={Operation}, Method={Method}, Url=<redacted>, Headers=<redacted>, " +
        $"Body={(Body is null ? "null" : "<redacted>")})";
}

public sealed record MediaServerHttpResponse(int StatusCode, string Body)
{
    public override string ToString() => $"MediaServerHttpResponse(StatusCode={StatusCode}, Body=<redacted>)";
}

public interface IMediaServerTransport : IDisposable
{
    Task<MediaServerHttpResponse> ExecuteAsync(MediaServerHttpRequest request, CancellationToken ct = default);

    Task DownloadToFileAsync(
        MediaServerHttpRequest request,
        string destinationPath,
        long maxBytes = MediaServerLimits.DefaultMaxImageBytes,
        CancellationToken ct = default) => throw new NotSupportedException("当前传输不支持文件下载");
}

/// <summary>
/// 媒体服务器专用 HTTP 传输：禁用自动重定向与 Cookie，TLS 校验走系统链并动态读取设置里的降级开关；
/// 每次请求带完整超时（含响应体读取），响应体流式限量读取并在返回/异常时释放连接。
/// </summary>
public sealed class MediaServerHttpTransport : IMediaServerTransport
{
    public const int DefaultMaxResponseBytes = 4 * 1024 * 1024;
    private static readonly object SharedGate = new();
    private static SharedTransport? _shared;
    private static bool _sharedShutdown;

    private readonly HttpClient _client;
    private readonly int _maxResponseBytes;
    private readonly TimeSpan _timeout;
    private int _disposed;

    public MediaServerHttpTransport(
        Func<bool>? allowTlsInsecure = null,
        TimeSpan? timeout = null,
        int maxResponseBytes = DefaultMaxResponseBytes)
    {
        if (maxResponseBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxResponseBytes));
        _maxResponseBytes = maxResponseBytes;
        _timeout = timeout ?? TimeSpan.FromSeconds(30);
        if (_timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ActivityHeadersPropagator = null,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
            AutomaticDecompression = DecompressionMethods.None,
        };
        if (allowTlsInsecure is not null)
        {
            handler.SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = CreateTlsValidationCallback(allowTlsInsecure),
            };
        }
        // 超时由每请求的 linked CTS 覆盖响应头与响应体，避免 ResponseHeadersRead 后无限等待。
        _client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    /// <summary>
    /// 共享传输门面：TLS 开关重置时只轮换内部具体传输，保持适配器/目录源持有的引用稳定；
    /// 重置前已开始的请求在旧连接上正常完成，重置后的新请求使用新连接池与最新 TLS 设置。
    /// </summary>
    public static IMediaServerTransport Shared
    {
        get
        {
            lock (SharedGate)
            {
                if (_sharedShutdown) throw new ObjectDisposedException(nameof(MediaServerHttpTransport));
                return _shared ??= new SharedTransport();
            }
        }
    }

    internal static RemoteCertificateValidationCallback CreateTlsValidationCallback(Func<bool> allowTlsInsecure) =>
        (_, _, _, errors) => allowTlsInsecure() || errors == SslPolicyErrors.None;

    // 地址探测和取样复用同一代连接池，设置切换不打断正在读取的响应体。
    internal static Task<T> WithSharedAsync<T>(Func<MediaServerHttpTransport, Task<T>> block) =>
        ((SharedTransport)Shared).UseAsync(block);

    /// <summary>TLS 降级开关切换后丢弃共享连接池，避免复用降级期间建立的连接。</summary>
    public static void ResetShared()
    {
        lock (SharedGate)
        {
            if (_sharedShutdown) return;
            _shared?.Reset();
        }
    }

    public static void ShutdownShared()
    {
        lock (SharedGate)
        {
            _sharedShutdown = true;
            _shared?.Shutdown();
        }
    }

    public async Task<MediaServerHttpResponse> ExecuteAsync(MediaServerHttpRequest request, CancellationToken ct = default)
    {
        EnsureNotDisposed();
        using var timeoutCts = CreateTimeoutCts(ct);
        try
        {
            using var message = BuildMessage(request);
            using var response = await _client.SendAsync(
                message,
                HttpCompletionOption.ResponseHeadersRead,
                timeoutCts.Token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            var buffer = new byte[8192];
            using var body = new MemoryStream();
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
                if (read <= 0) break;
                if (body.Length + read > _maxResponseBytes)
                {
                    // 非 2xx 响应体超限时仍保留状态码，供调用方执行 401 刷新等逻辑。
                    if (status is < 200 or > 299)
                    {
                        throw new MediaServerHttpException(request.Operation, status);
                    }
                    throw new MediaServerException("媒体服务器响应超过大小上限");
                }
                body.Write(buffer, 0, read);
            }
            return new MediaServerHttpResponse(
                status,
                Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length));
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            throw new MediaServerException("媒体服务器请求超时", ex);
        }
    }

    internal async Task<T> ReadFileAsync<T>(MediaServerHttpRequest request, MediaFileGet.Purpose purpose,
        Func<MediaFileGet.Result, CancellationToken, Task<T>> read, CancellationToken ct)
    {
        EnsureNotDisposed();
        using var timeout = CreateTimeoutCts(ct);
        try
        {
            using var result = await SendFileAsync(request, purpose, timeout.Token).ConfigureAwait(false);
            return await read(result, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MediaServerException("媒体服务器请求超时");
        }
    }

    private async Task<MediaFileGet.Result> SendFileAsync(
        MediaServerHttpRequest request, MediaFileGet.Purpose purpose, CancellationToken ct)
    {
        if (request.Method != MediaServerHttpMethod.Get || request.Body is not null)
            throw new MediaServerException("媒体文件仅支持 GET");
        try
        {
            // 专用客户端无默认头、Cookie、代理认证或自动跳转，所有请求头由每一跳显式创建。
            return await MediaFileGet.SendAsync(_client, _client, request.Url, request.ApiBaseUrl, request.Headers,
                purpose, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            throw new MediaServerException("无法获取媒体文件，请检查连接或重定向地址");
        }
    }

    /// <summary>流式下载到同目录 .part 临时文件并原子替换；超过上限、空响应或失败时清理临时文件。</summary>
    public async Task DownloadToFileAsync(
        MediaServerHttpRequest request,
        string destinationPath,
        long maxBytes = MediaServerLimits.DefaultMaxImageBytes,
        CancellationToken ct = default)
    {
        EnsureNotDisposed();
        if (string.IsNullOrWhiteSpace(destinationPath)) throw new ArgumentException("目标路径不能为空", nameof(destinationPath));
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        var partPath = $"{destinationPath}.{Guid.NewGuid():N}.part";
        using var timeoutCts = CreateTimeoutCts(ct);
        try
        {
            using var result = await SendFileAsync(request, MediaFileGet.Purpose.Download, timeoutCts.Token)
                .ConfigureAwait(false);
            var response = result.Response!;
            var status = (int)response.StatusCode;
            if (status != 200 || response.Content.Headers.Contains("Content-Range"))
            {
                // CDN 的拒绝不能触发源站会话刷新。
                if (result.Anonymous) throw new MediaServerException($"媒体文件下载失败（HTTP {status}）");
                throw new MediaServerHttpException(request.Operation, status);
            }
            var declaredLength = response.Content.Headers.ContentLength;
            if (declaredLength == 0)
            {
                throw new MediaServerEmptyResponseException(request.Operation);
            }
            if (declaredLength is > 0 && declaredLength.Value > maxBytes)
            {
                throw new MediaServerException("媒体服务器响应超过大小上限");
            }
            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            await using (var file = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long total = 0;
                while (true)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
                    if (read <= 0) break;
                    total += read;
                    if (total > maxBytes) throw new MediaServerException("媒体服务器响应超过大小上限");
                    await file.WriteAsync(buffer.AsMemory(0, read), timeoutCts.Token).ConfigureAwait(false);
                }
                if (total == 0) throw new MediaServerEmptyResponseException(request.Operation);
                await file.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            timeoutCts.Token.ThrowIfCancellationRequested();
            File.Move(partPath, destinationPath, overwrite: true);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            CleanupPart(partPath);
            throw new MediaServerException("媒体服务器请求超时", ex);
        }
        catch
        {
            CleanupPart(partPath);
            throw;
        }
    }

    private static void CleanupPart(string partPath)
    {
        try
        {
            if (File.Exists(partPath)) File.Delete(partPath);
        }
        catch
        {
            // 忽略清理失败。
        }
    }

    private CancellationTokenSource CreateTimeoutCts(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_timeout);
        return cts;
    }

    private HttpRequestMessage BuildMessage(MediaServerHttpRequest request)
    {
        var message = new HttpRequestMessage
        {
            RequestUri = new Uri(request.Url, UriKind.Absolute),
            Method = request.Method == MediaServerHttpMethod.Get ? HttpMethod.Get : HttpMethod.Post,
        };
        try
        {
            if (request.Body is not null)
            {
                message.Content = new StringContent(request.Body, Encoding.UTF8, "application/json");
            }
            foreach (var (name, value) in request.Headers)
            {
                if (message.Content is not null &&
                    name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    message.Content.Headers.Remove(name);
                    message.Content.Headers.TryAddWithoutValidation(name, value);
                    continue;
                }
                if (!message.Headers.TryAddWithoutValidation(name, value))
                {
                    message.Content ??= new ByteArrayContent([]);
                    message.Content.Headers.TryAddWithoutValidation(name, value);
                }
            }
            return message;
        }
        catch
        {
            message.Dispose();
            throw;
        }
    }

    private void EnsureNotDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(MediaServerHttpTransport));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _client.Dispose();
    }

    private sealed class SharedTransport : IMediaServerTransport
    {
        private readonly object _gate = new();
        private Generation? _current;
        private bool _shutdown;

        internal async Task<T> UseAsync<T>(Func<MediaServerHttpTransport, Task<T>> block)
        {
            var generation = Acquire();
            try { return await block(generation.Transport).ConfigureAwait(false); }
            finally { Release(generation); }
        }

        public async Task<MediaServerHttpResponse> ExecuteAsync(MediaServerHttpRequest request, CancellationToken ct = default)
        {
            var generation = Acquire();
            try
            {
                return await generation.Transport.ExecuteAsync(request, ct).ConfigureAwait(false);
            }
            finally
            {
                Release(generation);
            }
        }

        public async Task DownloadToFileAsync(
            MediaServerHttpRequest request,
            string destinationPath,
            long maxBytes = MediaServerLimits.DefaultMaxImageBytes,
            CancellationToken ct = default)
        {
            var generation = Acquire();
            try
            {
                await generation.Transport.DownloadToFileAsync(request, destinationPath, maxBytes, ct).ConfigureAwait(false);
            }
            finally
            {
                Release(generation);
            }
        }

        public void Reset()
        {
            Generation? toDispose;
            lock (_gate)
            {
                if (_shutdown) return;
                toDispose = RetireCurrentLocked();
            }
            toDispose?.Transport.Dispose();
        }

        public void Shutdown()
        {
            Generation? toDispose;
            lock (_gate)
            {
                _shutdown = true;
                toDispose = RetireCurrentLocked();
            }
            toDispose?.Transport.Dispose();
        }

        public void Dispose()
        {
            // 共享门面由静态生命周期管理，仅 ShutdownShared 释放内部传输。
        }

        private Generation Acquire()
        {
            lock (_gate)
            {
                if (_shutdown) throw new ObjectDisposedException(nameof(MediaServerHttpTransport));
                _current ??= new Generation();
                _current.Active++;
                return _current;
            }
        }

        private void Release(Generation generation)
        {
            var dispose = false;
            lock (_gate)
            {
                generation.Active--;
                if (generation.Retired && generation.Active == 0 && !generation.Disposed)
                {
                    generation.Disposed = true;
                    dispose = true;
                }
            }
            if (dispose) generation.Transport.Dispose();
        }

        private Generation? RetireCurrentLocked()
        {
            var current = _current;
            _current = null;
            if (current is null) return null;
            current.Retired = true;
            if (current.Active > 0) return null;
            current.Disposed = true;
            return current;
        }

        private sealed class Generation
        {
            public Generation()
            {
                Transport = new MediaServerHttpTransport(() => SettingsStore.Current.Network.AllowTlsInsecure);
            }

            public MediaServerHttpTransport Transport { get; }
            public int Active;
            public bool Retired;
            public bool Disposed;
        }
    }
}
