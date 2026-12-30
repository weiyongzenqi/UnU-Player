using System.Net;
using System.Net.Http;
using UnUPlayer.App.Library;
using UnUPlayer.App.Network;
using Xunit;

namespace UnUPlayer.App.Tests;

public class OnlineImageRequestTests
{
    private static readonly GatewayRuntimeSnapshot Snapshot =
        new(new(GatewayBaseUrl: "https://gateway.test"), "0123456789abcdef", 15);

    [Fact]
    public async Task GatewayToOfficialImageAndBackRemainsAnonymous()
    {
        var handler = new Chain("b", "https://lain.bgm.tv/pic/c", "https://gateway.test/bgm/i/pic/d");
        using var client = new HttpClient(handler);
        using var result = await OnlineImageRequest.SendAsync(client, new("https://gateway.test/bgm/i/pic/a"),
            OnlineImageKind.Avatar, Snapshot, "qa", default);
        Assert.True(OnlineImageRequest.IsComplete(result));
        Assert.Equal(new[] { true, true, false, false }, handler.Auth);
        Assert.Equal("/bgm/i/pic/b", handler.Paths[1]);
    }

    [Theory]
    [InlineData("/tmdb/asset/tmdb?path=%2Ft%2Fp%2Fw780%2Fx.jpg", true)]
    [InlineData("/tmdb/api/v1/tmdb/tv/1", false)]
    public async Task TmdbOnlyAuthenticatesInitialImageAsset(string path, bool expected)
    {
        var handler = new Chain("https://image.tmdb.org/t/p/w780/x.jpg",
            "https://gateway.test/tmdb/asset/tmdb?path=%2Ft%2Fp%2Fw780%2Fy.jpg");
        using var client = new HttpClient(handler);
        using var result = await OnlineImageRequest.SendAsync(client, new("https://gateway.test" + path),
            OnlineImageKind.Poster, Snapshot, "qa", default);
        Assert.Equal(new[] { expected, false, false }, handler.Auth);
    }

    [Theory]
    [InlineData("http://lain.bgm.tv/b")]
    [InlineData("https://user@lain.bgm.tv/b")]
    [InlineData("https://other.test/b")]
    [InlineData("https://gateway.test/bgm/api")]
    [InlineData("//127.0.0.1/b")]
    [InlineData("file:///sample")]
    [InlineData("/a")]
    public async Task UntrustedRedirectDoesNotSendSecondRequest(string target)
    {
        foreach (var kind in Enum.GetValues<OnlineImageKind>())
        {
            var handler = new Chain(target);
            using var client = new HttpClient(handler);
            await Assert.ThrowsAsync<HttpRequestException>(() => OnlineImageRequest.SendAsync(client,
                new("https://lain.bgm.tv/a"), kind, Snapshot, "qa", default));
            Assert.Single(handler.Paths);
        }
    }

    [Fact]
    public async Task UserClickedContentStaysOnApprovedHostAndObeysHopLimit()
    {
        var handler = new Chain("/b", "/c", "/d", "/e", "/f", "/g");
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<HttpRequestException>(() => OnlineImageRequest.SendAsync(client,
            new("https://external.test/a"), OnlineImageKind.Content, Snapshot, "qa", default));
        Assert.Equal(6, handler.Paths.Count);
        Assert.All(handler.Auth, value => Assert.False(value));
        using var partial = new HttpResponseMessage(HttpStatusCode.PartialContent);
        Assert.False(OnlineImageRequest.IsComplete(partial));
        partial.StatusCode = HttpStatusCode.OK;
        partial.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-2/99");
        Assert.False(OnlineImageRequest.IsComplete(partial));
    }

    private sealed class Chain(params string[] locations) : HttpMessageHandler
    {
        internal readonly List<bool> Auth = [];
        internal readonly List<string> Paths = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Same(Snapshot, GatewayRequestSnapshot.TryGet(request));
            GatewayRequestAuth.Apply(request, Snapshot);
            Auth.Add(request.Headers.Contains(GatewayRequestAuth.ApiKeyHeader));
            Paths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(Paths.Count > locations.Length ? new HttpResponseMessage(HttpStatusCode.OK) :
                new HttpResponseMessage(HttpStatusCode.Found)
                {
                    Headers = { Location = new Uri(locations[Paths.Count - 1], UriKind.RelativeOrAbsolute) },
                });
        }
    }
}
