using System.Net;
using System.Net.Sockets;
using System.Text;
using UnUPlayer.App.MediaServer;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class MediaServerReviewTests
{
    private static MediaServerClientIdentity TestClient() => new("UnU Player", "0.2.5", "客厅", "device-1");

    private static MediaServerSession Session(
        MediaServerVendor vendor = MediaServerVendor.Jellyfin,
        string baseUrl = "https://media.example.test/jellyfin",
        string token = "token-secret") => new(
            vendor,
            baseUrl,
            "srv",
            "10.0",
            "user",
            "alice",
            token,
            TestClient(),
            "conn-1");

    [Fact]
    public void EncodedCredentialParametersAreRejectedButEncodedQuerySlashIsAllowed()
    {
        const string baseUrl = "https://media.example.test/jellyfin";
        Assert.Null(MediaServerUrlPolicy.ResolveResourceUrl(baseUrl, "/Videos/1?%61pi_key=secret", "secret"));
        Assert.Null(MediaServerUrlPolicy.ResolveResourceUrl(baseUrl, "/Videos/1?foo=%73ecret", "secret"));
        Assert.Null(MediaServerUrlPolicy.ResolveResourceUrl(baseUrl, "/Videos/1?x=%ZZ", "secret"));
        Assert.Null(MediaServerUrlPolicy.ResolveResourceUrl(baseUrl, "/Videos/1?%74oken=other", "secret"));

        var encodedSlash = MediaServerUrlPolicy.ResolveResourceUrl(baseUrl, "/Videos/1?name=a%2Fb", "secret");
        Assert.NotNull(encodedSlash);
        Assert.Contains("name=a%2Fb", encodedSlash);
        Assert.Throws<ArgumentException>(() =>
            MediaServerUrlPolicy.BuildUrl(baseUrl, ["Items", "..", "detail"]));
        Assert.Throws<ArgumentException>(() =>
            MediaServerUrlPolicy.BuildUrl(baseUrl, ["Items", ".", "detail"]));
    }

    [Fact]
    public void UnsafeTokensAndAuthenticationHeadersAreRejected()
    {
        Assert.Throws<ArgumentException>(() => Session(token: "bad,token").Validate());
        Assert.Throws<ArgumentException>(() => Session(token: "bad\ntoken").Validate());
        Assert.Throws<ArgumentException>(() => Session(token: "bad\rtoken").Validate());

        var session = Session(MediaServerVendor.Emby, "https://media.example.test/emby");
        var info = new MediaServerPlaybackInfo("play-1", null,
        [
            new MediaServerMediaSource(
                "source-1",
                "原画",
                "mkv",
                1000,
                true,
                false,
                false,
                null,
                null,
                new Dictionary<string, string> { ["X-Tab"] = "a\tb", ["X-Ok"] = "ok" },
                null,
                null,
                []),
        ]);
        var plan = MediaServerResources.BuildDirectPlayPlan(
            session,
            new MediaServerPlaybackRequest("item-1"),
            info,
            new Dictionary<string, string> { ["X-Emby-Token"] = "token-secret" });
        Assert.Equal("ok", plan.Headers["X-Ok"]);
        Assert.False(plan.Headers.ContainsKey("X-Tab"));
        Assert.All(plan.Headers.Values, value =>
        {
            Assert.DoesNotContain(",", value);
            Assert.DoesNotContain("\r", value);
            Assert.DoesNotContain("\n", value);
            Assert.DoesNotContain("\t", value);
        });
        Assert.Throws<MediaServerException>(() => MediaServerResources.BuildDirectPlayPlan(
            session,
            new MediaServerPlaybackRequest("item-1"),
            info,
            new Dictionary<string, string> { ["X-Emby-Token"] = "bad,header" }));
        Assert.Throws<MediaServerException>(() => MediaServerResources.BuildDirectPlayPlan(
            session,
            new MediaServerPlaybackRequest("item-1"),
            info,
            new Dictionary<string, string> { ["X-Emby-Token"] = "bad\theader" }));
    }

    [Fact]
    public async Task AdaptersRejectNegativePagingAndTolerateNullEntries()
    {
        var jellyfinTransport = new QueuedTransport(
            Response("""{"Items":[null,{"Id":"i1","Name":"ok"}],"StartIndex":-1}"""),
            Response("""{"Items":[null,{"Id":"i1","Name":"ok"}],"StartIndex":0,"TotalRecordCount":null}"""),
            Response("""{"MediaSources":[null],"PlaySessionId":"p"}"""),
            Response("""{"Id":"i1","Type":"Episode","ProviderIds":{"Tmdb":null,"Tvdb":"42"}}"""));
        var jellyfin = new JellyfinApiAdapter(jellyfinTransport);
        var jellyfinSession = Session();
        await Assert.ThrowsAsync<MediaServerProtocolException>(() =>
            jellyfin.ListItemsAsync(jellyfinSession, new MediaServerItemsQuery()));
        var page = await jellyfin.ListItemsAsync(jellyfinSession, new MediaServerItemsQuery());
        Assert.Single(page.Items);
        Assert.Equal("i1", page.Items[0].Id);
        Assert.Equal(2, page.ReturnedItemCount);
        Assert.Equal(2, page.NextStartIndex);
        var playback = await jellyfin.GetPlaybackInfoAsync(jellyfinSession, new MediaServerPlaybackRequest("i1"));
        Assert.Empty(playback.MediaSources);
        var detail = await jellyfin.GetItemDetailAsync(jellyfinSession, "i1");
        Assert.False(detail.ProviderIds.ContainsKey("Tmdb"));
        Assert.Equal("42", detail.ProviderIds["Tvdb"]);

        var embyTransport = new QueuedTransport(
            Response("""{"Items":[],"StartIndex":0,"TotalRecordCount":-1}"""),
            Response("""{"Items":[null,{"Id":"e1","Name":"ok"}],"StartIndex":0}"""),
            Response("""{"MediaSources":[null]}"""));
        var emby = new EmbyApiAdapter(embyTransport);
        var embySession = Session(MediaServerVendor.Emby, "https://media.example.test/emby");
        await Assert.ThrowsAsync<MediaServerProtocolException>(() =>
            emby.ListItemsAsync(embySession, new MediaServerItemsQuery()));
        var embyPage = await emby.ListItemsAsync(embySession, new MediaServerItemsQuery());
        Assert.Single(embyPage.Items);
        Assert.Equal("e1", embyPage.Items[0].Id);
        Assert.Equal(2, embyPage.ReturnedItemCount);
        Assert.Equal(2, embyPage.NextStartIndex);
        var embyPlayback = await emby.GetPlaybackInfoAsync(embySession, new MediaServerPlaybackRequest("e1"));
        Assert.Empty(embyPlayback.MediaSources);
    }

    [Theory]
    [InlineData(MediaServerVendor.Jellyfin, "https://media.example.test/jellyfin")]
    [InlineData(MediaServerVendor.Emby, "https://media.example.test/emby")]
    public async Task ListPageRejectsWrongOffsetOverflowAndExcessSlots(MediaServerVendor vendor, string url)
    {
        var transport = new QueuedTransport(
            Response("""{"Items":[{"Id":"old"}],"StartIndex":0}"""),
            Response("""{"Items":[null,{"Id":"next","Name":"ok"}]}"""),
            Response("""{"Items":[null,null,null]}"""),
            Response("""{"Items":[null]}"""));
        var api = MediaServerApiFactory.Create(vendor, transport);
        var session = Session(vendor, url);
        var query = new MediaServerItemsQuery(StartIndex: 20, Limit: 2);
        await Assert.ThrowsAsync<MediaServerProtocolException>(() => api.ListItemsAsync(session, query));
        var page = await api.ListItemsAsync(session, query);
        Assert.Equal("next", Assert.Single(page.Items).Id);
        Assert.Equal(20, page.StartIndex);
        Assert.Equal(22, page.NextStartIndex);
        Assert.True(page.HasMore);
        await Assert.ThrowsAsync<MediaServerProtocolException>(() => api.ListItemsAsync(session, query));
        await Assert.ThrowsAsync<MediaServerProtocolException>(() =>
            api.ListItemsAsync(session, query with { StartIndex = int.MaxValue }));
    }

    [Fact]
    public async Task HttpTransportDownloadHandlesAtomicReplacementLimitsAndEmptyResponses()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        async Task ServeOnceAsync(string response)
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
                await using var stream = client.GetStream();
                var buffer = new byte[4096];
                _ = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response)).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
                // 测试失败路径下限制服务端任务等待时间，避免挂起。
            }
        }

        MediaServerHttpRequest Request(string path) => new(
            "test.download",
            MediaServerHttpMethod.Get,
            $"http://127.0.0.1:{port}/{path}",
            new Dictionary<string, string>());

        var root = TestFiles.CreateDirectory("ms-download-");
        try
        {
            using var transport = new MediaServerHttpTransport();
            var notFound = Path.Combine(root, "404.bin");
            var served = ServeOnceAsync("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            var httpError = await Assert.ThrowsAsync<MediaServerHttpException>(() =>
                transport.DownloadToFileAsync(Request("404"), notFound));
            Assert.Equal(404, httpError.StatusCode);
            await served;
            Assert.False(File.Exists(notFound));
            Assert.False(File.Exists(notFound + ".part"));

            var tooBig = Path.Combine(root, "too-big.bin");
            served = ServeOnceAsync("HTTP/1.1 200 OK\r\nContent-Length: 10\r\nConnection: close\r\n\r\n0123456789");
            await Assert.ThrowsAsync<MediaServerException>(() =>
                transport.DownloadToFileAsync(Request("limit-header"), tooBig, maxBytes: 5));
            await served;
            Assert.False(File.Exists(tooBig));
            Assert.False(File.Exists(tooBig + ".part"));

            var streamedTooBig = Path.Combine(root, "streamed-too-big.bin");
            served = ServeOnceAsync("HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n0123456789");
            await Assert.ThrowsAsync<MediaServerException>(() =>
                transport.DownloadToFileAsync(Request("limit-stream"), streamedTooBig, maxBytes: 5));
            await served;
            Assert.False(File.Exists(streamedTooBig));
            Assert.False(File.Exists(streamedTooBig + ".part"));

            var empty = Path.Combine(root, "empty.bin");
            served = ServeOnceAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await Assert.ThrowsAsync<MediaServerEmptyResponseException>(() =>
                transport.DownloadToFileAsync(Request("empty"), empty));
            await served;
            Assert.False(File.Exists(empty));
            Assert.False(File.Exists(empty + ".part"));

            var chunkedEmpty = Path.Combine(root, "chunked-empty.bin");
            served = ServeOnceAsync("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n0\r\n\r\n");
            await Assert.ThrowsAsync<MediaServerEmptyResponseException>(() =>
                transport.DownloadToFileAsync(Request("chunked-empty"), chunkedEmpty));
            await served;
            Assert.False(File.Exists(chunkedEmpty));
            Assert.False(File.Exists(chunkedEmpty + ".part"));

            var preserved = Path.Combine(root, "preserved.bin");
            File.WriteAllText(preserved, "keep");
            served = ServeOnceAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await Assert.ThrowsAsync<MediaServerEmptyResponseException>(() =>
                transport.DownloadToFileAsync(Request("empty-preserve"), preserved));
            await served;
            Assert.Equal("keep", File.ReadAllText(preserved));
            Assert.False(File.Exists(preserved + ".part"));

            var success = Path.Combine(root, "success.bin");
            File.WriteAllText(success, "old-content");
            served = ServeOnceAsync("HTTP/1.1 200 OK\r\nContent-Length: 3\r\nConnection: close\r\n\r\nabc");
            await transport.DownloadToFileAsync(Request("success"), success);
            await served;
            Assert.Equal("abc", File.ReadAllText(success));
            Assert.False(File.Exists(success + ".part"));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task HttpTransportTimesOutSlowResponseBodies()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        async Task<(Task Server, TaskCompletionSource<bool> Release)> StartStallAsync()
        {
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var server = Task.Run(async () =>
            {
                try
                {
                    using var client = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    await using var stream = client.GetStream();
                    var buffer = new byte[4096];
                    _ = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(
                        "HTTP/1.1 200 OK\r\nContent-Length: 100\r\nConnection: close\r\n\r\n"))
                        .AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                    await release.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (Exception)
                {
                    // 服务端只用于制造挂起响应体，超时/失败时静默结束。
                }
            });
            await Task.Yield();
            return (server, release);
        }

        var request = new MediaServerHttpRequest(
            "test.stall",
            MediaServerHttpMethod.Get,
            $"http://127.0.0.1:{port}/stall",
            new Dictionary<string, string>());
        using var transport = new MediaServerHttpTransport(timeout: TimeSpan.FromMilliseconds(300));
        var (firstServer, firstRelease) = await StartStallAsync();
        try
        {
            var executeError = await Assert.ThrowsAsync<MediaServerException>(() => transport.ExecuteAsync(request));
            Assert.Contains("超时", executeError.Message);
        }
        finally
        {
            firstRelease.SetResult(true);
            await firstServer;
        }

        var root = TestFiles.CreateDirectory("ms-timeout-");
        try
        {
            var destination = Path.Combine(root, "stall.bin");
            var (secondServer, secondRelease) = await StartStallAsync();
            try
            {
                var downloadError = await Assert.ThrowsAsync<MediaServerException>(() =>
                    transport.DownloadToFileAsync(request, destination));
                Assert.Contains("超时", downloadError.Message);
            }
            finally
            {
                secondRelease.SetResult(true);
                await secondServer;
            }
            Assert.False(File.Exists(destination));
            Assert.False(File.Exists(destination + ".part"));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task HttpTransportLargeUnauthorizedBodyPreservesStatus()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var body = new string('x', 100);
        var serve = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
                await using var stream = client.GetStream();
                var buffer = new byte[4096];
                _ = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 401 Unauthorized\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"))
                    .AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
                // 测试失败路径下限制服务端任务等待时间。
            }
        });
        using var transport = new MediaServerHttpTransport(maxResponseBytes: 16);
        var error = await Assert.ThrowsAsync<MediaServerHttpException>(() => transport.ExecuteAsync(new MediaServerHttpRequest(
            "test.unauthorized",
            MediaServerHttpMethod.Get,
            $"http://127.0.0.1:{port}/unauthorized",
            new Dictionary<string, string>())));
        Assert.Equal(401, error.StatusCode);
        await serve;
    }

    [Fact]
    public async Task SharedTransportResetKeepsInFlightRequestsAndFacadeAlive()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        async Task ServeOnceAsync(
            string body,
            TaskCompletionSource<bool>? started = null,
            TaskCompletionSource<bool>? release = null)
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
                await using var stream = client.GetStream();
                var buffer = new byte[4096];
                _ = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                started?.TrySetResult(true);
                if (release is not null) await release.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"))
                    .AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
                // 测试失败路径下限制服务端任务等待时间。
            }
        }

        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var shared = MediaServerHttpTransport.Shared;
        Assert.Same(shared, MediaServerHttpTransport.Shared);
        var firstServer = ServeOnceAsync("first", started, release);
        var firstTask = shared.ExecuteAsync(new MediaServerHttpRequest(
            "test.first",
            MediaServerHttpMethod.Get,
            $"http://127.0.0.1:{port}/first",
            new Dictionary<string, string>()));
        await started.Task;
        MediaServerHttpTransport.ResetShared();
        Assert.Same(shared, MediaServerHttpTransport.Shared);
        release.SetResult(true);
        var first = await firstTask;
        Assert.Equal("first", first.Body);
        await firstServer;

        var secondServer = ServeOnceAsync("second");
        var second = await MediaServerHttpTransport.Shared.ExecuteAsync(new MediaServerHttpRequest(
            "test.second",
            MediaServerHttpMethod.Get,
            $"http://127.0.0.1:{port}/second",
            new Dictionary<string, string>()));
        Assert.Equal("second", second.Body);
        await secondServer;
    }

    [Fact]
    public async Task CatalogImageDownloadRetriesOnceOnUnauthorized()
    {
        var connection = new MediaServerConnection(
            "conn-1",
            MediaServerVendor.Jellyfin,
            "家庭服",
            "https://media.example.test/jellyfin",
            "srv",
            "10.11",
            "user",
            "alice",
            "token-1",
            "device-1");
        var api = new CatalogApi
        {
            PublicInfo = new MediaServerPublicInfo(
                MediaServerVendor.Jellyfin,
                "srv",
                "家庭服",
                "10.11",
                "Jellyfin Server",
                connection.BaseUrl),
        };
        var transport = new RecordingDownloadTransport { FailUnauthorizedOnce = true };
        using var catalog = new StoredMediaServerCatalogSource(
            connection.ToSummary(),
            new MediaServerConnectionService(new SingleStore(connection), TestClient, _ => api, () => "conn-1"),
            api,
            transport);
        var reference = catalog.ImageReference("item-1", imageTag: "tag-1");
        var root = TestFiles.CreateDirectory("ms-catalog-401-");
        try
        {
            var destination = Path.Combine(root, "poster.bin");
            Assert.True(await catalog.DownloadImageAsync(reference, destination));
            Assert.Equal(2, transport.Calls);
            Assert.True(File.Exists(destination));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task CatalogImageDownloadUsesBoundedDefaultAndHandlesEmptyWithoutPublishing()
    {
        var connection = new MediaServerConnection(
            "conn-1",
            MediaServerVendor.Jellyfin,
            "家庭服",
            "https://media.example.test/jellyfin",
            "srv",
            "10.11",
            "user",
            "alice",
            "token-1",
            "device-1");
        var api = new CatalogApi
        {
            PublicInfo = new MediaServerPublicInfo(
                MediaServerVendor.Jellyfin,
                "srv",
                "家庭服",
                "10.11",
                "Jellyfin Server",
                connection.BaseUrl),
        };
        var transport = new RecordingDownloadTransport();
        using var catalog = new StoredMediaServerCatalogSource(
            connection.ToSummary(),
            new MediaServerConnectionService(new SingleStore(connection), TestClient, _ => api, () => "conn-1"),
            api,
            transport);
        var reference = catalog.ImageReference("item-1", imageTag: "tag-1", maxWidth: 480);
        var root = TestFiles.CreateDirectory("ms-catalog-download-");
        try
        {
            var destination = Path.Combine(root, "poster.bin");
            transport.ThrowEmpty = true;
            Assert.False(await catalog.DownloadImageAsync(reference, destination));
            Assert.Equal(MediaServerLimits.DefaultMaxImageBytes, transport.LastMaxBytes);
            Assert.False(File.Exists(destination));

            transport.ThrowEmpty = false;
            Assert.True(await catalog.DownloadImageAsync(reference, destination));
            Assert.Equal(MediaServerLimits.DefaultMaxImageBytes, transport.LastMaxBytes);
            Assert.True(File.Exists(destination));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentCatalogRequestsShareOneSessionAndHandleDisposal(bool disposeWhileWaiting)
    {
        var connection = new MediaServerConnection(
            "conn-1",
            MediaServerVendor.Jellyfin,
            "家庭服",
            "https://media.example.test/jellyfin",
            "srv",
            "10.11",
            "user",
            "alice",
            "token-1",
            "device-1");
        var api = new CatalogApi
        {
            PublicInfo = new MediaServerPublicInfo(
                MediaServerVendor.Jellyfin,
                "srv",
                "家庭服",
                "10.11",
                "Jellyfin Server",
                connection.BaseUrl),
            PublicInfoEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
            PublicInfoGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        using var catalog = new StoredMediaServerCatalogSource(
            connection.ToSummary(),
            new MediaServerConnectionService(new SingleStore(connection), TestClient, _ => api, () => "conn-1"),
            api,
            new RecordingDownloadTransport());

        var firstTask = catalog.ListLibrariesAsync();
        await api.PublicInfoEntered!.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var secondTask = catalog.ListLibrariesAsync();
        if (disposeWhileWaiting) catalog.Dispose();
        api.PublicInfoGate!.SetResult(true);
        var libraries = await firstTask;
        Assert.Equal("lib-1", libraries.Single().Id);
        if (!disposeWhileWaiting)
        {
            Assert.Equal("lib-1", Assert.Single(await secondTask).Id);
            Assert.Equal(1, api.PublicInfoCalls);
            return;
        }
        var disposed = await Assert.ThrowsAsync<ObjectDisposedException>(() => secondTask);
        Assert.Equal(nameof(StoredMediaServerCatalogSource), disposed.ObjectName);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => catalog.ListLibrariesAsync());
    }

    [Fact]
    public async Task ConnectionServiceLogsOutWhenConnectionValidationFails()
    {
        var api = new LogoutRecordingApi
        {
            Session = Session(MediaServerVendor.Emby, "https://media.example.test/emby"),
        };
        var service = new MediaServerConnectionService(
            new SingleStore(null),
            TestClient,
            _ => api,
            () => " ");
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.ConnectAsync(MediaServerVendor.Emby, "Emby", "https://media.example.test", "bob", "pw"));
        Assert.Equal(1, api.LogoutCalls);
    }

    private sealed class QueuedTransport : IMediaServerTransport
    {
        private readonly Queue<MediaServerHttpResponse> _responses;

        public QueuedTransport(params MediaServerHttpResponse[] responses)
        {
            _responses = new Queue<MediaServerHttpResponse>(responses);
        }

        public Task<MediaServerHttpResponse> ExecuteAsync(MediaServerHttpRequest request, CancellationToken ct = default)
        {
            if (_responses.Count == 0) throw new InvalidOperationException("测试响应队列为空");
            return Task.FromResult(_responses.Dequeue());
        }

        public void Dispose()
        {
        }
    }

    private static MediaServerHttpResponse Response(string body) => new(200, body);

    private sealed class SingleStore : IMediaServerConnectionStore
    {
        private readonly MediaServerConnection? _connection;

        public SingleStore(MediaServerConnection? connection) => _connection = connection;

        public IReadOnlyList<MediaServerConnection> LoadAll() =>
            _connection is null ? [] : [_connection];

        public void Add(MediaServerConnection connection, bool allowCleartext) => throw new NotSupportedException();
        public void Update(MediaServerConnection connection, bool allowCleartext) => throw new NotSupportedException();
        public void Remove(string id) => throw new NotSupportedException();
    }

    private sealed class RecordingDownloadTransport : IMediaServerTransport
    {
        public bool ThrowEmpty { get; set; }
        public bool FailUnauthorizedOnce { get; set; }
        public long LastMaxBytes { get; private set; }
        public int Calls { get; private set; }

        public Task<MediaServerHttpResponse> ExecuteAsync(MediaServerHttpRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task DownloadToFileAsync(
            MediaServerHttpRequest request,
            string destinationPath,
            long maxBytes = MediaServerLimits.DefaultMaxImageBytes,
            CancellationToken ct = default)
        {
            Calls++;
            LastMaxBytes = maxBytes;
            if (FailUnauthorizedOnce)
            {
                FailUnauthorizedOnce = false;
                throw new MediaServerHttpException(request.Operation, 401);
            }
            if (ThrowEmpty) throw new MediaServerEmptyResponseException(request.Operation);
            File.WriteAllBytes(destinationPath, [1, 2, 3]);
            return Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }

    private sealed class CatalogApi : MediaServerApi
    {
        public int PublicInfoCalls { get; private set; }
        public MediaServerPublicInfo PublicInfo { get; set; } = null!;
        public TaskCompletionSource<bool>? PublicInfoEntered { get; set; }
        public TaskCompletionSource<bool>? PublicInfoGate { get; set; }

        public MediaServerVendor Vendor => MediaServerVendor.Jellyfin;

        public async Task<MediaServerPublicInfo> GetPublicInfoAsync(
            string baseUrl,
            bool allowCleartext = false,
            CancellationToken ct = default)
        {
            PublicInfoCalls++;
            PublicInfoEntered?.TrySetResult(true);
            if (PublicInfoGate is not null) await PublicInfoGate.Task.WaitAsync(ct);
            return PublicInfo;
        }

        public Task<IReadOnlyList<MediaServerLibrary>> ListLibrariesAsync(
            MediaServerSession session,
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MediaServerLibrary>>([new MediaServerLibrary("lib-1", "动画", "tvshows", null)]);

        public Task<MediaServerSession> AuthenticateAsync(string baseUrl, string username, string password, MediaServerClientIdentity client, bool allowCleartext = false, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MediaServerPage<MediaServerItem>> ListItemsAsync(MediaServerSession session, MediaServerItemsQuery query, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MediaServerItemDetail> GetItemDetailAsync(MediaServerSession session, string itemId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MediaServerPlaybackInfo> GetPlaybackInfoAsync(MediaServerSession session, MediaServerPlaybackRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MediaServerPlaybackPlan> PreparePlaybackAsync(MediaServerSession session, MediaServerPlaybackRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public MediaServerImageRequest ImageRequest(MediaServerSession session, string itemId, MediaServerImageType imageType = MediaServerImageType.Primary, int? imageIndex = null, string? imageTag = null, int? maxWidth = null, int? maxHeight = null) =>
            MediaServerResources.BuildImageRequest(
                session,
                itemId,
                imageType,
                imageIndex,
                imageTag,
                maxWidth,
                maxHeight,
                new Dictionary<string, string>
                {
                    ["Authorization"] = MediaServerAuthentication.JellyfinTokenAuthorization(session.AccessToken),
                });
        public Task ReportPlaybackStartedAsync(MediaServerSession session, MediaServerPlaybackState state, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ReportPlaybackProgressAsync(MediaServerSession session, MediaServerPlaybackState state, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ReportPlaybackStoppedAsync(MediaServerSession session, MediaServerPlaybackState state, bool failed, CancellationToken ct = default) => throw new NotSupportedException();
        public Task LogoutAsync(MediaServerSession session, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class LogoutRecordingApi : MediaServerApi
    {
        public MediaServerSession Session { get; set; } = null!;
        public int LogoutCalls { get; private set; }

        public MediaServerVendor Vendor => MediaServerVendor.Emby;

        public Task<MediaServerSession> AuthenticateAsync(string baseUrl, string username, string password, MediaServerClientIdentity client, bool allowCleartext = false, CancellationToken ct = default) =>
            Task.FromResult(Session);

        public Task LogoutAsync(MediaServerSession session, CancellationToken ct = default)
        {
            LogoutCalls++;
            return Task.CompletedTask;
        }

        public Task<MediaServerPublicInfo> GetPublicInfoAsync(string baseUrl, bool allowCleartext = false, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<MediaServerLibrary>> ListLibrariesAsync(MediaServerSession session, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MediaServerPage<MediaServerItem>> ListItemsAsync(MediaServerSession session, MediaServerItemsQuery query, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MediaServerItemDetail> GetItemDetailAsync(MediaServerSession session, string itemId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MediaServerPlaybackInfo> GetPlaybackInfoAsync(MediaServerSession session, MediaServerPlaybackRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MediaServerPlaybackPlan> PreparePlaybackAsync(MediaServerSession session, MediaServerPlaybackRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public MediaServerImageRequest ImageRequest(MediaServerSession session, string itemId, MediaServerImageType imageType = MediaServerImageType.Primary, int? imageIndex = null, string? imageTag = null, int? maxWidth = null, int? maxHeight = null) => throw new NotSupportedException();
        public Task ReportPlaybackStartedAsync(MediaServerSession session, MediaServerPlaybackState state, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ReportPlaybackProgressAsync(MediaServerSession session, MediaServerPlaybackState state, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ReportPlaybackStoppedAsync(MediaServerSession session, MediaServerPlaybackState state, bool failed, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
