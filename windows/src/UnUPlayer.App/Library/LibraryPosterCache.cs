using System.Net;
using System.Net.Http;
using UnUPlayer.App.Network;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Library;

/// <summary>
/// 番剧海报与 TMDB 图片本地缓存：只下载 http/https 图片，禁止自动重定向、限制 8MiB 与 15 秒超时，
/// 先写同目录 .part 临时文件后原子替换；文件名仅由条目 Id/TMDB 图片键与受支持的图片扩展名决定。
/// </summary>
public sealed class LibraryPosterCache : IDisposable
{
    public const long MaxPosterBytes = 8L * 1024 * 1024;
    private const long MaxResponseBytes = MaxPosterBytes;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultRequestInterval = TimeSpan.FromMilliseconds(100);
    internal static readonly string[] KnownExtensions = ["jpg", "png", "webp"];
    private static readonly SemaphoreSlim SharedRequestGate = new(1, 1);
    private static long SharedNextRequestAtTicks;

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _cacheDir;
    private readonly PosterCacheDirectory _directory;
    private readonly Func<long> _getCacheLimit;
    private readonly string _userAgent;
    private readonly bool _useSharedGate;
    private readonly int _requestIntervalMs;
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private long _nextRequestAtTicks;
    private readonly CancellationTokenSource _disposeCts = new();
    private int _inFlight;
    private int _ownedClientDisposed;
    private int _disposed;

    public LibraryPosterCache(
        string cacheDir,
        HttpClient? httpClient = null,
        TimeSpan? minRequestInterval = null)
        : this(cacheDir, httpClient, minRequestInterval, static () => SettingsStore.Current.Library.PosterCacheMiB * 1024L * 1024)
    {
    }

    internal LibraryPosterCache(string cacheDir, HttpClient? httpClient, TimeSpan? minRequestInterval, long maxCacheBytes)
        : this(cacheDir, httpClient, minRequestInterval, FixedLimit(maxCacheBytes))
    {
    }

    private static Func<long> FixedLimit(long maxCacheBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCacheBytes);
        return () => maxCacheBytes;
    }

    internal LibraryPosterCache(string cacheDir, HttpClient? httpClient, TimeSpan? minRequestInterval, Func<long> getCacheLimit)
    {
        _getCacheLimit = getCacheLimit;
        var normalized = (cacheDir ?? string.Empty).Trim();
        if (normalized.Length == 0) throw new ArgumentException("海报缓存目录不能为空", nameof(cacheDir));
        if (normalized.Any(char.IsControl)) throw new ArgumentException("海报缓存目录包含非法字符", nameof(cacheDir));
        _cacheDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(normalized));
        _directory = PosterCacheDirectory.For(_cacheDir);
        _useSharedGate = minRequestInterval is null;
        var interval = minRequestInterval ?? DefaultRequestInterval;
        _requestIntervalMs = (int)Math.Clamp(interval.TotalMilliseconds, 0, 60_000);
        if (httpClient is null)
        {
            _httpClient = GatewayHttpTransport.CreateClient();
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        _userAgent = $"UnU-Player/{MediaServerClientIdentityProvider.ResolveClientVersion()}";
    }

    public async Task<LibraryPosterDownloadResult> DownloadAsync(
        long subjectId,
        string? posterUrl,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(LibraryPosterCache));
        if (subjectId <= 0) throw new ArgumentOutOfRangeException(nameof(subjectId));
        var snapshot = GatewayConnectionPolicy.Snapshot;
        var endpoints = BangumiEndpointPolicy.Current;
        var mappedPosterUrl = BangumiEndpointPolicy.MapImageUrl(posterUrl, endpoints, snapshot);
        if (!TryNormalizePosterUrl(mappedPosterUrl, out var uri))
        {
            return new LibraryPosterDownloadResult(null, false, "海报地址无效");
        }
        return await DownloadToCacheAsync($"bangumi-{subjectId}", uri, snapshot, ct).ConfigureAwait(false);
    }

    /// <summary>下载 TMDB TV 海报到缓存目录（文件名 tmdb-&lt;id&gt;-poster.[ext]）。</summary>
    public Task<LibraryPosterDownloadResult> DownloadTmdbPosterAsync(
        long tmdbId,
        string? posterUrl,
        CancellationToken ct = default) =>
        DownloadTmdbImageAsync(tmdbId, "poster", posterUrl, ct);

    /// <summary>下载 TMDB TV 宽幅头图到缓存目录（文件名 tmdb-&lt;id&gt;-backdrop.[ext]）。</summary>
    public Task<LibraryPosterDownloadResult> DownloadTmdbBackdropAsync(
        long tmdbId,
        string? backdropUrl,
        CancellationToken ct = default) =>
        DownloadTmdbImageAsync(tmdbId, "backdrop", backdropUrl, ct);

    /// <summary>下载 TMDB 季海报到缓存目录（文件名 tmdb-&lt;id&gt;-s&lt;season&gt;.[ext]）。</summary>
    public Task<LibraryPosterDownloadResult> DownloadTmdbSeasonPosterAsync(
        long tmdbId,
        int seasonNumber,
        string? posterUrl,
        CancellationToken ct = default)
    {
        if (seasonNumber is < 0 or > 99) throw new ArgumentOutOfRangeException(nameof(seasonNumber));
        return DownloadTmdbImageAsync(tmdbId, $"s{seasonNumber}", posterUrl, ct);
    }

    /// <summary>下载 TMDB 单集剧照到缓存目录（文件名 tmdb-&lt;id&gt;-s&lt;season&gt;e&lt;episode&gt;.[ext]）。</summary>
    public Task<LibraryPosterDownloadResult> DownloadTmdbEpisodeStillAsync(
        long tmdbId,
        int seasonNumber,
        int episodeNumber,
        string? stillUrl,
        CancellationToken ct = default)
    {
        if (seasonNumber is < 0 or > 99) throw new ArgumentOutOfRangeException(nameof(seasonNumber));
        if (episodeNumber is < 0 or > 99_999) throw new ArgumentOutOfRangeException(nameof(episodeNumber));
        return DownloadTmdbImageAsync(tmdbId, $"s{seasonNumber}e{episodeNumber}", stillUrl, ct);
    }

    private async Task<LibraryPosterDownloadResult> DownloadTmdbImageAsync(
        long tmdbId,
        string imageKey,
        string? imageUrl,
        CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(LibraryPosterCache));
        if (tmdbId is <= 0 or > 10_000_000_000) throw new ArgumentOutOfRangeException(nameof(tmdbId));
        var snapshot = GatewayConnectionPolicy.Snapshot;
        if (!TryNormalizePosterUrl(imageUrl, out var uri))
        {
            return new LibraryPosterDownloadResult(null, false, "海报地址无效");
        }
        return await DownloadToCacheAsync($"tmdb-{tmdbId}-{imageKey}", uri, snapshot, ct).ConfigureAwait(false);
    }

    private async Task<LibraryPosterDownloadResult> DownloadToCacheAsync(
        string fileKey,
        Uri uri,
        GatewayRuntimeSnapshot snapshot,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        try
        {
            return await _directory.JoinAsync(fileKey, uri.AbsoluteUri, snapshot.Version,
                flight => TransferAsync(flight, uri, snapshot), waiting.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && _disposeCts.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(LibraryPosterCache));
        }
    }

    private async Task<LibraryPosterDownloadResult> TransferAsync(
        PosterCacheDirectory.Flight flight, Uri uri, GatewayRuntimeSnapshot snapshot)
    {
        // 首个调用方释放实例后，其余等待者仍可借用正在传输的客户端。
        Interlocked.Increment(ref _inFlight);
        string? tempPath = null;
        var fileKey = flight.Key;
        try
        {
            if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(LibraryPosterCache));
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(flight.Token);
            timeoutCts.CancelAfter(RequestTimeout);
            timeoutCts.Token.ThrowIfCancellationRequested();
            await WaitForRequestSlotAsync(timeoutCts.Token).ConfigureAwait(false);
            using var response = await OnlineImageRequest.SendAsync(_httpClient, uri, OnlineImageKind.Poster,
                snapshot, _userAgent, timeoutCts.Token).ConfigureAwait(false);
            flight.Token.ThrowIfCancellationRequested();
            if (!OnlineImageRequest.IsComplete(response))
            {
                if (GatewayRetryAfter.ShouldRecord(response))
                {
                    ExtendNextRequestAt(GatewayRetryAfter.ComputeDeadlineTicks(response));
                }
                return new LibraryPosterDownloadResult(
                    null,
                    false,
                    $"海报下载失败: HTTP {(int)response.StatusCode}");
            }
            var contentType = response.Content.Headers.ContentType?.MediaType?.Trim().ToLowerInvariant();
            var extension = ExtensionForContentType(contentType);
            if (extension is null)
            {
                return new LibraryPosterDownloadResult(null, false, "海报格式不支持");
            }
            if (response.Content.Headers.ContentLength is long length)
            {
                if (length > MaxResponseBytes)
                {
                    return new LibraryPosterDownloadResult(null, false, "海报大小超出限制");
                }
                if (length == 0)
                {
                    return new LibraryPosterDownloadResult(null, false, "海报内容为空");
                }
            }
            PosterCacheDirectory.EnsureSafeDirectory(_cacheDir, create: true);
            var destination = Path.Combine(_cacheDir, $"{fileKey}.{extension}");
            tempPath = Path.Combine(_cacheDir, $"{fileKey}.{Guid.NewGuid():N}.part");
            long total = 0;
            await using (var stream = await response.Content
                .ReadAsStreamAsync(timeoutCts.Token)
                .ConfigureAwait(false))
            await using (var file = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                16 * 1024,
                FileOptions.Asynchronous))
            {
                var buffer = new byte[16 * 1024];
                while (true)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
                    if (read <= 0) break;
                    total += read;
                    if (total > MaxResponseBytes)
                    {
                        return new LibraryPosterDownloadResult(null, false, "海报大小超出限制");
                    }
                    await file.WriteAsync(buffer.AsMemory(0, read), timeoutCts.Token).ConfigureAwait(false);
                }
                await file.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            if (total <= 0)
            {
                return new LibraryPosterDownloadResult(null, false, "海报内容为空");
            }
            _directory.Publish(flight, tempPath, destination, total, _getCacheLimit, timeoutCts.Token);
            tempPath = null;
            return new LibraryPosterDownloadResult(destination, true, null);
        }
        catch (OperationCanceledException) when (flight.Token.IsCancellationRequested)
        {
            return new LibraryPosterDownloadResult(null, false, "海报请求已失效");
        }
        catch (OperationCanceledException)
        {
            return new LibraryPosterDownloadResult(null, false, "海报下载超时");
        }
        catch (HttpRequestException)
        {
            return new LibraryPosterDownloadResult(null, false, "海报下载失败");
        }
        catch (IOException)
        {
            return new LibraryPosterDownloadResult(null, false, "海报保存失败");
        }
        catch (UnauthorizedAccessException)
        {
            return new LibraryPosterDownloadResult(null, false, "海报保存失败");
        }
        finally
        {
            if (tempPath is not null)
            {
                try
                {
                    PosterCacheDirectory.EnsureSafeDirectory(_cacheDir);
                    PosterCacheDirectory.TryDeleteRegularFile(tempPath);
                }
                catch
                {
                    // 临时文件清理失败不覆盖主错误。
                }
            }
            if (Interlocked.Decrement(ref _inFlight) == 0 && Volatile.Read(ref _disposed) != 0)
            {
                DisposeOwnedClient();
            }
        }
    }

    /// <summary>查找已缓存的海报文件（时间表复用同一 Bangumi 海报缓存目录，避免重复下载）。</summary>
    public static string? TryGetCachedPath(string cacheDir, long subjectId) =>
        subjectId > 0 ? FindCachedPath(cacheDir, $"bangumi-{subjectId}") : null;

    internal static string? TryGetCachedTmdbPath(
        string cacheDir, long tmdbId, bool backdrop = false, int? seasonNumber = null)
    {
        if (tmdbId is <= 0 or > 10_000_000_000 || seasonNumber is < 0 or > 99 ||
            (backdrop && seasonNumber.HasValue)) return null;
        var suffix = backdrop ? "backdrop" : seasonNumber.HasValue ? $"s{seasonNumber}" : "poster";
        return FindCachedPath(cacheDir, $"tmdb-{tmdbId}-{suffix}");
    }

    internal static string? TryGetCachedTmdbEpisodeStillPath(
        string cacheDir, long tmdbId, int seasonNumber, int episodeNumber)
    {
        if (tmdbId is <= 0 or > 10_000_000_000 || seasonNumber is < 0 or > 99 ||
            episodeNumber is < 0 or > 99_999) return null;
        return FindCachedPath(cacheDir, $"tmdb-{tmdbId}-s{seasonNumber}e{episodeNumber}");
    }

    private static string? FindCachedPath(string cacheDir, string fileKey)
    {
        if (string.IsNullOrWhiteSpace(cacheDir) || cacheDir.Any(char.IsControl)) return null;
        string normalized;
        try
        {
            normalized = Path.GetFullPath(cacheDir.Trim());
            PosterCacheDirectory.EnsureSafeDirectory(normalized);
        }
        catch
        {
            return null;
        }
        // 旧扩展名可能仍被解码器占用，不能依赖发布后立即删除成功。
        string? newest = null;
        var lastWrite = DateTime.MinValue;
        foreach (var extension in KnownExtensions)
        {
            var path = Path.Combine(normalized, $"{fileKey}.{extension}");
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    info.Length is <= 0 or > MaxPosterBytes) continue;
                if (newest is null || info.LastWriteTimeUtc > lastWrite)
                {
                    lastWrite = info.LastWriteTimeUtc;
                    newest = path;
                }
            }
            catch
            {
                // 单个扩展路径不可访问时继续检查其余扩展名。
            }
        }
        return newest;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        if (Volatile.Read(ref _inFlight) == 0) DisposeOwnedClient();
    }

    private void DisposeOwnedClient()
    {
        if (Interlocked.Exchange(ref _ownedClientDisposed, 1) != 0) return;
        if (_ownsHttpClient) _httpClient.Dispose();
    }

    private async Task WaitForRequestSlotAsync(CancellationToken ct)
    {
        if (_requestIntervalMs <= 0) return;
        var gate = _useSharedGate ? SharedRequestGate : _requestGate;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            while (true)
            {
                var now = Environment.TickCount64;
                var next = _useSharedGate
                    ? Volatile.Read(ref SharedNextRequestAtTicks)
                    : Interlocked.Read(ref _nextRequestAtTicks);
                var wait = next - now;
                if (wait > 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(wait), ct).ConfigureAwait(false);
                    continue;
                }
                ExtendNextRequestAt(now + _requestIntervalMs);
                break;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private void ExtendNextRequestAt(long deadline)
    {
        if (_useSharedGate)
        {
            var current = Volatile.Read(ref SharedNextRequestAtTicks);
            while (deadline > current)
            {
                var previous = Interlocked.CompareExchange(ref SharedNextRequestAtTicks, deadline, current);
                if (previous == current) break;
                current = previous;
            }
        }
        else
        {
            var current = Interlocked.Read(ref _nextRequestAtTicks);
            while (deadline > current)
            {
                var previous = Interlocked.CompareExchange(ref _nextRequestAtTicks, deadline, current);
                if (previous == current) break;
                current = previous;
            }
        }
    }

    private static string? ExtensionForContentType(string? contentType) => contentType switch
    {
        "image/jpeg" or "image/jpg" => "jpg",
        "image/png" => "png",
        "image/webp" => "webp",
        _ => null,
    };

    private static bool TryNormalizePosterUrl(string? value, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var parsed)) return false;
        if ((parsed.Scheme != Uri.UriSchemeHttps && parsed.Scheme != Uri.UriSchemeHttp) ||
            !string.IsNullOrEmpty(parsed.UserInfo))
        {
            return false;
        }
        uri = parsed;
        return true;
    }
}
