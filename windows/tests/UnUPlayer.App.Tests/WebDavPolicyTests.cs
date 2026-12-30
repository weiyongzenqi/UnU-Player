using System.Xml;
using UnUPlayer.App.Media;
using UnUPlayer.App.WebDav;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class WebDavPolicyTests
{
    [Fact]
    public void BaseUrlValidationAcceptsHttpAndHttpsWithHostOnly()
    {
        var https = WebDavUrlPolicy.ValidateWebDavBaseUrl("  https://example.invalid/dav/  ");
        Assert.True(https.IsValid);
        Assert.Equal("https://example.invalid/dav", https.NormalizedUrl);
        Assert.False(https.RequiresCleartextConfirmation);
        Assert.Null(https.ErrorMessage);

        var http = WebDavUrlPolicy.ValidateWebDavBaseUrl("http://192.168.1.20:8080/webdav/");
        Assert.True(http.IsValid);
        Assert.Equal("http://192.168.1.20:8080/webdav", http.NormalizedUrl);
        Assert.True(http.RequiresCleartextConfirmation);

        Assert.True(WebDavUrlPolicy.ValidateWebDavBaseUrl("https://localhost/dav").IsValid);
        Assert.True(WebDavUrlPolicy.ValidateWebDavBaseUrl("http://[fd00::1]:8080/dav").IsValid);
        var canonical = WebDavUrlPolicy.ValidateWebDavBaseUrl("HTTPS://EXAMPLE.invalid:443/Dav/");
        Assert.True(canonical.IsValid);
        Assert.Equal("https://example.invalid/Dav", canonical.NormalizedUrl);
    }

    [Fact]
    public void BaseUrlValidationRejectsInvalidForms()
    {
        Assert.False(WebDavUrlPolicy.ValidateWebDavBaseUrl(" ").IsValid);
        Assert.False(WebDavUrlPolicy.ValidateWebDavBaseUrl("https://").IsValid);
        Assert.False(WebDavUrlPolicy.ValidateWebDavBaseUrl("example.invalid/dav").IsValid);
        Assert.False(WebDavUrlPolicy.ValidateWebDavBaseUrl("ftp://example.invalid/dav").IsValid);

        var userInfo = WebDavUrlPolicy.ValidateWebDavBaseUrl("https://user:secret@example.invalid/dav");
        Assert.False(userInfo.IsValid);
        Assert.Contains("user:password@", userInfo.ErrorMessage ?? string.Empty);

        Assert.False(WebDavUrlPolicy.ValidateWebDavBaseUrl("https://example.invalid/dav?token=value").IsValid);
        Assert.False(WebDavUrlPolicy.ValidateWebDavBaseUrl("https://example.invalid/dav#directory").IsValid);
        Assert.False(WebDavUrlPolicy.ValidateWebDavBaseUrl("https://example.invalid\\dav").IsValid);
        Assert.False(WebDavUrlPolicy.ValidateWebDavBaseUrl("https://example.invalid\\dav/x").IsValid);
    }

    [Fact]
    public void OriginComparisonNormalizesDefaultPorts()
    {
        Assert.True(WebDavUrlPolicy.WebDavUrlsHaveSameOrigin("https://example.com/dav", "https://example.com:443/x"));
        Assert.True(WebDavUrlPolicy.WebDavUrlsHaveSameOrigin("http://example.com:80/dav", "http://example.com/x"));
        Assert.False(WebDavUrlPolicy.WebDavUrlsHaveSameOrigin("https://example.com/dav", "http://example.com/dav"));
        Assert.False(WebDavUrlPolicy.WebDavUrlsHaveSameOrigin("https://example.com/dav", "https://example.com:8443/dav"));
        Assert.False(WebDavUrlPolicy.WebDavUrlsHaveSameOrigin("not a url", "https://example.com/dav"));
    }

    [Fact]
    public void RequestUrlConstructionMatchesMountAndOriginRules()
    {
        Assert.Equal(
            "https://host/dav/Anime/",
            WebDavUrlPolicy.BuildWebDavRequestUrl("https://host/dav", "https://host/dav/Anime/"));
        Assert.Equal(
            "https://host:443/dav/x.mkv",
            WebDavUrlPolicy.BuildWebDavRequestUrl("https://host/dav", "https://host:443/dav/x.mkv"));
        Assert.Equal(
            "https://host/dav/anime/",
            WebDavUrlPolicy.BuildWebDavRequestUrl("https://host/dav", "/anime/"));
        Assert.Equal(
            "https://host/dav/anime/Season 1/",
            WebDavUrlPolicy.BuildWebDavRequestUrl("https://host/dav", "/dav/anime/Season 1/"));
        Assert.Equal(
            "https://host/dav/anime",
            WebDavUrlPolicy.BuildWebDavRequestUrl("https://host/dav", "anime"));
        Assert.Equal(
            "https://host/anime/",
            WebDavUrlPolicy.BuildWebDavRequestUrl("https://host", "/anime/"));

        var crossOrigin = Assert.Throws<WebDavException>(
            () => WebDavUrlPolicy.BuildWebDavRequestUrl("https://host/dav", "https://evil/dav/x"));
        Assert.Contains("跨源", crossOrigin.Message);
        Assert.Throws<WebDavException>(
            () => WebDavUrlPolicy.BuildWebDavRequestUrl("https://host/dav", "http://host/dav/x"));
        Assert.Throws<WebDavException>(
            () => WebDavUrlPolicy.BuildWebDavRequestUrl("https://host/dav", "ftp://host/dav/x"));
        var userInfo = Assert.Throws<WebDavException>(
            () => WebDavUrlPolicy.BuildWebDavRequestUrl("https://host/dav", "https://injected:token@host/dav/x"));
        Assert.Contains("凭据", userInfo.Message);
    }

    [Fact]
    public void ResolveWebDavUrlPercentEncodesPathSegments()
    {
        Assert.Equal(
            "https://example.com/webdav/%E5%8A%A8%E6%BC%AB/",
            WebDavUrlPolicy.ResolveWebDavUrl("https://example.com/webdav", "/动漫/"));
        Assert.Equal(
            "https://example.com/dav/episode.mkv",
            WebDavUrlPolicy.ResolveWebDavUrl("https://example.com/dav", "/episode.mkv"));
    }

    [Fact]
    public void RedirectResolutionSupportsRelativePathsAndRejectsUnsafeTargets()
    {
        Assert.Equal(
            "https://example.invalid/dav/episode.mkv",
            WebDavUrlPolicy.ResolveWebDavRedirectUrl(
                "https://example.invalid/dav/dir/source.mkv",
                "../episode.mkv"));
        Assert.Equal(
            "https://example.invalid/dav/episode.mkv?download=1",
            WebDavUrlPolicy.ResolveWebDavRedirectUrl(
                "https://example.invalid/dav/source.mkv",
                "/dav/episode.mkv?download=1"));
        Assert.Null(WebDavUrlPolicy.ResolveWebDavRedirectUrl(
            "https://example.invalid/dav/source.mkv",
            "http://example.invalid/dav/episode.mkv"));
        Assert.Equal(
            "https://other.invalid/dav/episode.mkv",
            WebDavUrlPolicy.ResolveWebDavRedirectUrl(
                "https://example.invalid/dav/source.mkv",
                "https://other.invalid/dav/episode.mkv"));
        Assert.Null(WebDavUrlPolicy.ResolveWebDavRedirectUrl(
            "https://example.invalid/dav/source.mkv",
            "https://user:secret@example.invalid/dav/episode.mkv"));
        Assert.Equal(
            "https://example.invalid/dav/source.mkv",
            WebDavUrlPolicy.ResolveWebDavRedirectUrl(
                "https://example.invalid/dav/source.mkv",
                "#fragment"));
        Assert.Equal(
            "https://example.invalid/dav/source.mkv?token=next",
            WebDavUrlPolicy.ResolveWebDavRedirectUrl(
                "https://example.invalid/dav/source.mkv?token=old",
                "?token=next"));
    }

    [Fact]
    public void SelfEntryFilterUsesCanonicalResourceIdentity()
    {
        static MediaEntry Entry(string name, string path) => new(name, path, true);

        var entries = new List<MediaEntry>
        {
            Entry("第一部番剧", "/webdav/Anime/第一部番剧/"),
            Entry("Anime", "/webdav/Anime/"),
            Entry("第二部番剧", "/webdav/Anime/第二部番剧/"),
        };
        Assert.Equal(
            ["第一部番剧", "第二部番剧"],
            WebDavUrlPolicy.FilterWebDavSelfEntry("https://example.com/webdav", "/Anime", entries)
                .Select(entry => entry.Name));

        var withoutSelf = new List<MediaEntry>
        {
            Entry("第一部番剧", "/webdav/Anime/第一部番剧/"),
            Entry("第二部番剧", "/webdav/Anime/第二部番剧/"),
        };
        Assert.Equal(
            withoutSelf,
            WebDavUrlPolicy.FilterWebDavSelfEntry("https://example.com/webdav", "/Anime", withoutSelf));

        var encoded = new List<MediaEntry>
        {
            Entry("动漫", "HTTPS://EXAMPLE.COM/webdav/%E5%8A%A8%E6%BC%AB/?ignored=1"),
            Entry("番剧 A", "/webdav/%E5%8A%A8%E6%BC%AB/A/"),
        };
        Assert.Equal(
            ["番剧 A"],
            WebDavUrlPolicy.FilterWebDavSelfEntry("https://example.com/webdav", "/动漫/", encoded)
                .Select(entry => entry.Name));

        var explicitPort = new List<MediaEntry>
        {
            Entry("动漫", "https://example.com:443/webdav/%E5%8A%A8%E6%BC%AB/"),
            Entry("番剧 A", "/webdav/%E5%8A%A8%E6%BC%AB/A/"),
        };
        Assert.Equal(
            ["番剧 A"],
            WebDavUrlPolicy.FilterWebDavSelfEntry("https://example.com/webdav", "/动漫/", explicitPort)
                .Select(entry => entry.Name));

        var rootSelf = new List<MediaEntry>
        {
            Entry("根目录", "/"),
            Entry("Anime", "/webdav/Anime/"),
        };
        Assert.Equal(
            ["Anime"],
            WebDavUrlPolicy.FilterWebDavSelfEntry("https://example.com/webdav", "/", rootSelf)
                .Select(entry => entry.Name));

        var sensitive = Assert.Throws<WebDavException>(() =>
            WebDavUrlPolicy.FilterWebDavSelfEntry(
                "https://example.com/webdav",
                "/动漫/",
                [Entry("异源", "https://user:secret@evil.example/x.mkv?token=secret-token")]));
        Assert.DoesNotContain("secret", sensitive.Message);
        Assert.DoesNotContain("token", sensitive.Message);
    }

    [Fact]
    public void PropfindParserReadsDisplayNamesCollectionsSizesAndDates()
    {
        const string xml = """
            <d:multistatus xmlns:d="DAV:" xmlns:D="DAV:">
              <d:response>
                <d:href>/Anime/</d:href>
                <d:propstat><d:prop>
                  <d:displayname></d:displayname>
                  <d:resourcetype><D:collection/></d:resourcetype>
                </d:prop></d:propstat>
              </d:response>
              <D:response>
                <D:href>/Anime/Episode01.mkv</D:href>
                <D:propstat><D:prop>
                  <D:displayname>第一集.mkv</D:displayname>
                  <D:getcontentlength>8</D:getcontentlength>
                  <D:getlastmodified>Mon, 01 Jan 2024 00:00:00 GMT</D:getlastmodified>
                  <D:resourcetype/>
                </D:prop></D:propstat>
              </D:response>
              <response>
                <href>/Anime/02.mkv</href>
                <propstat><prop>
                  <displayname>   </displayname>
                  <resourcetype/>
                </prop></propstat>
              </response>
            </d:multistatus>
            """;

        var entries = PropfindParser.Parse(xml);
        Assert.Equal(3, entries.Count);
        Assert.Equal("Anime", entries[0].Name);
        Assert.Equal("/Anime/", entries[0].Path);
        Assert.True(entries[0].IsDirectory);
        Assert.Equal("第一集.mkv", entries[1].Name);
        Assert.Equal(8, entries[1].Size);
        Assert.Equal(1_704_067_200_000L, entries[1].LastModified);
        Assert.False(entries[1].IsDirectory);
        Assert.Equal("02.mkv", entries[2].Name);
    }

    [Fact]
    public void PropfindParserParsesStrictRfcAndIsoDates()
    {
        static long ParseDate(string date) => PropfindParser.Parse($"""
            <D:multistatus xmlns:D="DAV:">
              <D:response>
                <D:href>/dav/a.mkv</D:href>
                <D:propstat><D:prop><D:getlastmodified>{date}</D:getlastmodified></D:prop></D:propstat>
              </D:response>
            </D:multistatus>
            """).Single().LastModified;

        Assert.Equal(1_704_067_200_000L, ParseDate("Mon, 01 Jan 2024 00:00:00 GMT"));
        Assert.Equal(1_704_067_200_000L, ParseDate("Mon, 01 Jan 2024 08:00:00 +0800"));
        Assert.Equal(1_704_067_200_123L, ParseDate("2024-01-01T08:00:00.123+08:00"));
        Assert.Equal(1_704_067_200_000L, ParseDate("2024-01-01T00:00:00Z"));
        Assert.Equal(1_704_067_200_000L, ParseDate("2024-01-01T00:00:00"));
        Assert.Equal(1_704_096_000_000L, ParseDate("2024-01-01T08:00:00"));
        Assert.Equal(0L, ParseDate("1/2/2024"));
        Assert.Equal(0L, ParseDate("2024-01-01"));
        Assert.Equal(0L, ParseDate("2024/01/02"));
        Assert.Equal(0L, ParseDate("2024-02-30T00:00:00Z"));
        Assert.Equal(0L, ParseDate("2024-01-01T00:00:00Zgarbage"));
        Assert.Equal(0L, ParseDate("Mon, 01 Jan 2024 00:00:00 GMT garbage"));
    }

    [Fact]
    public void PropfindParserScopesPropertiesRejectsNestingAndStripsHrefForFallbackName()
    {
        Assert.Throws<XmlException>(() => PropfindParser.Parse("   "));
        Assert.Throws<XmlException>(() => PropfindParser.Parse("""
            <D:multistatus xmlns:D="DAV:">
              <D:response>
                <D:href>/outer/</D:href>
                <D:response><D:href>/inner/</D:href></D:response>
              </D:response>
            </D:multistatus>
            """));

        var scoped = PropfindParser.Parse("""
            <D:multistatus xmlns:D="DAV:" xmlns:X="urn:other">
              <D:response>
                <D:href>/dav/a.mp4?token=secret#frag</D:href>
                <D:displayname>outside.mp4</D:displayname>
                <D:propstat><D:prop>
                  <D:resourcetype><D:collection/></D:resourcetype>
                  <D:displayname></D:displayname>
                  <X:displayname>evil.mp4</X:displayname>
                </D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat>
                <D:propstat><D:prop>
                  <D:resourcetype/>
                  <D:displayname>ignored.mp4</D:displayname>
                </D:prop><D:status>HTTP/1.1 404 Not Found</D:status></D:propstat>
              </D:response>
              <D:response>
                <D:href>/dav/%E7%AC%AC%E4%B8%80%E9%9B%86.mkv</D:href>
                <D:propstat><D:prop><D:resourcetype/></D:prop></D:propstat>
              </D:response>
            </D:multistatus>
            """);
        Assert.Equal(2, scoped.Count);
        Assert.Equal("a.mp4", scoped[0].Name);
        Assert.True(scoped[0].IsDirectory);
        Assert.Equal("第一集.mkv", scoped[1].Name);
        Assert.False(scoped[1].IsDirectory);
    }

    [Fact]
    public void BaseUrlNormalizesEncodedPathAndResolvesMountBoundaries()
    {
        var unicode = WebDavUrlPolicy.ValidateWebDavBaseUrl("https://example.invalid/动漫/");
        Assert.True(unicode.IsValid);
        Assert.Equal("https://example.invalid/%E5%8A%A8%E6%BC%AB", unicode.NormalizedUrl);

        var spaced = WebDavUrlPolicy.ValidateWebDavBaseUrl("https://example.invalid/My WebDAV/");
        Assert.True(spaced.IsValid);
        Assert.Equal("https://example.invalid/My%20WebDAV", spaced.NormalizedUrl);

        Assert.Equal(
            "https://example.invalid/%E5%8A%A8%E6%BC%AB/%E7%AC%AC1%E9%9B%86.mkv",
            WebDavUrlPolicy.ResolveWebDavUrl(
                "https://example.invalid/动漫",
                "/%e5%8a%a8%e6%bc%ab/%e7%ac%ac1%e9%9b%86.mkv"));
        Assert.Equal(
            "https://example.invalid/%e5%8a%a8%e6%bc%ab/x.mkv",
            WebDavUrlPolicy.BuildWebDavRequestUrl(
                "https://example.invalid/动漫",
                "/%e5%8a%a8%e6%bc%ab/x.mkv"));

        static MediaEntry Entry(string name, string path) => new(name, path, true);
        var entries = new List<MediaEntry>
        {
            Entry("动漫", "/%e5%8a%a8%e6%bc%ab/"),
            Entry("A", "/动漫/A/"),
        };
        Assert.Equal(
            ["A"],
            WebDavUrlPolicy.FilterWebDavSelfEntry("https://example.invalid/动漫", "/动漫/", entries)
                .Select(entry => entry.Name));
    }

    [Fact]
    public void EntryPathsNormalizeToMountRelativeAndParentCalculates()
    {
        Assert.Equal(
            "/dav/Anime/",
            WebDavUrlPolicy.NormalizeWebDavEntryPath(
                "https://host/dav", "/", "/dav/Anime/", isDirectory: true));
        Assert.Equal(
            "/dav/Anime/",
            WebDavUrlPolicy.NormalizeWebDavEntryPath(
                "https://host/dav", "/", "Anime/", isDirectory: true));
        Assert.Equal(
            "/dav/Anime/",
            WebDavUrlPolicy.NormalizeWebDavEntryPath(
                "https://host/dav", "/", "https://host/dav/Anime/", isDirectory: true));
        Assert.Equal(
            "/dav/Anime/next.mp4",
            WebDavUrlPolicy.NormalizeWebDavEntryPath(
                "https://host/dav", "/Anime/", "next.mp4", isDirectory: false));
        Assert.Equal(
            "/dav/Anime/",
            WebDavUrlPolicy.NormalizeWebDavEntryPath(
                "https://host", "/dav/", "Anime", isDirectory: true));
        Assert.Throws<WebDavException>(() =>
            WebDavUrlPolicy.NormalizeWebDavEntryPath(
                "https://host/dav", "/", "https://evil.invalid/x", isDirectory: true));

        Assert.Equal("/Anime/", WebDavUrlPolicy.TryToMountRelativeWebDavPath("https://host/dav", "/dav/Anime/"));
        Assert.Equal("/episode.mp4", WebDavUrlPolicy.TryToMountRelativeWebDavPath("https://host/dav", "/dav/episode.mp4"));
        Assert.Equal("/", WebDavUrlPolicy.TryToMountRelativeWebDavPath("https://host/dav", "/dav/"));
        Assert.Null(WebDavUrlPolicy.TryToMountRelativeWebDavPath("https://host/dav", "/other/"));
        Assert.Null(WebDavUrlPolicy.TryToMountRelativeWebDavPath("https://host/dav", "/dav2/x"));
        Assert.Equal("/Anime/", WebDavUrlPolicy.TryToMountRelativeWebDavPath("https://host/Dav", "/dav/Anime/"));
        Assert.Equal("/dav/Anime/", WebDavUrlPolicy.TryToMountRelativeWebDavPath("https://host", "/dav/Anime/"));

        Assert.Null(WebDavUrlPolicy.GetParentWebDavPath("/"));
        Assert.Null(WebDavUrlPolicy.GetParentWebDavPath(string.Empty));
        Assert.Equal("/", WebDavUrlPolicy.GetParentWebDavPath("/Anime/"));
        Assert.Equal("/Anime/", WebDavUrlPolicy.GetParentWebDavPath("/Anime/Sub/"));
    }

    [Fact]
    public void PathTraversalAndUnsafeBasePathsAreRejected()
    {
        Assert.Throws<WebDavException>(
            () => WebDavUrlPolicy.ResolveWebDavUrl("https://host/webdav", "/webdav/../admin/x"));
        Assert.Throws<WebDavException>(
            () => WebDavUrlPolicy.ResolveWebDavUrl("https://host/webdav", "/webdav/%2e%2e/admin/x"));
        Assert.Throws<WebDavException>(
            () => WebDavUrlPolicy.BuildWebDavRequestUrl("https://host/webdav", "/webdav/%2E%2E/admin/x"));
        Assert.Throws<WebDavException>(
            () => WebDavUrlPolicy.ResolveWebDavUrl("https://host/webdav", "/%5cadmin"));
        Assert.Throws<WebDavException>(
            () => WebDavUrlPolicy.ResolveWebDavUrl("https://host/webdav", "https://host/webdav/../admin"));
        Assert.Throws<WebDavException>(
            () => WebDavUrlPolicy.BuildWebDavRequestUrl("https://host/webdav", "https://host/webdav/%2e%2e/admin"));
        Assert.False(WebDavUrlPolicy.ValidateWebDavBaseUrl("https://host/a/../b").IsValid);
        Assert.False(WebDavUrlPolicy.ValidateWebDavBaseUrl("https://host/%2e%2e/b").IsValid);
        Assert.False(WebDavUrlPolicy.ValidateWebDavBaseUrl("https://host/a%5c/b").IsValid);
    }

    [Fact]
    public void PropfindParserRejectsDtdAndUnknownValues()
    {
        const string xml = """
            <!DOCTYPE foo [ <!ENTITY xxe SYSTEM "file:///c:/windows/win.ini"> ]>
            <D:multistatus xmlns:D="DAV:">
              <D:response>
                <D:href>/dav/a.mkv</D:href>
                <D:propstat><D:prop><D:displayname>&xxe;</D:displayname></D:prop></D:propstat>
              </D:response>
            </D:multistatus>
            """;
        Assert.Throws<XmlException>(() => PropfindParser.Parse(xml));
    }
}
