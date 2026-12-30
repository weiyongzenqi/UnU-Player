using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace UnUPlayer.App.Network;

/// <summary>
/// 网关 HTTP 传输：按运行期快照动态选择网关连接处理器（手动优选 IP 时绕过系统代理/DNS，
/// 全部失败不回退系统 DNS）或默认处理器（外链图片等仍走系统 DNS/代理）。
/// 配置切换时旧网关处理器退休，并在响应体消费完成或响应释放后回收，避免连接池累积。
/// </summary>
internal static class GatewayHttpTransport
{
    private static readonly TimeSpan PreferredIpConnectTimeout = TimeSpan.FromSeconds(3);

    public static HttpClient CreateClient() => CreateClientCore(null, null);

    internal static HttpClient CreateClient(GatewayRuntimeSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return CreateClientCore(snapshot, null);
    }

    internal static GatewayDynamicHandler CreateDynamicHandler(GatewayRuntimeSnapshot? fixedSnapshot = null) =>
        new(fixedSnapshot);

    internal static GatewayDynamicHandler CreateDynamicHandler(Func<GatewayRuntimeSnapshot> snapshotProvider)
    {
        ArgumentNullException.ThrowIfNull(snapshotProvider);
        return new GatewayDynamicHandler(null, snapshotProvider);
    }

    private static HttpClient CreateClientCore(
        GatewayRuntimeSnapshot? fixedSnapshot,
        Func<GatewayRuntimeSnapshot>? snapshotProvider) =>
        new(new GatewayDynamicHandler(fixedSnapshot, snapshotProvider), disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

    internal static SocketsHttpHandler CreateGatewayHandler(GatewayConnectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var handler = CreateBaseHandler();
        var addresses = ParsePreferredIps(options.PreferredIps);
        if (addresses.Count > 0)
        {
            handler.UseProxy = false;
            handler.ConnectCallback = (context, ct) => ConnectPreferredAsync(addresses, context.DnsEndPoint, ct);
        }
        return handler;
    }

    internal static SocketsHttpHandler CreateDefaultHandler() => CreateBaseHandler();

    internal static IReadOnlyList<IPAddress> ParsePreferredIps(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        var result = new List<IPAddress>();
        foreach (var token in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (IPAddress.TryParse(token, out var address)) result.Add(address);
        }
        return result;
    }

    internal static async ValueTask<Stream> ConnectPreferredAsync(
        IReadOnlyList<IPAddress> addresses,
        DnsEndPoint endpoint,
        CancellationToken ct,
        TimeSpan? perAddressTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        ArgumentNullException.ThrowIfNull(endpoint);
        var attemptTimeout = perAddressTimeout is { } custom && custom > TimeSpan.Zero
            ? custom
            : PreferredIpConnectTimeout;
        Exception? last = null;
        foreach (var address in addresses)
        {
            ct.ThrowIfCancellationRequested();
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attemptCts.CancelAfter(attemptTimeout);
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true,
            };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), attemptCts.Token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                socket.Dispose();
                throw;
            }
            catch (OperationCanceledException ex)
            {
                socket.Dispose();
                last = new TimeoutException("连接网关优选地址超时", ex);
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                socket.Dispose();
                last = ex;
            }
        }
        throw new HttpRequestException("无法连接网关优选地址", last);
    }

    private static SocketsHttpHandler CreateBaseHandler() =>
        new()
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };

    internal sealed class GatewayDynamicHandler : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly GatewayRuntimeSnapshot? _fixedSnapshot;
        private readonly Func<GatewayRuntimeSnapshot>? _snapshotProvider;
        private readonly List<GatewayGeneration> _generations = new();
        private readonly GatewayGeneration _defaultGeneration;
        private GatewayGeneration _gatewayGeneration;
        private GatewayConnectionOptions _gatewayOptions;
        private long _gatewaySnapshotVersion;
        private bool _disposed;

        internal GatewayDynamicHandler(
            GatewayRuntimeSnapshot? fixedSnapshot = null,
            Func<GatewayRuntimeSnapshot>? snapshotProvider = null)
        {
            _fixedSnapshot = fixedSnapshot;
            _snapshotProvider = snapshotProvider;
            var snapshot = ResolveInitialSnapshot();
            _defaultGeneration = new GatewayGeneration(CreateDefaultHandler());
            _gatewayGeneration = new GatewayGeneration(CreateGatewayHandler(snapshot.Options));
            _gatewayOptions = snapshot.Options;
            _gatewaySnapshotVersion = snapshot.Version;
            _generations.Add(_defaultGeneration);
            _generations.Add(_gatewayGeneration);
        }

        /// <summary>当前尚未释放的网关处理器数量（不含默认外链处理器），供生命周期测试观察。</summary>
        internal int LiveGatewayHandlerCount
        {
            get
            {
                lock (_gate)
                {
                    return _generations.Count(generation =>
                        !ReferenceEquals(generation, _defaultGeneration) && !generation.Disposed);
                }
            }
        }

        private GatewayRuntimeSnapshot ResolveInitialSnapshot() =>
            _fixedSnapshot ?? _snapshotProvider?.Invoke() ?? GatewayConnectionPolicy.Snapshot;

        /// <summary>当前网关处理器代次选项，供代次回退防护测试观察。</summary>
        internal GatewayConnectionOptions GatewayOptionsForTests
        {
            get
            {
                lock (_gate) return _gatewayOptions;
            }
        }

        private GatewayRuntimeSnapshot ResolveSnapshot(HttpRequestMessage request)
        {
            if (_fixedSnapshot is not null) return _fixedSnapshot;
            var pinned = GatewayRequestSnapshot.TryGet(request);
            if (pinned is not null) return pinned;
            if (_snapshotProvider is not null) return _snapshotProvider();
            return GatewayConnectionPolicy.Snapshot;
        }

        private bool IsNewerSnapshot(GatewayRuntimeSnapshot snapshot)
        {
            if (snapshot.Version > _gatewaySnapshotVersion) return true;
            return snapshot.Version == 0 && _gatewaySnapshotVersion == 0;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            GatewayGeneration selected;
            List<GatewayGeneration>? toDispose = null;
            lock (_gate)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(GatewayDynamicHandler));
                var snapshot = ResolveSnapshot(request);
                if (snapshot.Options != _gatewayOptions && IsNewerSnapshot(snapshot))
                {
                    var next = new GatewayGeneration(CreateGatewayHandler(snapshot.Options));
                    _gatewayOptions = snapshot.Options;
                    _gatewaySnapshotVersion = snapshot.Version;
                    var previous = _gatewayGeneration;
                    _gatewayGeneration = next;
                    _generations.Add(next);
                    previous.Retired = true;
                    if (previous.ActiveRequests == 0)
                    {
                        previous.Disposed = true;
                        _generations.Remove(previous);
                        (toDispose ??= new()).Add(previous);
                    }
                }
                GatewayRequestAuth.Apply(request, snapshot);
                selected = GatewayEndpointResolver.IsGatewayEndpointUrl(request.RequestUri, snapshot)
                    ? _gatewayGeneration
                    : _defaultGeneration;
                selected.ActiveRequests++;
            }

            var leaseTransferred = false;
            try
            {
                DisposeGenerations(toDispose);
                var response = await selected.Invoker.SendAsync(request, cancellationToken).ConfigureAwait(false);
                try
                {
                    var content = response.Content ?? new ByteArrayContent([]);
                    response.Content = new LeaseHttpContent(content, () => Release(selected));
                    leaseTransferred = true;
                }
                catch
                {
                    response.Dispose();
                    throw;
                }
                return response;
            }
            finally
            {
                if (!leaseTransferred) Release(selected);
            }
        }

        private void Release(GatewayGeneration generation)
        {
            GatewayGeneration? toDispose = null;
            lock (_gate)
            {
                if (generation.ActiveRequests > 0) generation.ActiveRequests--;
                if (generation.Retired && generation.ActiveRequests == 0 && !generation.Disposed)
                {
                    generation.Disposed = true;
                    _generations.Remove(generation);
                    toDispose = generation;
                }
            }
            toDispose?.DisposeResources();
        }

        private static void DisposeGenerations(List<GatewayGeneration>? generations)
        {
            if (generations is null) return;
            foreach (var generation in generations) generation.DisposeResources();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                List<GatewayGeneration>? toDispose = null;
                lock (_gate)
                {
                    if (!_disposed)
                    {
                        _disposed = true;
                        toDispose = _generations.ToList();
                        _generations.Clear();
                        foreach (var generation in toDispose) generation.Disposed = true;
                    }
                }
                if (toDispose is not null)
                {
                    foreach (var generation in toDispose) generation.DisposeResources();
                }
            }
            base.Dispose(disposing);
        }

        private sealed class GatewayGeneration
        {
            private int _disposeState;

            public GatewayGeneration(SocketsHttpHandler handler)
            {
                Handler = handler;
                Invoker = new HttpMessageInvoker(handler, disposeHandler: false);
            }

            public SocketsHttpHandler Handler { get; }
            public HttpMessageInvoker Invoker { get; }
            public int ActiveRequests { get; set; }
            public bool Retired { get; set; }
            public bool Disposed { get; set; }

            public void DisposeResources()
            {
                if (Interlocked.Exchange(ref _disposeState, 1) != 0) return;
                try
                {
                    Invoker.Dispose();
                }
                catch
                {
                    // 清理异常不得影响调用方请求或后续代次释放。
                }
                finally
                {
                    try
                    {
                        Handler.Dispose();
                    }
                    catch
                    {
                        // 同上，处理器释放失败不向外传播。
                    }
                }
            }
        }
    }

    /// <summary>把响应体的生命周期挂到处理器代次租约：响应体读完、流关闭或响应释放时才释放旧代次。</summary>
    private sealed class LeaseHttpContent : HttpContent
    {
        private readonly HttpContent _inner;
        private Action? _release;

        public LeaseHttpContent(HttpContent inner, Action release)
        {
            _inner = inner;
            _release = release;
            foreach (var header in inner.Headers)
            {
                Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        private void ReleaseLease() => Interlocked.Exchange(ref _release, null)?.Invoke();

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            CreateWrappedStreamAsync(CancellationToken.None);

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            CreateWrappedStreamAsync(cancellationToken);

        private async Task<Stream> CreateWrappedStreamAsync(CancellationToken cancellationToken)
        {
            try
            {
                var stream = await _inner.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                return new LeaseStream(stream, ReleaseLease);
            }
            catch
            {
                ReleaseLease();
                throw;
            }
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context,
            CancellationToken cancellationToken)
        {
            try
            {
                await _inner.CopyToAsync(stream, context, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                ReleaseLease();
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            if (_inner.Headers.ContentLength is long contentLength)
            {
                length = contentLength;
                return true;
            }
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try
                {
                    _inner.Dispose();
                }
                finally
                {
                    ReleaseLease();
                    base.Dispose(true);
                }
                return;
            }
            base.Dispose(false);
        }
    }

    private sealed class LeaseStream : Stream
    {
        private readonly Stream _inner;
        private Action? _release;

        public LeaseStream(Stream inner, Action release)
        {
            _inner = inner;
            _release = release;
        }

        private void Complete() => Interlocked.Exchange(ref _release, null)?.Invoke();

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override void Flush() => _inner.Flush();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            if (read == 0) Complete();
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            var read = _inner.Read(buffer);
            if (read == 0) Complete();
            return read;
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0) Complete();
            return read;
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => _inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => _inner.Write(buffer);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try
                {
                    _inner.Dispose();
                }
                finally
                {
                    Complete();
                }
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            try
            {
                await _inner.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                Complete();
                await base.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
