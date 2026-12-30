using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using UnUPlayer.App.Media;
using UnUPlayer.App.MediaServer;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class MediaServerTests
{
    private static MediaServerClientIdentity TestClient() => new("UnU Player", "0.2.5", "客厅", "device-1");

    [Fact]
    public void BaseUrlValidationPreservesSubPathAndRejectsUnsafeUrls()
    {
        var jellyfin = MediaServerUrlPolicy.ValidateBaseUrl(" https://media.example.test/reverse/jellyfin/ ", MediaServerVendor.Jellyfin);
        var emby = MediaServerUrlPolicy.ValidateBaseUrl("https://media.example.test/reverse", MediaServerVendor.Emby);
        var existingEmby = MediaServerUrlPolicy.ValidateBaseUrl("https://media.example.test/reverse/Emby/", MediaServerVendor.Emby);

        Assert.Equal("https://media.example.test/reverse/jellyfin", jellyfin.NormalizedApiBaseUrl);
        Assert.Equal("https://media.example.test/reverse/emby", emby.NormalizedApiBaseUrl);
        Assert.Equal("https://media.example.test/reverse/Emby", existingEmby.NormalizedApiBaseUrl);
        Assert.Equal(
            "https://media.example.test/reverse/jellyfin/System/Info/Public",
            MediaServerUrlPolicy.BuildUrl(jellyfin.NormalizedApiBaseUrl!, ["System", "Info", "Public"]));

        Assert.False(MediaServerUrlPolicy.ValidateBaseUrl("media.example.test", MediaServerVendor.Jellyfin).IsValid);
        Assert.False(MediaServerUrlPolicy.ValidateBaseUrl("https://user:password@media.example.test", MediaServerVendor.Jellyfin).IsValid);
        Assert.False(MediaServerUrlPolicy.ValidateBaseUrl("https://media.example.test?api_key=secret", MediaServerVendor.Jellyfin).IsValid);
        Assert.False(MediaServerUrlPolicy.ValidateBaseUrl("https://media.example.test/#fragment", MediaServerVendor.Jellyfin).IsValid);
        Assert.True(MediaServerUrlPolicy.ValidateBaseUrl("http://media.example.test", MediaServerVendor.Jellyfin).RequiresCleartextConfirmation);
        Assert.Throws<MediaServerUrlException>(() =>
            MediaServerUrlPolicy.RequireApiBaseUrl("http://media.example.test", MediaServerVendor.Jellyfin, allowCleartext: false));
        Assert.Equal("http://media.example.test", MediaServerUrlPolicy.RequireApiBaseUrl("http://media.example.test", MediaServerVendor.Jellyfin, allowCleartext: true));
    }

    [Fact]
    public void ResourceUrlResolutionEnforcesSameOriginBasePathAndCredentialRules()
    {
        const string baseUrl = "https://media.example.test/jellyfin";
        Assert.Equal(
            "https://media.example.test/jellyfin/Videos/1/stream.mkv?static=true",
            MediaServerUrlPolicy.ResolveResourceUrl(baseUrl, "/Videos/1/stream.mkv?static=true", "secret"));
        Assert.Equal(
            "https://media.example.test/jellyfin/Subtitles/1/Stream.ass",
            MediaServerUrlPolicy.ResolveResourceUrl(baseUrl, "Subtitles/1/Stream.ass", "secret"));
        Assert.Equal(
            "https://media.example.test/jellyfin/Videos/1/stream.mkv?x=1",
            MediaServerUrlPolicy.ResolveResourceUrl(baseUrl, "https://media.example.test/jellyfin/Videos/1/stream.mkv?x=1", "secret"));

        Assert.Null(MediaServerUrlPolicy.ResolveResourceUrl(baseUrl, "https://evil.example.test/jellyfin/Videos/1", "secret"));
        Assert.Null(MediaServerUrlPolicy.ResolveResourceUrl(baseUrl, "https://media.example.test/other/Videos/1", "secret"));
        Assert.Null(MediaServerUrlPolicy.ResolveResourceUrl(baseUrl, "https://media.example.test/jellyfin2/Videos/1", "secret"));
        Assert.Null(MediaServerUrlPolicy.ResolveResourceUrl(baseUrl, "https://user:pass@media.example.test/jellyfin/Videos/1", "secret"));
        Assert.Null(MediaServerUrlPolicy.ResolveResourceUrl(baseUrl, "/Videos/../Secrets", "secret"));
        Assert.Null(MediaServerUrlPolicy.ResolveResourceUrl(baseUrl, "/Videos/%2e%2e/Secrets", "secret"));
        Assert.Null(MediaServerUrlPolicy.ResolveResourceUrl(baseUrl, "//evil.example.test/Videos", "secret"));
        Assert.Null(MediaServerUrlPolicy.ResolveResourceUrl(baseUrl, "/Videos/1?api_key=secret", "secret"));
        Assert.Null(MediaServerUrlPolicy.ResolveResourceUrl(baseUrl, "/Videos/1?access_token=other", "secret"));
        Assert.Null(MediaServerUrlPolicy.ResolveResourceUrl(baseUrl, "/Videos/secret/1", "secret"));
        Assert.Null(MediaServerUrlPolicy.ResolveResourceUrl(baseUrl, "/Videos/1#fragment", "secret"));
    }

    [Fact]
    public void AuthenticationHeadersEncodeValuesAndAreMpvSafe()
    {
        var client = TestClient();
        var anonymous = MediaServerAuthentication.JellyfinAuthorization(client);
        var authenticated = MediaServerAuthentication.JellyfinAuthorization(client, "token value");
        var emby = MediaServerAuthentication.EmbyAuthorization(client, "user id");

        Assert.StartsWith("MediaBrowser Client=\"UnU%20Player\"", anonymous);
        Assert.Contains("Device=\"%E5%AE%A2%E5%8E%85\"", anonymous);
        Assert.DoesNotContain("Token=", anonymous);
        Assert.Contains("Token=\"token%20value\"", authenticated);
        Assert.StartsWith("Emby Client=\"UnU%20Player\"", emby);
        Assert.Contains("UserId=\"user%20id\"", emby);
        Assert.DoesNotContain("Token=", emby);
        Assert.Equal("MediaBrowser Token=\"a%20b%2Cc\"", MediaServerAuthentication.JellyfinTokenAuthorization("a b,c"));
        Assert.DoesNotContain(",", MediaServerAuthentication.JellyfinTokenAuthorization("a b"));
    }

    [Fact]
    public void HistoryKeysAreStableParseableAndResolveCurrentConnections()
    {
        var key = MediaServerHistoryKeys.MediaKey(MediaServerVendor.Jellyfin, "srv", "user", "item:1");
        Assert.StartsWith("jellyfin:v2:", key);
        var parsed = MediaServerHistoryKeys.Parse(key);
        Assert.NotNull(parsed);
        Assert.Equal(MediaSourceKind.Jellyfin, parsed!.SourceKind);
        Assert.Null(parsed.ConnectionId);
        Assert.Equal("item:1", parsed.ItemId);
        Assert.Equal(MediaServerHistoryKeys.ConnectionKey(MediaServerVendor.Jellyfin, "srv", "user"), parsed.StableConnectionKey);
        Assert.NotEqual(
            MediaServerHistoryKeys.ConnectionKey(MediaServerVendor.Jellyfin, "srv", "user"),
            MediaServerHistoryKeys.ConnectionKey(MediaServerVendor.Emby, "srv", "user"));
        Assert.Null(MediaServerHistoryKeys.Parse("jellyfin:v2:missing"));
        Assert.Null(MediaServerHistoryKeys.Parse("https://host/x"));

        var legacy = MediaServerHistoryKeys.Parse("emby:conn-1:item-2");
        Assert.Equal("conn-1", legacy!.ConnectionId);
        Assert.Equal("item-2", legacy.ItemId);

        var connections = new[]
        {
            new MediaServerConnectionIdentity("conn-1", MediaServerVendor.Emby, "srv", "user", CredentialUnavailable: true),
            new MediaServerConnectionIdentity("conn-2", MediaServerVendor.Emby, "srv", "user"),
        };
        Assert.Equal("conn-1", MediaServerHistoryKeys.ResolveConnectionId(legacy, connections));
        var stable = MediaServerHistoryKeys.Parse(MediaServerHistoryKeys.MediaKey(MediaServerVendor.Emby, "srv", "user", "item-2"));
        Assert.Equal("conn-2", MediaServerHistoryKeys.ResolveConnectionId(stable!, connections));
    }

    [Fact]
    public void DirectPlayPlanSelectsSourceFiltersHeadersAndMapsSubtitles()
    {
        var session = new MediaServerSession(
            MediaServerVendor.Jellyfin,
            "https://media.example.test/jellyfin",
            "srv",
            "10.0",
            "user",
            "alice",
            "token-secret",
            TestClient(),
            "conn-1");
        var info = new MediaServerPlaybackInfo("play-1", null,
        [
            new MediaServerMediaSource("no-play", "no", "mp4", 1000, false, true, false, null, null,
                new Dictionary<string, string>(), null, null, []),
            new MediaServerMediaSource("source-1", "原画", "mkv", 123450000, true, true, false,
                "https://media.example.test/jellyfin/Videos/1/stream.mkv?api_key=token-secret",
                "https://media.example.test/jellyfin/Videos/1/master.m3u8?access_token=token-secret",
                new Dictionary<string, string>
                {
                    ["Referer"] = "https://upstream.example/secret",
                    ["X-Bad"] = "a,b",
                    ["Bad Header"] = "value",
                    ["Host"] = "evil.example",
                },
                1, 2,
                [
                    new MediaServerMediaStream(2, "Subtitle", "ass", "chi", "简体", true, "External",
                        "https://media.example.test/jellyfin/Videos/1/Subtitles/2/Stream.ass", true),
                    new MediaServerMediaStream(3, "Subtitle", "srt", "eng", "外部", true, "External",
                        "https://evil.example.test/sub.srt", true),
                    new MediaServerMediaStream(-1, "Subtitle", null, null, null, true, "External", "/x", false),
                ]),
        ]);
        var request = new MediaServerPlaybackRequest("item-1", StartPositionMs: 1200);
        var plan = MediaServerResources.BuildDirectPlayPlan(
            session,
            request,
            info,
            new Dictionary<string, string> { ["Authorization"] = MediaServerAuthentication.JellyfinTokenAuthorization(session.AccessToken) });

        Assert.Equal("source-1", plan.MediaSourceId);
        Assert.Equal(MediaServerPlayMethod.DirectPlay, plan.PlayMethod);
        Assert.Equal("play-1", plan.PlaySessionId);
        Assert.Equal(1200, plan.InitialPositionMs);
        Assert.Equal(2, plan.DefaultSubtitleStreamIndex);
        Assert.Equal(
            "https://media.example.test/jellyfin/Videos/item-1/stream.mkv?Static=true&MediaSourceId=source-1&PlaySessionId=play-1&DeviceId=device-1",
            plan.Url);
        Assert.Equal("https://upstream.example/secret", plan.Headers["Referer"]);
        Assert.True(plan.Headers.ContainsKey("Authorization"));
        Assert.False(plan.Headers.ContainsKey("X-Bad"));
        Assert.False(plan.Headers.ContainsKey("Bad Header"));
        Assert.False(plan.Headers.ContainsKey("Host"));
        Assert.Single(plan.ExternalSubtitles);
        Assert.Equal(2, plan.ExternalSubtitles[0].StreamIndex);
        Assert.DoesNotContain("token-secret", plan.ToString());

        var unavailable = Assert.Throws<MediaServerPlaybackUnavailableException>(() =>
            MediaServerResources.BuildDirectPlayPlan(
                session,
                new MediaServerPlaybackRequest("item-1", MediaSourceId: "missing"),
                info,
                new Dictionary<string, string>()));
        Assert.Null(unavailable.ErrorCode);
    }

    [Fact]
    public void ImageRequestMatchesReferenceCacheKeyAndValidatesDimensions()
    {
        var session = new MediaServerSession(
            MediaServerVendor.Jellyfin,
            "https://media.example.test/jellyfin",
            "srv",
            null,
            "user",
            "alice",
            "token",
            TestClient(),
            "conn-1");
        var request = MediaServerResources.BuildImageRequest(
            session,
            "item-1",
            MediaServerImageType.Primary,
            imageIndex: null,
            imageTag: "tag-1",
            maxWidth: 640,
            maxHeight: null,
            new Dictionary<string, string> { ["Authorization"] = "MediaBrowser Token=\"token\"" });
        var reference = MediaServerResources.BuildImageReference(
            session.Vendor, session.ServerId, "item-1", MediaServerImageType.Primary, null, "tag-1", 640, null);

        Assert.Equal("https://media.example.test/jellyfin/Items/item-1/Images/Primary?tag=tag-1&maxWidth=640", request.Url);
        Assert.Equal(reference.CacheKey, request.CacheKey);
        Assert.DoesNotContain("token", request.CacheKey);
        Assert.Throws<ArgumentException>(() => MediaServerResources.BuildImageReference(
            session.Vendor, session.ServerId, "item-1", MediaServerImageType.Primary, null, null, 0, null));
        Assert.Throws<ArgumentException>(() => MediaServerResources.BuildImageReference(
            session.Vendor, session.ServerId, "item-1", MediaServerImageType.Primary, -1, null, null, null));
    }

    [Fact]
    public async Task JellyfinAdapterAuthenticatesListsItemsAndBuildsPlaybackInfo()
    {
        var transport = new QueuedTransport(
            Response("""{"Id":"jf-server","ServerName":"家庭服","Version":"10.11.11","ProductName":"Jellyfin Server","Future":true}"""),
            Response("""{"AccessToken":"jf-secret","ServerId":"jf-server","User":{"Id":"jf-user","Name":"alice"}}"""),
            Response("""{"Items":[{"Id":"lib-1","Name":"动画","CollectionType":"tvshows","ImageTags":{"Primary":"tag-1"}}]}"""),
            Response("""
                {"Items":[
                  {"Id":"episode-1","Name":"第一话","Type":"Episode","RunTimeTicks":123450000,
                   "UserData":{"PlaybackPositionTicks":50000000,"Played":false,"PlayedPercentage":40.5}},
                  {"Id":"future-1","Name":"未来类型","Type":"FutureVideo"}
                ],"TotalRecordCount":50,"StartIndex":20}
                """),
            Response("""
                {"PlaySessionId":"play-jf","ErrorCode":"NoCompatibleStream","MediaSources":[
                  {"Id":"source-1","Name":"原画","Container":"mkv","RunTimeTicks":123450000,"SupportsDirectPlay":true,
                   "SupportsDirectStream":true,"SupportsTranscoding":false,
                   "DirectStreamUrl":"/Videos/episode-1/stream.mkv?static=true",
                   "RequiredHttpHeaders":{"Referer":"https://upstream.example/secret"},
                   "MediaStreams":[
                     {"Index":2,"Type":"Subtitle","Codec":"ass","Language":"chi","IsExternal":true,
                      "DeliveryUrl":"/Videos/episode-1/Subtitles/2/Stream.ass"},
                     {"Index":-1,"Type":"Subtitle"}
                   ]},
                  {"Id":"source-tokenized","SupportsDirectPlay":true,
                   "DirectStreamUrl":"/Videos/episode-1/stream?api_key=jf-secret",
                   "MediaStreams":[{"Index":3,"DeliveryUrl":"/subtitle?ApiKey=jf-secret"}]}
                ]}
                """),
            Response("""
                {"Id":"episode-1","Type":"Episode","SeriesId":"series-1","ProviderIds":{"Tmdb":"285574"},
                 "SeriesName":"测试番","IndexNumber":3,"ParentIndexNumber":1}
                """),
            Response("""
                {"PlaySessionId":"play-jf","MediaSources":[
                  {"Id":"source-1","Container":"mkv","SupportsDirectPlay":true,
                   "RequiredHttpHeaders":{"Referer":"https://upstream.example/secret"},
                   "MediaStreams":[{"Index":2,"Type":"Subtitle","IsExternal":true,
                     "DeliveryUrl":"/Videos/episode-1/Subtitles/2/Stream.ass"}]}
                ]}
                """));
        var adapter = new JellyfinApiAdapter(transport);
        var session = await adapter.AuthenticateAsync("https://media.example.test/jellyfin/", " alice ", "password-secret", TestClient());
        var libraries = await adapter.ListLibrariesAsync(session);
        var page = await adapter.ListItemsAsync(session, new MediaServerItemsQuery(
            ParentId: "lib-1",
            StartIndex: 20,
            Limit: 2,
            Recursive: true,
            IncludeItemTypes: new HashSet<MediaServerItemKind> { MediaServerItemKind.Episode, MediaServerItemKind.Unknown },
            SearchTerm: " 第一 "));
        var playback = await adapter.GetPlaybackInfoAsync(session, new MediaServerPlaybackRequest("episode-1", StartPositionMs: 1200));
        var detail = await adapter.GetItemDetailAsync(session, "episode-1");
        var plan = await adapter.PreparePlaybackAsync(
            session with { ConnectionId = "conn-1" },
            new MediaServerPlaybackRequest("episode-1", StartPositionMs: 1200));

        Assert.Equal("jf-server", session.ServerId);
        Assert.Equal("alice", session.Username);
        Assert.Equal("lib-1", libraries.Single().Id);
        Assert.Equal(20, page.StartIndex);
        Assert.Equal(50, page.TotalRecordCount);
        Assert.True(page.HasMore);
        Assert.Equal(12345, page.Items.First().RunTimeMs);
        Assert.Equal(5000, page.Items.First().UserData!.PlaybackPositionMs);
        Assert.Equal(MediaServerItemKind.Unknown, page.Items.Last().Kind);
        Assert.Equal("play-jf", playback.PlaySessionId);
        Assert.Equal("NoCompatibleStream", playback.ErrorCode);
        Assert.Equal(2, playback.MediaSources.Count);
        Assert.Single(playback.MediaSources.First().MediaStreams);
        Assert.Null(playback.MediaSources.Last().DirectStreamUrl);
        Assert.Null(playback.MediaSources.Last().MediaStreams.Single().DeliveryUrl);
        Assert.Equal("series-1", detail.SeriesId);
        Assert.Equal("285574", detail.ProviderIds["Tmdb"]);
        Assert.Equal("source-1", plan.MediaSourceId);
        Assert.Contains("Token=\"jf-secret\"", plan.Headers["Authorization"]);
        Assert.Equal("/jellyfin/System/Info/Public", PathOf(transport.Requests[0]));
        Assert.Contains("Authorization", transport.Requests[1].Headers.Keys);
        Assert.DoesNotContain("Token=", transport.Requests[1].Headers["Authorization"]);
        Assert.Equal("/jellyfin/UserViews", PathOf(transport.Requests[2]));
        Assert.Contains("UserId=jf-user", transport.Requests[2].Url);
        Assert.Equal("/jellyfin/Items", PathOf(transport.Requests[3]));
        Assert.Contains("IncludeItemTypes=Episode", Uri.UnescapeDataString(transport.Requests[3].Url));
        Assert.Contains("SearchTerm=第一", Uri.UnescapeDataString(transport.Requests[3].Url));
        Assert.Equal("/jellyfin/Items/episode-1/PlaybackInfo", PathOf(transport.Requests[4]));
        Assert.Contains("\"StartTimeTicks\":12000000", transport.Requests[4].Body);
        Assert.Contains("\"EnableDirectStream\":false", transport.Requests[4].Body);
        Assert.Contains("\"EnableTranscoding\":false", transport.Requests[4].Body);
        // preparePlayback 会再次请求 PlaybackInfo（第 7 个请求）。
        Assert.Equal(7, transport.Requests.Count);
        Assert.Equal("/jellyfin/Items/episode-1/PlaybackInfo", PathOf(transport.Requests[6]));
    }

    [Fact]
    public async Task JellyfinAdapterRejectsWrongProductBeforeSendingPassword()
    {
        var transport = new QueuedTransport(
            Response("""{"Id":"emby-server","ServerName":"Emby","Version":"4.8","ProductName":"Emby Server"}"""));
        var adapter = new JellyfinApiAdapter(transport);
        await Assert.ThrowsAsync<MediaServerProtocolException>(() =>
            adapter.AuthenticateAsync("https://media.example.test", "alice", "must-not-send", TestClient()));
        Assert.Single(transport.Requests);
        Assert.Equal(MediaServerHttpMethod.Get, transport.Requests[0].Method);
        Assert.Null(transport.Requests[0].Body);
    }

    [Fact]
    public async Task EmbyAdapterUsesIndependentApiRootUserPathsAndHeaders()
    {
        var transport = new QueuedTransport(
            Response("""{"Id":"emby-server","ServerName":"Emby Home","Version":"4.8.11","ProductName":"Emby Server"}"""),
            Response("""{"AccessToken":"emby-secret","ServerId":"emby-server","User":{"Id":"emby-user","Name":"bob"}}"""),
            Response("""{"Items":[{"Id":"lib-e","Name":"电影","CollectionType":"movies"}]}"""),
            Response("""{"Items":[{"Id":"movie-e","Name":"电影一","Type":"Movie","RunTimeTicks":90000000}],"StartIndex":0}"""),
            Response("""{"PlaySessionId":"play-e","MediaSources":[{"Id":"source-e","SupportsDirectPlay":true,"DirectStreamUrl":"/emby/Videos/movie-e/stream.mp4?static=true","MediaStreams":[{"Index":1,"Type":"Audio","Codec":"aac"}]}]}"""));
        var adapter = new EmbyApiAdapter(transport);
        var session = await adapter.AuthenticateAsync("https://emby.example.test/proxy", "bob", "emby-password", TestClient());
        var libraries = await adapter.ListLibrariesAsync(session);
        var page = await adapter.ListItemsAsync(session, new MediaServerItemsQuery(Limit: 1));
        var playback = await adapter.GetPlaybackInfoAsync(session, new MediaServerPlaybackRequest("movie-e"));

        Assert.Equal("https://emby.example.test/proxy/emby", session.ApiBaseUrl);
        Assert.Equal("lib-e", libraries.Single().Id);
        Assert.Equal(MediaServerItemKind.Movie, page.Items.Single().Kind);
        Assert.True(page.HasMore);
        Assert.Equal("play-e", playback.PlaySessionId);
        Assert.Equal("source-e", playback.MediaSources.Single().Id);
        Assert.Equal("/proxy/emby/System/Info/Public", PathOf(transport.Requests[0]));
        Assert.Equal("/proxy/emby/Users/AuthenticateByName", PathOf(transport.Requests[1]));
        Assert.True(transport.Requests[1].Headers.ContainsKey("X-Emby-Authorization"));
        Assert.False(transport.Requests[1].Headers.ContainsKey("X-Emby-Token"));
        Assert.Equal("/proxy/emby/Users/emby-user/Views", PathOf(transport.Requests[2]));
        Assert.Equal("emby-secret", transport.Requests[2].Headers["X-Emby-Token"]);
        Assert.Equal("/proxy/emby/Users/emby-user/Items", PathOf(transport.Requests[3]));
        Assert.Equal("/proxy/emby/Items/movie-e/PlaybackInfo", PathOf(transport.Requests[4]));
        Assert.Contains("\"EnableDirectStream\":false", transport.Requests[4].Body);
    }

    [Fact]
    public async Task AdaptersReportPlaybackAndRedactSensitiveValues()
    {
        var transport = new QueuedTransport(Response(""), Response(""), Response(""));
        var adapter = new JellyfinApiAdapter(transport);
        var session = new MediaServerSession(
            MediaServerVendor.Jellyfin,
            "https://media.example.test/jellyfin",
            "srv",
            null,
            "user",
            "alice",
            "jf-secret",
            TestClient(),
            "conn-1");
        var state = new MediaServerPlaybackState("item-1", "source-1", "play-1", MediaServerPlayMethod.DirectPlay, 1200, 1, 2, true, false);
        await adapter.ReportPlaybackStartedAsync(session, state);
        await adapter.ReportPlaybackProgressAsync(session, state);
        await adapter.ReportPlaybackStoppedAsync(session, state, failed: false);
        Assert.Equal("/jellyfin/Sessions/Playing", PathOf(transport.Requests[0]));
        Assert.Equal("/jellyfin/Sessions/Playing/Progress", PathOf(transport.Requests[1]));
        Assert.Equal("/jellyfin/Sessions/Playing/Stopped", PathOf(transport.Requests[2]));
        Assert.Contains("\"PositionTicks\":12000000", transport.Requests[0].Body);
        Assert.Contains("\"PlayMethod\":\"DirectPlay\"", transport.Requests[0].Body);
        Assert.Contains("\"Failed\":false", transport.Requests[2].Body);
        Assert.DoesNotContain("jf-secret", session.ToString());
        Assert.DoesNotContain("jf-secret", transport.Requests[0].ToString());
        Assert.DoesNotContain("https://media.example.test", transport.Requests[0].ToString());
    }

    [Fact]
    public async Task AdaptersHandleNullArraysAndRejectMalformedJson()
    {
        var session = new MediaServerSession(
            MediaServerVendor.Jellyfin,
            "https://media.example.test/jellyfin",
            "srv",
            null,
            "user",
            "alice",
            "token",
            TestClient(),
            "conn-1");
        var transport = new QueuedTransport(
            Response("""{"Items":null}"""),
            Response("""{"Items":null}"""),
            Response("""{"MediaSources":null}"""),
            Response("{ not json"),
            Response("""{"Id":"srv","ProductName":null}"""));
        var jellyfin = new JellyfinApiAdapter(transport);
        Assert.Empty(await jellyfin.ListLibrariesAsync(session));
        Assert.Empty((await jellyfin.ListItemsAsync(session, new MediaServerItemsQuery())).Items);
        var info = await jellyfin.GetPlaybackInfoAsync(session, new MediaServerPlaybackRequest("item-1"));
        Assert.Empty(info.MediaSources);
        await Assert.ThrowsAsync<MediaServerProtocolException>(() =>
            jellyfin.GetItemDetailAsync(session, "item-1"));
        var emby = new EmbyApiAdapter(transport);
        var publicInfo = await emby.GetPublicInfoAsync("https://media.example.test");
        Assert.Equal("srv", publicInfo.ServerId);
        Assert.Null(publicInfo.ProductName);
    }

    [Fact]
    public async Task HttpTransportDoesNotFollowRedirectsAndLimitsResponseSize()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        async Task<string> ServeOnceAsync(string response)
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            var buffer = new byte[2048];
            _ = await stream.ReadAsync(buffer);
            var bytes = Encoding.ASCII.GetBytes(response);
            await stream.WriteAsync(bytes);
            return Encoding.ASCII.GetString(bytes);
        }

        var served = ServeOnceAsync("HTTP/1.1 302 Found\r\nLocation: https://evil.example/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        using var transport = new MediaServerHttpTransport(maxResponseBytes: 16);
        var response = await transport.ExecuteAsync(new MediaServerHttpRequest(
            "test.redirect",
            MediaServerHttpMethod.Get,
            $"http://127.0.0.1:{port}/start",
            new Dictionary<string, string>()));
        Assert.Equal(302, response.StatusCode);
        Assert.Equal(string.Empty, response.Body);
        await served;

        served = ServeOnceAsync("HTTP/1.1 200 OK\r\nContent-Length: 100\r\nConnection: close\r\n\r\n" + new string('x', 100));
        await Assert.ThrowsAsync<MediaServerException>(() => transport.ExecuteAsync(new MediaServerHttpRequest(
            "test.limit",
            MediaServerHttpMethod.Get,
            $"http://127.0.0.1:{port}/large",
            new Dictionary<string, string>())));
        await served;
    }

    [Fact]
    public async Task SessionReporterRetriesStartedOnceSetsStopAndRefreshesOnUnauthorized()
    {
        var baseSession = new MediaServerSession(
            MediaServerVendor.Jellyfin,
            "https://media.example.test/jellyfin",
            "srv",
            null,
            "user",
            "alice",
            "old-token",
            TestClient(),
            "conn-1");
        var state = new MediaServerPlaybackState("item-1", "source-1", "play-1", MediaServerPlayMethod.DirectPlay, 1200, null, null, false, false);

        var api = new RecordingApi();
        api.StartErrors.Enqueue(new MediaServerException("temporary"));
        var reporter = new MediaServerSessionReporter(api, baseSession);
        Assert.False(await reporter.ReportProgressAsync(state));
        Assert.Empty(api.Calls);
        await Assert.ThrowsAsync<MediaServerException>(() => reporter.ReportStartedAsync(state));
        Assert.False(await reporter.HasActiveStartedSessionAsync());
        Assert.True(await reporter.ReportStartedAsync(state));
        Assert.False(await reporter.ReportStartedAsync(state));
        Assert.True(await reporter.HasActiveStartedSessionAsync());
        Assert.True(await reporter.ReportProgressAsync(state));

        api.ProgressErrors.Enqueue(new MediaServerHttpException("progress", 401));
        var refreshed = false;
        var refreshingReporter = new MediaServerSessionReporter(
            api,
            baseSession,
            (failed, _) =>
            {
                refreshed = true;
                Assert.Equal("old-token", failed.AccessToken);
                return Task.FromResult<MediaServerSession?>(baseSession with { AccessToken = "new-token" });
            });
        Assert.True(await refreshingReporter.ReportStartedAsync(state));
        Assert.True(await refreshingReporter.ReportProgressAsync(state));
        Assert.True(refreshed);
        Assert.Contains("Progress:new-token", api.Calls);
        Assert.True(await refreshingReporter.ReportStoppedAsync(state));
        Assert.Contains("Stopped:new-token", api.Calls);
        Assert.False(await refreshingReporter.ReportProgressAsync(state));
        Assert.False(await refreshingReporter.ReportStoppedAsync(state));

        var failingStopApi = new RecordingApi();
        failingStopApi.StopErrors.Enqueue(new MediaServerException("stop-failed"));
        var stopReporter = new MediaServerSessionReporter(failingStopApi, baseSession);
        await Assert.ThrowsAsync<MediaServerException>(() => stopReporter.ReportStoppedAsync(state));
        Assert.False(await stopReporter.ReportStoppedAsync(state));
        Assert.Equal(1, failingStopApi.Calls.Count(c => c.StartsWith("Stopped:", StringComparison.Ordinal)));
    }

    private sealed class RecordingApi : MediaServerApi
    {
        public Queue<Exception?> StartErrors { get; } = new();
        public Queue<Exception?> ProgressErrors { get; } = new();
        public Queue<Exception?> StopErrors { get; } = new();
        public List<string> Calls { get; } = [];

        public MediaServerVendor Vendor => MediaServerVendor.Jellyfin;

        public Task<MediaServerPublicInfo> GetPublicInfoAsync(string baseUrl, bool allowCleartext = false, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<MediaServerSession> AuthenticateAsync(string baseUrl, string username, string password, MediaServerClientIdentity client, bool allowCleartext = false, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<MediaServerLibrary>> ListLibrariesAsync(MediaServerSession session, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<MediaServerPage<MediaServerItem>> ListItemsAsync(MediaServerSession session, MediaServerItemsQuery query, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<MediaServerItemDetail> GetItemDetailAsync(MediaServerSession session, string itemId, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<MediaServerPlaybackInfo> GetPlaybackInfoAsync(MediaServerSession session, MediaServerPlaybackRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<MediaServerPlaybackPlan> PreparePlaybackAsync(MediaServerSession session, MediaServerPlaybackRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public MediaServerImageRequest ImageRequest(MediaServerSession session, string itemId, MediaServerImageType imageType = MediaServerImageType.Primary, int? imageIndex = null, string? imageTag = null, int? maxWidth = null, int? maxHeight = null) =>
            throw new NotSupportedException();

        public Task ReportPlaybackStartedAsync(MediaServerSession session, MediaServerPlaybackState state, CancellationToken ct = default)
        {
            Calls.Add("Started:" + session.AccessToken);
            ThrowIfQueued(StartErrors);
            return Task.CompletedTask;
        }

        public Task ReportPlaybackProgressAsync(MediaServerSession session, MediaServerPlaybackState state, CancellationToken ct = default)
        {
            Calls.Add("Progress:" + session.AccessToken);
            ThrowIfQueued(ProgressErrors);
            return Task.CompletedTask;
        }

        public Task ReportPlaybackStoppedAsync(MediaServerSession session, MediaServerPlaybackState state, bool failed, CancellationToken ct = default)
        {
            Calls.Add("Stopped:" + session.AccessToken);
            ThrowIfQueued(StopErrors);
            return Task.CompletedTask;
        }

        public Task LogoutAsync(MediaServerSession session, CancellationToken ct = default) => Task.CompletedTask;

        private static void ThrowIfQueued(Queue<Exception?> queue)
        {
            if (queue.Count > 0 && queue.Dequeue() is { } error) throw error;
        }
    }

    private sealed class QueuedTransport : IMediaServerTransport
    {
        private readonly Queue<MediaServerHttpResponse> _responses;

        public QueuedTransport(params MediaServerHttpResponse[] responses)
        {
            _responses = new Queue<MediaServerHttpResponse>(responses);
        }

        public List<MediaServerHttpRequest> Requests { get; } = [];

        public Task<MediaServerHttpResponse> ExecuteAsync(MediaServerHttpRequest request, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Requests.Add(request);
            if (_responses.Count == 0) throw new InvalidOperationException("测试响应队列为空");
            return Task.FromResult(_responses.Dequeue());
        }

        public void Dispose()
        {
        }
    }

    private static MediaServerHttpResponse Response(string body) => new(200, body);

    private static string PathOf(MediaServerHttpRequest request) => new Uri(request.Url).AbsolutePath;
}
