using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using UnUPlayer.App.AniRss;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class AniRssTests
{
    [Fact]
    public void BaseUrlValidationSupportsContextPathAndRejectsUnsafeInputs()
    {
        var http = AniRssPolicy.ValidateBaseUrl("http://192.168.1.10:7789", cleartextConfirmed: false);
        Assert.False(http.IsValid);
        Assert.True(http.RequiresCleartextConfirmation);
        Assert.Equal(
            "http://192.168.1.10:7789",
            AniRssPolicy.ValidateBaseUrl("http://192.168.1.10:7789/", cleartextConfirmed: true).NormalizedUrl);
        Assert.Equal(
            "https://ani-rss.example.test",
            AniRssPolicy.ValidateBaseUrl("https://ani-rss.example.test/", cleartextConfirmed: false).NormalizedUrl);
        Assert.Equal(
            "https://example.com:1234/ani-rss",
            AniRssPolicy.ValidateBaseUrl("https://example.com:1234/ani-rss/", cleartextConfirmed: false).NormalizedUrl);
        foreach (var invalid in new[]
                 {
                     "",
                     new string('a', 513),
                     "ftp://ani-rss.example.test",
                     "https://user:secret@ani-rss.example.test",
                     "https://ani-rss.example.test/api",
                     "https://example.com:1234/ani-rss/api",
                     "https://ani-rss.example.test/API",
                     "https://ani-rss.example.test?key=value",
                     "https://ani-rss.example.test#fragment",
                     "https://ani-rss.example.test/a b",
                 })
        {
            Assert.False(AniRssPolicy.ValidateBaseUrl(invalid, false).IsValid, invalid);
        }
    }

    [Fact]
    public void MikanAndBangumiIdentityParsingRejectsDowngradeAndMalformedUrls()
    {
        const string page = "https://mikanani.me/Home/Bangumi/2353";
        Assert.Equal(2353L, AniRssPolicy.MikanIdFromPageUrl(page));
        Assert.Null(AniRssPolicy.MikanIdFromPageUrl("https://mikanani.me/Home/Bangumi/not-a-number"));
        Assert.EndsWith(
            "/images/Bangumi/2353.jpg",
            AniRssPolicy.ResolveMikanCoverUrl(page, "/images/Bangumi/2353.jpg"));
        Assert.EndsWith(
            "/images/Bangumi/2353.jpg",
            AniRssPolicy.ResolveMikanCoverUrl(page, "images/Bangumi/2353.jpg"));
        Assert.Null(AniRssPolicy.ResolveMikanCoverUrl(page, "http://cdn.example.test/poster.jpg"));
        Assert.Null(AniRssPolicy.ResolveMikanCoverUrl(page, "file:///tmp/poster.jpg"));
        Assert.Null(AniRssPolicy.ResolveMikanCoverUrl("https://example.test/not-mikan", "/a.jpg"));
        Assert.Equal(42L, AniRssPolicy.BangumiSubjectIdFromUrl("https://bgm.tv/subject/42"));
        Assert.Equal(42L, AniRssPolicy.BangumiSubjectIdFromUrl("https://bangumi.tv/subject/42/"));
        Assert.Null(AniRssPolicy.BangumiSubjectIdFromUrl("https://example.test/subject/42"));
        Assert.Null(AniRssPolicy.BangumiSubjectIdFromUrl("https://bgm.tv/subject/0"));
        Assert.Null(AniRssPolicy.BangumiSubjectIdFromUrl("https://user@bgm.tv/subject/42"));
    }

    [Fact]
    public void VersionRequiresMinimumAndRejectsMalformedValues()
    {
        AniRssPolicy.RequireSupportedVersion("v3.0.1");
        AniRssPolicy.RequireSupportedVersion("3.2.16");
        AniRssPolicy.RequireSupportedVersion("3.1.0-beta");
        var old = Assert.Throws<AniRssException>(() => AniRssPolicy.RequireSupportedVersion("3.0.0"));
        Assert.Contains("过旧", old.Message);
        Assert.Throws<AniRssProtocolException>(() => AniRssPolicy.RequireSupportedVersion("unknown"));
        Assert.Throws<AniRssProtocolException>(() => AniRssPolicy.RequireSupportedVersion(""));
        Assert.Throws<AniRssProtocolException>(() => AniRssPolicy.RequireSupportedVersion("99999999999.1.1"));
    }

    [Fact]
    public void PatchPayloadOnlyOverridesExplicitChoicesAndPreservesUnknownFields()
    {
        const string regex = "1080P.*\\d{1,3},CHS";
        var combination = new AniRssFilterCombination(
        [
            new AniRssFilterOption("1080P", regex),
            new AniRssFilterOption("简体", "CHS|GB"),
        ]);
        var primary = Group("主组", "https://rss.example/main.xml");
        var standby = Group("备用组", "https://rss.example/backup.xml", [combination]);
        var source = ParseObject("""
            {
              "title":"测试番剧 {tmdb-123}",
              "url":"https://rss.example/old.xml",
              "customDownloadPath":false,
              "customDownloadPathTemplate":"/server/default",
              "customPriorityKeywords":["服务端默认"],
              "match":["{{主组}}:服务端默认","{{备用组}}:旧规则"],
              "unknownFutureField":"kept"
            }
            """);
        var request = new AniRssCreateRequest(
            SubjectId: 42,
            Title: "测试番剧",
            PrimaryGroup: primary,
            StandbyGroups: [standby],
            FilterCombinationsByRss: new Dictionary<string, AniRssFilterCombination>
            {
                [standby.Rss] = combination,
            },
            CustomDownloadPath: " /downloads/Test ",
            CustomPriorityKeywords: [" 优先 ", "优先"],
            EpisodeOffset: 2);
        var payload = AniRssPolicy.PatchPayload(source, request);

        Assert.Equal("测试番剧 {tmdb-123}", payload["title"]!.GetValue<string>());
        Assert.Equal("kept", payload["unknownFutureField"]!.GetValue<string>());
        Assert.Equal("https://rss.example/main.xml", payload["url"]!.GetValue<string>());
        Assert.Equal("https://rss.example/old.xml", source["url"]!.GetValue<string>());
        Assert.Equal("主组", payload["subgroup"]!.GetValue<string>());
        Assert.True(payload["enable"]!.GetValue<bool>());
        Assert.Equal("/downloads/Test", payload["customDownloadPathTemplate"]!.GetValue<string>());
        Assert.True(payload["customDownloadPath"]!.GetValue<bool>());
        Assert.Equal(2, payload["offset"]!.GetValue<int>());
        var keywords = payload["customPriorityKeywords"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray();
        Assert.Equal(new[] { "优先" }, keywords);
        Assert.True(payload["customPriorityKeywordsEnable"]!.GetValue<bool>());
        var match = payload["match"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray();
        Assert.Equal(new[] { "{{主组}}:服务端默认", "{{备用组}}:" + regex, "{{备用组}}:CHS|GB" }, match);
        var standbyItem = payload["standbyRssList"]!.AsArray().Single()!.AsObject();
        Assert.Equal("备用组", standbyItem["label"]!.GetValue<string>());
        Assert.Equal("https://rss.example/backup.xml", standbyItem["url"]!.GetValue<string>());
        Assert.Equal(0, standbyItem["offset"]!.GetValue<int>());
    }

    [Fact]
    public void PatchPayloadKeepsServerKeywordsWhenNotExplicitlySet()
    {
        var primary = Group("主组", "https://rss.example/main.xml");
        var source = ParseObject("""
            {"title":"测试番剧","customPriorityKeywords":["服务端默认"],"url":"https://rss.example/old.xml"}
            """);
        var request = new AniRssCreateRequest(
            42,
            "测试番剧",
            primary,
            [],
            new Dictionary<string, AniRssFilterCombination>());
        var payload = AniRssPolicy.PatchPayload(source, request);
        Assert.Null(payload["customPriorityKeywordsEnable"]);
        Assert.Equal("服务端默认", payload["customPriorityKeywords"]!.AsArray().Single()!.GetValue<string>());
        Assert.Null(payload["match"]);
        Assert.Null(payload["customDownloadPath"]);
    }

    [Fact]
    public void CreateRequestValidationRejectsIdentityConflictsAndUnknownCombinations()
    {
        var verified = Group("主组", "https://rss.example/main.xml");
        var other = Group("其他", "https://rss.example/other.xml") with { BangumiUrl = "https://bgm.tv/subject/99" };
        var unverified = Group("无身份", "https://rss.example/none.xml") with { BangumiUrl = null, IdentityVerified = false };
        Assert.Throws<ArgumentException>(() => AniRssPolicy.ValidateCreateRequest(
            new AniRssCreateRequest(42, "测试", verified, [other], new Dictionary<string, AniRssFilterCombination>())));
        Assert.Throws<ArgumentException>(() => AniRssPolicy.ValidateCreateRequest(
            new AniRssCreateRequest(42, "测试", unverified, [], new Dictionary<string, AniRssFilterCombination>())));
        AniRssPolicy.ValidateCreateRequest(new AniRssCreateRequest(
            42, "测试", unverified, [], new Dictionary<string, AniRssFilterCombination>(),
            UnverifiedIdentityConfirmed: true));
        Assert.Throws<ArgumentException>(() => AniRssPolicy.ValidateCreateRequest(
            new AniRssCreateRequest(42, "测试", verified, [],
                new Dictionary<string, AniRssFilterCombination>
                {
                    [verified.Rss] = new AniRssFilterCombination([new AniRssFilterOption("a", "b")]),
                })));
        Assert.Throws<ArgumentException>(() => AniRssPolicy.ValidateCreateRequest(
            new AniRssCreateRequest(42, "测试", verified, [verified], new Dictionary<string, AniRssFilterCombination>())));
    }

    [Fact]
    public void ProtocolParsesProfileSubscriptionsPreviewAndMikanGroups()
    {
        using var profileDoc = JsonDocument.Parse("""{"version":"3.2.16","standbyRss":true}""");
        var profile = AniRssProtocol.ParseProfile(profileDoc.RootElement);
        Assert.Equal("3.2.16", profile.Version);
        Assert.True(profile.StandbyRssEnabled);
        using var badProfile = JsonDocument.Parse("""{"standbyRss":true}""");
        Assert.Throws<AniRssProtocolException>(() => AniRssProtocol.ParseProfile(badProfile.RootElement));
        using var oldProfile = JsonDocument.Parse("""{"version":"3.0.0"}""");
        Assert.Throws<AniRssException>(() => AniRssProtocol.ParseProfile(oldProfile.RootElement));

        using var listDoc = JsonDocument.Parse("""
            {"releaseDateList":["2026-08"],"weekList":[{"weekLabel":"周日","items":[
              {"id":"ani-1","title":"测试番剧","bgmUrl":"https://bgm.tv/subject/42","subgroup":"主组","enable":true,"url":"https://rss.example/main.xml","image":"https://lain.bgm.tv/pic/cover/test.jpg"},
              {"id":"ani-1","title":"重复"},
              {"id":"ani-2","title":"其他","bgmUrl":"https://example.test/not-bangumi.php","enable":false,"image":"file:///tmp/x.jpg"}
            ]}]}
            """);
        var subscriptions = AniRssProtocol.ParseSubscriptions(listDoc.RootElement);
        Assert.Equal(2, subscriptions.Count);
        Assert.Equal(42L, subscriptions[0].SubjectId);
        Assert.Equal("https://lain.bgm.tv/pic/cover/test.jpg", subscriptions[0].PosterUrl);
        Assert.Null(subscriptions[1].SubjectId);
        Assert.Null(subscriptions[1].PosterUrl);
        Assert.False(subscriptions[1].Enabled);

        using var previewDoc = JsonDocument.Parse("""
            {"downloadPath":"/downloads/Test","items":[{"title":"raw","reName":"S01E01.mkv","episode":1,"formatSize":"1 GB","hasDownloaded":false,"subgroup":"主组","pubDate":"2026-08-01"}],"omitList":[2,"3",null]}
            """);
        var preview = AniRssProtocol.ParsePreview(previewDoc.RootElement);
        Assert.Equal("/downloads/Test", preview.DownloadPath);
        Assert.Equal("S01E01.mkv", preview.Items.Single().RenamedTitle);
        Assert.Equal(1.0, preview.Items.Single().Episode);
        Assert.Equal(new[] { "2", "3" }, preview.OmittedEpisodes);

        using var mikanDoc = JsonDocument.Parse("""
            {"weeks":[{"weekLabel":"星期日","items":[
              {"title":"正确番剧","url":"https://mikanani.me/Home/Bangumi/100","bgmId":42,"cover":"/images/Bangumi/100.jpg","score":8.8,"exists":false},
              {"title":"同名错误番剧","url":"https://mikanani.me/Home/Bangumi/999","bgmId":999}
            ]}]}
            """);
        var candidates = AniRssProtocol.ParseMikanCandidates(42, mikanDoc.RootElement);
        var candidate = Assert.Single(candidates);
        Assert.True(candidate.IdentityVerified);
        Assert.Equal(42L, candidate.BangumiSubjectId);
        Assert.Equal(100L, candidate.MikanId);
        Assert.Equal("星期日", candidate.WeekLabel);
        Assert.EndsWith("/images/Bangumi/100.jpg", candidate.CoverUrl);
        using var conflictDoc = JsonDocument.Parse("""
            {"weeks":[{"items":[{"title":"冲突","url":"https://mikanani.me/Home/Bangumi/100","bgmId":42,"bgmUrl":"https://bgm.tv/subject/43"}]}]}
            """);
        Assert.Throws<AniRssProtocolException>(() => AniRssProtocol.ParseMikanCandidates(42, conflictDoc.RootElement));

        using var groupsDoc = JsonDocument.Parse("""
            [{
              "label":"测试字幕组",
              "rss":"https://mikanani.me/RSS/Bangumi?bangumiId=100&subgroupid=1",
              "bgmUrl":"https://bgm.tv/subject/42",
              "updateDay":"周日",
              "items":[{"title":"[Group] E01","formatSize":"1.2 GB"}],
              "groupRegex":{
                "tags":["1080P","简体"],
                "regexList":[
                  [{"label":"1080P","regex":"1080P.*\\d{1,3},CHS"},{"label":"简体","regex":"CHS|GB"}],
                  []
                ]
              }
            },{
              "label":"其他番剧","rss":"https://mikanani.me/RSS/other.xml","bgmUrl":"https://bgm.tv/subject/99"
            },{
              "label":"重复","rss":"https://mikanani.me/RSS/Bangumi?bangumiId=100&subgroupid=1","bgmUrl":"https://bgm.tv/subject/42"
            }]
            """);
        var groups = AniRssProtocol.ParseMikanGroups(42, candidate, false, groupsDoc.RootElement);
        var group = Assert.Single(groups);
        Assert.Equal(new[] { "1080P", "简体" }, group.Tags);
        var combo = Assert.Single(group.FilterCombinations);
        Assert.Equal("1080P.*\\d{1,3},CHS", combo.Options[0].Regex);
        Assert.Equal("[Group] E01", Assert.Single(group.Resources).Title);
        using var emptyGroups = JsonDocument.Parse("[]");
        Assert.Empty(AniRssProtocol.ParseMikanGroups(42, candidate, false, emptyGroups.RootElement));
    }

    [Fact]
    public async Task ClientUsesStrictRequestShapeAndManagesSubscriptions()
    {
        var handler = new RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/ani-rss/api/config")
            {
                Assert.Equal("https://example.test:1234/ani-rss/api/config", request.RequestUri.ToString());
                Assert.Equal("POST", request.Method.Method);
                Assert.Equal("new-api-key", string.Join(",", request.Headers.GetValues("api-key")));
                Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
                Assert.Equal("{}", request.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                return JsonResponse("""{"code":200,"message":"ok","data":{"version":"3.2.16","standbyRss":true}}""");
            }
            if (path == "/ani-rss/api/listAni")
            {
                return JsonResponse("""
                    {"code":200,"data":{"weekList":[{"items":[{"id":"ani-1","title":"测试番剧","bgmUrl":"https://bgm.tv/subject/42","subgroup":"主组","enable":true,"url":"https://rss.example/main.xml","image":"https://lain.bgm.tv/pic/cover/test.jpg"}]}]}}
                    """);
            }
            if (path == "/ani-rss/api/batchEnable")
            {
                Assert.Equal("?value=false", request.RequestUri!.Query);
                Assert.Equal("[\"ani-1\"]", request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                return JsonResponse("""{"code":200,"message":"修改完成"}""");
            }
            if (path == "/ani-rss/api/refreshAni")
            {
                Assert.Equal("{\"id\":\"ani-1\"}", request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                return JsonResponse("""{"code":200,"message":"已开始刷新"}""");
            }
            if (path == "/ani-rss/api/deleteAni")
            {
                Assert.Equal("?deleteFiles=false", request.RequestUri!.Query);
                Assert.Equal("[\"ani-1\"]", request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                return JsonResponse("""{"code":200,"message":"删除订阅成功"}""");
            }
            throw new InvalidOperationException("unexpected path " + path);
        });
        using var client = new AniRssClient(handler);
        const string baseUrl = "https://example.test:1234/ani-rss/";
        var profile = await client.GetProfileAsync(baseUrl, "new-api-key");
        Assert.Equal("3.2.16", profile.Version);
        Assert.True(profile.StandbyRssEnabled);

        var subscriptions = await client.ListSubscriptionsAsync(baseUrl, "new-api-key");
        var subscription = Assert.Single(subscriptions);
        Assert.Equal(42L, subscription.SubjectId);
        Assert.True(await client.IsSubscribedAsync(baseUrl, "new-api-key", 42));
        Assert.False(await client.IsSubscribedAsync(baseUrl, "new-api-key", 43));
        await client.SetSubscriptionEnabledAsync(baseUrl, "new-api-key", "ani-1", false);
        await client.RefreshSubscriptionAsync(baseUrl, "new-api-key", "ani-1");
        await client.DeleteSubscriptionAsync(baseUrl, "new-api-key", "ani-1");
        Assert.Equal(7, handler.CallCount);
    }

    [Fact]
    public async Task ClientRejectsBadEnvelopesRedirectsAndOversizedResponses()
    {
        HttpResponseMessage? next = null;
        var handler = new RecordingHandler(_ => next ?? throw new InvalidOperationException("no response queued"));
        using var client = new AniRssClient(handler, timeout: TimeSpan.FromSeconds(5));
        const string baseUrl = "https://example.test";

        next = JsonResponse("{}");
        var empty = await Assert.ThrowsAsync<AniRssProtocolException>(() => client.GetProfileAsync(baseUrl, "key"));
        Assert.Contains("缺少 code", empty.Message);

        next = JsonResponse("{}");
        var invalid = await Assert.ThrowsAsync<AniRssProtocolException>(() => client.GetProfileAsync(baseUrl, "key"));
        Assert.Contains("协议不兼容", invalid.Message);
        next = JsonResponse("""{"code":200,"message":"ok"}""");
        var missingData = await Assert.ThrowsAsync<AniRssProtocolException>(() => client.GetProfileAsync(baseUrl, "key"));
        Assert.Contains("缺少 data", missingData.Message);

        next = JsonResponse("""{"code":403,"message":"API Key 无效","data":null}""");
        var business = await Assert.ThrowsAsync<AniRssException>(() => client.GetProfileAsync(baseUrl, "bad-key"));
        Assert.Contains("API Key 无效", business.Message);
        Assert.DoesNotContain("bad-key", business.Message);

        next = JsonResponse("not json");
        await Assert.ThrowsAsync<AniRssProtocolException>(() => client.GetProfileAsync(baseUrl, "key"));

        next = new HttpResponseMessage(HttpStatusCode.Found)
        {
            Content = new StringContent("", Encoding.UTF8, "application/json"),
            Headers = { Location = new Uri("https://target.example/steal") },
        };
        var redirect = await Assert.ThrowsAsync<AniRssException>(() => client.GetProfileAsync(baseUrl, "key"));
        Assert.Contains("HTTP 302", redirect.Message);
        Assert.Equal(6, handler.CallCount);

        next = JsonResponse(new string('x', AniRssClient.MaxResponseBytes + 1));
        var oversized = await Assert.ThrowsAsync<AniRssException>(() => client.GetProfileAsync(baseUrl, "key"));
        Assert.Contains("超过大小上限", oversized.Message);

        next = JsonResponse("""{"code":200,"data":{"version":"3.0.0"}}""");
        var old = await Assert.ThrowsAsync<AniRssException>(() => client.GetProfileAsync(baseUrl, "key"));
        Assert.Contains("过旧", old.Message);
    }

    [Fact]
    public async Task ClientTimesOutAndPropagatesCallerCancellation()
    {
        var handler = new WaitingHandler();
        using var client = new AniRssClient(handler, timeout: TimeSpan.FromMilliseconds(80));
        var error = await Assert.ThrowsAsync<AniRssException>(() => client.GetProfileAsync("https://example.test", "key"));
        Assert.Contains("超时", error.Message);

        using var callerCts = new CancellationTokenSource();
        callerCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.GetProfileAsync("https://example.test", "key", callerCts.Token));
    }

    [Fact]
    public async Task PreparePreviewAddFlowAndConvergenceAfterResponseLoss()
    {
        var captured = new List<(string Path, string Body, string Query)>();
        var listCalls = 0;
        var handler = new RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            captured.Add((path, body, request.RequestUri.Query));
            if (path == "/api/rssToAni")
            {
                return JsonResponse("""
                    {"code":200,"data":{"id":"generated","title":"测试番剧 {tmdb-123}","url":"https://rss.example/main.xml","bgmUrl":"https://bgm.tv/subject/42","subgroup":"主组","enable":true,"exclude":["720[Pp]"],"unknownFutureField":"kept"}}
                    """);
            }
            if (path == "/api/previewAni")
            {
                return JsonResponse("""
                    {"code":200,"data":{"downloadPath":"/downloads/Test","items":[{"title":"raw","reName":"S01E01.mkv","episode":1,"hasDownloaded":false}],"omitList":["2"]}}
                    """);
            }
            if (path == "/api/listAni")
            {
                listCalls++;
                return listCalls == 1
                    ? JsonResponse("""{"code":200,"data":{"weekList":[]}}""")
                    : JsonResponse("""{"code":200,"data":{"weekList":[{"items":[{"id":"ani-42","title":"测试番剧","bgmUrl":"https://bgm.tv/subject/42","enable":true}]}]}}""");
            }
            if (path == "/api/addAni")
            {
                return JsonResponse("""{"code":500,"message":"服务端提交后连接异常"}""");
            }
            throw new InvalidOperationException(path);
        });
        using var client = new AniRssClient(handler);
        var combination = new AniRssFilterCombination([new AniRssFilterOption("1080P", "1080P.*\\d{1,3},CHS")]);
        var primary = Group("主组", "https://rss.example/main.xml", [combination]);
        var standby = Group("备用组", "https://rss.example/backup.xml");
        var request = new AniRssCreateRequest(
            42,
            "测试番剧",
            primary,
            [standby],
            new Dictionary<string, AniRssFilterCombination> { [primary.Rss] = combination });
        var prepared = await client.PrepareSubscriptionAsync("https://example.test", "key", request);
        Assert.Equal("测试番剧 {tmdb-123}", prepared.Title);
        var preview = await client.PreviewAsync("https://example.test", "key", prepared);
        Assert.Equal("/downloads/Test", preview.DownloadPath);
        Assert.Equal("S01E01.mkv", preview.Items.Single().RenamedTitle);
        await client.AddAsync("https://example.test", "key", prepared);

        var rssToAni = captured.Single(entry => entry.Path == "/api/rssToAni");
        var rssRequest = ParseObject(rssToAni.Body);
        Assert.Equal("mikan", rssRequest["type"]!.GetValue<string>());
        Assert.Equal("https://bgm.tv/subject/42", rssRequest["bgmUrl"]!.GetValue<string>());
        Assert.Equal(5, rssRequest.Count);
        var previewBody = captured.Single(entry => entry.Path == "/api/previewAni").Body;
        var addBodies = captured.Where(entry => entry.Path == "/api/addAni").Select(entry => entry.Body).ToList();
        Assert.Single(addBodies);
        Assert.Equal(previewBody, addBodies[0]);
        var previewPayload = ParseObject(previewBody);
        Assert.Equal("kept", previewPayload["unknownFutureField"]!.GetValue<string>());
        Assert.Equal(
            "{{主组}}:1080P.*\\d{1,3},CHS",
            previewPayload["match"]!.AsArray().Single()!.GetValue<string>());
        Assert.Null(previewPayload["ld"]);
        Assert.Equal(2, listCalls);
    }

    [Fact]
    public async Task AddConflictAndFailurePreserveOriginalError()
    {
        var addCalls = 0;
        var handler = new RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/listAni")
            {
                return JsonResponse("""
                    {"code":200,"data":{"weekList":[{"items":[{"id":"ani-42","title":"测试番剧","bgmUrl":"https://bgm.tv/subject/42","enable":true}]}]}}
                    """);
            }
            if (path == "/api/addAni")
            {
                addCalls++;
                return JsonResponse("""{"code":200,"message":"should not be called"}""");
            }
            throw new InvalidOperationException(path);
        });
        using var client = new AniRssClient(handler);
        var prepared = new AniRssPreparedSubscription(
            42,
            "测试番剧",
            ParseObject("""{"url":"https://rss.example/main.xml"}"""));
        var conflict = await Assert.ThrowsAsync<AniRssConflictException>(
            () => client.AddAsync("https://example.test", "key", prepared));
        Assert.Contains("已经存在", conflict.Message);
        Assert.Equal(0, addCalls);

        var failCalls = 0;
        var failHandler = new RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/listAni")
            {
                failCalls++;
                return JsonResponse("""{"code":200,"data":{"weekList":[]}}""");
            }
            if (path == "/api/addAni")
            {
                return JsonResponse("""{"code":500,"message":"写入失败"}""");
            }
            throw new InvalidOperationException(path);
        });
        using var failClient = new AniRssClient(failHandler);
        var error = await Assert.ThrowsAsync<AniRssException>(
            () => failClient.AddAsync("https://example.test", "key", prepared));
        Assert.Contains("写入失败", error.Message);
        Assert.Equal(2, failCalls);
    }

    [Fact]
    public async Task ConnectionSaveVerifiesBeforePersistingAndKeepsOldKeyWhenBlank()
    {
        var settings = new AniRssSettings
        {
            BaseUrl = "https://old.example.test",
            ApiKeyProtected = SecretVault.Protect(AniRssSettings.ApiKeyPurpose, "old-key"),
        };
        var handler = new RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var key = string.Join(",", request.Headers.GetValues("api-key"));
            if (path == "/api/config")
            {
                if (key == "bad-key")
                {
                    return JsonResponse("""{"code":403,"message":"API Key 无效"}""");
                }
                if (request.RequestUri.Host == "old-version.example.test")
                {
                    return JsonResponse("""{"code":200,"data":{"version":"3.0.0"}}""");
                }
                return JsonResponse("""{"code":200,"data":{"version":"3.2.16","standbyRss":true}}""");
            }
            throw new InvalidOperationException(path);
        });
        using var client = new AniRssClient(handler);
        var persisted = 0;

        var failed = await Assert.ThrowsAsync<AniRssException>(() =>
            AniRssConnectionService.SaveAsync(
                settings, "https://new.example.test", "bad-key", false, client, () => persisted++));
        Assert.Contains("API Key 无效", failed.Message);
        Assert.Equal("https://old.example.test", settings.BaseUrl);
        Assert.Equal(0, persisted);
        Assert.True(SecretVault.IsProtected(settings.ApiKeyProtected));
        Assert.Equal("old-key", SecretVault.Unprotect(AniRssSettings.ApiKeyPurpose, settings.ApiKeyProtected));

        var oldVersion = await Assert.ThrowsAsync<AniRssException>(() =>
            AniRssConnectionService.SaveAsync(
                settings, "https://old-version.example.test", "", false, client, () => persisted++));
        Assert.Contains("过旧", oldVersion.Message);
        Assert.Equal("https://old.example.test", settings.BaseUrl);

        var profile = await AniRssConnectionService.SaveAsync(
            settings, "https://new.example.test/", "", false, client, () => persisted++);
        Assert.Equal("3.2.16", profile.Version);
        Assert.Equal("https://new.example.test", settings.BaseUrl);
        Assert.Equal(1, persisted);
        Assert.Equal("old-key", SecretVault.Unprotect(AniRssSettings.ApiKeyPurpose, settings.ApiKeyProtected));

        var inspection = AniRssConnectionService.Inspect(settings);
        Assert.True(inspection.State.Configured);
        Assert.Equal("https://new.example.test", inspection.State.BaseUrl);
        Assert.Null(inspection.ErrorMessage);

        var newProfile = await AniRssConnectionService.SaveAsync(
            settings, "https://new.example.test", "new-key", false, client, () => persisted++);
        Assert.Equal("3.2.16", newProfile.Version);
        Assert.Equal("new-key", SecretVault.Unprotect(AniRssSettings.ApiKeyPurpose, settings.ApiKeyProtected));
        Assert.Equal(2, persisted);

        await AniRssConnectionService.ClearAsync(settings, () => persisted++);
        Assert.False(AniRssConnectionService.Inspect(settings).State.Configured);
        Assert.Equal("", settings.BaseUrl);
        Assert.Equal("", settings.ApiKeyProtected);
        Assert.Equal(3, persisted);
    }

    [Fact]
    public async Task ConnectionSaveRollsBackWhenPersistFailsAndHttpRequiresConfirmation()
    {
        var settings = new AniRssSettings();
        var handler = new RecordingHandler(_ => JsonResponse("""{"code":200,"data":{"version":"3.2.16"}}"""));
        using var client = new AniRssClient(handler);
        var cleartext = AniRssPolicy.ValidateBaseUrl("http://192.168.1.10:7789", cleartextConfirmed: false);
        Assert.False(cleartext.IsValid);
        Assert.True(cleartext.RequiresCleartextConfirmation);
        await Assert.ThrowsAsync<AniRssException>(() =>
            AniRssConnectionService.SaveAsync(settings, "http://192.168.1.10:7789", "key", false, client));
        Assert.Equal(0, handler.CallCount);

        var error = await Assert.ThrowsAsync<AniRssException>(() =>
            AniRssConnectionService.SaveAsync(
                settings,
                "https://example.test",
                "key",
                false,
                client,
                () => throw new InvalidOperationException("disk full")));
        Assert.Contains("保存失败", error.Message);
        Assert.Equal("", settings.BaseUrl);
        Assert.Equal("", settings.ApiKeyProtected);
        Assert.False(AniRssConnectionService.Inspect(settings).State.Configured);

        var plainSettings = new AniRssSettings
        {
            BaseUrl = "https://example.test",
            ApiKeyProtected = "plaintext-key",
        };
        plainSettings.Normalize();
        Assert.Equal("", plainSettings.ApiKeyProtected);
        Assert.Contains("API Key 尚未配置", AniRssConnectionService.Inspect(plainSettings).ErrorMessage);

        var httpProfile = await AniRssConnectionService.SaveAsync(
            settings, "http://192.168.1.10:7789", "key", true, client);
        Assert.Equal("3.2.16", httpProfile.Version);
        Assert.True(settings.CleartextConfirmed);
        Assert.True(AniRssConnectionService.TryResolveRequestContext(settings, out var httpContext, out _));
        Assert.Equal("http://192.168.1.10:7789", httpContext!.BaseUrl);

        settings.CleartextConfirmed = false;
        Assert.False(AniRssConnectionService.TryResolveRequestContext(settings, out var rejected, out var rejectError));
        Assert.Null(rejected);
        Assert.Contains("HTTP", rejectError);
    }

    [Fact]
    public async Task ConnectionClearRollsBackWhenPersistFails()
    {
        var protectedKey = SecretVault.Protect(AniRssSettings.ApiKeyPurpose, "key");
        var settings = new AniRssSettings
        {
            BaseUrl = "https://example.test",
            ApiKeyProtected = protectedKey,
        };
        var error = await Assert.ThrowsAsync<AniRssException>(() =>
            AniRssConnectionService.ClearAsync(settings, () => throw new InvalidOperationException("disk full")));
        Assert.Contains("断开连接失败", error.Message);
        Assert.Equal("https://example.test", settings.BaseUrl);
        Assert.Equal(protectedKey, settings.ApiKeyProtected);
        Assert.True(AniRssConnectionService.Inspect(settings).State.Configured);
    }

    [Fact]
    public void SettingsPersistenceStoresOnlyProtectedApiKeyAndNormalizesOnReload()
    {
        var root = TestFiles.CreateDirectory("anirss-settings-");
        try
        {
            SettingsStore.LoadFrom(root);
            var settings = SettingsStore.Current.AniRss;
            settings.BaseUrl = "https://anirss.example.test";
            settings.CleartextConfirmed = true;
            settings.ApiKeyProtected = SecretVault.Protect(AniRssSettings.ApiKeyPurpose, "secret-key");
            SettingsStore.RequestSave();
            SettingsStore.SaveNow();
            var raw = File.ReadAllText(Path.Combine(root, "settings.json"));
            Assert.Contains("unu-sec:v2:", raw);
            Assert.DoesNotContain("secret-key", raw);
            var plainSecret = SecretVault.Protect(AniRssSettings.ApiKeyPurpose, "another-key");
            Assert.True(SecretVault.IsProtected(plainSecret));

            SettingsStore.LoadFrom(root);
            var loaded = SettingsStore.Current.AniRss;
            Assert.Equal("https://anirss.example.test", loaded.BaseUrl);
            Assert.False(loaded.CleartextConfirmed);
            Assert.Equal("secret-key", SecretVault.Unprotect(AniRssSettings.ApiKeyPurpose, loaded.ApiKeyProtected));
            Assert.True(AniRssConnectionService.Inspect(loaded).State.Configured);

            File.WriteAllText(
                Path.Combine(root, "settings.json"),
                """{"version":1,"aniRss":{"baseUrl":"https://anirss.example.test","cleartextConfirmed":false,"apiKeyProtected":"plaintext-key"}}""");
            SettingsStore.LoadFrom(root);
            Assert.Equal("", SettingsStore.Current.AniRss.ApiKeyProtected);
            Assert.False(AniRssConnectionService.Inspect(SettingsStore.Current.AniRss).State.Configured);
        }
        finally
        {
            SettingsStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void TlsCallbackHonorsDynamicSwitch()
    {
        var allow = false;
        var callback = AniRssClient.CreateTlsValidationCallback(() => allow);
        Assert.False(callback(null!, null!, null!, System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.True(callback(null!, null!, null!, System.Net.Security.SslPolicyErrors.None));
        allow = true;
        Assert.True(callback(null!, null!, null!, System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch));
    }

    private static AniRssGroup Group(
        string label,
        string rss,
        IReadOnlyList<AniRssFilterCombination>? combinations = null) =>
        new(
            label,
            rss,
            "https://bgm.tv/subject/42",
            null,
            [],
            combinations ?? [],
            [],
            true);

    private static JsonObject ParseObject(string json) =>
        JsonNode.Parse(json)!.AsObject();

    private static HttpResponseMessage JsonResponse(string body) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            CallCount++;
            return Task.FromResult(_responder(request));
        }
    }

    private sealed class WaitingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        }
    }
}
