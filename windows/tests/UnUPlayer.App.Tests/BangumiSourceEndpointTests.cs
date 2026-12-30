using System.Net;
using System.Net.Http;
using System.Text;
using UnUPlayer.App.Library;
using UnUPlayer.App.Network;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class BangumiSourceEndpointTests : IDisposable
{
    private const string Api = "https://mirror.example/api";
    private const string Next = "https://mirror.example/p1";
    private const string Image = "https://mirror.example/img";

    public BangumiSourceEndpointTests()
    {
        GatewayConnectionPolicy.ResetForTests();
        BangumiEndpointPolicy.ResetForTests();
        SettingsStore.ResetForTests();
    }

    public void Dispose()
    {
        GatewayConnectionPolicy.ResetForTests();
        BangumiEndpointPolicy.ResetForTests();
        SettingsStore.ResetForTests();
    }

    [Fact]
    public void NormalizesHttpsEndpointsAndFallsBackWithoutAcceptedIdentity()
    {
        Assert.True(BangumiEndpointPolicy.TryNormalizeBaseUrl(
            "  https://api.example.com/prefix/  ", out var normalized, out _));
        Assert.Equal("https://api.example.com/prefix", normalized);

        foreach (var invalid in new[]
                 {
                     "", "not a url", "http://api.example.com", "https://user:pass@api.example.com",
                     "https://api.example.com/?a=1", "https://api.example.com/#frag",
                     "https://api.example.com/a b", "https://api.example.com\\path",
                     "https://api.example.com/" + new string('a', BangumiSourceSettings.MaxUrlChars),
                 })
        {
            Assert.False(BangumiEndpointPolicy.TryNormalizeBaseUrl(invalid, out _, out var error));
            Assert.False(string.IsNullOrWhiteSpace(error));
        }

        var settings = new BangumiSourceSettings
        {
            Preset = BangumiSourceSettings.PresetCustom,
            CustomSiteBaseUrl = BangumiSourceSettings.DefaultSiteBaseUrl,
            CustomApiBaseUrl = Api,
            CustomNextApiBaseUrl = Next,
            CustomImageBaseUrl = Image,
        };
        var gateway = BangumiEndpointPolicy.Resolve(settings);
        Assert.Equal(BangumiSourcePreset.Gateway, gateway.Preset);
        var identity = "CUSTOM|https://bgm.tv|https://mirror.example/api|https://mirror.example/p1|https://mirror.example/img";
        settings.ThirdPartyDisclaimerAcceptedFor = identity;
        var custom = BangumiEndpointPolicy.Resolve(settings);
        Assert.Equal(BangumiSourcePreset.Custom, custom.Preset);
        Assert.Equal(Api, custom.ApiBaseUrl);
        Assert.Equal(Next, custom.NextApiBaseUrl);
        Assert.Equal(Image, custom.ImageBaseUrl);
        Assert.Equal(identity, custom.Identity);

        // 端点变更后旧确认失效，必须重新确认。
        settings.CustomImageBaseUrl = "https://mirror.example/other";
        Assert.Equal(BangumiSourcePreset.Gateway, BangumiEndpointPolicy.Resolve(settings).Preset);
        settings.CustomApiBaseUrl = "http://mirror.example/api";
        settings.CustomImageBaseUrl = Image;
        Assert.Equal(BangumiSourcePreset.Gateway, BangumiEndpointPolicy.Resolve(settings).Preset);
    }

    [Fact]
    public void GatewayPresetTracksCustomGatewayRuntimeSnapshot()
    {
        GatewayConnectionPolicy.Configure(
            new GatewayConnectionOptions(GatewayBaseUrl: "https://gw.example/prefix"), null);
        var config = BangumiEndpointPolicy.Resolve(new BangumiSourceSettings());
        Assert.Equal(BangumiSourcePreset.Gateway, config.Preset);
        Assert.Equal("https://gw.example/prefix/bgm", config.ApiBaseUrl);
        Assert.Equal("https://gw.example/prefix/bgm", config.NextApiBaseUrl);
        Assert.Equal("https://gw.example/prefix/bgm/i", config.ImageBaseUrl);
        Assert.Equal(BangumiSourcePreset.Official, BangumiEndpointPolicy.Resolve(new BangumiSourceSettings
        {
            Preset = BangumiSourceSettings.PresetOfficial,
        }).Preset);
    }

    [Fact]
    public async Task SettingsPersistCustomSourceAndApplyRuntimePolicy()
    {
        var root = TestFiles.CreateDirectory("bangumi-source-settings-");
        try
        {
            SettingsStore.LoadFrom(root);
            var settings = SettingsStore.Current.BangumiSource;
            settings.Preset = BangumiSourceSettings.PresetCustom;
            settings.CustomApiBaseUrl = Api + "/";
            settings.CustomNextApiBaseUrl = Next + "/";
            settings.CustomImageBaseUrl = Image + "/";
            settings.ThirdPartyDisclaimerAcceptedFor = "CUSTOM|https://bgm.tv|" + Api + "|" + Next + "|" + Image;
            Assert.True(await SettingsStore.SaveNowAsync());

            SettingsStore.ResetForTests();
            SettingsStore.LoadFrom(root);
            var loaded = SettingsStore.Current.BangumiSource;
            Assert.Equal(BangumiSourceSettings.PresetCustom, loaded.Preset);
            Assert.Equal(Api, loaded.CustomApiBaseUrl);
            Assert.Equal(Next, loaded.CustomNextApiBaseUrl);
            Assert.Equal(Image, loaded.CustomImageBaseUrl);
            Assert.Equal("CUSTOM|https://bgm.tv|" + Api + "|" + Next + "|" + Image,
                loaded.ThirdPartyDisclaimerAcceptedFor);
            var current = BangumiEndpointPolicy.Current;
            Assert.Equal(BangumiSourcePreset.Custom, current.Preset);
            Assert.Equal(Api, current.ApiBaseUrl);
        }
        finally
        {
            SettingsStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task CustomClientsUseOfficialRoutesAndRewriteImages()
    {
        BangumiEndpointPolicy.ApplyFromSettings(CustomSettings());
        var config = BangumiEndpointPolicy.Current;
        Assert.Equal(BangumiSourcePreset.Custom, config.Preset);
        var handler = new RecordingHandler(request =>
        {
            var uri = request.RequestUri!;
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("X-API-Key"));
            if (uri.AbsolutePath == "/api/v0/search/subjects")
            {
                return JsonResponse("""
                    {"data":[{"id":7,"type":2,"name":"Sample","name_cn":"示例",
                      "images":{"large":"https://lain.bgm.tv/pic/cover/l/a.jpg"}}]}
                    """);
            }
            if (uri.AbsolutePath == "/p1/subjects/7/comments")
            {
                return JsonResponse("""
                    {"data":[{"id":1,"comment":"[img]https://lain.bgm.tv/a.png[/img]图",
                      "user":{"id":7,"avatar":{"small":"https://lain.bgm.tv/pic/user/s/7.jpg"}}}],"total":1}
                    """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        using var scrape = new BangumiScrapeClient(http, config.ApiBaseUrl, TimeSpan.Zero, null, null, config);
        var subjects = await scrape.SearchAsync("示例");
        var subject = Assert.Single(subjects);
        Assert.Equal("https://mirror.example/img/pic/cover/l/a.jpg", subject.PosterUrl);
        Assert.Equal(Api + "/v0/search/subjects", handler.Requests[0].RequestUri!.GetLeftPart(UriPartial.Path));

        using var comment = new BangumiCommentClient(http, config.NextApiBaseUrl, TimeSpan.Zero, null, null, config);
        var page = await comment.GetSubjectCommentsAsync(7);
        var item = Assert.Single(page.Comments);
        Assert.Equal("https://mirror.example/img/pic/user/s/7.jpg", item.Author.AvatarUrl);
        Assert.Contains(item.RichContent!.Nodes,
            node => node is BangumiRichTextNode.ImagePlaceholder { Url: "https://mirror.example/img/a.png" });
        Assert.Equal(Next + "/subjects/7/comments", handler.Requests[1].RequestUri!.GetLeftPart(UriPartial.Path));
    }

    [Fact]
    public void ImagePoliciesRespectCustomAndOfficialEndpoints()
    {
        var snapshot = GatewayConnectionPolicy.Snapshot;
        BangumiEndpointPolicy.ApplyFromSettings(CustomSettings());
        var custom = BangumiEndpointPolicy.Current;
        Assert.Equal(BangumiSourcePreset.Custom, custom.Preset);
        Assert.Equal(
            "https://mirror.example/img/pic/cover/l/a.jpg",
            BangumiEndpointPolicy.MapImageUrl("https://lain.bgm.tv/pic/cover/l/a.jpg", custom, snapshot));
        Assert.Equal(
            "https://mirror.example/img/pic/user/s/1.jpg",
            BangumiAvatarPolicy.Normalize("https://mirror.example/img/pic/user/s/1.jpg", snapshot));
        Assert.Null(BangumiAvatarPolicy.Normalize("https://lain.bgm.tv/pic/user/s/1.jpg", snapshot));
        Assert.Equal(
            BangumiImageUrlPolicy.AutoLoad,
            BangumiContentImagePolicy.Classify("https://mirror.example/img/pic/a.png", snapshot));
        Assert.Equal(
            BangumiImageUrlPolicy.ClickToLoad,
            BangumiContentImagePolicy.Classify("https://example.com/a.png", snapshot));
        Assert.StartsWith(
            "https://mirror.example/img/",
            BangumiContentImagePolicy.EmojiImageUrl("bgm1", snapshot));

        BangumiEndpointPolicy.ApplyFromSettings(new BangumiSourceSettings
        {
            Preset = BangumiSourceSettings.PresetOfficial,
        });
        Assert.Equal(BangumiSourcePreset.Official, BangumiEndpointPolicy.Current.Preset);
        Assert.Equal(
            "https://lain.bgm.tv/pic/cover/l/a.jpg",
            BangumiEndpointPolicy.MapImageUrl("https://lain.bgm.tv/pic/cover/l/a.jpg",
                BangumiEndpointPolicy.Current, snapshot));
        Assert.Equal(
            BangumiImageUrlPolicy.AutoLoad,
            BangumiContentImagePolicy.Classify("https://lain.bgm.tv/pic/photo/l/1.jpg", snapshot));
        Assert.Equal(
            "https://lain.bgm.tv/pic/user/s/1.jpg",
            BangumiAvatarPolicy.Normalize("https://lain.bgm.tv/pic/user/s/1.jpg", snapshot));
    }

    private static BangumiSourceSettings CustomSettings()
    {
        var config = new BangumiEndpointConfig(
            BangumiSourcePreset.Custom, BangumiSourceSettings.DefaultSiteBaseUrl, Api, Next, Image);
        return new BangumiSourceSettings
        {
            Preset = BangumiSourceSettings.PresetCustom,
            CustomSiteBaseUrl = BangumiSourceSettings.DefaultSiteBaseUrl,
            CustomApiBaseUrl = Api,
            CustomNextApiBaseUrl = Next,
            CustomImageBaseUrl = Image,
            ThirdPartyDisclaimerAcceptedFor = config.Identity,
        };
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Requests.Add(request);
            return Task.FromResult(_responder(request));
        }
    }
}
