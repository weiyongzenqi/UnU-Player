using System.Net;
using System.Net.Http;
using UnUPlayer.App.Network;

namespace UnUPlayer.App.Library;

internal enum OnlineImageKind { Poster, Avatar, Content }

/// <summary>仅处理图片 GET。保留首跳的授权范围和整条链的超时，禁止自动加载的正文绕过点击确认。</summary>
internal static class OnlineImageRequest
{
    internal static async Task<HttpResponseMessage> SendAsync(HttpClient client, Uri initial,
        OnlineImageKind kind, GatewayRuntimeSnapshot snapshot, string agent, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { initial.AbsoluteUri };
        var uri = initial;
        var authorized = TrustedEndpoint(initial, kind, snapshot);
        for (var hop = 0; ; hop++)
        {
            ct.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("Accept", kind == OnlineImageKind.Poster
                ? "image/jpeg,image/png,image/webp" : "image/jpeg,image/png,image/webp,image/gif");
            request.Headers.TryAddWithoutValidation("User-Agent", agent);
            GatewayRequestSnapshot.Pin(request, snapshot);
            if (!authorized) GatewayRequestAuth.MarkAnonymous(request);
            GatewayRequestAuth.Apply(request, snapshot);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;
            using (response)
            {
                if (hop >= 5 || response.Headers.Location is not { } location ||
                    location.OriginalString.Length > 4096 ||
                    location.OriginalString.Any(c => char.IsControl(c) || c is '\\' or '#') ||
                    !Uri.TryCreate(uri, location, out var next) || !Allowed(initial, uri, next, kind, snapshot) ||
                    !seen.Add(next.AbsoluteUri))
                    throw new HttpRequestException("图片跳转地址无效或超限");
                authorized &= TrustedEndpoint(next, kind, snapshot);
                uri = next;
            }
        }
    }

    internal static bool IsComplete(HttpResponseMessage response) =>
        response.StatusCode == HttpStatusCode.OK && !response.Content.Headers.Contains("Content-Range");

    private static bool TrustedEndpoint(Uri uri, OnlineImageKind kind, GatewayRuntimeSnapshot snapshot) =>
        GatewayEndpointResolver.IsGatewayImageUrl(uri, snapshot) ||
        kind == OnlineImageKind.Poster && GatewayEndpointResolver.IsTmdbImageUrl(uri, snapshot);

    private static bool Allowed(Uri initial, Uri current, Uri next, OnlineImageKind kind, GatewayRuntimeSnapshot snapshot)
    {
        if (next.Scheme is not ("https" or "http") || current.Scheme == "https" && next.Scheme != "https" ||
            next.UserInfo.Length != 0 || next.Fragment.Length != 0 || next.AbsoluteUri.Length > 4096 ||
            next.GetLeftPart(UriPartial.Authority).Contains('@')) return false;
        if (kind == OnlineImageKind.Avatar)
            return BangumiAvatarPolicy.Normalize(next.AbsoluteUri, snapshot) is not null;
        var sameSite = next.IdnHost.Equals(initial.IdnHost, StringComparison.OrdinalIgnoreCase) &&
            (initial.Scheme == next.Scheme && initial.Port == next.Port ||
             initial is { Scheme: "http", IsDefaultPort: true } && next is { Scheme: "https", IsDefaultPort: true });
        if (kind == OnlineImageKind.Content)
        {
            var target = BangumiContentImagePolicy.Classify(next.AbsoluteUri, snapshot);
            return target == BangumiImageUrlPolicy.AutoLoad ||
                target == BangumiImageUrlPolicy.ClickToLoad && sameSite &&
                BangumiContentImagePolicy.Classify(initial.AbsoluteUri, snapshot) == BangumiImageUrlPolicy.ClickToLoad;
        }
        // 外部订阅封面可在原站内跳转。网关、官方图床均按图片端点检查，不能跳至任意接口。
        if (TrustedEndpoint(next, kind, snapshot)) return true;
        if (GatewayEndpointResolver.IsGatewayEndpointUrl(next, snapshot)) return false;
        return sameSite && !TrustedEndpoint(initial, kind, snapshot) ||
            next is { Scheme: "https", IsDefaultPort: true } &&
            next.IdnHost is "lain.bgm.tv" or "image.tmdb.org" or "www.themoviedb.org" or "media.themoviedb.org" or
                "mikanani.me" or "mikanime.tv";
    }
}
