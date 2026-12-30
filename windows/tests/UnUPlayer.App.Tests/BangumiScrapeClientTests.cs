using System.Net;
using System.Text;
using System.Text.Json;
using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class BangumiScrapeClientTests
{
    [Fact]
    public async Task SearchSendsExpectedRequestAndParsesAnimeCandidates()
    {
        var handler = new StubHandler(async request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://api.bgm.tv/v0/search/subjects?limit=20&offset=0", request.RequestUri!.AbsoluteUri);
            Assert.Contains("application/json", request.Headers.Accept.ToString());
            Assert.StartsWith("UnU-Player/", request.Headers.UserAgent.ToString());
            var body = await request.Content!.ReadAsStringAsync();
            using var json = JsonDocument.Parse(body);
            Assert.Equal("示例 番剧", json.RootElement.GetProperty("keyword").GetString());
            Assert.Equal(2, json.RootElement.GetProperty("filter").GetProperty("type")[0].GetInt32());
            return JsonResponse("""
                {
                  "data": [
                    {
                      "id": 400602,
                      "type": 2,
                      "name": "Sample Anime",
                      "name_cn": "示例番剧",
                      "date": "2024-04-01",
                      "summary": "简介",
                      "rating": { "score": 8.2 },
                      "images": { "large": "https://lain.bgm.tv/pic/cover/l/a.jpg", "common": "https://lain.bgm.tv/pic/cover/c/a.jpg" },
                      "total_episodes": 12,
                      "tags": [ { "name": "科幻" }, { "name": "科幻" }, { "name": "冒险" } ],
                      "infobox": [
                        { "key": "动画制作", "value": [ { "v": "Studio A" }, { "v": "Studio B" } ] },
                        { "key": "别名", "value": "Other" }
                      ]
                    },
                    { "id": 1, "type": 1, "name": "不是动画" },
                    { "id": 0, "type": 2, "name": "坏 id" },
                    {
                      "id": 2,
                      "type": 2,
                      "name": "No CN",
                      "name_cn": "",
                      "images": { "common": "http://lain.bgm.tv/pic/cover/c/b.jpg" }
                    }
                  ]
                }
                """);
        });
        using var client = CreateClient(handler);
        var results = await client.SearchAsync("  示例 番剧  ", limit: 100);
        Assert.Equal(2, results.Count);
        var first = results[0];
        Assert.Equal(400602, first.SubjectId);
        Assert.Equal("示例番剧", first.Title);
        Assert.Equal("Sample Anime", first.OriginalTitle);
        Assert.Equal("2024-04-01", first.Date);
        Assert.Equal("简介", first.Summary);
        Assert.Equal(8.2, first.Rating);
        Assert.Equal("https://lain.bgm.tv/pic/cover/l/a.jpg", first.PosterUrl);
        Assert.Equal(12, first.EpisodeCount);
        Assert.Equal(["科幻", "冒险"], first.Tags);
        Assert.Equal(["Studio A", "Studio B"], first.Studios);

        var second = results[1];
        Assert.Equal("No CN", second.Title);
        Assert.Null(second.OriginalTitle);
        Assert.Equal("http://lain.bgm.tv/pic/cover/c/b.jpg", second.PosterUrl);
        Assert.Null(second.Rating);
        Assert.Null(second.EpisodeCount);
        Assert.Empty(second.Studios);

        Assert.Empty(await client.SearchAsync(" "));
        Assert.Empty(await client.SearchAsync(null));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task GetSubjectHandlesNotFoundTypeFilterErrorsAndOversize()
    {
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/1", StringComparison.Ordinal))
            {
                return JsonResponse("""{ "id": 1, "type": 1, "name": "Movie" }""");
            }
            if (path.EndsWith("/2", StringComparison.Ordinal))
            {
                return JsonResponse("""{ "id": 2, "type": 2, "name": "Anime", "name_cn": "动画", "images": { "common": "https://lain.bgm.tv/c.jpg" }, "rating": { "score": 8.5, "rank": 42 }, "collection": { "doing": 321 }, "eps": 13 }""");
            }
            if (path.EndsWith("/3", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (path.EndsWith("/4", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }
            if (path.EndsWith("/5", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new FixedLengthContent(5L * 1024 * 1024),
                };
            }
            if (path.EndsWith("/7", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new RepeatingContent(64 * 1024),
                };
            }
            if (path.EndsWith("/8", StringComparison.Ordinal))
            {
                throw new HttpRequestException("boom");
            }
            if (path.EndsWith("/9", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ThrowingContent(),
                };
            }
            return JsonResponse("not json");
        });
        using var client = CreateClient(handler);
        Assert.Null(await client.GetSubjectAsync(0));
        Assert.Null(await client.GetSubjectAsync(1));
        var subject = await client.GetSubjectAsync(2);
        Assert.NotNull(subject);
        Assert.Equal("动画", subject!.Title);
        Assert.Equal("Anime", subject.OriginalTitle);
        Assert.Equal("https://lain.bgm.tv/c.jpg", subject.PosterUrl);
        Assert.Equal(13, subject.EpisodeCount);
        Assert.Equal(8.5, subject.Rating);
        Assert.Equal(42, subject.Rank);
        Assert.Equal(321, subject.WatchingCount);
        Assert.Null(await client.GetSubjectAsync(3));

        var serverError = await Assert.ThrowsAsync<BangumiApiException>(() => client.GetSubjectAsync(4));
        Assert.Equal(500, serverError.StatusCode);
        var oversize = await Assert.ThrowsAsync<BangumiApiException>(() => client.GetSubjectAsync(5));
        Assert.Contains("过大", oversize.Message);
        await Assert.ThrowsAsync<BangumiApiException>(() => client.GetSubjectAsync(6));
        var streamingOversize = await Assert.ThrowsAsync<BangumiApiException>(() => client.GetSubjectAsync(7));
        Assert.Contains("过大", streamingOversize.Message);
        var networkError = await Assert.ThrowsAsync<BangumiApiException>(() => client.GetSubjectAsync(8));
        Assert.Contains("网络请求失败", networkError.Message);
        Assert.Null(networkError.StatusCode);
        var streamError = await Assert.ThrowsAsync<BangumiApiException>(() => client.GetSubjectAsync(9));
        Assert.Contains("网络请求失败", streamError.Message);
        Assert.Null(streamError.StatusCode);

        Assert.Throws<ArgumentException>(() => new BangumiScrapeClient(new HttpClient(handler), "ftp://example.test"));
        Assert.Throws<ArgumentException>(() => new BangumiScrapeClient(new HttpClient(handler), "https://user:pass@example.test"));
        client.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.SearchAsync("x"));
    }

    [Fact]
    public async Task GetEpisodesPaginatesAndFiltersMainEpisodes()
    {
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.Query.Contains("offset=0", StringComparison.Ordinal))
            {
                Assert.Equal(
                    "https://api.bgm.tv/v0/episodes?subject_id=321&type=0&limit=100&offset=0",
                    request.RequestUri.AbsoluteUri);
                return JsonResponse(BuildEpisodesPage(321, 100, 1));
            }
            Assert.Equal(
                "https://api.bgm.tv/v0/episodes?subject_id=321&type=0&limit=100&offset=100",
                request.RequestUri.AbsoluteUri);
            return JsonResponse("""
                {
                  "data": [
                    { "id": 9001, "subject_id": 321, "type": 0, "sort": 101, "ep": 101.0, "name_cn": " 终章\u0001 ", "name": "Final", "airdate": "2024-06-24", "desc": "第一段\r\n第二段\u0001" },
                    { "id": 9001, "subject_id": 321, "type": 0, "sort": 101, "name_cn": "重复剧集" },
                    { "id": 9002, "subject_id": 321, "type": 1, "sort": 102, "name": "SP" },
                    { "id": 9003, "subject_id": 322, "type": 0, "sort": 103, "name": "Other subject" },
                    { "id": 9004, "subject_id": 321, "type": 0, "sort": 104.5, "name": "Bad sort" },
                    { "id": 9005, "subject_id": 321, "type": 0, "sort": 105, "name": "Fallback name", "ep": -1 },
                    { "id": 0, "subject_id": 321, "type": 0, "sort": 106 },
                    { "id": 9007, "subject_id": 321, "sort": 107 },
                    { "id": 9008, "type": 0, "sort": 108, "name": "Missing Subject" },
                    { "id": 9009, "subject_id": 321, "type": "0", "sort": 109, "name": "String type" },
                    { "id": 9010, "subject_id": 321, "type": 1.0, "sort": 110, "name": "Special type" }
                  ]
                }
                """);
        });
        using var client = CreateClient(handler);
        var episodes = await client.GetEpisodesAsync(321);
        Assert.Equal(103, episodes.Count);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(1, episodes[0].Sort);
        Assert.Equal("第 1 集", episodes[0].Title);
        Assert.Equal("plot", episodes[0].Plot);
        Assert.Equal(100, episodes[99].Sort);

        var extra = episodes[100];
        Assert.Equal(9001, extra.EpisodeId);
        Assert.Equal(101, extra.Sort);
        Assert.Equal(101, extra.EpisodeNumber);
        Assert.Equal("终章", extra.Title);
        Assert.Equal("2024-06-24", extra.AirDate);
        Assert.Equal("第一段\n第二段", extra.Plot);

        var fallback = episodes[101];
        Assert.Equal(9005, fallback.EpisodeId);
        Assert.Equal(105, fallback.Sort);
        Assert.Equal("Fallback name", fallback.Title);
        Assert.Null(fallback.EpisodeNumber);
        Assert.Null(fallback.AirDate);
        Assert.Null(fallback.Plot);

        var minimal = episodes[102];
        Assert.Equal(9008, minimal.EpisodeId);
        Assert.Equal(108, minimal.Sort);
        Assert.Equal("Missing Subject", minimal.Title);
        Assert.Null(minimal.EpisodeNumber);
    }

    [Fact]
    public async Task GetEpisodesCapsAtThreePagesAndHandlesShortOrEmptyPages()
    {
        var handler = new StubHandler(request =>
        {
            var uri = request.RequestUri!;
            if (uri.Query.StartsWith("?subject_id=7&", StringComparison.Ordinal))
            {
                return JsonResponse("""{ "data": [ { "id": 1, "subject_id": 7, "type": 1, "sort": 1 } ] }""");
            }
            if (uri.Query.StartsWith("?subject_id=8&", StringComparison.Ordinal))
            {
                return JsonResponse("""{ "data": [] }""");
            }
            if (uri.Query.Contains("offset=0", StringComparison.Ordinal))
            {
                return JsonResponse(BuildEpisodesPage(5, 100, 1));
            }
            if (uri.Query.Contains("offset=100", StringComparison.Ordinal))
            {
                return JsonResponse(BuildEpisodesPage(5, 100, 101));
            }
            if (uri.Query.Contains("offset=200", StringComparison.Ordinal))
            {
                return JsonResponse(BuildEpisodesPage(5, 100, 201));
            }
            return JsonResponse("{}");
        });
        using var client = CreateClient(handler);
        Assert.Empty(await client.GetEpisodesAsync(0));
        Assert.Empty(await client.GetEpisodesAsync(-3));
        Assert.Empty(handler.Requests);

        Assert.Empty(await client.GetEpisodesAsync(7));
        Assert.Single(handler.Requests);
        Assert.Empty(await client.GetEpisodesAsync(8));
        Assert.Equal(2, handler.Requests.Count);

        handler.Requests.Clear();
        var capped = await client.GetEpisodesAsync(5);
        Assert.Equal(300, capped.Count);
        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, request =>
            Assert.Equal("/v0/episodes", request.RequestUri!.AbsolutePath));
    }

    [Fact]
    public async Task GetEpisodesRejectsMalformedResponsesAndTruncatesLongText()
    {
        var longTitle = new string('长', 600);
        var longPlot = new string('述', 2100);
        var handler = new StubHandler(request =>
        {
            var uri = request.RequestUri!;
            if (uri.Query.Contains("subject_id=61", StringComparison.Ordinal))
            {
                return JsonResponse("""{ "data": {} }""");
            }
            if (uri.Query.Contains("subject_id=62", StringComparison.Ordinal))
            {
                return JsonResponse("not json");
            }
            if (uri.Query.Contains("subject_id=63", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (uri.Query.Contains("subject_id=64", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
            }
            if (uri.Query.Contains("subject_id=65", StringComparison.Ordinal))
            {
                return JsonResponse(BuildEpisodesPage(65, BangumiScrapeClient.EpisodePageSize + 1, 1));
            }
            var json = "{\"data\":[{\"id\":1,\"subject_id\":66,\"type\":0,\"sort\":1,\"name_cn\":\""
                + longTitle + "\",\"desc\":\"" + longPlot + "\"}]}";
            return JsonResponse(json);
        });
        using var client = CreateClient(handler);
        var formatError = await Assert.ThrowsAsync<BangumiApiException>(() => client.GetEpisodesAsync(61));
        Assert.Contains("格式无效", formatError.Message);
        var parseError = await Assert.ThrowsAsync<BangumiApiException>(() => client.GetEpisodesAsync(62));
        Assert.Contains("解析失败", parseError.Message);
        var notFound = await Assert.ThrowsAsync<BangumiApiException>(() => client.GetEpisodesAsync(63));
        Assert.Equal(404, notFound.StatusCode);
        await Assert.ThrowsAsync<BangumiApiException>(() => client.GetEpisodesAsync(64));
        var oversizedPage = await Assert.ThrowsAsync<BangumiApiException>(() => client.GetEpisodesAsync(65));
        Assert.Contains("格式无效", oversizedPage.Message);

        var episodes = await client.GetEpisodesAsync(66);
        var episode = Assert.Single(episodes);
        Assert.Equal(500, episode.Title!.Length);
        Assert.Equal(2000, episode.Plot!.Length);
    }

    [Fact]
    public async Task GetSubjectSanitizesTextAndLimitsSummaryAndCatalogFields()
    {
        var longSummary = new string('述', 4100);
        var longTitle = new string('长', 520);
        var longTag = new string('标', 120);
        var longStudio = new string('社', 220);
        var handler = new StubHandler(_ => JsonResponse(
            "{\"id\":10,\"type\":2,\"name\":\"\\u0001Original\\t\",\"name_cn\":\" 长标题\\u0002 "
            + longTitle + "\",\"date\":\"2026-01-01\\u0003\",\"summary\":\"第一行\\u0001\\r\\n第二行 "
            + longSummary + "\",\"rating\":{\"score\":9.1,\"rank\":7},\"collection\":{\"doing\":99},"
            + "\"tags\":[{\"name\":\" " + longTag + " \"},{\"name\":\"\\u0004\"},{\"name\":\"科幻\"}],"
            + "\"infobox\":[{\"key\":\"动画制作\",\"value\":[{\"v\":\" " + longStudio + " \"},{\"v\":\"\\u0005\"},{\"v\":\"Studio B\"}]}]}"));
        using var client = CreateClient(handler);
        var subject = await client.GetSubjectAsync(10);
        Assert.NotNull(subject);
        Assert.True(subject!.Title.Length <= 500);
        Assert.DoesNotContain(subject.Title, ch => char.IsControl(ch));
        Assert.Equal("Original", subject.OriginalTitle);
        Assert.Equal("2026-01-01", subject.Date);
        Assert.StartsWith("第一行\n第二行", subject.Summary);
        Assert.True(subject.Summary!.Length <= 4000);
        Assert.False(subject.Summary!.Contains('\u0001'));
        Assert.Equal(9.1, subject.Rating);
        Assert.Equal(7, subject.Rank);
        Assert.Equal(99, subject.WatchingCount);
        Assert.Equal(2, subject.Tags.Count);
        Assert.Equal(100, subject.Tags[0].Length);
        Assert.Equal("科幻", subject.Tags[1]);
        Assert.Equal(2, subject.Studios.Count);
        Assert.Equal(200, subject.Studios[0].Length);
        Assert.Equal("Studio B", subject.Studios[1]);
    }

    [Fact]
    public async Task CalendarRequestsFixedEndpointAndReturnsJson()
    {
        var handler = new StubHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://api.bgm.tv/calendar", request.RequestUri!.AbsoluteUri);
            Assert.Contains("application/json", request.Headers.Accept.ToString());
            Assert.StartsWith("UnU-Player/", request.Headers.UserAgent.ToString());
            return JsonResponse("""[{"weekday":{"id":1},"items":[]}]""");
        });
        using var client = CreateClient(handler);
        var json = await client.GetCalendarJsonAsync();
        Assert.Equal("""[{"weekday":{"id":1},"items":[]}]""", json);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task CalendarStripsUtf8BomFromResponse()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("[]")]),
        });
        using var client = CreateClient(handler);
        Assert.Equal("[]", await client.GetCalendarJsonAsync());
    }

    [Fact]
    public async Task DisposeWhileRequestInFlightCancelsAndThrowsObjectDisposed()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new BlockingHandler(entered);
        var client = new BangumiScrapeClient(
            new HttpClient(handler),
            BaseUrl,
            TimeSpan.Zero);
        var request = client.SearchAsync("示例");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        client.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => request);
        client.Dispose();
    }

    private static BangumiScrapeClient CreateClient(HttpMessageHandler handler) =>
        new(new HttpClient(handler), BaseUrl, TimeSpan.Zero);

    private static string BuildEpisodesPage(long subjectId, int rawCount, int startSort)
    {
        var builder = new StringBuilder();
        builder.Append("{\"data\":[");
        for (var i = 0; i < rawCount; i++)
        {
            if (i > 0) builder.Append(',');
            var sort = startSort + i;
            builder.Append("{\"id\":").Append(800000 + sort)
                .Append(",\"subject_id\":").Append(subjectId)
                .Append(",\"type\":0,\"sort\":").Append(sort)
                .Append(",\"ep\":").Append(sort)
                .Append(",\"name\":\"Ep ").Append(sort)
                .Append("\",\"name_cn\":\"第 ").Append(sort)
                .Append(" 集\",\"airdate\":\"2024-04-01\",\"desc\":\"plot\"}");
        }
        builder.Append("]}");
        return builder.ToString();
    }

    private const string BaseUrl = "https://api.bgm.tv";

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private sealed class BlockingHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _entered;

        public BlockingHandler(TaskCompletionSource entered)
        {
            _entered = entered;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            _entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class ThrowingContent : HttpContent
    {
        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new ThrowingReadStream());

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new NotSupportedException();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class ThrowingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("connection reset");

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("connection reset"));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class RepeatingContent : HttpContent
    {
        private readonly int _chunkSize;

        public RepeatingContent(int chunkSize)
        {
            _chunkSize = chunkSize;
        }

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new RepeatStream(_chunkSize));

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new NotSupportedException();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class RepeatStream : Stream
    {
        private readonly byte[] _buffer;

        public RepeatStream(int size)
        {
            _buffer = new byte[size];
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var toCopy = Math.Min(count, _buffer.Length);
            _buffer.AsSpan(0, toCopy).CopyTo(buffer.AsSpan(offset, toCopy));
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var toCopy = Math.Min(buffer.Length, _buffer.Length);
            _buffer.AsSpan(0, toCopy).CopyTo(buffer.Span);
            return ValueTask.FromResult(toCopy);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FixedLengthContent : HttpContent
    {
        private readonly long _length;

        public FixedLengthContent(long length)
        {
            _length = length;
            Headers.ContentLength = length;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.CompletedTask;

        protected override bool TryComputeLength(out long length)
        {
            length = _length;
            return true;
        }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _responder;

        public StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
            : this(request => Task.FromResult(responder(request)))
        {
        }

        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return _responder(request);
        }
    }
}
