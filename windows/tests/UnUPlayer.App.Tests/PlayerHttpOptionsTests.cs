using UnUPlayer.App.Player;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class PlayerHttpOptionsTests
{
    [Fact]
    public void BuildMapsHeadersRedirectPolicyAndTlsSwitch()
    {
        var denied = PlayerHttpOptions.Build(null, followRedirects: false, allowTlsInsecure: false);
        Assert.Equal(string.Empty, denied.HeaderFields);
        Assert.Equal("max_redirects=0", denied.StreamLavfOptions);
        Assert.Equal("yes", denied.TlsVerify);
        Assert.Equal(HttpRedirectPolicy.Deny, denied.RedirectPolicy);
        Assert.False(denied.ContainsCredentials);

        var defaultOptions = PlayerHttpOptions.BuildDefault(allowTlsInsecure: false);
        Assert.Equal(string.Empty, defaultOptions.HeaderFields);
        Assert.Equal(string.Empty, defaultOptions.StreamLavfOptions);
        Assert.Equal("yes", defaultOptions.TlsVerify);
        Assert.Equal(HttpRedirectPolicy.Follow, defaultOptions.RedirectPolicy);
        Assert.False(defaultOptions.ContainsCredentials);
        Assert.Equal("no", PlayerHttpOptions.BuildDefault(allowTlsInsecure: true).TlsVerify);

        var limited = PlayerHttpOptions.Build(null, followRedirects: true, allowTlsInsecure: true);
        Assert.Equal("max_redirects=5", limited.StreamLavfOptions);
        Assert.Equal("no", limited.TlsVerify);
        Assert.Equal(HttpRedirectPolicy.FollowLimited, limited.RedirectPolicy);

        var basic = PlayerHttpOptions.Build(
            new Dictionary<string, string> { ["Authorization"] = "Basic dXNlcjpwYXNz" },
            followRedirects: true,
            allowTlsInsecure: false);
        Assert.Equal("Authorization: Basic dXNlcjpwYXNz", basic.HeaderFields);
        Assert.Equal("max_redirects=0", basic.StreamLavfOptions);
        Assert.Equal(HttpRedirectPolicy.Deny, basic.RedirectPolicy);
        Assert.True(basic.ContainsCredentials);
        Assert.DoesNotContain("dXNlcjpwYXNz", basic.ToString());

        foreach (var name in new[]
        {
            "Authorization",
            "authorization",
            "X-Emby-Token",
            "x-mediabrowser-token",
            "X-Emby-Authorization",
            "X-MediaBrowser-Authorization",
        })
        {
            var mediaServer = PlayerHttpOptions.Build(
                new Dictionary<string, string> { [name] = "token-value" },
                followRedirects: true,
                allowTlsInsecure: false);
            Assert.Equal("max_redirects=0", mediaServer.StreamLavfOptions);
            Assert.Equal(HttpRedirectPolicy.Deny, mediaServer.RedirectPolicy);
            Assert.True(mediaServer.ContainsCredentials);
        }
    }

    [Fact]
    public void HeaderSerializationEscapesMpvSeparatorsWithUtf8ByteLength()
    {
        Assert.Equal("Basic abc", PlayerHttpOptions.EscapeHeaderValue("Basic abc"));
        Assert.Equal("%3%a,b", PlayerHttpOptions.EscapeHeaderValue("a,b"));
        Assert.Equal("%3%a:b", PlayerHttpOptions.EscapeHeaderValue("a:b"));
        Assert.Equal("%4%%foo", PlayerHttpOptions.EscapeHeaderValue("%foo"));
        Assert.Equal("%2%\"x", PlayerHttpOptions.EscapeHeaderValue("\"x"));
        Assert.Equal("%2%[x", PlayerHttpOptions.EscapeHeaderValue("[x"));
        Assert.Equal("中文", PlayerHttpOptions.EscapeHeaderValue("中文"));
        Assert.Equal("%7%中:文", PlayerHttpOptions.EscapeHeaderValue("中:文"));

        var serialized = PlayerHttpOptions.SerializeHeaderFields(new Dictionary<string, string>
        {
            ["Authorization"] = "Basic x",
            ["X-Test"] = "a,b",
        });
        Assert.Equal("Authorization: Basic x,X-Test: %3%a,b", serialized);
    }

    [Fact]
    public void HeaderValidationRejectsInjectionAndInvalidNames()
    {
        Assert.Throws<ArgumentException>(() => PlayerHttpOptions.Build(
            new Dictionary<string, string> { ["X-Test"] = "value\r\nX-Evil: 1" },
            false,
            false));
        Assert.Throws<ArgumentException>(() => PlayerHttpOptions.Build(
            new Dictionary<string, string> { ["Bad:Name"] = "value" },
            false,
            false));
        Assert.Throws<ArgumentException>(() => PlayerHttpOptions.Build(
            new Dictionary<string, string> { [" "] = "value" },
            false,
            false));
        foreach (var badName in new[]
        {
            string.Empty,
            "X-A,X-B",
            "X Test",
            "X-Test=1",
            "\"X-Test\"",
            "X-Test:1",
            "X-Test\nX-Evil",
            "X-Test\n",
            "X-Test\r",
            "头部",
        })
        {
            Assert.Throws<ArgumentException>(() => PlayerHttpOptions.Build(
                new Dictionary<string, string> { [badName] = "value" },
                false,
                false));
        }

        var tokenAccepted = PlayerHttpOptions.Build(
            new Dictionary<string, string> { ["X-Custom_1!#$%&'*+-.^`|~"] = "value" },
            false,
            false);
        Assert.Equal("X-Custom_1!#$%&'*+-.^`|~: value", tokenAccepted.HeaderFields);
    }
}
