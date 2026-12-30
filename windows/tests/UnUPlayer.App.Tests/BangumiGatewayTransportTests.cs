using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using UnUPlayer.App.Danmaku;
using UnUPlayer.App.Library;
using UnUPlayer.App.Network;
using UnUPlayer.App.Schedule;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class BangumiGatewayTransportTests
{
    private const string GatewayBase = "https://gateway.example.com/prefix";
    private const string GatewayKey = "0123456789abcdef";

    [Fact]
    public async Task PreciseBroadcastRequestsOnlyUseTheGatewayAndPaddedQuarter()
    {
        var handler = new RecordingHandler(_ => JsonResponse("[]"));
        using var http = new HttpClient(handler);
        using var direct = new BangumiScrapeClient(http, minRequestInterval: TimeSpan.Zero);
        Assert.Null(await direct.GetBroadcastDataAsync(2026, 7));
        using var gateway = new BangumiScrapeClient(http, minRequestInterval: TimeSpan.Zero, gateway: CreateSnapshot());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => gateway.GetBroadcastDataAsync(2026, 8));
        Assert.NotNull(await gateway.GetBroadcastDataAsync(2026, 7));
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://gateway.example.com/prefix/bgm/bd/2026/07", request.Uri.AbsoluteUri);
        Assert.Equal(GatewayKey, Assert.Single(request.Headers["X-API-Key"]));
    }

    [Fact]
    public async Task ScrapeClientUsesGatewayRoutesAndMapsPosterUrl()
    {
        var snapshot = CreateSnapshot();
        var handler = new RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/prefix/bgm/q")
            {
                return JsonResponse("""
                    {"data":[{"id":1,"type":2,"name":"Sample","name_cn":"示例","images":{"large":"https://lain.bgm.tv/pic/cover/l/a.jpg"}}]}
                    """);
            }
            if (path == "/prefix/bgm/s/1")
            {
                return JsonResponse("""
                    {"id":1,"type":2,"name":"Sample","name_cn":"示例","images":{"large":"https://lain.bgm.tv/pic/cover/l/a.jpg"}}
                    """);
            }
            if (path == "/prefix/bgm/e/1")
            {
                return JsonResponse("""
                    {"data":[{"id":11,"type":0,"sort":1,"ep":1,"name":"第一话","airdate":"2024-04-01"}]}
                    """);
            }
            if (path == "/prefix/bgm/cal")
            {
                return JsonResponse("[]");
            }
            if (path == "/prefix/bgm/sn/2024/1")
            {
                return JsonResponse("""
                    {"data":[{"id":1,"type":2,"name":"Sample","name_cn":"示例","images":{"large":"https://lain.bgm.tv/pic/cover/l/a.jpg"}}],"total":1,"truncated":true}
                    """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        using var client = new BangumiScrapeClient(
            http,
            GatewayEndpointResolver.BangumiApiBaseUrl(snapshot),
            TimeSpan.Zero,
            null,
            snapshot);

        var search = await client.SearchAsync("示例", limit: 20);
        var subject = await client.GetSubjectAsync(1);
        var episodes = await client.GetEpisodesAsync(1);
        var calendar = await client.GetCalendarJsonAsync();
        var season = await client.GetSeasonSubjectsAsync(2024, 1);

        Assert.Single(search);
        Assert.Equal("https://gateway.example.com/prefix/bgm/i/pic/cover/l/a.jpg", search[0].PosterUrl);
        Assert.NotNull(subject);
        Assert.Equal("https://gateway.example.com/prefix/bgm/i/pic/cover/l/a.jpg", subject!.PosterUrl);
        Assert.Single(episodes);
        Assert.Equal("[]", calendar);
        Assert.True(season.Truncated);
        Assert.Single(season.Subjects);

        Assert.Equal(5, handler.Requests.Count);
        Assert.All(handler.Requests, request =>
            Assert.Equal(GatewayKey, Assert.Single(request.Headers["X-API-Key"])));
        Assert.Equal("https://gateway.example.com/prefix/bgm/q", handler.Requests[0].Uri.AbsoluteUri);
        Assert.Equal(HttpMethod.Post, handler.Requests[0].Method);
        using (var body = JsonDocument.Parse(handler.Requests[0].Body!))
        {
            Assert.Equal("示例", body.RootElement.GetProperty("k").GetString());
            Assert.Equal(20, body.RootElement.GetProperty("limit").GetInt32());
            Assert.Equal(0, body.RootElement.GetProperty("offset").GetInt32());
            Assert.Equal("match", body.RootElement.GetProperty("sort").GetString());
        }
        Assert.Equal("https://gateway.example.com/prefix/bgm/s/1", handler.Requests[1].Uri.AbsoluteUri);
        Assert.Equal(
            "https://gateway.example.com/prefix/bgm/e/1?type=0&limit=100&offset=0",
            handler.Requests[2].Uri.AbsoluteUri);
        Assert.Equal("https://gateway.example.com/prefix/bgm/cal", handler.Requests[3].Uri.AbsoluteUri);
        Assert.Equal("https://gateway.example.com/prefix/bgm/sn/2024/1", handler.Requests[4].Uri.AbsoluteUri);
    }

    [Fact]
    public async Task CommentClientUsesGatewayRoutesAndAuth()
    {
        var snapshot = CreateSnapshot();
        var handler = new RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/prefix/bgm/c/1") return JsonResponse("""{"data":[],"total":0}""");
            if (path == "/prefix/bgm/t/1") return JsonResponse("""{"data":[],"total":0}""");
            if (path == "/prefix/bgm/d/2")
            {
                return JsonResponse("""
                    {"id":2,"replies":[{"id":501,"content":"主楼","creatorID":77,"createdAt":100,"replies":[]}]}
                    """);
            }
            if (path == "/prefix/bgm/rv/1") return JsonResponse("""{"data":[],"total":0}""");
            if (path == "/prefix/bgm/rd/3") return JsonResponse("""{"id":3,"title":"标题","content":"正文"}""");
            if (path == "/prefix/bgm/rdc/3") return JsonResponse("[]");
            if (path == "/prefix/bgm/ec/4") return JsonResponse("[]");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(
            http,
            GatewayEndpointResolver.BangumiApiBaseUrl(snapshot),
            TimeSpan.Zero,
            null,
            snapshot);

        var comments = await client.GetSubjectCommentsAsync(1);
        var topics = await client.GetSubjectTopicsAsync(1);
        var detail = await client.GetTopicDetailAsync(2);
        var reviews = await client.GetSubjectReviewsAsync(1);
        var reviewDetail = await client.GetReviewDetailAsync(3);
        var episodeComments = await client.GetEpisodeCommentsAsync(4);

        Assert.Empty(comments.Comments);
        Assert.Empty(topics.Topics);
        Assert.Equal(2, detail.TopicId);
        Assert.Empty(reviews.Reviews);
        Assert.Equal("标题", reviewDetail.Title);
        Assert.Empty(episodeComments);

        Assert.Equal(7, handler.Requests.Count);
        Assert.All(handler.Requests, request =>
            Assert.Equal(GatewayKey, Assert.Single(request.Headers["X-API-Key"])));
        Assert.Equal(
            "https://gateway.example.com/prefix/bgm/c/1?limit=20&offset=0",
            handler.Requests[0].Uri.AbsoluteUri);
        Assert.Equal(
            "https://gateway.example.com/prefix/bgm/t/1?limit=20&offset=0",
            handler.Requests[1].Uri.AbsoluteUri);
        Assert.Equal("https://gateway.example.com/prefix/bgm/d/2", handler.Requests[2].Uri.AbsoluteUri);
        Assert.Equal(
            "https://gateway.example.com/prefix/bgm/rv/1?limit=20&offset=0",
            handler.Requests[3].Uri.AbsoluteUri);
        Assert.Equal("https://gateway.example.com/prefix/bgm/rd/3", handler.Requests[4].Uri.AbsoluteUri);
        Assert.Equal("https://gateway.example.com/prefix/bgm/rdc/3", handler.Requests[5].Uri.AbsoluteUri);
        Assert.Equal("https://gateway.example.com/prefix/bgm/ec/4", handler.Requests[6].Uri.AbsoluteUri);
    }

    [Fact]
    public async Task ImagePoliciesAndCachesUseGatewayEndpointAndAuth()
    {
        var snapshot = CreateSnapshot();
        var gatewayImageUrl = "https://gateway.example.com/prefix/bgm/i/pic/user/1.jpg";
        var imageBytes = new byte[] { 1, 2, 3, 4 };
        var handler = new RecordingHandler(_ => ImageResponse(imageBytes));
        var root = TestFiles.CreateDirectory("gateway-poster-");
        try
        {
            GatewayConnectionPolicy.Configure(snapshot.Options, snapshot.ApiKey);
            Assert.NotNull(BangumiAvatarPolicy.Normalize(gatewayImageUrl));
            Assert.Equal(BangumiImageUrlPolicy.AutoLoad, BangumiContentImagePolicy.Classify(gatewayImageUrl));

            using var http = new HttpClient(handler);
            using var avatarCache = new BangumiAvatarCache(http, TimeSpan.Zero);
            using var contentCache = new BangumiContentImageCache(http, TimeSpan.Zero);
            Assert.Equal(imageBytes, await avatarCache.LoadAsync(gatewayImageUrl));
            Assert.Equal(imageBytes, await contentCache.LoadAsync(gatewayImageUrl));

            using var posterCache = new LibraryPosterCache(root, http, TimeSpan.Zero);
            var poster = await posterCache.DownloadAsync(1, gatewayImageUrl);
            Assert.True(poster.Downloaded);
            Assert.NotNull(poster.Path);
            Assert.True(File.Exists(poster.Path));

            Assert.Equal(3, handler.Requests.Count);
            Assert.All(handler.Requests, request =>
            {
                Assert.Equal(GatewayKey, Assert.Single(request.Headers["X-API-Key"]));
                Assert.StartsWith("UnU-Player/", Assert.Single(request.Headers["User-Agent"]));
            });
        }
        finally
        {
            GatewayConnectionPolicy.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task DanmakuAccessUsesCustomGatewayBaseAndKey()
    {
        var snapshot = CreateSnapshot();
        var handler = new RecordingHandler(_ => JsonResponse("""{"animes":[]}"""));
        try
        {
            GatewayConnectionPolicy.Configure(snapshot.Options, snapshot.ApiKey);
            using var http = new HttpClient(handler);
            using var client = DanmakuAccess.CreateClient(
                new DanmakuSettings { UseProxy = true },
                http,
                TimeSpan.Zero);
            Assert.NotNull(client);
            await client!.SearchAnimeAsync("示例");

            var request = Assert.Single(handler.Requests);
            Assert.StartsWith(
                "https://gateway.example.com/prefix/dandan/api/v2/search/anime",
                request.Uri.AbsoluteUri);
            Assert.Equal($"Bearer {GatewayKey}", Assert.Single(request.Headers["Authorization"]));
        }
        finally
        {
            GatewayConnectionPolicy.ResetForTests();
        }
    }

    [Fact]
    public async Task CommentClientMapsRichImagesAvatarsAndRewrittenHostsToGateway()
    {
        var snapshot = CreateSnapshot();
        var handler = new RecordingHandler(request =>
        {
            Assert.Equal("/prefix/bgm/c/1", request.RequestUri!.AbsolutePath);
            return JsonResponse("""
                {"data":[{"id":10,"comment":"前[photo=162794]89/20/905741.jpg[/photo][img]https://lain.bgm.tv/pic/photo/l/raw.jpg[/img][img]https://public.example/custom/i/pic/photo/l/rewritten.jpg[/img](bgm1)","rate":8,"type":1,"updatedAt":100,"user":{"id":7,"username":"u","nickname":"n","avatar":{"small":"https://lain.bgm.tv/pic/user/s/7.jpg","medium":"https://public.example/custom/i/pic/user/m/7.jpg"}}}],"total":1}
                """);
        });
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(
            http,
            GatewayEndpointResolver.BangumiApiBaseUrl(snapshot),
            TimeSpan.Zero,
            null,
            snapshot);

        var page = await client.GetSubjectCommentsAsync(1);

        var comment = Assert.Single(page.Comments);
        Assert.Equal("https://gateway.example.com/prefix/bgm/i/pic/user/s/7.jpg", comment.Author.AvatarUrl);
        Assert.NotNull(comment.RichContent);
        var images = comment.RichContent!.Nodes
            .OfType<BangumiRichTextNode.ImagePlaceholder>()
            .Select(node => node.Url)
            .ToList();
        Assert.Equal(
            [
                "https://gateway.example.com/prefix/bgm/i/pic/photo/l/89/20/905741.jpg",
                "https://gateway.example.com/prefix/bgm/i/pic/photo/l/raw.jpg",
                "https://gateway.example.com/prefix/bgm/i/pic/photo/l/rewritten.jpg",
            ],
            images);
        Assert.Contains(comment.RichContent.Nodes, node => node is BangumiRichTextNode.Emoji { Code: "bgm1" });
    }

    [Fact]
    public async Task ReviewAndEpisodeClientsMapGatewayImages()
    {
        var snapshot = CreateSnapshot();
        var handler = new RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/prefix/bgm/rd/3")
            {
                return JsonResponse("""
                    {"id":3,"title":"标题","content":"[img]https://lain.bgm.tv/pic/photo/l/r.jpg[/img]","uid":9,"user":{"id":9,"nickname":"n","avatar":{"small":"https://public.example/custom/i/pic/user/s/9.jpg"}},"createdAt":100}
                    """);
            }
            if (path == "/prefix/bgm/rdc/3") return JsonResponse("[]");
            if (path == "/prefix/bgm/ec/4")
            {
                return JsonResponse("""
                    [{"id":5,"mainID":4,"creatorID":8,"content":"[photo=1]a/b.jpg[/photo]","createdAt":100,"user":{"id":8,"nickname":"n","avatar":{"small":"https://lain.bgm.tv/pic/user/s/8.jpg"}},"replies":[{"id":6,"mainID":4,"creatorID":9,"relatedID":5,"content":"回复[img]https://public.example/px/i/img/smiles/bgm/01.png[/img]","createdAt":101,"user":{"id":9,"nickname":"m","avatar":{"small":"https://lain.bgm.tv/pic/user/s/9.jpg"}}}]}]
                    """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(
            http,
            GatewayEndpointResolver.BangumiApiBaseUrl(snapshot),
            TimeSpan.Zero,
            null,
            snapshot);

        var review = await client.GetReviewDetailAsync(3);
        var episode = Assert.Single(await client.GetEpisodeCommentsAsync(4));

        Assert.Equal("https://gateway.example.com/prefix/bgm/i/pic/user/s/9.jpg", review.MainPost.Author.AvatarUrl);
        Assert.Equal(
            "https://gateway.example.com/prefix/bgm/i/pic/photo/l/r.jpg",
            Assert.Single(review.MainPost.RichContent!.Nodes.OfType<BangumiRichTextNode.ImagePlaceholder>()).Url);
        Assert.Equal("https://gateway.example.com/prefix/bgm/i/pic/user/s/8.jpg", episode.Author.AvatarUrl);
        Assert.Equal(
            "https://gateway.example.com/prefix/bgm/i/pic/photo/l/a/b.jpg",
            Assert.Single(episode.RichContent!.Nodes.OfType<BangumiRichTextNode.ImagePlaceholder>()).Url);
        var reply = Assert.Single(episode.Replies);
        Assert.Equal("https://gateway.example.com/prefix/bgm/i/pic/user/s/9.jpg", reply.Author.AvatarUrl);
        Assert.Equal(
            "https://gateway.example.com/prefix/bgm/i/img/smiles/bgm/01.png",
            Assert.Single(reply.RichContent!.Nodes.OfType<BangumiRichTextNode.ImagePlaceholder>()).Url);
    }

    [Fact]
    public void EmojiImageUrlAndCalendarPostersUseCurrentGatewayImageBase()
    {
        var snapshot = CreateSnapshot();
        GatewayConnectionPolicy.Configure(snapshot.Options, snapshot.ApiKey);
        try
        {
            var emojiUrl = BangumiContentImagePolicy.EmojiImageUrl("bgm1");
            Assert.Equal(
                "https://gateway.example.com/prefix/bgm/i/img/smiles/bgm/01.png",
                emojiUrl);
            Assert.Equal(BangumiImageUrlPolicy.AutoLoad, BangumiContentImagePolicy.Classify(emojiUrl));

            const string calendarJson = """
                [{"weekday":{"id":1},"items":[
                  {"id":101,"type":2,"name":"A","name_cn":"甲","images":{"large":"https://lain.bgm.tv/pic/cover/l/101.jpg"}},
                  {"id":102,"type":2,"name":"B","name_cn":"乙","images":{"large":"https://public.example/custom/i/pic/cover/l/102.jpg"}},
                  {"id":103,"type":2,"name":"C","name_cn":"丙","images":{"large":"https://lain.bgm.tv/pic/cover/l/103.jpg#fragment"}}
                ]}]
                """;
            var entries = ScheduleCalendarParser.Parse(calendarJson);
            Assert.Equal(3, entries.Count);
            var bySubject = entries.ToDictionary(entry => entry.SubjectId);
            Assert.Equal(
                "https://gateway.example.com/prefix/bgm/i/pic/cover/l/101.jpg",
                bySubject[101].PosterUrl);
            Assert.Equal(
                "https://gateway.example.com/prefix/bgm/i/pic/cover/l/102.jpg",
                bySubject[102].PosterUrl);
            Assert.Null(bySubject[103].PosterUrl);
        }
        finally
        {
            GatewayConnectionPolicy.ResetForTests();
        }
    }

    [Fact]
    public async Task ExplicitGatewaySnapshotClientUsesSnapshotTransportOptions()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        GatewayConnectionPolicy.Configure(
            new GatewayConnectionOptions("127.0.0.1", false, $"https://gateway.invalid:{port}/prefix"),
            GatewayKey);
        var snapshot = GatewayConnectionPolicy.Snapshot;
        GatewayConnectionPolicy.ResetForTests();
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
            using var client = new BangumiScrapeClient(
                null,
                BangumiScrapeClient.DefaultBaseUrl,
                TimeSpan.Zero,
                null,
                snapshot);
            var requestTask = client.GetSubjectAsync(1);
            using var accepted = await acceptedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            accepted.Close();
            await Assert.ThrowsAsync<BangumiApiException>(() => requestTask.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            GatewayConnectionPolicy.ResetForTests();
            listener.Stop();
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
    public async Task DanmakuAccessClientUsesCapturedSnapshotTransportAfterGlobalChange()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        GatewayConnectionPolicy.Configure(
            new GatewayConnectionOptions("127.0.0.1", false, $"https://gateway.invalid:{port}/prefix"),
            GatewayKey);
        var client = DanmakuAccess.CreateClient(new DanmakuSettings { UseProxy = true }, null, TimeSpan.Zero);
        GatewayConnectionPolicy.ResetForTests();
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
            Assert.NotNull(client);
            using (client)
            {
                var requestTask = client!.SearchAnimeAsync("示例");
                using var accepted = await acceptedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                accepted.Close();
                await Assert.ThrowsAsync<DandanplayApiException>(
                    () => requestTask.WaitAsync(TimeSpan.FromSeconds(5)));
            }
        }
        finally
        {
            GatewayConnectionPolicy.ResetForTests();
            listener.Stop();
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

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task RetryAfterBackoffIsNotOverwrittenByWaitingRequestSlot(HttpStatusCode status)
    {
        var firstSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestCount = 0;
        var handler = new AsyncHandler(async (request, ct) =>
        {
            var index = Interlocked.Increment(ref requestCount);
            if (index == 1)
            {
                firstSeen.TrySetResult();
                await Task.Delay(50, ct);
                var response = new HttpResponseMessage(status);
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
                return response;
            }
            return JsonResponse("""{"id":2,"type":2,"name":"示例"}""");
        });
        using var http = new HttpClient(handler);
        using var client = new BangumiScrapeClient(
            http,
            BangumiScrapeClient.DefaultBaseUrl,
            TimeSpan.FromMilliseconds(500));
        var firstTask = client.GetSubjectAsync(1);
        await firstSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopwatch = Stopwatch.StartNew();
        var secondTask = client.GetSubjectAsync(2);
        var firstError = await Assert.ThrowsAsync<BangumiApiException>(() => firstTask);
        Assert.Equal((int)status, firstError.StatusCode);
        var second = await secondTask;
        stopwatch.Stop();

        Assert.NotNull(second);
        Assert.True(
            stopwatch.ElapsedMilliseconds >= 800,
            $"第二次请求过早发出: {stopwatch.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task CommentClientRetryAfterBackoffIsNotOverwrittenByWaitingRequestSlot()
    {
        var firstSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestCount = 0;
        var handler = new AsyncHandler(async (request, ct) =>
        {
            var index = Interlocked.Increment(ref requestCount);
            if (index == 1)
            {
                firstSeen.TrySetResult();
                await Task.Delay(50, ct);
                var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
                return response;
            }
            return JsonResponse("""{"data":[],"total":0}""");
        });
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(
            http,
            BangumiCommentClient.DefaultBaseUrl,
            TimeSpan.FromMilliseconds(500));
        var firstTask = client.GetSubjectCommentsAsync(1);
        await firstSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopwatch = Stopwatch.StartNew();
        var secondTask = client.GetSubjectCommentsAsync(2);
        var firstError = await Assert.ThrowsAsync<BangumiCommentApiException>(() => firstTask);
        Assert.Equal(503, firstError.StatusCode);
        var second = await secondTask;
        stopwatch.Stop();

        Assert.Empty(second.Comments);
        Assert.True(
            stopwatch.ElapsedMilliseconds >= 800,
            $"第二次评论请求过早发出: {stopwatch.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task ImageCachesMapOfficialAndRewrittenUrlsToGatewayAtEntry()
    {
        var snapshot = CreateSnapshot();
        var imageBytes = new byte[] { 1, 2, 3, 4 };
        var handler = new RecordingHandler(_ => ImageResponse(imageBytes));
        var root = TestFiles.CreateDirectory("gateway-cache-entry-mapping-");
        try
        {
            GatewayConnectionPolicy.Configure(snapshot.Options, snapshot.ApiKey);
            using var http = new HttpClient(handler);
            using var avatarCache = new BangumiAvatarCache(http, TimeSpan.Zero);
            using var contentCache = new BangumiContentImageCache(http, TimeSpan.Zero);
            using var posterCache = new LibraryPosterCache(root, http, TimeSpan.Zero);
            Assert.Equal(imageBytes, await avatarCache.LoadAsync("https://lain.bgm.tv/pic/user/s/1.jpg"));
            Assert.Equal(imageBytes, await contentCache.LoadAsync("https://lain.bgm.tv/pic/photo/l/1.jpg"));
            var poster = await posterCache.DownloadAsync(
                1,
                "https://public.example/custom/i/pic/cover/l/1.jpg");
            Assert.True(poster.Downloaded);

            Assert.Equal(3, handler.Requests.Count);
            Assert.Equal(
                "https://gateway.example.com/prefix/bgm/i/pic/user/s/1.jpg",
                handler.Requests[0].Uri.AbsoluteUri);
            Assert.Equal(
                "https://gateway.example.com/prefix/bgm/i/pic/photo/l/1.jpg",
                handler.Requests[1].Uri.AbsoluteUri);
            Assert.Equal(
                "https://gateway.example.com/prefix/bgm/i/pic/cover/l/1.jpg",
                handler.Requests[2].Uri.AbsoluteUri);
            Assert.All(handler.Requests, request =>
            {
                Assert.Equal(GatewayKey, Assert.Single(request.Headers["X-API-Key"]));
                Assert.StartsWith("UnU-Player/", Assert.Single(request.Headers["User-Agent"]));
            });
        }
        finally
        {
            GatewayConnectionPolicy.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task BangumiAvatarCacheHonorsRetryAfterBackoff()
    {
        var firstSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestCount = 0;
        var imageBytes = new byte[] { 1, 2, 3, 4 };
        var handler = new AsyncHandler(async (request, ct) =>
        {
            if (Interlocked.Increment(ref requestCount) == 1)
            {
                firstSeen.TrySetResult();
                await Task.Delay(50, ct);
                var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
                return response;
            }
            return ImageResponse(imageBytes);
        });
        using var http = new HttpClient(handler);
        using var cache = new BangumiAvatarCache(http, TimeSpan.FromMilliseconds(500));
        var firstTask = cache.LoadAsync("https://lain.bgm.tv/pic/user/s/1.jpg");
        await firstSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopwatch = Stopwatch.StartNew();
        var secondTask = cache.LoadAsync("https://lain.bgm.tv/pic/user/s/2.jpg");
        Assert.Null(await firstTask);
        var second = await secondTask;
        stopwatch.Stop();

        Assert.Equal(imageBytes, second);
        Assert.True(
            stopwatch.ElapsedMilliseconds >= 800,
            $"第二次头像请求过早发出: {stopwatch.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task DandanplayClientHonorsRetryAfterBackoff()
    {
        var firstSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestCount = 0;
        var handler = new AsyncHandler(async (request, ct) =>
        {
            if (Interlocked.Increment(ref requestCount) == 1)
            {
                firstSeen.TrySetResult();
                await Task.Delay(50, ct);
                var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
                return response;
            }
            return JsonResponse("""{"animes":[]}""");
        });
        using var http = new HttpClient(handler);
        using var client = new DandanplayClient(
            string.Empty,
            string.Empty,
            httpClient: http,
            proxyApiKey: "proxy-key",
            minRequestInterval: TimeSpan.FromMilliseconds(500));
        var firstTask = client.SearchAnimeAsync("first");
        await firstSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopwatch = Stopwatch.StartNew();
        var secondTask = client.SearchAnimeAsync("second");
        var firstError = await Assert.ThrowsAsync<DandanplayApiException>(() => firstTask);
        Assert.Equal(429, firstError.StatusCode);
        var second = await secondTask;
        stopwatch.Stop();

        Assert.Empty(second.Animes);
        Assert.True(
            stopwatch.ElapsedMilliseconds >= 800,
            $"第二次弹弹请求过早发出: {stopwatch.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task LibraryPosterCacheHonorsRetryAfterBackoff()
    {
        var root = TestFiles.CreateDirectory("gateway-poster-retry-");
        try
        {
            var firstSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var requestCount = 0;
            var imageBytes = new byte[] { 1, 2, 3, 4 };
            var handler = new AsyncHandler(async (request, ct) =>
            {
                if (Interlocked.Increment(ref requestCount) == 1)
                {
                    firstSeen.TrySetResult();
                    await Task.Delay(50, ct);
                    var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
                    return response;
                }
                return ImageResponse(imageBytes);
            });
            using var http = new HttpClient(handler);
            using var cache = new LibraryPosterCache(root, http, TimeSpan.FromMilliseconds(500));
            var firstTask = cache.DownloadAsync(1, "https://lain.bgm.tv/pic/cover/l/first.jpg");
            await firstSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var stopwatch = Stopwatch.StartNew();
            var secondTask = cache.DownloadAsync(2, "https://lain.bgm.tv/pic/cover/l/second.jpg");
            var first = await firstTask;
            Assert.False(first.Downloaded);
            Assert.Contains("429", first.Error);
            var second = await secondTask;
            stopwatch.Stop();

            Assert.True(second.Downloaded);
            Assert.Equal(imageBytes, await File.ReadAllBytesAsync(second.Path!));
            Assert.True(
                stopwatch.ElapsedMilliseconds >= 800,
                $"第二次海报请求过早发出: {stopwatch.ElapsedMilliseconds}ms");
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    private static GatewayRuntimeSnapshot CreateSnapshot() =>
        new(new GatewayConnectionOptions("", false, GatewayBase), GatewayKey);

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private static HttpResponseMessage ImageResponse(byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed record RecordedRequest(
        HttpMethod Method,
        Uri Uri,
        IReadOnlyDictionary<string, string[]> Headers,
        string? Body);

    private sealed class AsyncHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public AsyncHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            _handler(request, cancellationToken);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        public List<RecordedRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var headers = request.Headers.ToDictionary(
                pair => pair.Key,
                pair => pair.Value.ToArray(),
                StringComparer.OrdinalIgnoreCase);
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri!, headers, body));
            return _handler(request);
        }
    }
}
