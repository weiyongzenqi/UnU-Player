using UnUPlayer.App.Danmaku;
using UnUPlayer.App.Data;
using UnUPlayer.App.Media;
using UnUPlayer.App.MediaServer;
using UnUPlayer.App.Services;
using UnUPlayer.App.WebDav;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class MediaFileRedirectTests
{
    private static TestResponse Redirect(string location, int status = 302) =>
        new(status, "Redirect", Headers: new() { ["Location"] = location, ["Set-Cookie"] = "origin=private" });

    private static void AssertAnonymous(TestRequest request)
    {
        Assert.Equal("GET", request.Method);
        foreach (var name in new[] { "Authorization", "X-Emby-Token", "Cookie", "Referer", "X-Private" })
            Assert.False(request.Headers.ContainsKey(name));
    }

    [Fact]
    public async Task SameOriginPlaybackLeavesSignedTargetUnusedAndAnonymous()
    {
        await using var server = new LocalHttpServer(r => r.Path switch
        {
            "/dav/start.mkv" => Redirect("step?download=1", 301),
            "/dav/step?download=1" => Redirect("play?X-Amz-Signature=once"),
            _ => new TestResponse(403, "Ticket consumed"),
        });
        using var transport = new WebDavHttpTransport();
        var client = new WebDavClient(transport, server.Origin + "/dav", "user", "pass");
        var request = await client.ResolvePlaybackRequestAsync("/start.mkv");
        Assert.Equal(server.Origin + "/dav/play?X-Amz-Signature=once", request.Url);
        Assert.True(request.FollowRedirects);
        Assert.Empty(request.Headers);
        Assert.Equal(2, server.Requests.Count);
        Assert.All(server.Requests, r => Assert.StartsWith("Basic ", r.Headers["Authorization"]));
    }

    [Fact]
    public async Task WebDavFileLeavingMountAndReturningRemainsAnonymous()
    {
        await using var server = new LocalHttpServer(r => r.Path switch
        {
            "/dav/a" => Redirect("/d/b"),
            "/d/b" => Redirect("/dav/c"),
            _ => new TestResponse(200, "OK", "abc"),
        });
        using var transport = new WebDavHttpTransport();
        var client = new WebDavClient(transport, server.Origin + "/dav", "user", "pass");
        Assert.Equal("abc", await client.ReadTextFileAsync("/a"));
        Assert.Equal(3, server.Requests.Count);
        Assert.Contains("Authorization", server.Requests.First().Headers.Keys);
        Assert.All(server.Requests.Skip(1), request => Assert.DoesNotContain("Authorization", request.Headers.Keys));
    }

    [Fact]
    public async Task PlaybackProbeUnsupportedRangeKeepsOriginalOriginAndDeniesPlayerRedirects()
    {
        await using var server = new LocalHttpServer(_ => new TestResponse(416, "Range Not Satisfiable"));
        using var transport = new WebDavHttpTransport();
        var client = new WebDavClient(transport, server.Origin + "/dav", "user", "pass");
        var request = await client.ResolvePlaybackRequestAsync("/episode.mkv");
        Assert.False(request.FollowRedirects);
        Assert.NotEmpty(request.Headers);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task CancellingTheAnonymousRangePropagatesToCaller()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var cdn = new LocalHttpServer(_ =>
        {
            cts.Cancel();
            return new TestResponse(200, "OK", "late", BodyStallMs: 1000);
        });
        await using var server = new LocalHttpServer(_ => Redirect(cdn.Origin + "/file"));
        using var transport = new WebDavHttpTransport();
        transport.Client.DefaultRequestHeaders.Add("X-Private", "private");
        var client = new WebDavClient(transport, server.Origin + "/dav", "user", "pass");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ReadHashPrefixAsync("/E1.mkv", cts.Token));
        AssertAnonymous(Assert.Single(cdn.Requests));
    }

    [Fact]
    public async Task WebDavHashFetchesNewTicketAndKeepsRangeWithoutRestoringCredentials()
    {
        var root = TestFiles.CreateDirectory("dav-hash-ticket-");
        string? origin = null;
        await using var cdn = new LocalHttpServer(_ => Redirect(origin + "/dav/back", 307));
        await using var server = new LocalHttpServer(request => request.Path == "/dav/back"
            ? new TestResponse(206, "Partial Content", "abc", new() { ["Content-Range"] = "bytes 0-2/3" })
            : Redirect(cdn.Origin + (request.Headers["Range"] == "bytes=0-0" ? "/play" : "/hash")));
        origin = server.Origin;
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var address = origin + "/dav";
            var record = SourcesStore.AddWebDavSource("测试", address, "user", "pass", true).Record;
            using var source = new WebDavSource(record.Id, "测试", address, "user", "pass", WebDavHttpTransport.Shared);
            var item = await source.ResolvePreparedPlayMediaAsync(new MediaEntry("E1.mkv", "/E1.mkv", false));
            Assert.Equal(cdn.Origin + "/play", item.Url);
            Assert.Empty(cdn.Requests);
            var playback = DanmakuPlaybackLoader.CreatePlaybackSource(item);
            Assert.Null(await RemoteDanmakuHash.ComputeAsync(playback with { UrlOrPath = origin + "/other" }, default));
            var result = await RemoteDanmakuHash.ComputeAsync(playback, default);
            Assert.Equal("900150983cd24fb0d6963f7d28e17f72", result!.Value.FileHash);
            Assert.Equal("/hash", Assert.Single(cdn.Requests).Path);
            Assert.Equal(3, server.Requests.Count);
            Assert.All(server.Requests.Take(2), r => Assert.StartsWith("Basic ", r.Headers["Authorization"]));
            AssertAnonymous(cdn.Requests.Single());
            AssertAnonymous(server.Requests.Last());
            Assert.All(cdn.Requests.Concat(server.Requests.Skip(1)), r =>
                Assert.Equal("bytes=0-16777215", r.Headers["Range"]));
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Theory]
    [InlineData(MediaServerVendor.Jellyfin)]
    [InlineData(MediaServerVendor.Emby)]
    public async Task PlaybackKeepsOriginalSubtitleAndHashIdentityWhileHandingOffUnusedTicket(MediaServerVendor vendor)
    {
        var root = TestFiles.CreateDirectory("ms-cdn-");
        await using var cdn = new LocalHttpServer(r => r.Path switch
        {
            "/hash" => new TestResponse(206, "Partial Content", "abc", new() { ["Content-Range"] = "bytes 0-2/3" }),
            "/sub?token=file" => new TestResponse(200, "OK", "sub"),
            _ => new TestResponse(404, "Not Found"),
        });
        await using var server = new LocalHttpServer(r => r.Headers.GetValueOrDefault("Range") switch
        {
            "bytes=0-0" => Redirect(cdn.Origin + "/play?sig=once"),
            "bytes=0-16777215" => Redirect(cdn.Origin + "/hash"),
            _ => Redirect(cdn.Origin + "/sub?token=file"),
        });
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var baseUrl = server.Origin + (vendor == MediaServerVendor.Emby ? "/emby" : "/jf");
            var connection = new MediaServerConnection("conn", vendor, "测试", baseUrl, "srv", null,
                "uid", "alice", "test-secret", "dev");
            SourcesStore.AddMediaServerConnection(connection, allowCleartext: true);
            var session = new MediaServerSession(vendor, baseUrl, "srv", null, "uid", "alice",
                connection.AccessToken, new MediaServerClientIdentity("test", "1", "test", "dev"), "conn");
            var authKey = vendor == MediaServerVendor.Emby ? "X-Emby-Token" : "Authorization";
            var auth = vendor == MediaServerVendor.Emby ? session.AccessToken :
                MediaServerAuthentication.JellyfinTokenAuthorization(session.AccessToken);
            var plan = MediaServerResources.BuildDirectPlayPlan(session, new MediaServerPlaybackRequest("item"),
                new MediaServerPlaybackInfo("play-id", null, [
                    new MediaServerMediaSource("source", "测试", "mkv", 123, true, true, false, null, null,
                        new Dictionary<string, string> { ["X-Private"] = "private" }, null, 2, [
                            new MediaServerMediaStream(2, "Subtitle", "ass", "chi", "字幕", true, "External",
                                "/Subtitles/2/Stream.ass", true),
                        ]),
                ]), new Dictionary<string, string> { [authKey] = auth });
            var key = MediaServerHistoryKeys.MediaKey(vendor, "srv", "uid", "item");
            var raw = MediaServerPlayableFactory.CreatePlaybackMedia(plan, "测试", vendor.SourceKind(), key);
            var playback = await MediaServerPlayableFactory.PrepareAsync(plan, raw, default);
            Assert.True(playback.FollowRedirects);
            Assert.Null(playback.Headers);
            Assert.Equal(cdn.Origin + "/play?sig=once", playback.Url);
            Assert.Empty(cdn.Requests);
            Assert.Equal("bytes=0-0", Assert.Single(server.Requests).Headers["Range"]);
            var queued = new PlaybackQueue([playback], 0).Current;
            Assert.Null(queued.ServerFile);
            Assert.Equal(plan.Url, queued.Url);
            var subtitle = Assert.Single(playback.ExternalSubtitles!);
            var loader = new MediaServerExternalSubtitleLoader(MediaServerHttpTransport.Shared);
            var path = await loader.DownloadAsync(subtitle, playback.ServerFile!.Origin.Resource.Headers, root);
            Assert.Equal("sub", await File.ReadAllTextAsync(path));
            var source = DanmakuPlaybackLoader.CreatePlaybackSource(playback);
            var settings = new DanmakuSettings { MatchPriority = "HASH", AllowRemoteHash = true };
            Assert.Null(DanmakuPlaybackLoader.BuildRequest(source, settings).HashProvider);
            settings.AllowMediaServerHash = true;
            Assert.Null(DanmakuPlaybackLoader.BuildRequest(DanmakuPlaybackLoader.CreatePlaybackSource(raw), settings).HashProvider);
            Assert.Null(DanmakuPlaybackLoader.BuildRequest(source with { MediaKey = key + "x" }, settings).HashProvider);
            Assert.True(DanmakuPlaybackLoader.ShouldCancelAutoLoad(settings, new DanmakuSettings(), source));
            var request = DanmakuPlaybackLoader.BuildRequest(source, settings);
            Assert.DoesNotContain("sig=", request.UrlOrPath);
            var hash = await request.HashProvider!(default);
            Assert.Equal("900150983cd24fb0d6963f7d28e17f72", hash!.Value.FileHash);
            Assert.Equal(["/sub?token=file", "/hash"], cdn.Requests.Select(r => r.Path));
            Assert.Equal("bytes=0-16777215", cdn.Requests.Last().Headers["Range"]);
            Assert.All(cdn.Requests, AssertAnonymous);
            Assert.All(server.Requests, r => Assert.Equal(auth, r.Headers[authKey]));
            SourcesStore.UpdateMediaServerConnection(connection with { AccessToken = "changed-secret" }, true);
            Assert.Null(await request.HashProvider(default));
            Assert.Equal(3, server.Requests.Count);
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task ImagesCanReturnAnonymouslyButLoginAndApiNeverFollowRedirects()
    {
        var root = TestFiles.CreateDirectory("ms-image-");
        string? origin = null;
        await using var cdn = new LocalHttpServer(_ => Redirect(origin + "/media/return", 308));
        await using var server = new LocalHttpServer(r => r.Path switch
        {
            "/media/image" => Redirect("step", 303),
            "/media/return" => new TestResponse(200, "OK", "img"),
            _ => Redirect(cdn.Origin + "/image"),
        });
        origin = server.Origin;
        try
        {
            using var transport = new MediaServerHttpTransport();
            var request = new MediaServerHttpRequest("image", MediaServerHttpMethod.Get, origin + "/media/image",
                new Dictionary<string, string> { ["X-Emby-Token"] = "test-secret" }) { ApiBaseUrl = origin + "/media" };
            var path = Path.Combine(root, "poster");
            await transport.DownloadToFileAsync(request, path);
            Assert.Equal("img", await File.ReadAllTextAsync(path));
            Assert.All(server.Requests.Take(2), r => Assert.Equal("test-secret", r.Headers["X-Emby-Token"]));
            AssertAnonymous(server.Requests.Last());
            AssertAnonymous(Assert.Single(cdn.Requests));
            Assert.Equal(303, (await transport.ExecuteAsync(request)).StatusCode);
            var post = request with { Method = MediaServerHttpMethod.Post, Body = "{}" };
            Assert.Equal(303, (await transport.ExecuteAsync(post)).StatusCode);
            await Assert.ThrowsAsync<MediaServerException>(() => transport.DownloadToFileAsync(post, path));
            Assert.Equal(5, server.Requests.Count);
        }
        finally { TestFiles.TryDeleteDirectory(root); }
    }

    [Theory]
    [InlineData("/loop")]
    [InlineData("/partial")]
    [InlineData("/echo")]
    [InlineData("/auth")]
    [InlineData("/bad")]
    [InlineData("/bad-range")]
    public async Task InvalidImageRedirectOrPartialResponsePreservesExistingFile(string path)
    {
        var root = TestFiles.CreateDirectory("ms-invalid-");
        await using var server = new LocalHttpServer(r => r.Path switch
        {
            "/loop" => Redirect("/loop#other"),
            "/partial" => new TestResponse(206, "Partial Content", "a"),
            "/bad-range" => new TestResponse(200, "OK", "a", new() { ["Content-Range"] = "bytes 0-0/3" }),
            "/auth" => Redirect("https://user:pass@invalid.test/"),
            "/echo" => Redirect("/leak?api_key=test%252Dsecret"),
            _ => Redirect("file:///tmp/invalid"),
        });
        try
        {
            using var transport = new MediaServerHttpTransport();
            var request = new MediaServerHttpRequest("test", MediaServerHttpMethod.Get, server.Origin + path,
                new Dictionary<string, string> { ["X-Emby-Token"] = "test-secret" });
            var destination = Path.Combine(root, "poster");
            await File.WriteAllTextAsync(destination, "old");
            await Assert.ThrowsAnyAsync<MediaServerException>(() => transport.DownloadToFileAsync(request, destination));
            Assert.Equal("old", await File.ReadAllTextAsync(destination));
            Assert.Single(server.Requests);
            Assert.Empty(Directory.EnumerateFiles(root, "*.part"));
        }
        finally { TestFiles.TryDeleteDirectory(root); }
    }
}
