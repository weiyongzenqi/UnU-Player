using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LogRedactorTests
{
    [Fact]
    public void AuthorizationSecretFieldsAndUserInfoAreRedacted()
    {
        var raw = "Authorization: Basic QWxhZGRpbjpvcGVuIHNlc2FtZQ==; " +
            "authorization=Bearer bearer-token password=plain-secret " +
            "AppSecret: app-secret https://user:pass@example.invalid/dav";

        var redacted = LogRedactor.Redact(raw);

        foreach (var secret in new[] { "QWxhZGRpbjpvcGVuIHNlc2FtZQ==", "bearer-token", "plain-secret", "app-secret", "user:pass" })
        {
            Assert.DoesNotContain(secret, redacted);
        }
        Assert.Contains("Authorization: Basic <redacted>", redacted);
        Assert.Contains("authorization=Bearer <redacted>", redacted);
        Assert.Contains("password=<redacted>", redacted);
        Assert.Contains("AppSecret: <redacted>", redacted);
        Assert.Contains("https://<redacted>@example.invalid/dav", redacted);
    }

    [Fact]
    public void JsonQuotedFieldsWithSpacesAndCommasAreRedacted()
    {
        var raw = "{\"password\":\"my secret\",\"appSecret\":\"a,b\",\"Authorization\":\"Bearer tok123\",\"client_secret\":\"abc def\"}";
        var redacted = LogRedactor.Redact(raw);

        foreach (var secret in new[] { "my secret", "a,b", "tok123", "abc def" })
        {
            Assert.DoesNotContain(secret, redacted);
        }
        Assert.Contains("\"password\":\"<redacted>\"", redacted);
        Assert.Contains("\"appSecret\":\"<redacted>\"", redacted);
        Assert.Contains("\"Authorization\":\"<redacted>\"", redacted);
        Assert.Contains("\"client_secret\":\"<redacted>\"", redacted);
    }

    [Fact]
    public void EscapedOuterJsonAndSingleQuotedFieldsAreRedacted()
    {
        var escapedJson = "{\\\"password\\\":\\\"my secret\\\",\\\"Authorization\\\":\\\"Bearer tok123\\\"}";
        var escapedRedacted = LogRedactor.Redact(escapedJson);
        Assert.Equal("{\\\"password\\\":\\\"<redacted>\\\",\\\"Authorization\\\":\\\"<redacted>\\\"}", escapedRedacted);

        var singleQuoted = "{'password':'single secret','client_secret':'x,y'}";
        var singleRedacted = LogRedactor.Redact(singleQuoted);
        Assert.Equal("{'password':'<redacted>','client_secret':'<redacted>'}", singleRedacted);

        var innerEscaped = "{\"password\":\"a\\\"b\"}";
        var innerRedacted = LogRedactor.Redact(innerEscaped);
        Assert.Equal("{\"password\":\"<redacted>\"}", innerRedacted);

        var authEscaped = "{\"Authorization\":\"Bearer tok\\\"tail\",\"token\":\"x\\\"y\"}";
        var authRedacted = LogRedactor.Redact(authEscaped);
        Assert.Equal("{\"Authorization\":\"<redacted>\",\"token\":\"<redacted>\"}", authRedacted);
    }

    [Fact]
    public void UnquotedBackslashAndQuotedTokensAreRedacted()
    {
        Assert.Equal("password=<redacted>", LogRedactor.Redact("password=abc\\def"));
        Assert.Equal("Authorization: Bearer <redacted>", LogRedactor.Redact("Authorization: Bearer tok\\rest"));
        Assert.Equal("Authorization: Bearer <redacted> status=200", LogRedactor.Redact("Authorization: Bearer \"tok\\\"tail\" status=200"));
        Assert.Equal("Authorization: Basic <redacted> status=200", LogRedactor.Redact("Authorization: Basic 'tok' status=200"));
    }

    [Fact]
    public void MediaServerHeadersAndResourceUrlsAreRedacted()
    {
        var raw = "Authorization: MediaBrowser Client=\"UnU\", Token=\"jellyfin-secret\"; " +
            "X-Emby-Token: emby-secret DeviceId=device-secret X-MediaBrowser-Token: media-secret " +
            "https://media.example.test/reverse/Videos/item/stream.mp4?api_key=query-secret&access_token=query-secret-2&PlaySessionId=play-session-secret";

        var redacted = LogRedactor.Redact(raw);

        foreach (var secret in new[]
                 {
                     "jellyfin-secret", "emby-secret", "device-secret", "media-secret",
                     "query-secret", "query-secret-2", "play-session-secret", "media.example.test",
                 })
        {
            Assert.DoesNotContain(secret, redacted);
        }
        Assert.Contains("<redacted-media-url>", redacted);
        Assert.Contains("X-Emby-Token: <redacted>", redacted);
        Assert.Contains("X-MediaBrowser-Token: <redacted>", redacted);
    }

    [Fact]
    public void AnyHttpUrlQueryAndFragmentAreRemoved()
    {
        var raw = "下载 https://cdn.example.test/video.m3u8?X-Amz-Signature=unknown-canary&safe=1 " +
            "以及 https://example.test/path#auth=fragment-canary，普通 https://example.test/health 保留";

        var redacted = LogRedactor.Redact(raw);

        Assert.DoesNotContain("unknown-canary", redacted);
        Assert.DoesNotContain("fragment-canary", redacted);
        Assert.Contains("https://cdn.example.test/video.m3u8?<redacted>", redacted);
        Assert.Contains("https://example.test/path?<redacted>", redacted);
        Assert.Contains("https://example.test/health", redacted);
    }

    [Fact]
    public void AuthorizationDigestSchemeIsRedacted()
    {
        var raw = "Authorization: Digest username=\"u\", response=\"digest-secret\", nonce=\"n\"";
        var redacted = LogRedactor.Redact(raw);
        Assert.DoesNotContain("digest-secret", redacted);
        Assert.DoesNotContain("response=", redacted);
        Assert.Contains("Authorization: <redacted>", redacted);
    }

    [Fact]
    public void AuthorizationDigestAndMediaBrowserPreserveFollowingFields()
    {
        Assert.Equal(
            "Authorization: <redacted> status=200 request=abc",
            LogRedactor.Redact("Authorization: Digest username=\"u\", response=\"digest-secret\", nonce=\"n\" status=200 request=abc"));
        Assert.Equal(
            "Authorization: <redacted> status=200",
            LogRedactor.Redact("Authorization: MediaBrowser Client=\"UnU\", Token=\"jellyfin-secret\" status=200"));
        Assert.Equal(
            "Authorization: <redacted> status=200",
            LogRedactor.Redact("Authorization: Custom tok status=200"));
    }

    [Fact]
    public void AuthorizationAndCookiePreserveFollowingFields()
    {
        var auth = LogRedactor.Redact("Authorization: Bearer tok status=200 request=abc");
        Assert.Equal("Authorization: Bearer <redacted> status=200 request=abc", auth);

        var cookie = LogRedactor.Redact("Cookie: session=abc; sid=def status=200");
        Assert.Equal("Cookie: <redacted> status=200", cookie);
    }

    [Fact]
    public void AdditionalSecretFieldsHeadersAndProtectedTokensAreRedacted()
    {
        var raw = "client_secret=foo secret=bar refresh_token=\"r t\" passwd: p1 pwd=p2 " +
            "unu-sec:v1:ABCDEF unu-sec:v2:GHIJKL https://example.test/only#frag-canary\n" +
            "Cookie: session=abc; sid=def\nSet-Cookie: token2=xyz";

        var redacted = LogRedactor.Redact(raw);

        foreach (var secret in new[] { "foo", "bar", "r t", "p1", "p2", "session=abc", "sid=def", "token2=xyz", "ABCDEF", "GHIJKL", "frag-canary" })
        {
            Assert.DoesNotContain(secret, redacted);
        }
        Assert.Contains("client_secret=<redacted>", redacted);
        Assert.Contains("secret=<redacted>", redacted);
        Assert.Contains("refresh_token=\"<redacted>\"", redacted);
        Assert.Contains("unu-sec:v1:<redacted>", redacted);
        Assert.Contains("unu-sec:v2:<redacted>", redacted);
        Assert.Contains("https://example.test/only?<redacted>", redacted);
    }

    [Fact]
    public void LongWhitespaceInputIsStillRedacted()
    {
        var raw = "Authorization: Bearer " + new string(' ', 20000) + "token-canary";
        var redacted = LogRedactor.Redact(raw);
        Assert.DoesNotContain("token-canary", redacted);
        Assert.StartsWith("Authorization: Bearer", redacted);
        Assert.Contains("<redacted>", redacted);
    }

    [Fact]
    public void NullAndEmptyTextAreHandled()
    {
        Assert.Equal(string.Empty, LogRedactor.Redact(null));
        Assert.Equal(string.Empty, LogRedactor.Redact(""));
    }
}
