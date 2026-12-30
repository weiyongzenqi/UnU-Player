using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using UnUPlayer.App.AniRss;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class AniRssHardeningTests
{
    [Fact]
    public void SanitizeDisplayTextHandlesSurrogatePairsAndControlCharacters()
    {
        Assert.Equal("a😀", AniRssPolicy.SanitizeDisplayText("a😀b", 3));
        Assert.Equal("a", AniRssPolicy.SanitizeDisplayText("a\uD83D", 4));
        Assert.Equal("", AniRssPolicy.SanitizeDisplayText("😀", 1));
        Assert.Equal("ab", AniRssPolicy.SanitizeDisplayText(" a\u0000b ", 10));
        Assert.Equal(string.Empty, AniRssPolicy.SanitizeDisplayText(null, 10));
        Assert.Equal(string.Empty, AniRssPolicy.SanitizeDisplayText("abc", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => AniRssPolicy.SanitizeDisplayText("abc", -1));
    }

    [Fact]
    public void SubscriptionParsingValidatesIdAndTrimsForOperations()
    {
        var data = JsonDocument.Parse("""
            {"weekList":[{"items":[{"id":"  ani-1  ","title":"测试番剧","enable":true}]}]}
            """).RootElement;
        var subscription = AniRssProtocol.ParseSubscriptions(data).Single();
        Assert.Equal("ani-1", subscription.Id);

        foreach (var invalidId in new[]
                 {
                     "",
                     "   ",
                     new string('a', AniRssPolicy.MaxSubscriptionIdChars + 1),
                     "ani\u0001bad",
                 })
        {
            var json = JsonSerializer.Serialize(new
            {
                weekList = new[]
                {
                    new
                    {
                        items = new[]
                        {
                            new { id = invalidId, title = "测试番剧", enable = true },
                        },
                    },
                },
            });
            using var document = JsonDocument.Parse(json);
            Assert.Throws<AniRssProtocolException>(
                () => AniRssProtocol.ParseSubscriptions(document.RootElement));
        }
    }

    [Fact]
    public void RedactionCoversEncodedFormsAndPreservesCase()
    {
        const string apiKey = "secret key+1/=";
        Assert.Equal("错误 *** 结束", AniRssPolicy.RedactSensitive("错误 secret%20key%2b1%2f%3d 结束", apiKey));
        Assert.Equal("错误 *** 结束", AniRssPolicy.RedactSensitive("错误 secret+key%2B1%2F%3D 结束", apiKey));
        Assert.Equal(
            "错误 *** 结束",
            AniRssPolicy.RedactSensitive("错误 secret%2520key%252B1%252F%253D 结束", apiKey));
        Assert.Equal("错误 *** 结束", AniRssPolicy.RedactSensitive("错误 secret+key%2b1%2f%3d 结束", apiKey));
        Assert.Equal(
            "错误 *** 结束",
            AniRssPolicy.RedactSensitive("错误 secret%2bkey%252b1%252f%253d 结束", apiKey));

        var escaped = Uri.EscapeDataString(apiKey);
        var formEncoded = WebUtility.UrlEncode(apiKey)!;
        foreach (var encoded in new[]
                 {
                     Uri.EscapeDataString(escaped),
                     WebUtility.UrlEncode(escaped)!,
                     Uri.EscapeDataString(formEncoded),
                     WebUtility.UrlEncode(formEncoded)!,
                 })
        {
            Assert.Equal("错误 *** 结束", AniRssPolicy.RedactSensitive($"错误 {encoded} 结束", apiKey));
        }

        // 仅百分号后的十六进制字符忽略大小写，不误替换 key 原文大小写不同的普通文本。
        Assert.Equal("错误 SECRET KEY 结束", AniRssPolicy.RedactSensitive("错误 SECRET KEY 结束", "secret key"));
        Assert.Equal("错误 Secret%20Key 结束", AniRssPolicy.RedactSensitive("错误 Secret%20Key 结束", "secret key"));

        // 含 % 的密钥：编码替换必须先于原文替换且最长形式优先，不能残留编码片段。
        Assert.Equal("错误 *** 结束", AniRssPolicy.RedactSensitive("错误 abc% 结束", "abc%"));
        Assert.Equal("错误 *** 结束", AniRssPolicy.RedactSensitive("错误 abc%25 结束", "abc%"));
        Assert.Equal("错误 *** 结束", AniRssPolicy.RedactSensitive("错误 abc%2525 结束", "abc%"));
        Assert.Equal("错误 *** 结束", AniRssPolicy.RedactSensitive("错误 abc%25 结束", "abc%25"));
        Assert.Equal("错误 *** 结束", AniRssPolicy.RedactSensitive("错误 abc%2525 结束", "abc%25"));
        Assert.Equal("错误 *** 结束", AniRssPolicy.RedactSensitive("错误 abc%252525 结束", "abc%25"));

        // JS encodeURIComponent 保留 !* 且空格为 %20；单重与双重编码均可脱敏。
        Assert.Equal("错误 *** 结束", AniRssPolicy.RedactSensitive("错误 a%20b!* 结束", "a b!*"));
        Assert.Equal("错误 *** 结束", AniRssPolicy.RedactSensitive("错误 a%2520b!* 结束", "a b!*"));
        Assert.Equal("错误 *** 结束", AniRssPolicy.RedactSensitive("错误 a%2520b%2521%252A 结束", "a b!*"));

        // 单重编码中字面 %AB 不做十六进制大小写折叠，避免误替换语义不同的文本。
        Assert.Equal("错误 abc%25ab 结束", AniRssPolicy.RedactSensitive("错误 abc%25ab 结束", "abc%AB"));
    }

    [Fact]
    public void MikanGroupFilterParsingCapsCombinationsAndSkipsOversizedRows()
    {
        var rows = new List<string>
        {
            "[" + string.Join(",", Enumerable.Range(0, AniRssPolicy.MaxFilterOptionsPerCombination + 1)
                .Select(index => $$"""{"label":"L{{index}}","regex":"r{{index}}"}""")) + "]",
        };
        rows.AddRange(Enumerable.Range(0, AniRssPolicy.MaxFilterCombinationsPerGroup + 5)
            .Select(index => $$"""[{"label":"L{{index}}","regex":"r{{index}}"}]"""));
        var group = ParseTestGroup(rows);
        Assert.True(group.FilterCombinationsTruncated);
        Assert.True(group.FilterOptionsTruncated);
        Assert.Equal(AniRssPolicy.MaxFilterCombinationsPerGroup, group.FilterCombinations.Count);
        Assert.All(group.FilterCombinations, combination => Assert.Single(combination.Options));
        Assert.Equal("L0", group.FilterCombinations[0].Options[0].Label);
    }

    [Fact]
    public void MikanGroupFilterParsingKeepsExactBoundariesAndReportsOnlyOversizedRows()
    {
        var exactRows = new List<string>
        {
            "[" + string.Join(",", Enumerable.Range(0, AniRssPolicy.MaxFilterOptionsPerCombination)
                .Select(index => $$"""{"label":"L{{index}}","regex":"r{{index}}"}""")) + "]",
        };
        exactRows.AddRange(Enumerable.Range(1, AniRssPolicy.MaxFilterCombinationsPerGroup - 1)
            .Select(index => $$"""[{"label":"L{{index}}","regex":"r{{index}}"}]"""));
        var exact = ParseTestGroup(exactRows);
        Assert.False(exact.FilterCombinationsTruncated);
        Assert.False(exact.FilterOptionsTruncated);
        Assert.Equal(AniRssPolicy.MaxFilterCombinationsPerGroup, exact.FilterCombinations.Count);
        Assert.Equal(
            AniRssPolicy.MaxFilterOptionsPerCombination,
            exact.FilterCombinations[0].Options.Count);

        var oversizedOnlyRows = new List<string>
        {
            "[" + string.Join(",", Enumerable.Range(0, AniRssPolicy.MaxFilterOptionsPerCombination + 1)
                .Select(index => $$"""{"label":"L{{index}}","regex":"r{{index}}"}""")) + "]",
            "[]",
        };
        var oversizedOnly = ParseTestGroup(oversizedOnlyRows);
        Assert.False(oversizedOnly.FilterCombinationsTruncated);
        Assert.True(oversizedOnly.FilterOptionsTruncated);
        Assert.Empty(oversizedOnly.FilterCombinations);

        // 64 个有效组合之后的空行/超限行不应误报组合截断；只有再出现有效组合才报组合截断。
        var tailRows = Enumerable.Range(0, AniRssPolicy.MaxFilterCombinationsPerGroup)
            .Select(index => $$"""[{"label":"T{{index}}","regex":"t{{index}}"}]""")
            .ToList();
        tailRows.Add("[]");
        var tailEmpty = ParseTestGroup(tailRows);
        Assert.False(tailEmpty.FilterCombinationsTruncated);
        Assert.False(tailEmpty.FilterOptionsTruncated);
        Assert.Equal(AniRssPolicy.MaxFilterCombinationsPerGroup, tailEmpty.FilterCombinations.Count);

        tailRows.Add("[" + string.Join(",", Enumerable.Range(0, AniRssPolicy.MaxFilterOptionsPerCombination + 1)
            .Select(index => $$"""{"label":"X{{index}}","regex":"x{{index}}"}""")) + "]");
        var tailOversized = ParseTestGroup(tailRows);
        Assert.False(tailOversized.FilterCombinationsTruncated);
        Assert.True(tailOversized.FilterOptionsTruncated);
        Assert.Equal(AniRssPolicy.MaxFilterCombinationsPerGroup, tailOversized.FilterCombinations.Count);

        tailRows.Add("""[{"label":"Extra","regex":"extra"}]""");
        var tailOverflow = ParseTestGroup(tailRows);
        Assert.True(tailOverflow.FilterCombinationsTruncated);
        Assert.True(tailOverflow.FilterOptionsTruncated);
        Assert.Equal(AniRssPolicy.MaxFilterCombinationsPerGroup, tailOverflow.FilterCombinations.Count);
    }

    private static AniRssGroup ParseTestGroup(IReadOnlyList<string> rows)
    {
        var candidate = new AniRssMikanCandidate(
            "测试番剧",
            "https://mikanani.me/Home/Bangumi/100",
            "https://bgm.tv/subject/42",
            42,
            100,
            "星期日",
            null,
            8.5,
            false,
            true);
        var json = $$"""
            [{
              "label":"测试字幕组",
              "rss":"https://mikanani.me/RSS/Bangumi?bangumiId=100&subgroupid=1",
              "bgmUrl":"https://bgm.tv/subject/42",
              "groupRegex":{"regexList":[{{string.Join(",", rows)}}]}
            }]
            """;
        using var document = JsonDocument.Parse(json);
        return AniRssProtocol.ParseMikanGroups(42, candidate, false, document.RootElement).Single();
    }

    [Fact]
    public async Task MikanRequestsUsePostJsonEscapedQueryAndApiKeyHeader()
    {
        var requests = new List<(string PathAndQuery, string Method, string Body, string? ApiKey)>();
        var handler = new RecordingHandler(request =>
        {
            requests.Add((
                request.RequestUri!.PathAndQuery,
                request.Method.Method,
                request.Content!.ReadAsStringAsync().GetAwaiter().GetResult(),
                request.Headers.TryGetValues("api-key", out var values) ? values.Single() : null));
            var path = request.RequestUri.AbsolutePath;
            if (path == "/ani-rss/api/mikan")
            {
                return JsonResponse("""
                    {"code":200,"data":{"weeks":[{"weekLabel":"星期日","items":[{"title":"测试番剧","url":"https://mikanani.me/Home/Bangumi/100","bgmId":42,"cover":"/images/Bangumi/100.jpg","score":8.8}]}]}}
                    """);
            }
            if (path == "/ani-rss/api/mikanGroup")
            {
                return JsonResponse("""
                    {"code":200,"data":[{"label":"主组","rss":"https://mikanani.me/RSS/Bangumi?bangumiId=100&subgroupid=1","bgmUrl":"https://bgm.tv/subject/42","updateDay":"周日"}]}
                    """);
            }
            throw new InvalidOperationException(path);
        });
        using var client = new AniRssClient(handler);
        const string baseUrl = "https://example.test/ani-rss";
        const string keyword = "测试 番剧&?";
        var candidates = await client.SearchMikanAsync(baseUrl, "secret-key", 42, keyword);
        Assert.Single(candidates);
        Assert.True(candidates[0].IdentityVerified);
        var groups = await client.LoadMikanGroupsAsync(baseUrl, "secret-key", 42, candidates[0], false);
        Assert.Single(groups);

        Assert.Equal(2, requests.Count);
        var search = requests[0];
        Assert.Equal("POST", search.Method);
        Assert.Equal("/ani-rss/api/mikan?text=" + Uri.EscapeDataString(keyword), search.PathAndQuery);
        Assert.Equal("{}", search.Body);
        Assert.Equal("secret-key", search.ApiKey);
        var group = requests[1];
        Assert.Equal("POST", group.Method);
        Assert.Equal(
            "/ani-rss/api/mikanGroup?url=" + Uri.EscapeDataString(candidates[0].PageUrl),
            group.PathAndQuery);
        Assert.Equal("{}", group.Body);
        Assert.Equal("secret-key", group.ApiKey);
    }

    [Fact]
    public async Task ClientRedactsApiKeyFromHttpAndEnvelopeErrors()
    {
        const string apiKey = "very-secret+key/=";
        const string escapedKey = "very-secret%2Bkey%2F%3D";
        HttpResponseMessage? next = null;
        var handler = new RecordingHandler(_ => next!);
        using var client = new AniRssClient(handler);

        next = new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                """{"message":"rejected key very-secret+key/= and very-secret%2Bkey%2F%3D"}""",
                Encoding.UTF8,
                "application/json"),
        };
        var httpError = await Assert.ThrowsAsync<AniRssException>(
            () => client.GetProfileAsync("https://example.test", apiKey));
        Assert.Contains("HTTP 400", httpError.Message);
        Assert.DoesNotContain(apiKey, httpError.Message);
        Assert.DoesNotContain(escapedKey, httpError.Message);
        Assert.Contains("***", httpError.Message);

        next = JsonResponse("""{"code":403,"message":"invalid key very-secret+key/=","data":null}""");
        var envelopeError = await Assert.ThrowsAsync<AniRssException>(
            () => client.GetProfileAsync("https://example.test", apiKey));
        Assert.DoesNotContain(apiKey, envelopeError.Message);
        Assert.Contains("***", envelopeError.Message);
    }

    [Fact]
    public void DefaultHandlerDisablesRedirectsCookiesProxyAndCompression()
    {
        var allow = false;
        using var handler = AniRssClient.CreateDefaultHandler(() => allow);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.False(handler.UseProxy);
        Assert.Equal(DecompressionMethods.None, handler.AutomaticDecompression);
        Assert.Equal(TimeSpan.FromSeconds(15), handler.ConnectTimeout);
        var callback = handler.SslOptions.RemoteCertificateValidationCallback;
        Assert.NotNull(callback);
        Assert.False(callback!(null!, null!, null!, SslPolicyErrors.RemoteCertificateChainErrors));
        allow = true;
        Assert.True(callback!(null!, null!, null!, SslPolicyErrors.RemoteCertificateNameMismatch));

        using var plain = AniRssClient.CreateDefaultHandler(null);
        Assert.Null(plain.SslOptions.RemoteCertificateValidationCallback);
    }

    [Fact]
    public async Task ClientRejectsUnknownLengthOversizedBodyAndSlowBodyTimeout()
    {
        var oversizedHandler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new EndlessContentStream()),
        });
        using var oversizedClient = new AniRssClient(oversizedHandler, timeout: TimeSpan.FromSeconds(5));
        var oversized = await Assert.ThrowsAsync<AniRssException>(
            () => oversizedClient.GetProfileAsync("https://example.test", "key"));
        Assert.Contains("超过大小上限", oversized.Message);

        var slowHandler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new SlowContentStream()),
        });
        using var slowClient = new AniRssClient(slowHandler, timeout: TimeSpan.FromMilliseconds(80));
        var timeout = await Assert.ThrowsAsync<AniRssException>(
            () => slowClient.GetProfileAsync("https://example.test", "key"));
        Assert.Contains("超时", timeout.Message);
    }

    [Fact]
    public async Task ConnectionGateSerializesConcurrentSavesAndHonorsWaitingCancellation()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var handler = new BlockingHandler(async () =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await release.Task;
            return JsonResponse("""{"code":200,"data":{"version":"3.2.16"}}""");
        });
        using var client = new AniRssClient(handler);
        var first = new AniRssSettings();
        var second = new AniRssSettings();
        var firstTask = AniRssConnectionService.SaveAsync(
            first, "https://first.example.test", "key", false, client);
        await entered.Task;

        using var waitingCts = new CancellationTokenSource();
        var waitingTask = AniRssConnectionService.SaveAsync(
            second, "https://second.example.test", "key", false, client, null, waitingCts.Token);
        await Task.Delay(50);
        waitingCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitingTask);
        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Equal("", second.BaseUrl);

        release.TrySetResult();
        var profile = await firstTask;
        Assert.Equal("3.2.16", profile.Version);
        Assert.Equal("https://first.example.test", first.BaseUrl);

        var third = new AniRssSettings();
        await AniRssConnectionService.SaveAsync(third, "https://third.example.test", "key", false, client);
        Assert.Equal("https://third.example.test", third.BaseUrl);
        Assert.Equal(2, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task ConnectionClearHonorsWaitingCancellationAndLeavesSettingsUntouched()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new BlockingHandler(async () =>
        {
            entered.TrySetResult();
            await release.Task;
            return JsonResponse("""{"code":200,"data":{"version":"3.2.16"}}""");
        });
        using var client = new AniRssClient(handler);
        var blocker = new AniRssSettings();
        var blockerTask = AniRssConnectionService.SaveAsync(
            blocker, "https://first.example.test", "key", false, client);
        await entered.Task;

        var protectedKey = SecretVault.Protect(AniRssSettings.ApiKeyPurpose, "saved-key");
        var settings = new AniRssSettings
        {
            BaseUrl = "https://saved.example.test",
            CleartextConfirmed = true,
            ApiKeyProtected = protectedKey,
        };
        using var cts = new CancellationTokenSource();
        var clearingTask = AniRssConnectionService.ClearAsync(settings, null, cts.Token);
        await Task.Delay(50);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => clearingTask);
        Assert.Equal("https://saved.example.test", settings.BaseUrl);
        Assert.True(settings.CleartextConfirmed);
        Assert.Equal(protectedKey, settings.ApiKeyProtected);

        release.TrySetResult();
        var profile = await blockerTask;
        Assert.Equal("3.2.16", profile.Version);
    }

    private static HttpResponseMessage JsonResponse(string body) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(_responder(request));
        }
    }

    private sealed class BlockingHandler : HttpMessageHandler
    {
        private readonly Func<Task<HttpResponseMessage>> _responder;

        public BlockingHandler(Func<Task<HttpResponseMessage>> responder) => _responder = responder;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            return await _responder();
        }
    }

    private sealed class EndlessContentStream : Stream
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

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var length = Math.Min(count, 32 * 1024);
            Array.Clear(buffer, offset, length);
            return length;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var length = Math.Min(buffer.Length, 32 * 1024);
            buffer.Span[..length].Clear();
            return ValueTask.FromResult(length);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class SlowContentStream : Stream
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

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
