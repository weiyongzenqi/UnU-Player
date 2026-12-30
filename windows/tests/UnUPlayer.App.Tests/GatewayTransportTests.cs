using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using UnUPlayer.App.Network;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class GatewayTransportTests
{
    [Fact]
    public void BuiltinConfigDecodesModuleEndpointsAndSharedKey()
    {
        Assert.StartsWith("https://", GatewayBuiltinConfig.BuiltinBangumiApiBaseUrl);
        Assert.EndsWith("/bgm", GatewayBuiltinConfig.BuiltinBangumiApiBaseUrl);
        Assert.EndsWith("/bgm/i", GatewayBuiltinConfig.BuiltinBangumiImageBaseUrl);
        Assert.EndsWith("/tmdb", GatewayBuiltinConfig.BuiltinTmdbBaseUrl);
        Assert.EndsWith("/dandan", GatewayBuiltinConfig.BuiltinDandanBaseUrl);
        Assert.NotEmpty(GatewayBuiltinConfig.BuiltinApiKey);

        var overrideSnapshot = new GatewayRuntimeSnapshot(
            new GatewayConnectionOptions(),
            "0123456789abcdef");
        Assert.Equal("0123456789abcdef", GatewayBuiltinConfig.ApiKey(overrideSnapshot));
        var fallbackSnapshot = new GatewayRuntimeSnapshot(new GatewayConnectionOptions(), string.Empty);
        Assert.Equal(GatewayBuiltinConfig.BuiltinApiKey, GatewayBuiltinConfig.ApiKey(fallbackSnapshot));
    }

    [Fact]
    public void EndpointResolverUsesCustomBaseAndRejectsLookalikes()
    {
        var snapshot = new GatewayRuntimeSnapshot(
            new GatewayConnectionOptions("", false, "https://gateway.example.com/prefix"),
            "0123456789abcdef");
        Assert.Equal("https://gateway.example.com/prefix/bgm", GatewayEndpointResolver.BangumiApiBaseUrl(snapshot));
        Assert.Equal("https://gateway.example.com/prefix/bgm/i", GatewayEndpointResolver.BangumiImageBaseUrl(snapshot));
        Assert.Equal("https://gateway.example.com/prefix/tmdb", GatewayEndpointResolver.TmdbBaseUrl(snapshot));
        Assert.Equal("https://gateway.example.com/prefix/dandan", GatewayEndpointResolver.DandanBaseUrl(snapshot));

        Assert.True(GatewayEndpointResolver.IsGatewayEndpointUrl(
            new Uri("https://gateway.example.com/prefix/bgm/s/1"), snapshot));
        Assert.True(GatewayEndpointResolver.IsGatewayEndpointUrl(
            new Uri("https://gateway.example.com/prefix/bgm/i/pic/cover/a.jpg"), snapshot));
        Assert.False(GatewayEndpointResolver.IsGatewayEndpointUrl(
            new Uri("https://gateway.example.com/prefix/bgm-evil/s/1"), snapshot));
        Assert.False(GatewayEndpointResolver.IsGatewayEndpointUrl(
            new Uri("https://gateway.example.com/prefix/other"), snapshot));
        Assert.False(GatewayEndpointResolver.IsGatewayEndpointUrl(
            new Uri("https://evil.example.com/prefix/bgm/s/1"), snapshot));
        Assert.True(GatewayEndpointResolver.IsGatewayImageUrl(
            new Uri("https://gateway.example.com/prefix/bgm/i/pic/cover/a.jpg"), snapshot));
        Assert.False(GatewayEndpointResolver.IsGatewayImageUrl(
            new Uri("https://gateway.example.com/prefix/bgm/s/1"), snapshot));

        Assert.Equal(
            "https://gateway.example.com/prefix/bgm/i/pic/cover/a.jpg",
            GatewayEndpointResolver.MapBangumiImageUrl("https://lain.bgm.tv/pic/cover/a.jpg", snapshot));
        Assert.Equal(
            "https://gateway.example.com/prefix/bgm/i/pic/cover/a.jpg?x=1",
            GatewayEndpointResolver.MapBangumiImageUrl("http://lain.bgm.tv/pic/cover/a.jpg?x=1", snapshot));
        Assert.Equal(
            "https://lain.bgm.tv/other/a.jpg",
            GatewayEndpointResolver.MapBangumiImageUrl("https://lain.bgm.tv/other/a.jpg", snapshot));
        Assert.Equal(
            "https://example.com/pic/a.jpg",
            GatewayEndpointResolver.MapBangumiImageUrl("https://example.com/pic/a.jpg", snapshot));
        // 服务端按 bgmPublicBase 重写出的其他主机/前缀图片地址，仍应归一到当前网关图片端点。
        Assert.Equal(
            "https://gateway.example.com/prefix/bgm/i/pic/cover/b.jpg",
            GatewayEndpointResolver.MapBangumiImageUrl(
                "https://public.example/custom/i/pic/cover/b.jpg",
                snapshot));
        Assert.Equal(
            "https://gateway.example.com/prefix/bgm/i/img/smiles/bgm/01.png?x=1",
            GatewayEndpointResolver.MapBangumiImageUrl(
                "https://public.example/bgm/i/img/smiles/bgm/01.png?x=1",
                snapshot));
        Assert.Equal(
            "https://public.example/custom/i/other/b.jpg",
            GatewayEndpointResolver.MapBangumiImageUrl(
                "https://public.example/custom/i/other/b.jpg",
                snapshot));
        // 外链即使含 /i/pic/ 片段，也不能因缺少合法模块前缀而被改写到网关。
        Assert.Equal(
            "https://example.com/i/pic/a.jpg",
            GatewayEndpointResolver.MapBangumiImageUrl(
                "https://example.com/i/pic/a.jpg",
                snapshot));
        Assert.Equal(
            "https://example.com/x/i/pic/a.jpg",
            GatewayEndpointResolver.MapBangumiImageUrl(
                "https://example.com/x/i/pic/a.jpg",
                snapshot));
    }

    [Fact]
    public void RequestAuthInjectsKeyOnlyForGatewayEndpoints()
    {
        var snapshot = new GatewayRuntimeSnapshot(
            new GatewayConnectionOptions("", false, "https://gateway.example.com/prefix"),
            "0123456789abcdef");

        using var gatewayRequest = new HttpRequestMessage(
            HttpMethod.Get,
            "https://gateway.example.com/prefix/bgm/s/1");
        GatewayRequestAuth.Apply(gatewayRequest, snapshot);
        Assert.Equal("0123456789abcdef", Assert.Single(gatewayRequest.Headers.GetValues("X-API-Key")));

        using var externalRequest = new HttpRequestMessage(HttpMethod.Get, "https://example.com/image.jpg");
        GatewayRequestAuth.Apply(externalRequest, snapshot);
        Assert.False(externalRequest.Headers.Contains("X-API-Key"));

        using var bearerRequest = new HttpRequestMessage(
            HttpMethod.Get,
            "https://gateway.example.com/prefix/dandan/api/v2/search/anime");
        bearerRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "existing");
        GatewayRequestAuth.Apply(bearerRequest, snapshot);
        Assert.False(bearerRequest.Headers.Contains("X-API-Key"));
    }

    [Fact]
    public async Task PreferredIpConnectCallbackConnectsToConfiguredIpWithoutDns()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var serverTask = Task.Run(async () =>
        {
            using var accepted = await listener.AcceptTcpClientAsync(cts.Token);
            using var stream = accepted.GetStream();
            var buffer = new byte[2048];
            var builder = new StringBuilder();
            while (!builder.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                var read = await stream.ReadAsync(buffer, cts.Token);
                if (read <= 0) break;
                builder.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }
            var response = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response), cts.Token);
            return builder.ToString();
        });

        var options = new GatewayConnectionOptions("127.0.0.1", false, "");
        using var handler = GatewayHttpTransport.CreateGatewayHandler(options);
        using var client = new HttpClient(handler);
        using var response = await client.GetAsync($"http://gateway.invalid:{port}/test")
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("OK", await response.Content.ReadAsStringAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        var requestText = await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("Host: gateway.invalid", requestText);
    }

    [Fact]
    public async Task PreferredIpConnectCallbackDoesNotFallBackToSystemDns()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            var options = new GatewayConnectionOptions("127.0.0.2", false, "");
            using var handler = GatewayHttpTransport.CreateGatewayHandler(options);
            using var client = new HttpClient(handler);
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                client.GetAsync($"http://localhost:{port}/test").WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task PreferredIpConnectCallbackFallsBackToNextAddress()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var serverTask = Task.Run(async () =>
        {
            using var accepted = await listener.AcceptTcpClientAsync(cts.Token);
            using var stream = accepted.GetStream();
            var buffer = new byte[2048];
            var builder = new StringBuilder();
            while (!builder.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                var read = await stream.ReadAsync(buffer, cts.Token);
                if (read <= 0) break;
                builder.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }
            var response = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response), cts.Token);
            return builder.ToString();
        });

        // 127.0.0.2 无监听应快速失败，随后按顺序尝试列表中的 127.0.0.1。
        var options = new GatewayConnectionOptions("127.0.0.2\n127.0.0.1", false, "");
        using var handler = GatewayHttpTransport.CreateGatewayHandler(options);
        using var client = new HttpClient(handler);
        using var response = await client.GetAsync($"http://gateway.invalid:{port}/test")
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("OK", await response.Content.ReadAsStringAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        var requestText = await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("Host: gateway.invalid", requestText);
    }

    [Fact]
    public async Task DynamicHandlerRetiresOldGatewayHandlersOnConfigSwitchWithoutLeaks()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accepted = new List<TcpClient>();
        using var acceptedGate = new SemaphoreSlim(0);
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var acceptLoop = Task.Run(async () =>
        {
            try
            {
                while (!serverCts.IsCancellationRequested)
                {
                    var connection = await listener.AcceptTcpClientAsync(serverCts.Token);
                    lock (accepted) accepted.Add(connection);
                    acceptedGate.Release();
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        });
        GatewayConnectionPolicy.Configure(
            new GatewayConnectionOptions("127.0.0.1", false, $"https://gateway.invalid:{port}/first"),
            "0123456789abcdef");
        try
        {
            using var handler = GatewayHttpTransport.CreateDynamicHandler();
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            Assert.Equal(1, handler.LiveGatewayHandlerCount);

            var firstRequest = client.GetAsync($"https://gateway.invalid:{port}/first/bgm/s/1");
            Assert.True(await acceptedGate.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, handler.LiveGatewayHandlerCount);

            GatewayConnectionPolicy.Configure(
                new GatewayConnectionOptions("127.0.0.1", false, $"https://gateway.invalid:{port}/second"),
                "0123456789abcdef");
            var secondRequest = client.GetAsync($"https://gateway.invalid:{port}/second/bgm/s/1");
            Assert.True(await acceptedGate.WaitAsync(TimeSpan.FromSeconds(5)));
            // 旧代次仍有在途请求时保留，新代次建立后达到 2；请求完成后再回收旧代次。
            Assert.Equal(2, handler.LiveGatewayHandlerCount);

            TcpClient firstConnection;
            TcpClient secondConnection;
            lock (accepted)
            {
                firstConnection = accepted[0];
                secondConnection = accepted[1];
            }
            firstConnection.Dispose();
            await Assert.ThrowsAnyAsync<Exception>(() => firstRequest.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, handler.LiveGatewayHandlerCount);

            secondConnection.Dispose();
            await Assert.ThrowsAnyAsync<Exception>(() => secondRequest.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, handler.LiveGatewayHandlerCount);
        }
        finally
        {
            GatewayConnectionPolicy.ResetForTests();
            serverCts.Cancel();
            listener.Stop();
            lock (accepted)
            {
                foreach (var connection in accepted) connection.Dispose();
            }
            try
            {
                await acceptLoop.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
                // 清理阶段不覆盖主断言失败。
            }
        }
    }

    [Fact]
    public async Task DynamicHandlerHoldsRetiredLeaseUntilResponseBodyConsumedAndIgnoresStalePinnedSnapshot()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var firstBodyGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var connections = new List<TcpClient>();
        var serverLoop = Task.Run(async () =>
        {
            try
            {
                while (!serverCts.IsCancellationRequested)
                {
                    var connection = await listener.AcceptTcpClientAsync(serverCts.Token);
                    lock (connections) connections.Add(connection);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using var stream = connection.GetStream();
                            var buffer = new byte[2048];
                            var builder = new StringBuilder();
                            while (!builder.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                            {
                                var read = await stream.ReadAsync(buffer, serverCts.Token);
                                if (read <= 0) return;
                                builder.Append(Encoding.ASCII.GetString(buffer, 0, read));
                            }
                            var isFirst = builder.ToString().StartsWith("GET /first/", StringComparison.Ordinal);
                            var body = isFirst ? "first-body" : "second";
                            var responseHeaders =
                                $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                            await stream.WriteAsync(Encoding.ASCII.GetBytes(responseHeaders), serverCts.Token);
                            if (isFirst)
                            {
                                await stream.WriteAsync(Encoding.ASCII.GetBytes("first"), serverCts.Token);
                                await stream.FlushAsync(serverCts.Token);
                                await firstBodyGate.Task.WaitAsync(serverCts.Token);
                                await stream.WriteAsync(Encoding.ASCII.GetBytes("-body"), serverCts.Token);
                            }
                            else
                            {
                                await stream.WriteAsync(Encoding.ASCII.GetBytes("second"), serverCts.Token);
                            }
                            await stream.FlushAsync(serverCts.Token);
                        }
                        catch
                        {
                        }
                    });
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        });
        var firstSnapshot = new GatewayRuntimeSnapshot(
            new GatewayConnectionOptions("127.0.0.1", false, $"http://gateway.invalid:{port}/first"),
            string.Empty,
            1);
        var currentSnapshot = firstSnapshot;
        try
        {
            using var handler = GatewayHttpTransport.CreateDynamicHandler(() => currentSnapshot);
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            var firstRequest = new HttpRequestMessage(
                HttpMethod.Get,
                $"http://gateway.invalid:{port}/first/bgm/s/1");
            using var firstResponse = await client
                .SendAsync(firstRequest, HttpCompletionOption.ResponseHeadersRead)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, handler.LiveGatewayHandlerCount);

            currentSnapshot = new GatewayRuntimeSnapshot(
                new GatewayConnectionOptions("127.0.0.1", false, $"http://gateway.invalid:{port}/second"),
                string.Empty,
                2);
            using var secondResponse = await client
                .GetAsync($"http://gateway.invalid:{port}/second/bgm/s/1")
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("second", await secondResponse.Content.ReadAsStringAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            // 首个响应体尚未读完，旧代次租约仍在，不能提前释放。
            Assert.Equal(2, handler.LiveGatewayHandlerCount);

            firstBodyGate.TrySetResult();
            Assert.Equal(
                "first-body",
                await firstResponse.Content.ReadAsStringAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, handler.LiveGatewayHandlerCount);

            // 携带旧版本固定快照的请求不能把当前代次回退到旧选项。
            using var staleRequest = new HttpRequestMessage(
                HttpMethod.Get,
                $"http://gateway.invalid:{port}/first/bgm/s/1");
            GatewayRequestSnapshot.Pin(staleRequest, firstSnapshot);
            using var staleResponse = await client
                .SendAsync(staleRequest, HttpCompletionOption.ResponseHeadersRead)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(
                "first-body",
                await staleResponse.Content.ReadAsStringAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(
                $"http://gateway.invalid:{port}/second",
                handler.GatewayOptionsForTests.GatewayBaseUrl);
            Assert.Equal(1, handler.LiveGatewayHandlerCount);
        }
        finally
        {
            firstBodyGate.TrySetResult();
            serverCts.Cancel();
            listener.Stop();
            lock (connections)
            {
                foreach (var connection in connections) connection.Dispose();
            }
            try
            {
                await serverLoop.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
            }
        }
    }
}
