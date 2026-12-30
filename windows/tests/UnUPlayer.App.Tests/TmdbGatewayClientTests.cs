using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using UnUPlayer.App.Library;
using UnUPlayer.App.Network;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class TmdbGatewayClientTests
{
    private const string BaseUrl = "https://gateway.example.com/tmdb";
    private const string ApiKey = "test-gateway-key";

    [Fact]
    public async Task SearchTvUsesGatewayPathAndApiKeyHeader()
    {
        string? apiKeyHeader = null;
        string? authorizationHeader = null;
        var handler = new StubHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(
                "https://gateway.example.com/tmdb/api/v1/tmdb/search/tv",
                request.RequestUri!.GetLeftPart(UriPartial.Path));
            Assert.Contains("year=2023", request.RequestUri.Query);
            Assert.Contains("language=zh-CN", request.RequestUri.Query);
            Assert.Contains("page=1", request.RequestUri.Query);
            apiKeyHeader = request.Headers.TryGetValues("X-API-Key", out var values) ? values.Single() : null;
            authorizationHeader = request.Headers.Authorization?.ToString();
            return JsonResponse("""
                {"page":1,"totalPages":1,"candidates":[
                    {"tmdbId":123,"name":"葬送的芙莉莲","originalName":"Sousou no Frieren",
                     "firstAirDate":"2023-09-29","backdropPath":"/bd1.jpg"},
                    {"tmdbId":999,"name":"别剧","firstAirDate":"2022-01-01"}
                ]}
                """);
        });
        using var http = new HttpClient(handler);
        using var client = new TmdbGatewayClient(http, BaseUrl, ApiKey, null, TimeSpan.Zero);
        var results = await client.SearchTvAsync("葬送的芙莉莲", 2023);

        Assert.Equal(ApiKey, apiKeyHeader);
        Assert.Null(authorizationHeader);
        Assert.Equal(2, results.Count);
        var hit = results[0];
        Assert.Equal(123, hit.TmdbId);
        Assert.Equal("葬送的芙莉莲", hit.Name);
        Assert.Equal("Sousou no Frieren", hit.OriginalName);
        Assert.Equal("2023-09-29", hit.FirstAirDate);
        Assert.Equal("/bd1.jpg", hit.BackdropPath);
    }

    [Fact]
    public async Task FetchTvDetailsParsesMetadata()
    {
        var handler = new StubHandler(request =>
        {
            Assert.Contains("language=zh-CN", request.RequestUri!.Query);
            return JsonResponse("""
                {"tvId":123,"name":"中文剧名","originalName":"Original","overview":"中文简介",
                 "voteAverage":8.6,"firstAirDate":"2026-07-01","posterPath":"/poster.jpg",
                 "backdropPath":"/backdrop.jpg","genres":["动画","奇幻"]}
                """);
        });
        using var http = new HttpClient(handler);
        using var client = new TmdbGatewayClient(http, BaseUrl, ApiKey, null, TimeSpan.Zero);
        var details = await client.FetchTvDetailsAsync(123);

        Assert.NotNull(details);
        Assert.Equal(123, details!.TmdbId);
        Assert.Equal("中文剧名", details.Name);
        Assert.Equal("Original", details.OriginalName);
        Assert.Equal("中文简介", details.Overview);
        Assert.Equal(8.6, details.VoteAverage);
        Assert.Equal([ "动画", "奇幻" ], details.Genres);
        Assert.Equal("/poster.jpg", details.PosterPath);
        Assert.Equal("/backdrop.jpg", details.BackdropPath);
        Assert.Null(await client.FetchTvDetailsAsync(0));
    }

    [Fact]
    public async Task SearchTvFallsBackToTraditionalChineseWhenSimplifiedHasNoChinese()
    {
        var languages = new List<string>();
        var handler = new StubHandler(request =>
        {
            var query = request.RequestUri!.Query;
            var language = query.Split('&').First(part => part.StartsWith("language=", StringComparison.Ordinal));
            languages.Add(language);
            return JsonResponse(language == "language=zh-CN"
                ? """{"candidates":[{"tmdbId":123,"name":"Sousou no Frieren"}]}"""
                : """{"candidates":[{"tmdbId":123,"name":"葬送的芙莉蓮","originalName":"Sousou no Frieren"}]}""");
        });
        using var http = new HttpClient(handler);
        using var client = new TmdbGatewayClient(http, BaseUrl, ApiKey, null, TimeSpan.Zero);
        var results = await client.SearchTvAsync("Sousou no Frieren");

        Assert.Equal(["language=zh-CN", "language=zh-TW"], languages);
        Assert.Equal("葬送的芙莉蓮", Assert.Single(results).Name);
    }

    [Fact]
    public async Task SearchTvPropagatesSimplifiedFailureWithoutTraditionalRequest()
    {
        var requests = 0;
        var handler = new StubHandler(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        using var http = new HttpClient(handler);
        using var client = new TmdbGatewayClient(http, BaseUrl, ApiKey, null, TimeSpan.Zero);
        var error = await Assert.ThrowsAsync<TmdbApiException>(() => client.SearchTvAsync("Frieren"));
        Assert.Equal(503, error.StatusCode);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task FetchTvImagePathsSelectsByLanguagePriorityAndToleratesLegacyResponse()
    {
        var handler = new StubHandler(request =>
        {
            Assert.Contains("language=zh-CN", request.RequestUri!.Query);
            return JsonResponse("""
                {"tvId":123,"imageBaseUrl":"https://image.tmdb.org/t/p","backdrops":[
                    {"filePath":"/en.jpg","language":"en"},
                    {"filePath":"/a.jpg","language":"zh"},
                    {"filePath":"/neutral.jpg"}
                ],"posters":[
                    {"filePath":"/p-en.jpg","language":"en"},
                    {"filePath":"/p-zh.jpg","language":"zh-CN"}
                ]}
                """);
        });
        using var http = new HttpClient(handler);
        using var client = new TmdbGatewayClient(http, BaseUrl, ApiKey, null, TimeSpan.Zero);
        var images = await client.FetchTvImagePathsAsync(123);
        Assert.Equal("/a.jpg", images.BackdropPath);
        Assert.Equal("/p-zh.jpg", images.PosterPath);
        Assert.Null((await client.FetchTvImagePathsAsync(0)).BackdropPath);

        var legacyHandler = new StubHandler(_ => JsonResponse("""{"tvId":123,"backdrops":[]}"""));
        using var legacyHttp = new HttpClient(legacyHandler);
        using var legacyClient = new TmdbGatewayClient(legacyHttp, BaseUrl, ApiKey, null, TimeSpan.Zero);
        Assert.Null((await legacyClient.FetchTvImagePathsAsync(123)).PosterPath);
    }

    [Fact]
    public async Task FetchSeasonImagesParsesStillPathsPosterAndEpisodes()
    {
        var handler = new StubHandler(request =>
        {
            Assert.Contains("language=zh-CN", request.RequestUri!.Query);
            return JsonResponse("""
                {"tvId":123,"seasonNumber":1,"posterPath":"/season1.jpg","episodes":[
                    {"episodeNumber":1,"name":"第一集","stillPath":"/s1.jpg"},
                    {"episodeNumber":2,"name":"第二集","stillPath":null},
                    {"episodeNumber":3,"name":"第三集","stillPath":"/s3.jpg"}
                ]}
                """);
        });
        using var http = new HttpClient(handler);
        using var client = new TmdbGatewayClient(http, BaseUrl, ApiKey, null, TimeSpan.Zero);
        var images = await client.FetchSeasonImagesAsync(123, 1);

        Assert.Equal("/season1.jpg", images.PosterPath);
        Assert.Equal(2, images.StillPaths.Count);
        Assert.Equal("/s1.jpg", images.StillPaths[1]);
        Assert.Equal("/s3.jpg", images.StillPaths[3]);
        Assert.Equal([1, 2, 3], images.Episodes.Select(episode => episode.EpisodeNumber));
        Assert.Equal("第一集", images.Episodes[0].Name);
        Assert.Empty((await client.FetchSeasonImagesAsync(123, -1)).StillPaths);
    }

    [Fact]
    public async Task InvalidSchemaAndIdentityMismatchAreRejected()
    {
        foreach (var responseBody in new[]
                 {
                     "{}",
                     """{"error":{"code":"UPSTREAM_FAILED","requestId":"request-1"}}""",
                 })
        {
            var handler = new StubHandler(_ => JsonResponse(responseBody));
            using var http = new HttpClient(handler);
            using var client = new TmdbGatewayClient(http, BaseUrl, ApiKey, null, TimeSpan.Zero);
            var error = await Assert.ThrowsAsync<TmdbApiException>(() => client.SearchTvAsync("Frieren"));
            Assert.Contains("响应格式无效", error.Message);
        }

        var imageHandler = new StubHandler(_ => JsonResponse("""{"tvId":456,"backdrops":[]}"""));
        using var imageHttp = new HttpClient(imageHandler);
        using var imageClient = new TmdbGatewayClient(imageHttp, BaseUrl, ApiKey, null, TimeSpan.Zero);
        var imageError = await Assert.ThrowsAsync<TmdbApiException>(() => imageClient.FetchTvImagePathsAsync(123));
        Assert.Contains("身份不匹配", imageError.Message);

        var seasonHandler = new StubHandler(_ => JsonResponse("""{"tvId":123,"seasonNumber":2,"episodes":[]}"""));
        using var seasonHttp = new HttpClient(seasonHandler);
        using var seasonClient = new TmdbGatewayClient(seasonHttp, BaseUrl, ApiKey, null, TimeSpan.Zero);
        var seasonError = await Assert.ThrowsAsync<TmdbApiException>(() => seasonClient.FetchSeasonImagesAsync(123, 1));
        Assert.Contains("身份不匹配", seasonError.Message);

        var detailHandler = new StubHandler(_ => JsonResponse("""{"tvId":456,"name":"中文剧名"}"""));
        using var detailHttp = new HttpClient(detailHandler);
        using var detailClient = new TmdbGatewayClient(detailHttp, BaseUrl, ApiKey, null, TimeSpan.Zero);
        Assert.Null(await detailClient.FetchTvDetailsAsync(123));
    }

    [Fact]
    public async Task ErrorEnvelopeCarriesStatusErrorCodeRequestIdAndRetryAfter()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent(
                """{"error":{"code":"RATE_LIMITED","requestId":"req-1","retryAfterSeconds":12}}""",
                Encoding.UTF8,
                "application/json"),
        });
        using var http = new HttpClient(handler);
        using var client = new TmdbGatewayClient(http, BaseUrl, ApiKey, null, TimeSpan.Zero);
        var error = await Assert.ThrowsAsync<TmdbApiException>(() => client.SearchTvAsync("Frieren"));
        Assert.Equal(429, error.StatusCode);
        Assert.Equal("RATE_LIMITED", error.ErrorCode);
        Assert.Equal("req-1", error.RequestId);
        Assert.Equal(12, error.RetryAfterSeconds);

        var headerHandler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Headers = { { "X-Request-Id", "req-header" } },
        });
        using var headerHttp = new HttpClient(headerHandler);
        using var headerClient = new TmdbGatewayClient(headerHttp, BaseUrl, ApiKey, null, TimeSpan.Zero);
        var headerError = await Assert.ThrowsAsync<TmdbApiException>(() => headerClient.SearchTvAsync("Frieren"));
        Assert.Equal(502, headerError.StatusCode);
        Assert.Equal("req-header", headerError.RequestId);
    }

    [Fact]
    public void ImageUrlUsesGatewayAssetRouteByDefaultAndExplicitBaseWhenProvided()
    {
        using var http = new HttpClient(new StubHandler(_ => JsonResponse("{}")));
        using var gatewayClient = new TmdbGatewayClient(http, BaseUrl, ApiKey, null, TimeSpan.Zero);
        Assert.Equal(
            "https://gateway.example.com/tmdb/asset/tmdb?path=%2Ft%2Fp%2Fw780%2Fposter.jpg",
            gatewayClient.ImageUrl("/poster.jpg"));
        Assert.Equal(
            "https://gateway.example.com/tmdb/asset/tmdb?path=%2Ft%2Fp%2Foriginal%2Fbackdrop.jpg",
            gatewayClient.ImageUrl("/backdrop.jpg", "original"));
        Assert.Throws<ArgumentException>(() => gatewayClient.ImageUrl("../secret.jpg"));
        Assert.Throws<ArgumentException>(() => gatewayClient.ImageUrl("/poster.jpg", "w780?x=1"));
        Assert.Throws<ArgumentException>(() => gatewayClient.ImageUrl("/poster.jpg", "w999"));
        Assert.Throws<ArgumentException>(() => gatewayClient.ImageUrl("/nested/poster.jpg"));
        Assert.Throws<ArgumentException>(() => gatewayClient.ImageUrl("/poster.svg"));
        Assert.Throws<ArgumentException>(() => gatewayClient.ImageUrl("/bad name.jpg"));

        using var directClient = new TmdbGatewayClient(
            http,
            BaseUrl,
            ApiKey,
            "https://image.tmdb.org/t/p",
            TimeSpan.Zero);
        Assert.Equal("https://image.tmdb.org/t/p/w780/poster.jpg", directClient.ImageUrl("/poster.jpg"));
    }

    [Fact]
    public void ImageUrlUsesResolvedGatewayBaseFromRuntimeSnapshot()
    {
        try
        {
            GatewayConnectionPolicy.Configure(
                new GatewayConnectionOptions("", false, "https://gateway.example.com/prefix"),
                "0123456789abcdef");
            using var http = new HttpClient(new StubHandler(_ => JsonResponse("{}")));
            using var client = new TmdbGatewayClient(http, null, null, null, TimeSpan.Zero);
            Assert.Equal(
                "https://gateway.example.com/prefix/tmdb/asset/tmdb?path=%2Ft%2Fp%2Fw780%2Fposter.jpg",
                client.ImageUrl("/poster.jpg"));
        }
        finally
        {
            GatewayConnectionPolicy.ResetForTests();
        }
    }

    [Fact]
    public async Task DefaultClientUsesCapturedSnapshotTransportAfterGlobalChange()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        TmdbGatewayClient client;
        try
        {
            GatewayConnectionPolicy.Configure(
                new GatewayConnectionOptions("127.0.0.1", false, $"https://gateway.invalid:{port}/prefix"),
                "0123456789abcdef");
            client = new TmdbGatewayClient(null, null, null, null, TimeSpan.Zero);
        }
        finally
        {
            GatewayConnectionPolicy.ResetForTests();
        }
        using var acceptCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var acceptedTcs = new TaskCompletionSource<TcpClient>(TaskCreationOptions.RunContinuationsAsynchronously);
        var acceptLoop = Task.Run(async () =>
        {
            try
            {
                var connection = await listener.AcceptTcpClientAsync(acceptCts.Token);
                acceptedTcs.TrySetResult(connection);
            }
            catch (OperationCanceledException)
            {
                acceptedTcs.TrySetCanceled();
            }
            catch (ObjectDisposedException)
            {
                acceptedTcs.TrySetCanceled();
            }
        });
        try
        {
            using (client)
            {
                var requestTask = client.SearchTvAsync("示例");
                using var accepted = await acceptedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                accepted.Close();
                await Assert.ThrowsAsync<TmdbApiException>(
                    () => requestTask.WaitAsync(TimeSpan.FromSeconds(5)));
            }
        }
        finally
        {
            GatewayConnectionPolicy.ResetForTests();
            listener.Stop();
            await acceptLoop.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void ExplicitCustomBaseRequiresApiKeyAndRejectsPlaintext()
    {
        using var http = new HttpClient(new StubHandler(_ => JsonResponse("{}")));
        Assert.Throws<ArgumentException>(() => new TmdbGatewayClient(http, "https://custom.example.com/tmdb"));
        Assert.Throws<ArgumentException>(() => new TmdbGatewayClient(http, "http://gateway.example.com/tmdb", ApiKey));
        Assert.Throws<ArgumentException>(() => new TmdbGatewayClient(http, "http://127.0.0.1:8080/tmdb", ApiKey));
        using var custom = new TmdbGatewayClient(http, "https://custom.example.com/tmdb", ApiKey);
        Assert.Equal(
            "https://custom.example.com/tmdb/asset/tmdb?path=%2Ft%2Fp%2Fw780%2Fposter.jpg",
            custom.ImageUrl("/poster.jpg"));
        try
        {
            GatewayConnectionPolicy.Configure(
                new GatewayConnectionOptions("", false, "https://gateway.example.com/prefix"),
                "0123456789abcdef");
            Assert.Throws<ArgumentException>(
                () => new TmdbGatewayClient(http, "https://gateway.example.com/prefix/tmdb2"));
            using var snapshotBase = new TmdbGatewayClient(http, "https://gateway.example.com/prefix/tmdb");
            Assert.Equal(
                "https://gateway.example.com/prefix/tmdb/asset/tmdb?path=%2Ft%2Fp%2Fw780%2Fposter.jpg",
                snapshotBase.ImageUrl("/poster.jpg"));
        }
        finally
        {
            GatewayConnectionPolicy.ResetForTests();
        }
    }

    [Fact]
    public async Task CrossOriginRedirectedResponseIsRejected()
    {
        var handler = new StubHandler(_ =>
        {
            var response = JsonResponse("""{"candidates":[]}""");
            response.RequestMessage = new HttpRequestMessage(
                HttpMethod.Get,
                "https://evil.example.com/tmdb/api/v1/tmdb/search/tv");
            return response;
        });
        using var http = new HttpClient(handler);
        using var client = new TmdbGatewayClient(http, BaseUrl, ApiKey, null, TimeSpan.Zero);
        var error = await Assert.ThrowsAsync<TmdbApiException>(() => client.SearchTvAsync("Frieren"));
        Assert.Contains("来源与请求不一致", error.Message);
    }

    [Fact]
    public async Task SearchTvIgnoresJapaneseOriginalNameWhenDecidingTraditionalFallback()
    {
        var languages = new List<string>();
        var handler = new StubHandler(request =>
        {
            var query = request.RequestUri!.Query;
            var language = query.Split('&').First(part => part.StartsWith("language=", StringComparison.Ordinal));
            languages.Add(language);
            return JsonResponse(language == "language=zh-CN"
                ? """{"candidates":[{"tmdbId":123,"name":"Sousou no Frieren","originalName":"葬送のフリーレン"}]}"""
                : """{"candidates":[{"tmdbId":123,"name":"葬送的芙莉蓮","originalName":"Sousou no Frieren"}]}""");
        });
        using var http = new HttpClient(handler);
        using var client = new TmdbGatewayClient(http, BaseUrl, ApiKey, null, TimeSpan.Zero);
        var results = await client.SearchTvAsync("Frieren");
        Assert.Equal(["language=zh-CN", "language=zh-TW"], languages);
        Assert.Equal("葬送的芙莉蓮", Assert.Single(results).Name);

        var kanaLanguages = new List<string>();
        var kanaHandler = new StubHandler(request =>
        {
            var query = request.RequestUri!.Query;
            var language = query.Split('&').First(part => part.StartsWith("language=", StringComparison.Ordinal));
            kanaLanguages.Add(language);
            return JsonResponse(language == "language=zh-CN"
                ? """{"candidates":[{"tmdbId":123,"name":"葬送のフリーレン"}]}"""
                : """{"candidates":[{"tmdbId":123,"name":"葬送的芙莉蓮"}]}""");
        });
        using var kanaHttp = new HttpClient(kanaHandler);
        using var kanaClient = new TmdbGatewayClient(kanaHttp, BaseUrl, ApiKey, null, TimeSpan.Zero);
        var kanaResults = await kanaClient.SearchTvAsync("Frieren");
        Assert.Equal(["language=zh-CN", "language=zh-TW"], kanaLanguages);
        Assert.Equal("葬送的芙莉蓮", Assert.Single(kanaResults).Name);
    }

    [Fact]
    public async Task SearchTvTraditionalFallbackFailureReturnsSimplified()
    {
        var requests = 0;
        var handler = new StubHandler(_ =>
        {
            requests++;
            return requests == 1
                ? JsonResponse("""{"candidates":[{"tmdbId":123,"name":"Sousou no Frieren"}]}""")
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        using var http = new HttpClient(handler);
        using var client = new TmdbGatewayClient(http, BaseUrl, ApiKey, null, TimeSpan.Zero);
        var results = await client.SearchTvAsync("Sousou no Frieren");
        Assert.Equal(2, requests);
        Assert.Equal("Sousou no Frieren", Assert.Single(results).Name);
    }

    [Fact]
    public async Task RetryAfterHeaderIsRecordedBeforeUnreadableErrorBodyAndDelaysNextRequest()
    {
        var requestStarts = new List<long>();
        var throwingContent = new ThrowingStreamContent();
        var handler = new StubHandler(_ =>
        {
            requestStarts.Add(Environment.TickCount64);
            if (requestStarts.Count == 1)
            {
                var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = throwingContent,
                };
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
                return response;
            }
            return JsonResponse("""{"candidates":[{"tmdbId":1,"name":"芙莉莲"}]}""");
        });
        using var http = new HttpClient(handler);
        using var client = new TmdbGatewayClient(http, BaseUrl, ApiKey, null, TimeSpan.FromMilliseconds(50));
        var error = await Assert.ThrowsAsync<TmdbApiException>(() => client.SearchTvAsync("Frieren"));
        Assert.Equal(429, error.StatusCode);
        Assert.Equal(1, error.RetryAfterSeconds);
        Assert.True(throwingContent.ReadAttempted, "错误体读取路径未被执行");
        var results = await client.SearchTvAsync("Frieren");
        Assert.Equal(1, Assert.Single(results).TmdbId);
        Assert.Equal(2, requestStarts.Count);
        Assert.True(
            requestStarts[1] - requestStarts[0] >= 800,
            "Retry-After 退避未在错误体读取前生效");
    }

    [Fact]
    public async Task TooManyRequestsWithoutRetryAfterUsesDefaultBackoff()
    {
        var requests = 0;
        var handler = new StubHandler(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        });
        using var http = new HttpClient(handler);
        using var client = new TmdbGatewayClient(http, BaseUrl, ApiKey, null, TimeSpan.FromMilliseconds(50));
        var error = await Assert.ThrowsAsync<TmdbApiException>(() => client.SearchTvAsync("Frieren"));
        Assert.Equal(429, error.StatusCode);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.SearchTvAsync("Frieren", ct: cts.Token));
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task DefaultSharedGateThrottlesSequentialRequests()
    {
        var starts = new List<long>();
        var handler = new StubHandler(_ =>
        {
            starts.Add(Environment.TickCount64);
            return JsonResponse("""{"candidates":[{"tmdbId":1,"name":"芙莉莲"}]}""");
        });
        using var http = new HttpClient(handler);
        using var client = new TmdbGatewayClient(http, BaseUrl, ApiKey);
        await client.SearchTvAsync("A");
        await client.SearchTvAsync("B");
        Assert.Equal(2, starts.Count);
        Assert.True(starts[1] - starts[0] >= 900, "默认共享节流门未间隔请求");
    }

    [Fact]
    public async Task OversizedResponsesAreBoundedForSuccessAndError()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new UnknownLengthContent(new byte[(int)TmdbGatewayClient.MaxResponseBytes + 1]),
        });
        using var http = new HttpClient(handler);
        using var client = new TmdbGatewayClient(http, BaseUrl, ApiKey, null, TimeSpan.Zero);
        var streamedError = await Assert.ThrowsAsync<TmdbApiException>(() => client.SearchTvAsync("Frieren"));
        Assert.Contains("大小上限", streamedError.Message);

        var knownHandler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                new string('x', (int)TmdbGatewayClient.MaxResponseBytes + 1),
                Encoding.UTF8,
                "application/json"),
        });
        using var knownHttp = new HttpClient(knownHandler);
        using var knownClient = new TmdbGatewayClient(knownHttp, BaseUrl, ApiKey, null, TimeSpan.Zero);
        var knownError = await Assert.ThrowsAsync<TmdbApiException>(() => knownClient.SearchTvAsync("Frieren"));
        Assert.Contains("大小上限", knownError.Message);

        var errorHandler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent(
                """{"error":{"code":"BIG_ERROR","requestId":"req-big"}}""" +
                new string(' ', (int)TmdbGatewayClient.MaxErrorResponseBytes + 1),
                Encoding.UTF8,
                "application/json"),
        });
        using var errorHttp = new HttpClient(errorHandler);
        using var errorClient = new TmdbGatewayClient(errorHttp, BaseUrl, ApiKey, null, TimeSpan.Zero);
        var statusError = await Assert.ThrowsAsync<TmdbApiException>(() => errorClient.SearchTvAsync("Frieren"));
        Assert.Equal(502, statusError.StatusCode);
        Assert.Null(statusError.ErrorCode);
    }

    [Fact]
    public async Task DisposeWhileRequestInFlightCancelsAndRejectsFurtherCalls()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new AsyncStubHandler(async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return JsonResponse("{}");
        });
        using var http = new HttpClient(handler);
        var client = new TmdbGatewayClient(http, BaseUrl, ApiKey, null, TimeSpan.Zero);
        var task = client.SearchTvAsync("Frieren");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        client.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => task.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.SearchTvAsync("Frieren"));
        client.Dispose();
    }

    [Fact]
    public async Task SearchTvHonorsPreCanceledToken()
    {
        var requests = 0;
        var handler = new StubHandler(_ =>
        {
            requests++;
            return JsonResponse("""{"candidates":[]}""");
        });
        using var http = new HttpClient(handler);
        using var client = new TmdbGatewayClient(http, BaseUrl, ApiKey, null, TimeSpan.Zero);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.SearchTvAsync("Frieren", ct: cts.Token));
        Assert.Equal(0, requests);
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(_handler(request));
    }

    private sealed class AsyncStubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public AsyncStubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            _handler(request, cancellationToken);
    }

    private sealed class ThrowingStreamContent : HttpContent
    {
        private readonly ThrowingReadStream _stream = new();

        public bool ReadAttempted => _stream.ReadAttempted;

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(_stream);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.FromException(new IOException("不应序列化测试错误体"));

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class ThrowingReadStream : Stream
    {
        private int _readAttempted;

        public bool ReadAttempted => Volatile.Read(ref _readAttempted) != 0;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Volatile.Write(ref _readAttempted, 1);
            throw new OperationCanceledException();
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            Volatile.Write(ref _readAttempted, 1);
            return ValueTask.FromException<int>(new OperationCanceledException());
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class UnknownLengthContent : HttpContent
    {
        private readonly byte[] _bytes;

        public UnknownLengthContent(byte[] bytes)
        {
            _bytes = bytes;
        }

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new MemoryStream(_bytes, writable: false));

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(_bytes.AsMemory()).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
