using System.Net;
using System.Net.Http;

namespace UnUPlayer.App.Network;

/// <summary>仅对当前网关端点 URL 注入 X-API-Key；外链与已带 Authorization 的请求不重复注入。</summary>
internal static class GatewayRequestAuth
{
    public const string ApiKeyHeader = "X-API-Key";
    private static readonly HttpRequestOptionsKey<bool> Anonymous = new("UnUPlayer.Anonymous");

    // 动态传输处理器也会执行 Apply。匿名跳转即使返回网关也不能重新附加密钥。
    internal static void MarkAnonymous(HttpRequestMessage request) => request.Options.Set(Anonymous, true);

    public static void Apply(HttpRequestMessage request, GatewayRuntimeSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(snapshot);
        if (request.Options.TryGetValue(Anonymous, out var anonymous) && anonymous) return;
        if (!GatewayEndpointResolver.IsGatewayEndpointUrl(request.RequestUri, snapshot)) return;
        if (request.Headers.Contains(ApiKeyHeader) || request.Headers.Authorization is not null) return;
        var key = GatewayBuiltinConfig.ApiKey(snapshot);
        if (key.Length == 0) return;
        request.Headers.TryAddWithoutValidation(ApiKeyHeader, key);
    }
}

/// <summary>把请求创建时的运行期快照固定在请求上，确保映射、鉴权与传输处理器使用同一代次。</summary>
internal static class GatewayRequestSnapshot
{
    private static readonly HttpRequestOptionsKey<GatewayRuntimeSnapshot> SnapshotKey =
        new("UnUPlayer.GatewaySnapshot");

    public static void Pin(HttpRequestMessage request, GatewayRuntimeSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(snapshot);
        request.Options.Set(SnapshotKey, snapshot);
    }

    public static GatewayRuntimeSnapshot? TryGet(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Options.TryGetValue(SnapshotKey, out var snapshot) ? snapshot : null;
    }
}

/// <summary>统一解析带 Retry-After 的错误响应退避截止时间（429 无头默认 30 秒，其他状态仅在带头时记录）。</summary>
internal static class GatewayRetryAfter
{
    public static bool ShouldRecord(HttpResponseMessage response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return response.StatusCode == HttpStatusCode.TooManyRequests || response.Headers.RetryAfter is not null;
    }

    public static long ComputeDeadlineTicks(HttpResponseMessage response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var retryAfter = response.Headers.RetryAfter;
        TimeSpan? delay = retryAfter?.Delta;
        if (delay is null && retryAfter?.Date is { } date)
        {
            delay = date - DateTimeOffset.UtcNow;
        }
        var seconds = Math.Clamp(delay?.TotalSeconds ?? 30, 1, 60);
        return Environment.TickCount64 + (long)(seconds * 1000);
    }
}
