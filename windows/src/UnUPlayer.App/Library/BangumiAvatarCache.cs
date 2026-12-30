using System.Net;
using System.Net.Http;
using UnUPlayer.App.Network;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Library;

/// <summary>Bangumi 头像内存缓存与安全下载：官方图床白名单、禁自动重定向、15 秒超时、256KiB 流式限量、single-flight 去重与有界 TTL 缓存。</summary>
public sealed class BangumiAvatarCache : IDisposable
{
    public const long MaxAvatarBytes = 256L * 1024;
    public const int MaxEntries = 64;
    private static readonly TimeSpan DefaultRequestInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly SemaphoreSlim SharedRequestGate = new(1, 1);
    private static long SharedNextRequestAtTicks;
    private static readonly HashSet<string> SupportedMediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/jpeg",
        "image/png",
        "image/webp",
        "image/gif",
    };

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _userAgent;
    private readonly bool _useSharedGate;
    private readonly int _requestIntervalMs;
    private readonly long _requestTimeoutMs;
    private readonly long _ttlMs;
    private readonly Func<long> _nowMs;
    private readonly int _maxEntries;
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private readonly object _cacheGate = new();
    private readonly Dictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, InflightEntry> _inflight = new(StringComparer.Ordinal);
    private long _nextRequestAtTicks;
    private int _inFlightRequests;
    private int _ownedClientDisposed;
    private int _disposed;

    public BangumiAvatarCache()
        : this(GatewayHttpTransport.CreateClient(), null, null, null, null, MaxEntries, ownsHttpClient: true)
    {
    }

    internal BangumiAvatarCache(HttpClient? httpClient, TimeSpan? minRequestInterval = null)
        : this(httpClient, minRequestInterval, null, null, null, MaxEntries)
    {
    }

    internal BangumiAvatarCache(
        HttpClient? httpClient,
        TimeSpan? minRequestInterval,
        TimeSpan? requestTimeout,
        TimeSpan? cacheTtl,
        Func<long>? nowMs,
        int maxEntries,
        bool ownsHttpClient = false)
    {
        if (maxEntries <= 0) throw new ArgumentOutOfRangeException(nameof(maxEntries));
        if (httpClient is null)
        {
            var handler = CreateDefaultHandler();
            _httpClient = new HttpClient(handler, disposeHandler: true);
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
            _ownsHttpClient = ownsHttpClient;
        }
        _userAgent = $"UnU-Player/{MediaServerClientIdentityProvider.ResolveClientVersion()}";
        _useSharedGate = minRequestInterval is null;
        var interval = minRequestInterval ?? DefaultRequestInterval;
        _requestIntervalMs = (int)Math.Clamp(interval.TotalMilliseconds, 0, 60_000);
        var timeout = requestTimeout ?? DefaultRequestTimeout;
        _requestTimeoutMs = (long)Math.Clamp(timeout.TotalMilliseconds, 1, 120_000);
        var ttl = cacheTtl ?? DefaultTtl;
        _ttlMs = (long)Math.Clamp(ttl.TotalMilliseconds, 0, TimeSpan.FromDays(365).TotalMilliseconds);
        _nowMs = nowMs ?? (() => Environment.TickCount64);
        _maxEntries = maxEntries;
    }

    internal int InFlightRequestCount => Volatile.Read(ref _inFlightRequests);

    internal static HttpClientHandler CreateDefaultHandler() =>
        new()
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };

    public async Task<byte[]?> LoadAsync(string? avatarUrl, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(BangumiAvatarCache));
        ct.ThrowIfCancellationRequested();
        var snapshot = GatewayConnectionPolicy.Snapshot;
        var endpoints = BangumiEndpointPolicy.Current;
        var mappedAvatarUrl = BangumiEndpointPolicy.MapImageUrl(avatarUrl, endpoints, snapshot);
        var url = BangumiAvatarPolicy.Normalize(mappedAvatarUrl, snapshot, endpoints);
        if (url is null) return null;
        InflightEntry entry;
        var owner = false;
        lock (_cacheGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(BangumiAvatarCache));
            }
            var now = _nowMs();
            if (_cache.TryGetValue(url, out var cached))
            {
                if (now < cached.ExpiresAtMs)
                {
                    cached.LastAccessMs = now;
                    return cached.Bytes;
                }
                _cache.Remove(url);
            }
            if (_inflight.TryGetValue(url, out var existing))
            {
                entry = existing;
            }
            else
            {
                entry = new InflightEntry(new CancellationTokenSource());
                _inflight[url] = entry;
                owner = true;
            }
            entry.Waiters++;
        }
        if (owner)
        {
            _ = FetchAndStoreAsync(url, entry, snapshot);
        }
        try
        {
            return await entry.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            ReleaseWaiter(url, entry);
        }
    }

    private void ReleaseWaiter(string url, InflightEntry entry)
    {
        var cancel = false;
        lock (_cacheGate)
        {
            if (entry.Waiters > 0) entry.Waiters--;
            if (entry.Waiters == 0 && !entry.Task.IsCompleted)
            {
                if (_inflight.TryGetValue(url, out var current) && ReferenceEquals(current, entry))
                {
                    _inflight.Remove(url);
                }
                cancel = true;
            }
        }
        if (!cancel) return;
        entry.Cancel();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        List<InflightEntry> entries;
        lock (_cacheGate)
        {
            entries = _inflight.Values.ToList();
            _cache.Clear();
            _inflight.Clear();
        }
        foreach (var entry in entries) entry.Cancel();
        if (Volatile.Read(ref _inFlightRequests) == 0) DisposeOwnedClient();
    }

    private void DisposeOwnedClient()
    {
        if (Interlocked.Exchange(ref _ownedClientDisposed, 1) != 0) return;
        if (_ownsHttpClient) _httpClient.Dispose();
    }

    private async Task FetchAndStoreAsync(string url, InflightEntry entry, GatewayRuntimeSnapshot snapshot)
    {
        try
        {
            byte[]? bytes = null;
            try
            {
                bytes = await FetchAsync(url, entry.Cancellation.Token, snapshot).ConfigureAwait(false);
            }
            catch
            {
                bytes = null;
            }
            lock (_cacheGate)
            {
                if (_inflight.TryGetValue(url, out var current) && ReferenceEquals(current, entry))
                {
                    _inflight.Remove(url);
                }
                if (bytes is not null && Volatile.Read(ref _disposed) == 0)
                {
                    var now = _nowMs();
                    _cache[url] = new CacheEntry(bytes, now + _ttlMs, now);
                    if (_cache.Count > _maxEntries)
                    {
                        var overflow = _cache.Count - _maxEntries;
                        var evicted = _cache
                            .OrderBy(pair => pair.Value.LastAccessMs)
                            .Take(overflow)
                            .Select(pair => pair.Key)
                            .ToList();
                        foreach (var key in evicted) _cache.Remove(key);
                    }
                }
            }
            entry.Completion.TrySetResult(bytes);
        }
        finally
        {
            entry.DisposeCancellation();
        }
    }

    private async Task<byte[]?> FetchAsync(
        string url,
        CancellationToken fetchToken,
        GatewayRuntimeSnapshot snapshot)
    {
        Interlocked.Increment(ref _inFlightRequests);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return null;
            await WaitForRequestSlotAsync(fetchToken).ConfigureAwait(false);
            fetchToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _disposed) != 0) return null;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(fetchToken);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(_requestTimeoutMs));
            using var response = await OnlineImageRequest.SendAsync(_httpClient, new Uri(url), OnlineImageKind.Avatar,
                snapshot, _userAgent, timeoutCts.Token).ConfigureAwait(false);
            if (!OnlineImageRequest.IsComplete(response))
            {
                if (GatewayRetryAfter.ShouldRecord(response))
                {
                    ExtendNextRequestAt(GatewayRetryAfter.ComputeDeadlineTicks(response));
                }
                return null;
            }
            var mediaType = response.Content.Headers.ContentType?.MediaType?.Trim();
            if (string.IsNullOrEmpty(mediaType) || !SupportedMediaTypes.Contains(mediaType)) return null;
            if (response.Content.Headers.ContentLength is long length && (length <= 0 || length > MaxAvatarBytes))
            {
                return null;
            }
            await using var stream = await response.Content
                .ReadAsStreamAsync(timeoutCts.Token)
                .ConfigureAwait(false);
            return await ReadLimitedAsync(stream, maxBytes: MaxAvatarBytes, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }
        finally
        {
            if (Interlocked.Decrement(ref _inFlightRequests) == 0 && Volatile.Read(ref _disposed) != 0)
            {
                DisposeOwnedClient();
            }
        }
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

    private static async Task<byte[]?> ReadLimitedAsync(Stream stream, long maxBytes, CancellationToken ct)
    {
        using var memory = new MemoryStream();
        var buffer = new byte[8 * 1024];
        long total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read <= 0) break;
            total += read;
            if (total > maxBytes) return null;
            memory.Write(buffer, 0, read);
        }
        return total == 0 ? null : memory.ToArray();
    }

    private sealed class InflightEntry
    {
        private readonly object _ctsGate = new();
        private bool _canceling;
        private bool _disposeRequested;
        private bool _ctsDisposed;

        public InflightEntry(CancellationTokenSource cancellation)
        {
            Cancellation = cancellation;
        }

        public CancellationTokenSource Cancellation { get; }
        public TaskCompletionSource<byte[]?> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<byte[]?> Task => Completion.Task;
        public int Waiters { get; set; }

        public void Cancel()
        {
            lock (_ctsGate)
            {
                if (_ctsDisposed || _canceling) return;
                _canceling = true;
            }
            try
            {
                Cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                var disposeNow = false;
                lock (_ctsGate)
                {
                    _canceling = false;
                    if (_disposeRequested && !_ctsDisposed)
                    {
                        _ctsDisposed = true;
                        disposeNow = true;
                    }
                }
                if (disposeNow) Cancellation.Dispose();
            }
        }

        public void DisposeCancellation()
        {
            var disposeNow = false;
            lock (_ctsGate)
            {
                if (_ctsDisposed) return;
                _disposeRequested = true;
                if (!_canceling)
                {
                    _ctsDisposed = true;
                    disposeNow = true;
                }
            }
            if (disposeNow) Cancellation.Dispose();
        }
    }

    private sealed class CacheEntry
    {
        public CacheEntry(byte[] bytes, long expiresAtMs, long lastAccessMs)
        {
            Bytes = bytes;
            ExpiresAtMs = expiresAtMs;
            LastAccessMs = lastAccessMs;
        }

        public byte[] Bytes { get; }
        public long ExpiresAtMs { get; }
        public long LastAccessMs { get; set; }
    }
}
