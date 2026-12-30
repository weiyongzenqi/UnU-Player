using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using UnUPlayer.App.Data;
using UnUPlayer.App.Danmaku;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using UnUPlayer.App.WebDav;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class WebDavClientTests
{
    [Fact]
    public async Task RemoteHashUsesRegisteredSourceAndDropsAuthOutsideMount()
    {
        var root = TestFiles.CreateDirectory("webdav-danmaku-");
        await using var server = new LocalHttpServer(request => request.Path switch
        {
            "/dav/E1.mkv" => new TestResponse(206, "Partial Content", "abc",
                new() { ["Content-Range"] = "bytes 0-2/3" }),
            "/dav/E2.mkv" => new TestResponse(302, "Found", Headers: new() { ["Location"] = "/outside" }),
            "/dav/E3.mkv" => new TestResponse(206, "Partial Content", "abc",
                new() { ["Content-Range"] = "bytes 1-3/4" }),
            "/dav/E4.mkv" => new TestResponse(200, "OK", "abc"),
            _ => new TestResponse(404, "Not Found"),
        });
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var address = server.Origin + "/dav";
            var record = SourcesStore.AddWebDavSource("回环", address, "user", "pwd", allowCleartext: true).Record;
            using var source = new WebDavSource(record.Id, "回环", address, "user", "pwd", WebDavHttpTransport.Shared);
            var playable = await source.ResolvePlayMediaAsync(new MediaEntry("E1.mkv", "/E1.mkv", false));
            var media = DanmakuPlaybackLoader.CreatePlaybackSource(playable);
            var disabled = DanmakuPlaybackLoader.BuildRequest(media, new DanmakuSettings());
            Assert.Null(disabled.HashProvider);
            Assert.Equal("/E1.mkv", disabled.UrlOrPath);
            var request = DanmakuPlaybackLoader.BuildRequest(media, new DanmakuSettings { AllowRemoteHash = true });
            Assert.Empty(server.Requests);
            Assert.NotNull(request.HashProvider);
            Assert.Equal("/E1.mkv", request.UrlOrPath);
            var result = await request.HashProvider!(default);
            Assert.Equal(3, result!.Value.FileSize);
            Assert.Equal("900150983cd24fb0d6963f7d28e17f72", result.Value.FileHash);
            var range = Assert.Single(server.Requests);
            Assert.Equal("bytes=0-16777215", range.Headers["Range"]);
            Assert.StartsWith("Basic ", range.Headers["Authorization"]);

            var client = new WebDavClient(WebDavHttpTransport.Shared, address, "user", "pwd");
            Assert.Null(await client.ReadHashPrefixAsync("/E2.mkv", default));
            Assert.Equal("/outside", server.Requests[^1].Path);
            Assert.False(server.Requests[^1].Headers.ContainsKey("Authorization"));
            Assert.Null(await client.ReadHashPrefixAsync("/E3.mkv", default));
            Assert.Equal(result, await client.ReadHashPrefixAsync("/E4.mkv", default));
            Assert.Null(await client.ReadHashPrefixAsync("/%252E%252E/escape.mkv", default));
            Assert.Null(await client.ReadHashPrefixAsync("/%25252E%25252E/escape.mkv", default));
            Assert.Null(await client.ReadHashPrefixAsync("/bad?key=secret.mkv", default));
            Assert.Null(await RemoteDanmakuHash.ComputeAsync(media with { UrlOrPath = server.Origin + "/outside" }, default));
            Assert.Null(await RemoteDanmakuHash.ComputeAsync(media with { MediaKey = MediaKeys.WebDav(record.Id, "/E2.mkv") }, default));
            Assert.True(SourcesStore.RemoveSource(record.Id));
            Assert.Null(await request.HashProvider!(default));
            Assert.Equal(5, server.Requests.Count);
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task PropfindListsDirectoriesAndVideosWithBasicAuthAndSelfFilter()
    {
        var server = new LocalHttpServer(request =>
        {
            if (request.Method == "PROPFIND" && request.Path == "/dav/")
            {
                return new TestResponse(
                    207,
                    "Multi-Status",
                    Multistatus($"""
                        <D:response><D:href>/dav/</D:href><D:propstat><D:prop>
                          <D:displayname>dav</D:displayname>
                          <D:resourcetype><D:collection/></D:resourcetype>
                        </D:prop></D:propstat></D:response>
                        <D:response><D:href>/dav/Anime/</D:href><D:propstat><D:prop>
                          <D:displayname>Anime</D:displayname>
                          <D:resourcetype><D:collection/></D:resourcetype>
                        </D:prop></D:propstat></D:response>
                        <D:response><D:href>/dav/episode.mp4</D:href><D:propstat><D:prop>
                          <D:displayname>episode.mp4</D:displayname>
                          <D:getcontentlength>8</D:getcontentlength>
                          <D:resourcetype/>
                        </D:prop></D:propstat></D:response>
                        <D:response><D:href>/dav/note.txt</D:href><D:propstat><D:prop>
                          <D:displayname>note.txt</D:displayname><D:resourcetype/>
                        </D:prop></D:propstat></D:response>
                        """));
            }
            return new TestResponse(404, "Not Found");
        });
        await using (server)
        {
            using var transport = new WebDavHttpTransport();
            var client = new WebDavClient(transport, server.Origin + "/dav", "user", "pass", TimeSpan.Zero);

            var entries = await client.ListDirectoryAsync("/");
            Assert.Equal(["Anime", "episode.mp4"], entries.Select(entry => entry.Name));
            Assert.Equal(["/Anime/", "/episode.mp4"], entries.Select(entry => entry.Path));
            Assert.True(entries[0].IsDirectory);
            Assert.Equal(8, entries[1].Size);

            var all = await client.ListDirectoryAllAsync("/");
            Assert.Equal(["Anime", "episode.mp4", "note.txt"], all.Select(entry => entry.Name));

            var request = server.Requests[0];
            Assert.Equal(2, server.Requests.Count);
            Assert.Equal("PROPFIND", request.Method);
            Assert.Equal("1", request.Headers["Depth"]);
            var expectedAuth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("user:pass"));
            Assert.Equal(expectedAuth, request.Headers["Authorization"]);
            Assert.Contains("<D:propfind", request.Body);

            Assert.Equal(
                expectedAuth,
                client.PlayHeaders()["Authorization"]);
            Assert.Empty(new WebDavClient(transport, server.Origin, "", "", TimeSpan.Zero).PlayHeaders());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScanReadsUtf8DirectoryNfoAndBangumiIniWithOrWithoutBom(bool withBom)
    {
        var prefix = withBom ? "\uFEFF" : "";
        var listing = Multistatus("""
            <D:response><D:href>/dav/tvshow.nfo</D:href><D:propstat><D:prop>
              <D:resourcetype/>
            </D:prop></D:propstat></D:response>
            """);
        const string nfo = """<?xml version="1.0" encoding="utf-8"?><tvshow><title>回环番剧</title></tvshow>""";
        await using var server = new LocalHttpServer(request => (request.Method, request.Path) switch
        {
            ("PROPFIND", "/dav/") => new TestResponse(207, "Multi-Status", prefix + listing),
            ("GET", "/dav/tvshow.nfo") => new TestResponse(200, "OK", prefix + nfo),
            ("GET", "/dav/bangumi.ini") => new TestResponse(200, "OK", prefix + "[Bangumi]\r\nid=42"),
            _ => new TestResponse(404, "Not Found"),
        });
        using var transport = new WebDavHttpTransport();
        var client = new WebDavClient(transport, server.Origin + "/dav", "", "", TimeSpan.Zero);

        var entry = Assert.Single(await client.ListForScanAsync("/", default));
        Assert.Equal("/tvshow.nfo", entry.Path);
        Assert.Equal("回环番剧", NfoParser.ParseTvShowNfo(await client.ReadTextFileAsync(entry.Path))?.Title);
        Assert.Equal(new BangumiIni(42), NfoParser.ParseBangumiIni(await client.ReadTextFileAsync("/bangumi.ini")));
    }

    [Theory]
    [InlineData("中文\uFEFF正文", "中文\uFEFF正文")]
    [InlineData("\uFEFF\uFEFF正文", "\uFEFF正文")]
    [InlineData("\uFEFF", "")]
    public async Task ReadTextFileSkipsOnlyOneLeadingUtf8Bom(string body, string expected)
    {
        await using var server = new LocalHttpServer(_ => new TestResponse(200, "OK", body));
        using var transport = new WebDavHttpTransport();
        var client = new WebDavClient(transport, server.Origin + "/dav", "", "", TimeSpan.Zero);
        Assert.Equal(expected, await client.ReadTextFileAsync("/note.txt"));
    }

    [Theory]
    [InlineData(206, false)]
    [InlineData(207, true)]
    [InlineData(200, true)]
    [InlineData(207, false)]
    [InlineData(200, false)]
    public async Task OnlyFullPropfindResponsesCanBeUsedForLibraryScans(int status, bool ranged)
    {
        var body = Multistatus("""
            <D:response><D:href>/dav/a.mp4</D:href><D:propstat><D:prop>
              <D:resourcetype/>
            </D:prop></D:propstat></D:response>
            """);
        var length = Encoding.UTF8.GetByteCount(body);
        await using var server = new LocalHttpServer(_ => new TestResponse(status, "Response", body,
            ranged ? new() { ["Content-Range"] = $"bytes 0-{length - 1}/{length * 2}" } : null));
        using var transport = new WebDavHttpTransport();
        var client = new WebDavClient(transport, server.Origin + "/dav", "", "", TimeSpan.Zero);
        Assert.Equal("a.mp4", Assert.Single(await client.ListDirectoryAsync("/")).Name);
        if (status == 206 || ranged)
            await Assert.ThrowsAsync<WebDavException>(() => client.ListForScanAsync("/", default));
        else
            Assert.Equal("a.mp4", Assert.Single(await client.ListForScanAsync("/", default)).Name);
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task PropfindNormalizesRelativeAndAbsoluteHrefsToMountRelativePaths()
    {
        string? origin = null;
        var server = new LocalHttpServer(request =>
        {
            if (request.Method == "PROPFIND" && request.Path == "/dav/")
            {
                return new TestResponse(207, "Multi-Status", Multistatus("""
                    <D:response><D:href>Anime/</D:href><D:propstat><D:prop>
                      <D:displayname>Anime</D:displayname>
                      <D:resourcetype><D:collection/></D:resourcetype>
                    </D:prop></D:propstat></D:response>
                    <D:response><D:href>/dav/root.mp4</D:href><D:propstat><D:prop>
                      <D:displayname>root.mp4</D:displayname><D:resourcetype/>
                    </D:prop></D:propstat></D:response>
                    <D:response><D:href></D:href><D:propstat><D:prop>
                      <D:displayname>empty-href</D:displayname><D:resourcetype/>
                    </D:prop></D:propstat></D:response>
                    <D:response><D:href>../escape.mp4</D:href><D:propstat><D:prop>
                      <D:displayname>escape.mp4</D:displayname><D:resourcetype/>
                    </D:prop></D:propstat></D:response>
                    <D:response><D:href>/outside/other.mp4</D:href><D:propstat><D:prop>
                      <D:displayname>other.mp4</D:displayname><D:resourcetype/>
                    </D:prop></D:propstat></D:response>
                    """));
            }
            if (request.Method == "PROPFIND" && request.Path == "/dav/Anime/")
            {
                return new TestResponse(207, "Multi-Status", Multistatus($"""
                    <D:response><D:href>01.mp4</D:href><D:propstat><D:prop>
                      <D:displayname>01.mp4</D:displayname><D:resourcetype/>
                    </D:prop></D:propstat></D:response>
                    <D:response><D:href>{origin}/dav/Anime/02.mp4</D:href><D:propstat><D:prop>
                      <D:displayname>02.mp4</D:displayname><D:resourcetype/>
                    </D:prop></D:propstat></D:response>
                    """));
            }
            return new TestResponse(404, "Not Found");
        });
        origin = server.Origin;
        await using (server)
        {
            using var transport = new WebDavHttpTransport();
            var client = new WebDavClient(transport, server.Origin + "/dav", "", "", TimeSpan.Zero);
            var root = await client.ListDirectoryAsync("/");
            Assert.Equal(["Anime", "root.mp4"], root.Select(entry => entry.Name));
            Assert.Equal(["/Anime/", "/root.mp4"], root.Select(entry => entry.Path));

            var nested = await client.ListDirectoryAsync("/Anime/");
            Assert.Equal(["/Anime/01.mp4", "/Anime/02.mp4"], nested.Select(entry => entry.Path));
        }
    }

    [Fact]
    public async Task PropfindFallsBackToDaviCandidateAndReusesPreferredVariant()
    {
        var server = new LocalHttpServer(request =>
        {
            if (request.Path == "/dav/")
            {
                return new TestResponse(
                    207,
                    "Multi-Status",
                    Multistatus("""
                        <D:response><D:href>/dav/a.mp4</D:href><D:propstat><D:prop>
                          <D:getcontentlength>1</D:getcontentlength><D:resourcetype/>
                        </D:prop></D:propstat></D:response>
                        """));
            }
            return new TestResponse(404, "Not Found");
        });
        await using (server)
        {
            using var transport = new WebDavHttpTransport();
            var client = new WebDavClient(transport, server.Origin, "", "", TimeSpan.Zero);
            var first = await client.ListDirectoryAsync("/");
            Assert.Equal("a.mp4", Assert.Single(first).Name);
            var firstCount = server.Requests.Count;
            Assert.Equal(6, firstCount);
            Assert.Equal("1", server.Requests[0].Headers["Depth"]);

            var second = await client.ListDirectoryAsync("/");
            Assert.Single(second);
            Assert.Equal(firstCount + 1, server.Requests.Count);
            Assert.Equal("/dav/", server.Requests[^1].Path);
        }
    }

    [Fact]
    public async Task PropfindAuthFailureStopsFallback()
    {
        var server = new LocalHttpServer(_ => new TestResponse(401, "Unauthorized"));
        await using (server)
        {
            using var transport = new WebDavHttpTransport();
            var client = new WebDavClient(transport, server.Origin + "/dav", "user", "pass", TimeSpan.Zero);
            var error = await Assert.ThrowsAsync<WebDavException>(() => client.ListDirectoryAsync("/"));
            Assert.Equal(401, error.StatusCode);
            Assert.Single(server.Requests);
        }
    }

    [Fact]
    public async Task ReadTextFollowsSameOriginRedirectWithAuthAndDownloadEnforcesLimit()
    {
        var server = new LocalHttpServer(request =>
        {
            if (request.Method == "GET" && request.Path == "/dav/note.txt")
            {
                return new TestResponse(302, "Found", Headers: new() { ["Location"] = "/dav/note2.txt" });
            }
            if (request.Method == "GET" && request.Path == "/dav/note2.txt")
            {
                return new TestResponse(200, "OK", "hello");
            }
            if (request.Method == "GET" && request.Path == "/dav/file.bin")
            {
                return new TestResponse(200, "OK", "0123456789");
            }
            if (request.Method == "GET" && request.Path == "/dav/big.bin")
            {
                return new TestResponse(200, "OK", new string('x', 32));
            }
            if (request.Method == "DELETE" && request.Path == "/dav/file.bin")
            {
                return new TestResponse(204, "No Content");
            }
            if (request.Method == "PROPFIND" && request.Path == "/dav/")
            {
                return new TestResponse(207, "Multi-Status", Multistatus(string.Empty));
            }
            return new TestResponse(404, "Not Found");
        });
        var downloadRoot = TestFiles.CreateDirectory("webdav-download-");
        await using (server)
        {
            try
            {
                using var transport = new WebDavHttpTransport();
                var client = new WebDavClient(transport, server.Origin + "/dav", "user", "pass", TimeSpan.Zero);
                Assert.Equal("hello", await client.ReadTextFileAsync("/note.txt"));
                Assert.Null(await client.ReadTextFileAsync("/missing.txt"));
                Assert.True(await client.TestConnectionAsync());

                var dest = Path.Combine(downloadRoot, "file.bin");
                Assert.True(await client.DownloadToFileAsync("/file.bin", dest, maxBytes: 10));
                Assert.Equal("0123456789", File.ReadAllText(dest));
                Assert.Empty(Directory.GetFiles(downloadRoot, "*.part"));

                var tooSmall = Path.Combine(downloadRoot, "too-small.bin");
                Assert.False(await client.DownloadToFileAsync("/file.bin", tooSmall, maxBytes: 9));
                Assert.False(File.Exists(tooSmall));
                Assert.Empty(Directory.GetFiles(downloadRoot, "*.part"));

                var overLimit = Path.Combine(downloadRoot, "over-limit.bin");
                Assert.False(await client.DownloadToFileAsync("/big.bin", overLimit, maxBytes: 16));
                Assert.False(File.Exists(overLimit));
                Assert.Empty(Directory.GetFiles(downloadRoot, "*.part"));

                Assert.True(await client.DeleteFileAsync("/file.bin"));
                Assert.False(await client.DeleteFileAsync("/missing.bin"));
                Assert.Equal(2, server.Requests.Count(request => request.Path == "/dav/note2.txt" || request.Path == "/dav/note.txt" && request.Method == "GET"));
                Assert.All(
                    server.Requests.Where(request => request.Path is "/dav/note.txt" or "/dav/note2.txt"),
                    request => Assert.Equal(
                        "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("user:pass")),
                        request.Headers["Authorization"]));
            }
            finally
            {
                TestFiles.TryDeleteDirectory(downloadRoot);
            }
        }
    }

    [Fact]
    public async Task SignedFileRedirectReadsNfoAndDownloadsPosterOnceWithoutSourceHeaders()
    {
        const string nfo = "\uFEFF<tvshow><title>回环番剧</title></tvshow>";
        await using var files = new LocalHttpServer(request => request.Path switch
        {
            "/tvshow.nfo?sig=a%2Fb%2Bc" => new TestResponse(200, "OK", nfo),
            "/poster.jpg?sig=once" => new TestResponse(200, "OK", "image"),
            "/large.jpg?sig=once" => new TestResponse(200, "OK", "large", OmitContentLength: true),
            _ => new TestResponse(404, "Not Found"),
        });
        await using var source = new LocalHttpServer(request => new TestResponse(302, "Found", Headers: new()
        {
            ["Location"] = files.Origin + request.Path["/dav".Length..] +
                (request.Path.EndsWith(".nfo", StringComparison.Ordinal) ? "?sig=a%2Fb%2Bc#fragment" : "?sig=once"),
            ["Set-Cookie"] = "session=private; Path=/",
        }));
        using var transport = new WebDavHttpTransport();
        var client = new WebDavClient(transport, source.Origin + "/dav", "user", "pass", TimeSpan.Zero);
        var root = TestFiles.CreateDirectory("webdav-signed-file-");
        try
        {
            var text = await client.ReadTextFileAsync("/tvshow.nfo");
            Assert.Equal("回环番剧", NfoParser.ParseTvShowNfo(text)?.Title);
            var poster = Path.Combine(root, "poster.jpg");
            Assert.True(await client.DownloadToFileAsync("/poster.jpg", poster, maxBytes: 5));
            Assert.False(await client.DownloadToFileAsync("/large.jpg", poster, maxBytes: 4));
            Assert.Equal("image", File.ReadAllText(poster));
            Assert.Empty(Directory.GetFiles(root, "*.part"));
            Assert.Equal(3, source.Requests.Count);
            Assert.All(source.Requests, request => Assert.StartsWith("Basic ", request.Headers["Authorization"]));
            Assert.Equal(["/tvshow.nfo?sig=a%2Fb%2Bc", "/poster.jpg?sig=once", "/large.jpg?sig=once"],
                files.Requests.Select(request => request.Path));
            Assert.All(files.Requests, AssertAnonymousFileGet);
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Theory]
    [InlineData(206, true)]
    [InlineData(206, false)]
    [InlineData(204, false)]
    [InlineData(200, true)]
    public async Task RedirectedPartialOrMissingBodyCannotReplaceAnExistingFile(int code, bool range)
    {
        await using var files = new LocalHttpServer(_ => new TestResponse(code, "Response",
            code == 204 ? "" : "partial", Headers: range ? new() { ["Content-Range"] = "bytes 0-6/123" } : null));
        await using var source = new LocalHttpServer(_ => new TestResponse(302, "Found",
            Headers: new() { ["Location"] = files.Origin + "/asset" }));
        using var transport = new WebDavHttpTransport();
        var client = new WebDavClient(transport, source.Origin + "/dav", "user", "pass", TimeSpan.Zero);
        var root = TestFiles.CreateDirectory("webdav-redirect-partial-");
        try
        {
            var file = Path.Combine(root, "poster.jpg");
            File.WriteAllText(file, "existing");
            Assert.Null(await client.ReadTextFileAsync("/tvshow.nfo"));
            Assert.False(await client.DownloadToFileAsync("/poster.jpg", file));
            Assert.Equal("existing", File.ReadAllText(file));
            Assert.Empty(Directory.GetFiles(root, "*.part"));
            Assert.Equal(2, files.Requests.Count);
            Assert.All(files.Requests, AssertAnonymousFileGet);
        }
        finally { TestFiles.TryDeleteDirectory(root); }
    }

    [Fact]
    public async Task FileRedirectNeverRestoresSourceHeadersAfterCrossingOrigins()
    {
        string? origin = null;
        await using var files = new LocalHttpServer(_ => new TestResponse(307, "Temporary Redirect",
            Headers: new() { ["Location"] = origin + "/dav/return?sig=next", ["Set-Cookie"] = "file=private; Path=/" }));
        await using var source = new LocalHttpServer(request => request.Path switch
        {
            "/dav/bangumi.ini" => new TestResponse(301, "Moved", Headers: new() { ["Location"] = "/dav/sign" }),
            "/dav/sign" => new TestResponse(302, "Found", Headers: new() { ["Location"] = files.Origin + "/file" }),
            "/dav/return?sig=next" => new TestResponse(303, "See Other", Headers: new() { ["Location"] = "final" }),
            "/dav/final" => new TestResponse(200, "OK", "[Bangumi]\nid=8"),
            _ => new TestResponse(404, "Not Found"),
        });
        origin = source.Origin;
        using var transport = new WebDavHttpTransport();
        transport.Client.DefaultRequestHeaders.Add("Cookie", "session=private");
        transport.Client.DefaultRequestHeaders.Referrer = new Uri(origin + "/private");
        transport.Client.DefaultRequestHeaders.Add("X-Api-Key", "private");
        var client = new WebDavClient(transport, origin + "/dav", "user", "pass", TimeSpan.Zero);

        var text = await client.ReadTextFileAsync("/bangumi.ini");
        Assert.Equal(new BangumiIni(8), NfoParser.ParseBangumiIni(text));
        Assert.Equal(4, source.Requests.Count);
        Assert.All(source.Requests.Take(2), request =>
        {
            Assert.StartsWith("Basic ", request.Headers["Authorization"]);
            Assert.Equal("private", request.Headers["X-Api-Key"]);
        });
        AssertAnonymousFileGet(Assert.Single(files.Requests));
        Assert.All(source.Requests.Skip(2), AssertAnonymousFileGet);
    }

    private static void AssertAnonymousFileGet(TestRequest request)
    {
        Assert.Equal("GET", request.Method);
        foreach (var name in new[] { "Authorization", "Proxy-Authorization", "Cookie", "Referer", "X-Api-Key", "Range" })
            Assert.False(request.Headers.ContainsKey(name));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrossOriginFileRedirectDoesNotApplyToInitialHrefsPropfindOrDelete(bool rewrite)
    {
        await using var files = new LocalHttpServer(_ => new TestResponse(200, "OK", "unexpected"));
        await using var source = new LocalHttpServer(request => rewrite && request.Method != "GET"
            ? new TestResponse(303, "See Other", Headers: new() { ["Location"] = "/dav/rewritten" })
            : new TestResponse(302, "Found", Headers: new() { ["Location"] = files.Origin + "/other" }));
        using var transport = new WebDavHttpTransport();
        var client = new WebDavClient(transport, source.Origin + "/dav", "user", "pass", TimeSpan.Zero);

        Assert.Null(await client.ReadTextFileAsync(files.Origin + "/tvshow.nfo"));
        Assert.Empty(source.Requests);
        await Assert.ThrowsAsync<WebDavException>(() => client.ListForScanAsync("/", default));
        Assert.False(await client.DeleteFileAsync("/image.jpg"));
        Assert.Equal(rewrite ? 4 : 2, source.Requests.Count);
        Assert.Empty(files.Requests);
    }

    [Fact]
    public async Task FileRedirectRejectsUserInfoUnsupportedSchemeLoopsAndExcessiveHops()
    {
        var hops = 0;
        await using var files = new LocalHttpServer(request => request.Path switch
        {
            "/loop" => new TestResponse(302, "Found", Headers: new() { ["Location"] = "/loop#again" }),
            _ => new TestResponse(308, "Redirect",
                Headers: new() { ["Location"] = $"/next{Interlocked.Increment(ref hops)}" }),
        });
        await using var source = new LocalHttpServer(request => new TestResponse(302, "Found", Headers: new()
        {
            ["Location"] = request.Path switch
            {
                "/dav/userinfo" => new UriBuilder(files.Origin) { UserName = "user", Password = "pass" }.Uri.AbsoluteUri,
                "/dav/ftp" => new UriBuilder(files.Origin) { Scheme = "ftp" }.Uri.AbsoluteUri,
                "/dav/loop" => files.Origin + "/loop",
                _ => files.Origin + "/start",
            },
        }));
        using var transport = new WebDavHttpTransport();
        var client = new WebDavClient(transport, source.Origin + "/dav", "user", "pass", TimeSpan.Zero);
        Assert.Null(await client.ReadTextFileAsync("/userinfo"));
        Assert.Null(await client.ReadTextFileAsync("/ftp"));
        Assert.Empty(files.Requests);
        Assert.Null(await client.ReadTextFileAsync("/loop"));
        Assert.Single(files.Requests);
        Assert.Null(await client.ReadTextFileAsync("/many"));
        Assert.Equal(5, hops);
        Assert.All(files.Requests, AssertAnonymousFileGet);
    }

    [Fact]
    public async Task FileRedirectPropagatesCancellationDuringAnonymousGet()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var files = new LocalHttpServer(_ =>
        {
            cts.Cancel();
            return new TestResponse(200, "OK", "late", BodyStallMs: 1000);
        });
        await using var source = new LocalHttpServer(_ => new TestResponse(302, "Found",
            Headers: new() { ["Location"] = files.Origin + "/once" }));
        using var transport = new WebDavHttpTransport();
        var client = new WebDavClient(transport, source.Origin + "/dav", "user", "pass", TimeSpan.Zero);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ReadTextFileAsync("/tvshow.nfo", cts.Token));
        AssertAnonymousFileGet(Assert.Single(files.Requests));
    }

    [Fact]
    public async Task PlaybackRequestKeepsAuthSameOriginAndDropsItAcrossOrigin()
    {
        var server = new LocalHttpServer(request =>
        {
            if (request.Method == "GET" && request.Path == "/dav/video.mp4")
            {
                return new TestResponse(302, "Found", Headers: new() { ["Location"] = "/dav/final.mp4" });
            }
            if (request.Method == "GET" && request.Path == "/dav/final.mp4")
            {
                return new TestResponse(206, "Partial Content");
            }
            if (request.Method == "GET" && request.Path == "/dav/cross.mp4")
            {
                return new TestResponse(302, "Found", Headers: new() { ["Location"] = "https://other.invalid/v.mp4" });
            }
            return new TestResponse(404, "Not Found");
        });
        await using (server)
        {
            using var transport = new WebDavHttpTransport();
            var client = new WebDavClient(transport, server.Origin + "/dav", "user", "pass", TimeSpan.Zero);
            var expectedAuth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("user:pass"));

            var sameOrigin = await client.ResolvePlaybackRequestAsync("/video.mp4");
            Assert.Equal(server.Origin + "/dav/final.mp4", sameOrigin.Url);
            Assert.False(sameOrigin.FollowRedirects);
            Assert.Equal(expectedAuth, sameOrigin.Headers["Authorization"]);
            Assert.Equal(2, server.Requests.Count);
            Assert.All(server.Requests, request =>
            {
                Assert.Equal("bytes=0-0", request.Headers["Range"]);
                Assert.Equal(expectedAuth, request.Headers["Authorization"]);
            });

            var beforeCross = server.Requests.Count;
            var crossOrigin = await client.ResolvePlaybackRequestAsync("/cross.mp4");
            Assert.Equal("https://other.invalid/v.mp4", crossOrigin.Url);
            Assert.True(crossOrigin.FollowRedirects);
            Assert.Empty(crossOrigin.Headers);
            var crossRequest = server.Requests[beforeCross];
            Assert.Equal("bytes=0-0", crossRequest.Headers["Range"]);
            Assert.Equal(expectedAuth, crossRequest.Headers["Authorization"]);
        }
    }

    [Fact]
    public async Task PropfindBodylessCandidateSendsXmlContentTypeAndDepth()
    {
        var server = new LocalHttpServer(request =>
        {
            if (request.Method == "PROPFIND" &&
                request.Path == "/" &&
                request.Body.Length == 0 &&
                request.Headers.TryGetValue("Content-Type", out var contentType) &&
                contentType.Contains("text/xml", StringComparison.OrdinalIgnoreCase))
            {
                return new TestResponse(207, "Multi-Status", Multistatus("""
                    <D:response><D:href>/</D:href><D:propstat><D:prop>
                      <D:resourcetype><D:collection/></D:resourcetype>
                    </D:prop></D:propstat></D:response>
                    """));
            }
            return new TestResponse(404, "Not Found");
        });
        await using (server)
        {
            using var transport = new WebDavHttpTransport();
            var client = new WebDavClient(transport, server.Origin, "user", "pass", TimeSpan.Zero);
            var entries = await client.ListDirectoryAsync("/");
            Assert.Empty(entries);
            Assert.Equal(3, server.Requests.Count);
            var bodyless = server.Requests[2];
            Assert.Equal("PROPFIND", bodyless.Method);
            Assert.Equal("1", bodyless.Headers["Depth"]);
            Assert.Equal(string.Empty, bodyless.Body);
            Assert.Contains("text/xml", bodyless.Headers["Content-Type"]);
            Assert.Contains("charset", bodyless.Headers["Content-Type"]);
        }
    }

    [Fact]
    public async Task RequestRedirectsRejectCrossOriginAndLoops()
    {
        var crossServer = new LocalHttpServer(
            _ => new TestResponse(302, "Found", Headers: new() { ["Location"] = "https://other.invalid/evil" }));
        await using (crossServer)
        {
            using var transport = new WebDavHttpTransport();
            var client = new WebDavClient(transport, crossServer.Origin + "/dav", "user", "pass", TimeSpan.Zero);
            var error = await Assert.ThrowsAsync<WebDavException>(() => client.ListDirectoryAsync("/"));
            Assert.Contains("其他源", error.Message);
            Assert.Single(crossServer.Requests);
        }

        var loopServer = new LocalHttpServer(
            _ => new TestResponse(302, "Found", Headers: new() { ["Location"] = "/dav/" }));
        await using (loopServer)
        {
            using var transport = new WebDavHttpTransport();
            var client = new WebDavClient(transport, loopServer.Origin + "/dav", "user", "pass", TimeSpan.Zero);
            var error = await Assert.ThrowsAsync<WebDavException>(() => client.ListDirectoryAsync("/"));
            Assert.Contains("循环", error.Message);
            Assert.Single(loopServer.Requests);
        }
    }

    [Fact]
    public async Task RequestRedirectsCapHopsAndRewrite303ToGetWithoutBody()
    {
        var hops = 0;
        var hopServer = new LocalHttpServer(_ =>
        {
            var next = Interlocked.Increment(ref hops);
            return new TestResponse(302, "Found", Headers: new() { ["Location"] = $"/dav/hop{next}" });
        });
        await using (hopServer)
        {
            using var transport = new WebDavHttpTransport();
            var client = new WebDavClient(transport, hopServer.Origin + "/dav", "user", "pass", TimeSpan.Zero);
            var error = await Assert.ThrowsAsync<WebDavException>(() => client.ListDirectoryAsync("/"));
            Assert.Contains("超过上限", error.Message);
            Assert.Equal(6, hopServer.Requests.Count);
        }

        var rewriteServer = new LocalHttpServer(request =>
        {
            if (request.Method == "PROPFIND" && request.Path == "/dav/")
            {
                return new TestResponse(303, "See Other", Headers: new() { ["Location"] = "/dav/result" });
            }
            if (request.Method == "GET" && request.Path == "/dav/result")
            {
                return new TestResponse(207, "Multi-Status", Multistatus(string.Empty));
            }
            return new TestResponse(404, "Not Found");
        });
        await using (rewriteServer)
        {
            using var transport = new WebDavHttpTransport();
            var client = new WebDavClient(transport, rewriteServer.Origin + "/dav", "user", "pass", TimeSpan.Zero);
            Assert.Empty(await client.ListDirectoryAsync("/"));
            Assert.Equal(2, rewriteServer.Requests.Count);
            var redirected = rewriteServer.Requests[1];
            Assert.Equal("GET", redirected.Method);
            Assert.Equal("/dav/result", redirected.Path);
            Assert.False(redirected.Headers.ContainsKey("Depth"));
            Assert.False(redirected.Headers.ContainsKey("Content-Type"));
            Assert.Equal(string.Empty, redirected.Body);
        }
    }

    [Fact]
    public async Task DownloadEnforcesStreamingLimitWithoutContentLength()
    {
        var server = new LocalHttpServer(request =>
        {
            if (request.Method == "GET" && request.Path == "/dav/small.txt")
            {
                return new TestResponse(200, "OK", "hello", OmitContentLength: true);
            }
            if (request.Method == "GET" && request.Path == "/dav/big.bin")
            {
                return new TestResponse(200, "OK", new string('x', 32), OmitContentLength: true);
            }
            return new TestResponse(404, "Not Found");
        });
        var downloadRoot = TestFiles.CreateDirectory("webdav-stream-limit-");
        await using (server)
        {
            try
            {
                using var transport = new WebDavHttpTransport();
                var client = new WebDavClient(transport, server.Origin + "/dav", "user", "pass", TimeSpan.Zero);
                Assert.Equal("hello", await client.ReadTextFileAsync("/small.txt"));

                var overLimit = Path.Combine(downloadRoot, "over-limit.bin");
                Assert.False(await client.DownloadToFileAsync("/big.bin", overLimit, maxBytes: 16));
                Assert.False(File.Exists(overLimit));
                Assert.Empty(Directory.GetFiles(downloadRoot, "*.part"));
            }
            finally
            {
                TestFiles.TryDeleteDirectory(downloadRoot);
            }
        }
    }

    [Fact]
    public async Task DirectoryBodyTimeoutKeepsItsCauseForTheBrowser()
    {
        await using var server = new LocalHttpServer(_ => new TestResponse(207, "Multi-Status", "late", BodyStallMs: 600));
        using var transport = new WebDavHttpTransport(timeout: TimeSpan.FromMilliseconds(150));
        var client = new WebDavClient(transport, server.Origin + "/dav", "", "", TimeSpan.Zero);
        var error = await Assert.ThrowsAsync<WebDavException>(() => client.ListDirectoryAsync("/"));
        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
        Assert.Contains("超时", BrowserDirectory.WebDavFailure(error));
    }

    [Fact]
    public async Task DownloadTimeoutReturnsFalseAndProbeWrapsFailure()
    {
        var server = new LocalHttpServer(request =>
        {
            if (request.Method == "GET" && request.Path == "/dav/slow.bin")
            {
                Thread.Sleep(350);
                return new TestResponse(200, "OK", "late");
            }
            return new TestResponse(404, "Not Found");
        });
        var downloadRoot = TestFiles.CreateDirectory("webdav-timeout-");
        await using (server)
        {
            try
            {
                using var transport = new WebDavHttpTransport(timeout: TimeSpan.FromMilliseconds(80));
                var client = new WebDavClient(transport, server.Origin + "/dav", "user", "pass", TimeSpan.Zero);
                var destination = Path.Combine(downloadRoot, "slow.bin");
                Assert.False(await client.DownloadToFileAsync("/slow.bin", destination));
                Assert.False(File.Exists(destination));
                Assert.Empty(Directory.GetFiles(downloadRoot, "*.part"));

                var probeError = await Assert.ThrowsAsync<WebDavException>(
                    () => client.ResolvePlaybackRequestAsync("/slow.bin"));
                Assert.Contains("探测失败", probeError.Message);
            }
            finally
            {
                TestFiles.TryDeleteDirectory(downloadRoot);
            }
        }
    }

    [Fact]
    public async Task TransportDisablesAutoRedirectAndCandidateListIsBounded()
    {
        Assert.Equal(15, WebDavClient.BuildPropfindCandidates("https://host.example").Count);
        Assert.Equal(5, WebDavClient.BuildPropfindCandidates("https://host.example/dav").Count);

        var server = new LocalHttpServer(
            _ => new TestResponse(302, "Found", Headers: new() { ["Location"] = "/dav/next" }));
        await using (server)
        {
            using var transport = new WebDavHttpTransport();
            using var response = await transport.Client.GetAsync(server.Origin + "/dav/start");
            Assert.Equal(302, (int)response.StatusCode);
            Assert.Single(server.Requests);
        }
    }

    [Fact]
    public async Task PreferredCandidateIsNotCachedBeforeHrefValidation()
    {
        var originReady = 0;
        var server = new LocalHttpServer(request =>
        {
            if (request.Method == "PROPFIND" && request.Path == "/")
            {
                if (Volatile.Read(ref originReady) == 1)
                {
                    return new TestResponse(207, "Multi-Status", Multistatus("""
                        <D:response><D:href>/ok.mp4</D:href><D:propstat><D:prop>
                          <D:resourcetype/>
                        </D:prop></D:propstat></D:response>
                        """));
                }
                return new TestResponse(404, "Not Found");
            }
            if (request.Method == "PROPFIND" && request.Path == "/dav/")
            {
                return new TestResponse(207, "Multi-Status", Multistatus("""
                    <D:response><D:href>https://evil.invalid/x.mp4</D:href><D:propstat><D:prop>
                      <D:resourcetype/>
                    </D:prop></D:propstat></D:response>
                    """));
            }
            return new TestResponse(404, "Not Found");
        });
        await using (server)
        {
            using var transport = new WebDavHttpTransport();
            var client = new WebDavClient(transport, server.Origin, "", "", TimeSpan.Zero);
            var error = await Assert.ThrowsAsync<WebDavException>(() => client.ListDirectoryAsync("/"));
            Assert.Contains("跨源", error.Message);
            Assert.Contains(server.Requests, request => request.Path == "/dav/");

            Volatile.Write(ref originReady, 1);
            var before = server.Requests.Count;
            var entries = await client.ListDirectoryAsync("/");
            Assert.Equal("ok.mp4", Assert.Single(entries).Name);
            Assert.Equal("/", server.Requests[before].Path);
        }
    }

    [Fact]
    public async Task ResponseBodyStallTimesOutAndCallerCancellationPropagates()
    {
        var readServer = new LocalHttpServer(request =>
        {
            if (request.Path == "/dav/stall.txt")
            {
                return new TestResponse(200, "OK", "hello", BodyStallMs: 500);
            }
            return new TestResponse(404, "Not Found");
        });
        await using (readServer)
        {
            using var transport = new WebDavHttpTransport(timeout: TimeSpan.FromMilliseconds(80));
            var client = new WebDavClient(transport, readServer.Origin + "/dav", "", "", TimeSpan.Zero);
            Assert.Null(await client.ReadTextFileAsync("/stall.txt"));
        }

        var downloadRoot = TestFiles.CreateDirectory("webdav-body-timeout-");
        var downloadServer = new LocalHttpServer(request =>
        {
            if (request.Path == "/dav/stall.bin")
            {
                return new TestResponse(200, "OK", "hello", BodyStallMs: 500);
            }
            return new TestResponse(404, "Not Found");
        });
        await using (downloadServer)
        {
            try
            {
                using var transport = new WebDavHttpTransport(timeout: TimeSpan.FromMilliseconds(80));
                var client = new WebDavClient(transport, downloadServer.Origin + "/dav", "", "", TimeSpan.Zero);
                var destination = Path.Combine(downloadRoot, "stall.bin");
                Assert.False(await client.DownloadToFileAsync("/stall.bin", destination));
                Assert.False(File.Exists(destination));
                Assert.Empty(Directory.GetFiles(downloadRoot, "*.part"));
            }
            finally
            {
                TestFiles.TryDeleteDirectory(downloadRoot);
            }
        }

        var cancelRoot = TestFiles.CreateDirectory("webdav-cancel-");
        try
        {
            using var transport = new WebDavHttpTransport();
            var client = new WebDavClient(transport, "https://example.invalid/dav", "", "", TimeSpan.Zero);
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ListDirectoryAsync("/", cts.Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ReadTextFileAsync("/a.txt", cts.Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => client.DownloadToFileAsync("/a.bin", Path.Combine(cancelRoot, "a.bin"), ct: cts.Token));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(cancelRoot);
        }
    }

    [Fact]
    public void SharedTransportReusesSingletonAndCanShutdown()
    {
        WebDavHttpTransport.ShutdownShared();
        try
        {
            var first = WebDavHttpTransport.Shared;
            Assert.Same(first, WebDavHttpTransport.Shared);
            WebDavHttpTransport.ShutdownShared();
            var second = WebDavHttpTransport.Shared;
            Assert.NotSame(first, second);
        }
        finally
        {
            WebDavHttpTransport.ShutdownShared();
        }
    }

    [Fact]
    public async Task SourceResolvesPreparedPlaybackAndLeavesTransportOwnedByCaller()
    {
        var server = new LocalHttpServer(request =>
        {
            if (request.Method == "GET" && request.Path == "/dav/same.mp4")
            {
                return new TestResponse(302, "Found", Headers: new() { ["Location"] = "/dav/final.mp4" });
            }
            if (request.Method == "GET" && request.Path == "/dav/final.mp4")
            {
                return request.Headers.ContainsKey("Range")
                    ? new TestResponse(206, "Partial Content")
                    : new TestResponse(200, "OK", "complete");
            }
            if (request.Method == "GET" && request.Path == "/dav/cross.mp4")
            {
                return new TestResponse(302, "Found", Headers: new() { ["Location"] = "https://other.invalid/v.mp4" });
            }
            return new TestResponse(404, "Not Found");
        });
        await using (server)
        {
            using var transport = new WebDavHttpTransport();
            var source = new WebDavSource(
                "conn-1",
                "我的 WebDAV",
                server.Origin + "/dav",
                "user",
                "pass",
                transport,
                TimeSpan.Zero);
            Assert.Equal(MediaSourceKind.WebDav, source.Kind);
            Assert.Equal("我的 WebDAV", source.DisplayName);
            Assert.Equal(server.Origin + "/dav/same.mp4", source.ResolvePlayUrl("/same.mp4"));
            var expectedAuth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("user:pass"));

            var same = await source.ResolvePreparedPlayMediaAsync(new MediaEntry("same.mp4", "/same.mp4", false));
            Assert.Equal(server.Origin + "/dav/final.mp4", same.Url);
            Assert.Equal("same.mp4", same.Title);
            Assert.Equal(MediaSourceKind.WebDav, same.SourceKind);
            Assert.Equal(MediaKeys.WebDav("conn-1", "/same.mp4"), same.MediaKey);
            Assert.NotNull(same.Headers);
            Assert.Equal(expectedAuth, same.Headers!["Authorization"]);
            Assert.False(same.FollowRedirects);

            var cross = await source.ResolvePreparedPlayMediaAsync(new MediaEntry("cross.mp4", "/cross.mp4", false));
            Assert.Equal("https://other.invalid/v.mp4", cross.Url);
            Assert.NotNull(cross.Headers);
            Assert.Empty(cross.Headers!);
            Assert.True(cross.FollowRedirects);
            Assert.Equal(MediaKeys.WebDav("conn-1", "/cross.mp4"), cross.MediaKey);

            source.Dispose();
            var afterDispose = new WebDavClient(transport, server.Origin + "/dav", "", "", TimeSpan.Zero);
            Assert.Equal("complete", await afterDispose.ReadTextFileAsync("/final.mp4"));
        }
    }

    [Fact]
    public async Task BrowserQueueRefreshesTransportAndPasswordBeforeEachProbe()
    {
        await using var server = new LocalHttpServer(request =>
        {
            if (request.Method == "GET" && request.Path == "/dav/ep01.mp4")
            {
                return new TestResponse(206, "Partial Content");
            }
            return new TestResponse(404, "Not Found");
        });
        var root = TestFiles.CreateDirectory("webdav-queue-refresh-");
        try
        {
            SourcesStore.Configure(root);
            var oldTransport = WebDavHttpTransport.Shared;
            var address = server.Origin + "/dav";
            var record = SourcesStore.AddWebDavSource("我的 WebDAV", address, "user", "pass", allowCleartext: true).Record;
            using var source = new WebDavSource(record.Id, record.DisplayName, address, "user", "pass", oldTransport);
            var entry = new MediaEntry(
                "ep01.mp4",
                "/ep01.mp4",
                false,
                TmdbId: 9,
                SeasonNumber: 2,
                EpisodeNumber: 3);
            var item = source.CreateQueueItem(entry) with { ShowOverrideKey = "tmdb:9" };
            var prepare = PlaybackQueueBuilder.CreateBrowserPreparer(source);
            Assert.Empty(server.Requests);
            WebDavHttpTransport.ResetShared();
            Assert.True(oldTransport.IsDisposed);
            await Assert.ThrowsAsync<WebDavException>(() => source.ResolvePreparedPlayMediaAsync(entry));
            SourcesStore.UpdateWebDavSource(record.Id, "新名称", address, "user", WebDavSecretChange.Replace,
                "changed", allowCleartext: true);

            var prepared = await prepare(item, CancellationToken.None);
            var expectedAuth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("user:changed"));
            Assert.Equal(expectedAuth, Assert.Single(server.Requests).Headers["Authorization"]);
            Assert.Equal(server.Origin + "/dav/ep01.mp4", prepared.Url);
            Assert.Equal(expectedAuth, prepared.Headers!["Authorization"]);
            Assert.Equal(item.MediaKey, prepared.MediaKey);
            Assert.Equal("ep01.mp4", prepared.Title);
            Assert.Equal(9, prepared.TmdbId);
            Assert.Equal(2, prepared.SeasonNumber);
            Assert.Equal(3, prepared.EpisodeNumber);
            Assert.Equal("tmdb:9", prepared.ShowOverrideKey);
            Assert.Null(prepared.Queue);

            WebDavHttpTransport.ResetShared();
            SourcesStore.UpdateWebDavSource(record.Id, "新名称", address, "user", WebDavSecretChange.Replace,
                "changed-again", allowCleartext: true);
            var second = await prepare(item, CancellationToken.None);
            Assert.Equal(2, server.Requests.Count);
            var newAuth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("user:changed-again"));
            Assert.Equal(newAuth, server.Requests[1].Headers["Authorization"]);
            Assert.Equal(newAuth, second.Headers!["Authorization"]);
        }
        finally
        {
            WebDavHttpTransport.ResetShared();
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task BrowserQueueRejectsInvalidKeysUnavailableOrChangedSourceBeforeNetwork()
    {
        await using var server = new LocalHttpServer(_ => new TestResponse(206, "Partial Content"));
        var root = TestFiles.CreateDirectory("webdav-queue-identity-");
        try
        {
            SourcesStore.Configure(root);
            var address = server.Origin + "/dav";
            var record = SourcesStore.AddWebDavSource("A", address, "user", "pass", allowCleartext: true).Record;
            using var source = new WebDavSource(record.Id, "A", address, "user", "pass", WebDavHttpTransport.Shared);
            var item = source.CreateQueueItem(new MediaEntry("ep01.mp4", "/ep01.mp4", false));
            var prepare = PlaybackQueueBuilder.CreateBrowserPreparer(source);
            foreach (var key in new[] { null, "invalid", "webdav:other:/ep01.mp4", $"webdav:{record.Id}:/",
                         $"webdav:{record.Id}:/ep01.mp4?token=abc", $"webdav:{record.Id}://other/file" })
            {
                await Assert.ThrowsAsync<ArgumentException>(() => prepare(item with { MediaKey = key }, CancellationToken.None));
            }
            await Assert.ThrowsAsync<ArgumentException>(() =>
                prepare(item with { SourceKind = MediaSourceKind.Local }, CancellationToken.None));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => prepare(item, new CancellationToken(true)));

            SourcesStore.UpdateWebDavSource(record.Id, "A", address + "2", "user",
                WebDavSecretChange.KeepExisting, allowCleartext: true);
            await Assert.ThrowsAsync<WebDavException>(() => prepare(item, CancellationToken.None));
            SourcesStore.UpdateWebDavSource(record.Id, "A", address, "new-user",
                WebDavSecretChange.KeepExisting, allowCleartext: true);
            await Assert.ThrowsAsync<WebDavException>(() => prepare(item, CancellationToken.None));
            SourcesStore.UpdateWebDavSource(record.Id, "A", address, "user",
                WebDavSecretChange.KeepExisting, allowCleartext: true);
            using (var connection = new SqliteConnection($"Data Source={Path.Combine(root, "library.db")};Mode=ReadWrite;Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE media_sources SET secret_protected = @secret WHERE id = @id;";
                command.Parameters.AddWithValue("@secret", SecretVault.ProtectedPrefix + "AAAA");
                command.Parameters.AddWithValue("@id", record.Id);
                Assert.Equal(1, command.ExecuteNonQuery());
            }
            Assert.True(SourcesStore.GetWebDavSourceCredentials(record.Id)!.CredentialUnavailable);
            await Assert.ThrowsAsync<WebDavException>(() => prepare(item, CancellationToken.None));
            Assert.True(SourcesStore.RemoveSource(record.Id));
            await Assert.ThrowsAsync<WebDavException>(() => prepare(item, CancellationToken.None));
            Assert.Empty(server.Requests);
        }
        finally
        {
            WebDavHttpTransport.ResetShared();
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Theory]
    [InlineData("remove")]
    [InlineData("password")]
    [InlineData("address")]
    [InlineData("cancel")]
    public async Task BrowserQueueDiscardsProbeIfConnectionChangesDuringRequest(string operation)
    {
        using var cts = new CancellationTokenSource();
        Action? onProbe = null;
        await using var server = new LocalHttpServer(_ =>
        {
            onProbe!();
            return new TestResponse(206, "Partial Content");
        });
        var root = TestFiles.CreateDirectory("webdav-queue-probe-");
        try
        {
            SourcesStore.Configure(root);
            var address = server.Origin + "/dav";
            var record = SourcesStore.AddWebDavSource("A", address, "user", "pass", allowCleartext: true).Record;
            using var source = new WebDavSource(record.Id, "A", address, "user", "pass", WebDavHttpTransport.Shared);
            var item = source.CreateQueueItem(new MediaEntry("ep01.mp4", "/ep01.mp4", false));
            var prepare = PlaybackQueueBuilder.CreateBrowserPreparer(source);
            var changed = false;
            onProbe = () =>
            {
                if (operation == "cancel")
                {
                    changed = true;
                    cts.Cancel();
                }
                else if (operation == "remove")
                {
                    changed = SourcesStore.RemoveSource(record.Id);
                }
                else
                {
                    var saved = operation == "password"
                        ? SourcesStore.UpdateWebDavSource(record.Id, "A", address, "user",
                            WebDavSecretChange.Replace, "changed", allowCleartext: true)
                        : SourcesStore.UpdateWebDavSource(record.Id, "A", address + "2", "user",
                            WebDavSecretChange.KeepExisting, allowCleartext: true);
                    changed = saved is not null;
                }
            };
            if (operation == "cancel")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => prepare(item, cts.Token));
            else
                await Assert.ThrowsAsync<WebDavException>(() => prepare(item, cts.Token));
            Assert.True(changed);
            Assert.Single(server.Requests);
        }
        finally
        {
            WebDavHttpTransport.ResetShared();
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Theory]
    [InlineData(LibraryScanMode.Automatic)]
    [InlineData(LibraryScanMode.Nfo)]
    public async Task WebDavLibraryScanThroughPlaybackAndRemovalUsesTheMountedDirectory(LibraryScanMode mode)
    {
        const string mount = "/dav/Series/Show/";
        static string Entry(string leaf) => $"""
            <D:response><D:href>{mount}{leaf}</D:href><D:propstat><D:prop>
            <D:displayname>{leaf}</D:displayname><D:resourcetype/>
            </D:prop></D:propstat></D:response>
            """;
        var dir = TestFiles.CreateDirectory("webdav-library-");
        await using var server = new LocalHttpServer(request =>
        {
            if (!request.Path.StartsWith(mount, StringComparison.Ordinal))
                return new TestResponse(404, "Not Found");
            if (request.Method == "PROPFIND" && request.Path == mount)
                return new TestResponse(207, "Multi-Status",
                    Multistatus(Entry("tvshow.nfo") + Entry("S01E01.mp4") + Entry("S01E02.mp4")));
            if (request.Path == mount + "tvshow.nfo")
                return new TestResponse(200, "OK", "<tvshow><title>回环番剧</title></tvshow>");
            if (request.Path.EndsWith(".mp4", StringComparison.Ordinal))
                return new TestResponse(206, "Partial Content", "X");
            return new TestResponse(404, "Not Found");
        });
        try
        {
            WebDavHttpTransport.ResetShared();
            SourcesStore.Configure(dir);
            var source = SourcesStore.AddWebDavSource("本地回环", server.Origin + "/dav/", "", "", allowCleartext: true).Record;
            LibraryScanTarget.Add(source, "/Series/Show/", "测试番剧", mode, []);
            var target = Assert.Single(LibraryScanTarget.Load());
            using var transport = new WebDavHttpTransport();
            using var media = new WebDavSource(source.Id, source.DisplayName, source.Address, "", "", transport);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var result = await RemoteLibraryScanner.ScanAndPublishAsync(target.Remote!, media,
                Path.Combine(dir, "cache", "library", "posters"), timeout.Token);
            Assert.Empty(result.Errors);
            Assert.Equal(2, result.Episodes);
            var summary = Assert.Single(SourcesStore.ListLibraryShows());
            Assert.Equal("回环番剧", summary.Title);
            var show = SourcesStore.GetLibraryShow(summary.Id)!;
            var episodes = Assert.Single(show.Seasons).Episodes;
            var first = await LibraryPlaybackQueue.PrepareCurrentAsync(show, episodes[0], timeout.Token);
            Assert.Equal(server.Origin + mount + "S01E01.mp4", first.Url);
            Assert.NotNull(first.Queue);
            var next = first.Queue.Items[1];
            var second = await first.Queue.PrepareItemAsync!(next, timeout.Token);
            Assert.Equal(server.Origin + mount + "S01E02.mp4", second.Url);
            Assert.True(SourcesStore.RemoveRemoteLibraryRoot(target.Remote!));
            var count = server.Requests.Count;
            await Assert.ThrowsAsync<InvalidOperationException>(() => first.Queue.PrepareItemAsync!(next, timeout.Token));
            Assert.Equal(count, server.Requests.Count);
            Assert.Empty(SourcesStore.ListLibraryShows());
            Assert.NotNull(SourcesStore.GetSource(source.Id));
            Assert.All(server.Requests, request => Assert.StartsWith(mount, request.Path));
        }
        finally
        {
            WebDavHttpTransport.ResetShared();
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(dir);
        }
    }

    private static string Multistatus(string responses) =>
        $"""<?xml version="1.0" encoding="utf-8"?><D:multistatus xmlns:D="DAV:">{responses}</D:multistatus>""";

}
