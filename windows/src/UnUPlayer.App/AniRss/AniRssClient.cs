using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.AniRss;

/// <summary>
/// Ani-RSS 严格 HTTP 客户端：仅允许固定 /api/* 路径、POST JSON、api-key 头、禁自动重定向与 Cookie，
/// TLS 默认走系统链并在启用全局降级开关时动态生效；请求超时覆盖响应体读取，响应体流式限量读取，
/// 错误与日志均不包含 API Key 或响应原文。
/// </summary>
public sealed class AniRssClient : IDisposable
{
    public const int SuccessCode = 200;
    public const int MaxResponseBytes = 4 * 1024 * 1024;
    public const int MaxErrorResponseBytes = 64 * 1024;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(45);

    private static readonly HashSet<string> AllowedPaths = new(StringComparer.Ordinal)
    {
        "/api/config",
        "/api/mikan",
        "/api/mikanGroup",
        "/api/rssToAni",
        "/api/previewAni",
        "/api/addAni",
        "/api/listAni",
        "/api/batchEnable",
        "/api/refreshAni",
        "/api/deleteAni",
    };

    private readonly HttpClient _client;
    private readonly TimeSpan _timeout;
    private readonly SemaphoreSlim _preparationGate = new(1, 1);
    private readonly SemaphoreSlim _createGate = new(1, 1);
    private int _disposed;

    public AniRssClient(
        HttpMessageHandler? handler = null,
        Func<bool>? allowTlsInsecure = null,
        TimeSpan? timeout = null)
    {
        _timeout = timeout ?? DefaultTimeout;
        if (_timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        if (handler is null)
        {
            handler = CreateDefaultHandler(allowTlsInsecure);
        }
        _client = new HttpClient(handler, disposeHandler: handler is SocketsHttpHandler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    internal static SocketsHttpHandler CreateDefaultHandler(Func<bool>? allowTlsInsecure)
    {
        var sockets = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
            AutomaticDecompression = DecompressionMethods.None,
        };
        if (allowTlsInsecure is not null)
        {
            sockets.SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = CreateTlsValidationCallback(allowTlsInsecure),
            };
        }
        return sockets;
    }

    internal static RemoteCertificateValidationCallback CreateTlsValidationCallback(Func<bool> allowTlsInsecure) =>
        (_, _, _, errors) => allowTlsInsecure() || errors == SslPolicyErrors.None;

    public async Task<AniRssServerProfile> GetProfileAsync(string baseUrl, string apiKey, CancellationToken ct = default)
    {
        var data = await ExecuteDataAsync(baseUrl, apiKey, "/api/config", new JsonObject(), null, ct).ConfigureAwait(false);
        return AniRssProtocol.ParseProfile(data);
    }

    public async Task<IReadOnlyList<AniRssSubscription>> ListSubscriptionsAsync(
        string baseUrl,
        string apiKey,
        CancellationToken ct = default)
    {
        var data = await ExecuteDataAsync(baseUrl, apiKey, "/api/listAni", new JsonObject(), null, ct).ConfigureAwait(false);
        return AniRssProtocol.ParseSubscriptions(data);
    }

    public async Task<IReadOnlyList<AniRssMikanCandidate>> SearchMikanAsync(
        string baseUrl,
        string apiKey,
        long subjectId,
        string query,
        CancellationToken ct = default)
    {
        if (subjectId <= 0) throw new ArgumentException("Bangumi subject ID 无效", nameof(subjectId));
        var keyword = AniRssPolicy.RequireSearchKeyword(query);
        var data = await ExecuteDataAsync(
            baseUrl,
            apiKey,
            "/api/mikan",
            new JsonObject(),
            new Dictionary<string, string> { ["text"] = keyword },
            ct).ConfigureAwait(false);
        return AniRssProtocol.ParseMikanCandidates(subjectId, data);
    }

    public async Task<IReadOnlyList<AniRssGroup>> LoadMikanGroupsAsync(
        string baseUrl,
        string apiKey,
        long subjectId,
        AniRssMikanCandidate candidate,
        bool allowUnverifiedIdentity,
        CancellationToken ct = default)
    {
        if (subjectId <= 0) throw new ArgumentException("Bangumi subject ID 无效", nameof(subjectId));
        ArgumentNullException.ThrowIfNull(candidate);
        if (AniRssPolicy.MikanIdFromPageUrl(candidate.PageUrl) is null)
        {
            throw new ArgumentException("Mikan 番剧地址无效", nameof(candidate));
        }
        if (!candidate.IdentityVerified && !allowUnverifiedIdentity)
        {
            throw new ArgumentException("候选缺少 Bangumi 身份，请先明确确认", nameof(candidate));
        }
        var data = await ExecuteDataAsync(
            baseUrl,
            apiKey,
            "/api/mikanGroup",
            new JsonObject(),
            new Dictionary<string, string> { ["url"] = candidate.PageUrl },
            ct).ConfigureAwait(false);
        return AniRssProtocol.ParseMikanGroups(subjectId, candidate, allowUnverifiedIdentity, data);
    }

    public async Task<AniRssPreparedSubscription> PrepareSubscriptionAsync(
        string baseUrl,
        string apiKey,
        AniRssCreateRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        AniRssPolicy.ValidateCreateRequest(request);
        await _preparationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var body = new JsonObject
            {
                ["url"] = request.PrimaryGroup.Rss,
                ["type"] = "mikan",
                ["bgmUrl"] = request.PrimaryGroup.BangumiUrl ?? $"https://bgm.tv/subject/{request.SubjectId}",
                ["subgroup"] = request.PrimaryGroup.Label,
                ["enable"] = true,
            };
            var data = await ExecuteDataAsync(baseUrl, apiKey, "/api/rssToAni", body, null, ct).ConfigureAwait(false);
            var payload = AniRssProtocol.ParsePreparedPayload(data, request);
            var title = AniRssPolicy.GetStringNode(payload["title"]) ?? request.Title;
            return new AniRssPreparedSubscription(request.SubjectId, title, payload);
        }
        finally
        {
            _preparationGate.Release();
        }
    }

    public async Task<AniRssPreview> PreviewAsync(
        string baseUrl,
        string apiKey,
        AniRssPreparedSubscription subscription,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        var payload = RequirePreparedPayload(subscription);
        var data = await ExecuteDataAsync(baseUrl, apiKey, "/api/previewAni", payload, null, ct).ConfigureAwait(false);
        return AniRssProtocol.ParsePreview(data);
    }

    public async Task<bool> IsSubscribedAsync(
        string baseUrl,
        string apiKey,
        long subjectId,
        CancellationToken ct = default)
    {
        if (subjectId <= 0) throw new ArgumentException("Bangumi subject ID 无效", nameof(subjectId));
        var subscriptions = await ListSubscriptionsAsync(baseUrl, apiKey, ct).ConfigureAwait(false);
        return subscriptions.Any(subscription => subscription.SubjectId == subjectId);
    }

    public async Task AddAsync(
        string baseUrl,
        string apiKey,
        AniRssPreparedSubscription subscription,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        var payload = RequirePreparedPayload(subscription);
        await _createGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await IsSubscribedAsync(baseUrl, apiKey, subscription.SubjectId, ct).ConfigureAwait(false))
            {
                throw new AniRssConflictException("Ani-RSS 中已经存在这部番剧的订阅");
            }
            try
            {
                await ExecuteUnitAsync(baseUrl, apiKey, "/api/addAni", payload, null, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception original)
            {
                bool added;
                try
                {
                    added = await IsSubscribedAsync(baseUrl, apiKey, subscription.SubjectId, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    added = false;
                }
                if (!added)
                {
                    ExceptionDispatchInfo.Capture(original).Throw();
                    throw;
                }
            }
        }
        finally
        {
            _createGate.Release();
        }
    }

    public Task SetSubscriptionEnabledAsync(
        string baseUrl,
        string apiKey,
        string id,
        bool enabled,
        CancellationToken ct = default)
    {
        var normalized = AniRssPolicy.RequireSubscriptionId(id);
        var body = new JsonArray(normalized);
        return ExecuteUnitAsync(
            baseUrl,
            apiKey,
            "/api/batchEnable",
            body,
            new Dictionary<string, string> { ["value"] = enabled ? "true" : "false" },
            ct);
    }

    public Task RefreshSubscriptionAsync(
        string baseUrl,
        string apiKey,
        string id,
        CancellationToken ct = default)
    {
        var normalized = AniRssPolicy.RequireSubscriptionId(id);
        var body = new JsonObject { ["id"] = normalized };
        return ExecuteUnitAsync(baseUrl, apiKey, "/api/refreshAni", body, null, ct);
    }

    public Task DeleteSubscriptionAsync(
        string baseUrl,
        string apiKey,
        string id,
        CancellationToken ct = default)
    {
        var normalized = AniRssPolicy.RequireSubscriptionId(id);
        var body = new JsonArray(normalized);
        return ExecuteUnitAsync(
            baseUrl,
            apiKey,
            "/api/deleteAni",
            body,
            new Dictionary<string, string> { ["deleteFiles"] = "false" },
            ct);
    }

    private static JsonObject RequirePreparedPayload(AniRssPreparedSubscription subscription)
    {
        if (subscription.Payload is null) throw new ArgumentException("Ani-RSS 订阅载荷无效");
        var payload = (JsonObject)subscription.Payload.DeepClone();
        return AniRssPolicy.RequirePayload(payload);
    }

    private async Task<JsonElement> ExecuteDataAsync(
        string baseUrl,
        string apiKey,
        string path,
        JsonNode? body,
        IReadOnlyDictionary<string, string>? parameters,
        CancellationToken ct)
    {
        using var document = await ExecuteEnvelopeAsync(baseUrl, apiKey, path, body, parameters, ct).ConfigureAwait(false);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("data", out var data))
        {
            throw new AniRssProtocolException($"{path} 响应 envelope 缺少 data");
        }
        return data.Clone();
    }

    private async Task ExecuteUnitAsync(
        string baseUrl,
        string apiKey,
        string path,
        JsonNode? body,
        IReadOnlyDictionary<string, string>? parameters,
        CancellationToken ct)
    {
        using var _ = await ExecuteEnvelopeAsync(baseUrl, apiKey, path, body, parameters, ct).ConfigureAwait(false);
    }

    private async Task<JsonDocument> ExecuteEnvelopeAsync(
        string baseUrl,
        string apiKey,
        string path,
        JsonNode? body,
        IReadOnlyDictionary<string, string>? parameters,
        CancellationToken ct)
    {
        EnsureUsable();
        if (!AllowedPaths.Contains(path)) throw new ArgumentException("不允许的 Ani-RSS 路径", nameof(path));
        var normalizedBase = AniRssPolicy.RequireRequestBaseUrl(baseUrl);
        var normalizedKey = AniRssPolicy.NormalizeApiKey(apiKey);
        ct.ThrowIfCancellationRequested();

        var url = BuildRequestUrl(normalizedBase, path, parameters);
        var bodyText = body?.ToJsonString() ?? "{}";
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            request.Headers.TryAddWithoutValidation(
                "User-Agent",
                $"UnU-Player/{MediaServerClientIdentityProvider.ResolveClientVersion()}");
            request.Headers.TryAddWithoutValidation("api-key", normalizedKey);
            request.Content = new StringContent(bodyText, Encoding.UTF8, "application/json");
            using var response = await _client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeoutCts.Token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (status is < 200 or > 299)
            {
                var detail = await TryReadErrorDetailAsync(response.Content, timeoutCts.Token, normalizedKey).ConfigureAwait(false);
                throw new AniRssException($"Ani-RSS HTTP {status}{(detail is null ? string.Empty : "：" + detail)}");
            }
            var responseText = await ReadLimitedAsync(response.Content, MaxResponseBytes, timeoutCts.Token).ConfigureAwait(false);
            return ParseEnvelope(responseText, path, normalizedKey);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            throw new AniRssException("Ani-RSS 请求超时", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new AniRssException("Ani-RSS 请求失败", ex);
        }
        catch (IOException ex)
        {
            throw new AniRssException("Ani-RSS 请求失败", ex);
        }
    }

    private static JsonDocument ParseEnvelope(string responseText, string path, string sensitiveValue)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(responseText);
        }
        catch (JsonException ex)
        {
            throw new AniRssProtocolException("响应不是合法 JSON", ex);
        }
        try
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new AniRssProtocolException("响应 envelope 应为对象");
            }
            var code = ReadEnvelopeCode(document.RootElement)
                       ?? throw new AniRssProtocolException("响应 envelope 缺少 code");
            if (code != SuccessCode)
            {
                var detail = ExtractEnvelopeErrorMessage(document.RootElement, sensitiveValue);
                if (detail is not null) throw new AniRssException(detail);
                throw new AniRssException($"Ani-RSS 请求失败（code={code}）");
            }
            return document;
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    private static int? ReadEnvelopeCode(JsonElement root)
    {
        if (!root.TryGetProperty("code", out var codeElement)) return null;
        return codeElement.ValueKind switch
        {
            JsonValueKind.Number when codeElement.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(
                codeElement.GetString(),
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsed) => parsed,
            _ => null,
        };
    }

    private static string? ExtractEnvelopeErrorMessage(JsonElement root, string sensitiveValue)
    {
        foreach (var name in new[] { "message", "msg", "error" })
        {
            if (!root.TryGetProperty(name, out var element)) continue;
            string? value = element.ValueKind switch
            {
                JsonValueKind.String => element.GetString(),
                JsonValueKind.Number => element.GetRawText(),
                _ => null,
            };
            if (string.IsNullOrWhiteSpace(value)) continue;
            var sanitized = new string(value.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
            sanitized = AniRssPolicy.RedactSensitive(sanitized, sensitiveValue);
            var truncated = AniRssPolicy.TruncateSafe(sanitized, 180);
            if (!string.IsNullOrEmpty(truncated)) return truncated;
        }
        return null;
    }

    private static string BuildRequestUrl(
        string normalizedBase,
        string path,
        IReadOnlyDictionary<string, string>? parameters)
    {
        var url = normalizedBase + path;
        if (parameters is null || parameters.Count == 0) return url;
        var query = string.Join(
            "&",
            parameters.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));
        return url + "?" + query;
    }

    private static async Task<string> ReadLimitedAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        var declaredLength = content.Headers.ContentLength;
        if (declaredLength is > 0 && declaredLength.Value > maxBytes)
        {
            throw new AniRssException("Ani-RSS 响应超过大小上限");
        }
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[32 * 1024];
        using var body = new MemoryStream();
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read <= 0) break;
            if (body.Length + read > maxBytes)
            {
                throw new AniRssException("Ani-RSS 响应超过大小上限");
            }
            body.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length);
    }

    private static async Task<string?> TryReadErrorDetailAsync(
        HttpContent content,
        CancellationToken ct,
        string sensitiveValue)
    {
        try
        {
            var body = await ReadLimitedAsync(content, MaxErrorResponseBytes, ct).ConfigureAwait(false);
            return AniRssPolicy.ExtractErrorDetail(body, sensitiveValue);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private void EnsureUsable()
    {
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(AniRssClient));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _client.Dispose();
        _preparationGate.Dispose();
        _createGate.Dispose();
    }
}
