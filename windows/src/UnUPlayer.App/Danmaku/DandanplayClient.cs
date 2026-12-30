using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using UnUPlayer.App.Network;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Danmaku;

public sealed class DandanplayApiException : Exception
{
    public int? StatusCode { get; }
    internal bool Transient { get; init; }

    public DandanplayApiException(string message, int? statusCode = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>
/// 弹弹play 开放弹幕 API v2 客户端：支持直连签名鉴权与代理 Bearer 鉴权，禁自动重定向、
/// 请求间隔门、15 秒超时与 4MiB 响应上限；响应使用 JsonDocument 容错解析，错误信息不回显响应体。
/// </summary>
public sealed class DandanplayClient : IDisposable
{
    public const string DefaultBaseUrl = "https://api.dandanplay.net";
    public const int MaxKeywordChars = 100;
    public const int MaxFileNameChars = 512;
    private const long MaxResponseBytes = 4L * 1024 * 1024;
    private const int MaxComments = 100_000;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultRequestInterval = TimeSpan.FromMilliseconds(520);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _baseUrl;
    internal string MatchEndpoint => _baseUrl;
    private readonly string _appId;
    private readonly string _appSecret;
    private readonly string? _proxyApiKey;
    private readonly string _userAgent;
    private readonly Func<long> _unixTimeSeconds;
    private readonly int _requestIntervalMs;
    private readonly bool _useSharedGate;
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private long _nextRequestAtTicks;
    private int _inFlight;
    private int _ownedClientDisposed;
    private int _disposed;

    private static readonly SemaphoreSlim SharedRequestGate = new(1, 1);
    private static long SharedNextRequestAtTicks;

    public DandanplayClient(
        string appId,
        string appSecret,
        HttpClient? httpClient = null,
        string baseUrl = DefaultBaseUrl,
        string? proxyApiKey = null,
        TimeSpan? minRequestInterval = null,
        Func<long>? unixTimeSeconds = null,
        GatewayRuntimeSnapshot? gateway = null)
    {
        var normalizedProxy = (proxyApiKey ?? string.Empty).Trim();
        var normalizedAppId = (appId ?? string.Empty).Trim();
        var normalizedSecret = (appSecret ?? string.Empty).Trim();
        if (normalizedProxy.Length == 0 &&
            (normalizedAppId.Length == 0 || normalizedSecret.Length == 0))
        {
            throw new ArgumentException("弹弹play 凭证未配置", nameof(appId));
        }
        if (normalizedProxy.Length > 4096 || normalizedProxy.Any(char.IsControl))
        {
            throw new ArgumentException("弹弹play 代理密钥无效", nameof(proxyApiKey));
        }
        var normalizedBase = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (!Uri.TryCreate(normalizedBase, UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp) ||
            !string.IsNullOrEmpty(baseUri.UserInfo) ||
            !string.IsNullOrEmpty(baseUri.Query) ||
            !string.IsNullOrEmpty(baseUri.Fragment))
        {
            throw new ArgumentException("弹弹play 服务地址无效", nameof(baseUrl));
        }
        if (normalizedAppId.Any(char.IsControl) || normalizedSecret.Any(char.IsControl))
        {
            throw new ArgumentException("弹弹play 凭证包含非法字符", nameof(appId));
        }
        _baseUrl = normalizedBase;
        _appId = normalizedAppId;
        _appSecret = normalizedSecret;
        _proxyApiKey = normalizedProxy.Length == 0 ? null : normalizedProxy;
        _unixTimeSeconds = unixTimeSeconds ?? (() => DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if (httpClient is null)
        {
            if (_proxyApiKey is not null)
            {
                _httpClient = gateway is not null
                    ? GatewayHttpTransport.CreateClient(gateway)
                    : GatewayHttpTransport.CreateClient();
            }
            else
            {
                var handler = new HttpClientHandler
                {
                    AllowAutoRedirect = false,
                    AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                };
                _httpClient = new HttpClient(handler, disposeHandler: true);
            }
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        _userAgent = $"UnU-Player/{MediaServerClientIdentityProvider.ResolveClientVersion()}";
        _useSharedGate = minRequestInterval is null;
        var interval = minRequestInterval ?? DefaultRequestInterval;
        _requestIntervalMs = (int)Math.Clamp(interval.TotalMilliseconds, 0, 60_000);
    }

    public async Task<DandanplayMatchResponse> MatchAsync(
        string fileName,
        string fileHash,
        long fileSize,
        CancellationToken ct = default)
    {
        EnsureUsable();
        var normalizedFileName = (fileName ?? string.Empty).Trim();
        if (normalizedFileName.Length == 0) throw new ArgumentException("文件名不能为空", nameof(fileName));
        if (normalizedFileName.Length > MaxFileNameChars) normalizedFileName = normalizedFileName[..MaxFileNameChars];
        var normalizedHash = (fileHash ?? string.Empty).Trim().ToLowerInvariant();
        if (!IsMd5Hex(normalizedHash)) throw new ArgumentException("文件哈希格式无效", nameof(fileHash));
        if (fileSize < 0) throw new ArgumentOutOfRangeException(nameof(fileSize));
        var body = JsonSerializer.Serialize(
            new DandanplayMatchRequestBody
            {
                FileName = normalizedFileName,
                FileHash = normalizedHash,
                FileSize = fileSize,
                MatchMode = "hashAndFileName",
            },
            DandanplayJsonContext.Default.DandanplayMatchRequestBody);
        var payload = await SendAsync(HttpMethod.Post, "/api/v2/match", query: string.Empty, body, ct)
            .ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("isMatched", out var flag) || flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                root.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False)
                throw new DandanplayApiException("弹弹play 匹配响应无效");
            var isMatched = GetBool(root, "isMatched");
            var errorMessage = GetString(root, "errorMessage");
            var matches = new List<DandanplayMatchResult>();
            if (root.TryGetProperty("matches", out var matchesElement) &&
                matchesElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in matchesElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var episodeId = GetLong(item, "episodeId");
                    // 拉取弹幕只依赖剧集 ID。Android 模型允许没有番剧 ID 的哈希命中。
                    var animeId = Math.Max(0, GetLong(item, "animeId") ?? 0);
                    if (episodeId is null or <= 0) continue;
                    matches.Add(new DandanplayMatchResult(
                        episodeId.Value,
                        animeId,
                        GetString(item, "animeTitle") ?? string.Empty,
                        GetString(item, "episodeTitle") ?? string.Empty,
                        GetInt(item, "shift") ?? 0));
                }
            }
            if (isMatched && matches.Count == 0) throw new DandanplayApiException("弹弹play 匹配响应缺少有效剧集");
            return new DandanplayMatchResponse(isMatched, matches, errorMessage);
        }
        catch (JsonException ex)
        {
            throw new DandanplayApiException("弹弹play 响应解析失败", inner: ex);
        }
    }

    public async Task<IReadOnlyList<DanmakuEntry>> GetCommentsAsync(
        long episodeId,
        bool withRelated = true,
        CancellationToken ct = default)
    {
        EnsureUsable();
        if (episodeId <= 0) throw new ArgumentOutOfRangeException(nameof(episodeId));
        var query = withRelated ? "withRelated=true&chConvert=1" : "withRelated=false&chConvert=1";
        var payload = await SendAsync(
            HttpMethod.Get,
            $"/api/v2/comment/{episodeId}",
            query,
            body: null,
            ct).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("comments", out var comments) ||
                comments.ValueKind != JsonValueKind.Array)
            {
                return [];
            }
            var entries = new List<DanmakuEntry>();
            foreach (var item in comments.EnumerateArray())
            {
                if (entries.Count >= MaxComments) break;
                if (item.ValueKind != JsonValueKind.Object) continue;
                var p = GetString(item, "p");
                var text = GetRawString(item, "m");
                if (p is null || text is null) continue;
                if (text.Length == 0) continue;
                if (text.Length > 2000) text = text[..2000];
                var parts = p.Split(',');
                if (parts.Length < 3) continue;
                if (!double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var time) ||
                    !double.IsFinite(time) || time < 0)
                {
                    continue;
                }
                var mode = int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var modeCode)
                    ? modeCode
                    : 1;
                var color = int.TryParse(parts[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var colorValue) &&
                    colorValue is >= 0 and <= 0xFFFFFF
                    ? colorValue
                    : 0xFFFFFF;
                entries.Add(new DanmakuEntry(
                    time,
                    DanmakuModeExtensions.FromCode(mode),
                    color,
                    text,
                    DanmakuSource.Dandanplay,
                    null));
            }
            // Android sortedBy 保持同一时刻的服务端顺序，避免密集弹幕在轨道竞争时换序。
            return entries.OrderBy(static entry => entry.TimeSec).ToArray();
        }
        catch (JsonException ex)
        {
            throw new DandanplayApiException("弹弹play 响应解析失败", inner: ex);
        }
    }

    public async Task<DandanplaySearchEpisodesResponse> SearchEpisodesByTmdbAsync(
        long tmdbId,
        CancellationToken ct = default)
    {
        EnsureUsable();
        if (tmdbId <= 0) throw new ArgumentOutOfRangeException(nameof(tmdbId));
        var payload = await SendAsync(
            HttpMethod.Get,
            "/api/v2/search/episodes",
            $"tmdbId={tmdbId}",
            body: null,
            ct).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("animes", out var animes) ||
                animes.ValueKind != JsonValueKind.Array)
            {
                return new DandanplaySearchEpisodesResponse([]);
            }
            var result = new List<DandanplayAnime>();
            foreach (var item in animes.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var animeId = GetLong(item, "animeId");
                if (animeId is null or <= 0) continue;
                result.Add(new DandanplayAnime(
                    animeId.Value,
                    GetString(item, "animeTitle") ?? string.Empty,
                    GetString(item, "type"),
                    ParseEpisodes(item)));
            }
            return new DandanplaySearchEpisodesResponse(result);
        }
        catch (JsonException ex)
        {
            throw new DandanplayApiException("弹弹play 响应解析失败", inner: ex);
        }
    }

    public async Task<DandanplaySearchAnimeResponse> SearchAnimeAsync(string keyword, CancellationToken ct = default)
    {
        EnsureUsable();
        var normalized = (keyword ?? string.Empty).Trim();
        if (normalized.Length == 0) return new DandanplaySearchAnimeResponse([]);
        if (normalized.Length > MaxKeywordChars) normalized = normalized[..MaxKeywordChars];
        var payload = await SendAsync(
            HttpMethod.Get,
            "/api/v2/search/anime",
            $"keyword={Uri.EscapeDataString(normalized)}",
            body: null,
            ct).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("animes", out var animes) ||
                animes.ValueKind != JsonValueKind.Array)
            {
                return new DandanplaySearchAnimeResponse([]);
            }
            var result = new List<DandanplayAnimeSummary>();
            foreach (var item in animes.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var animeId = GetLong(item, "animeId");
                if (animeId is null or <= 0) continue;
                var rating = GetDouble(item, "rating");
                var episodeCount = GetInt(item, "episodeCount");
                result.Add(new DandanplayAnimeSummary(
                    animeId.Value,
                    GetString(item, "animeTitle") ?? string.Empty,
                    GetString(item, "type"),
                    GetString(item, "typeDescription"),
                    GetString(item, "bangumiId"),
                    GetString(item, "imageUrl"),
                    GetString(item, "startDate"),
                    episodeCount is > 0 ? episodeCount : null,
                    rating is > 0 ? rating : null,
                    GetString(item, "intro")));
            }
            return new DandanplaySearchAnimeResponse(result);
        }
        catch (JsonException ex)
        {
            throw new DandanplayApiException("弹弹play 响应解析失败", inner: ex);
        }
    }

    public async Task<DandanplayBangumiResponse> GetBangumiAsync(long animeId, CancellationToken ct = default)
    {
        EnsureUsable();
        if (animeId <= 0) throw new ArgumentOutOfRangeException(nameof(animeId));
        var payload = await SendAsync(
            HttpMethod.Get,
            $"/api/v2/bangumi/{animeId}",
            query: string.Empty,
            body: null,
            ct).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("bangumi", out var bangumi) ||
                bangumi.ValueKind != JsonValueKind.Object)
            {
                return new DandanplayBangumiResponse(null);
            }
            var resolvedId = GetLong(bangumi, "animeId");
            if (resolvedId is null or <= 0) return new DandanplayBangumiResponse(null);
            var relateds = new List<DandanplayRelated>();
            if (bangumi.TryGetProperty("relateds", out var relatedArray) &&
                relatedArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in relatedArray.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var relatedId = GetLong(item, "animeId");
                    if (relatedId is null or <= 0) continue;
                    var relatedRating = GetDouble(item, "rating");
                    relateds.Add(new DandanplayRelated(
                        relatedId.Value,
                        GetString(item, "animeTitle") ?? string.Empty,
                        GetString(item, "imageUrl"),
                        relatedRating is > 0 ? relatedRating : null,
                        GetString(item, "startDate")));
                }
            }
            return new DandanplayBangumiResponse(new DandanplayBangumi(
                resolvedId.Value,
                GetString(bangumi, "animeTitle") ?? string.Empty,
                GetString(bangumi, "imageUrl"),
                ParseEpisodes(bangumi),
                relateds));
        }
        catch (JsonException ex)
        {
            throw new DandanplayApiException("弹弹play 响应解析失败", inner: ex);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        if (Volatile.Read(ref _inFlight) == 0) DisposeOwnedClient();
    }

    private void DisposeOwnedClient()
    {
        if (Interlocked.Exchange(ref _ownedClientDisposed, 1) != 0) return;
        if (_ownsHttpClient) _httpClient.Dispose();
    }

    private async Task<byte[]> SendAsync(
        HttpMethod method,
        string path,
        string query,
        string? body,
        CancellationToken ct)
    {
        EnsureUsable();
        ct.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _inFlight);
        try
        {
            EnsureUsable();
            using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
            await WaitForRequestSlotAsync(requestCts.Token).ConfigureAwait(false);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(requestCts.Token);
            timeoutCts.CancelAfter(RequestTimeout);
            var url = _baseUrl + path + (query.Length == 0 ? string.Empty : "?" + query);
            using var request = new HttpRequestMessage(method, url);
            if (_proxyApiKey is not null)
            {
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _proxyApiKey);
            }
            else
            {
                var timestamp = _unixTimeSeconds();
                request.Headers.TryAddWithoutValidation("X-AppId", _appId);
                request.Headers.TryAddWithoutValidation(
                    "X-Timestamp",
                    timestamp.ToString(CultureInfo.InvariantCulture));
                request.Headers.TryAddWithoutValidation(
                    "X-Signature",
                    DandanplaySignature.Compute(_appId, timestamp, path, _appSecret));
            }
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
            if (body is not null)
            {
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            }
            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var backoff = GatewayRetryAfter.ShouldRecord(response);
                if (backoff)
                {
                    ExtendNextRequestAt(GatewayRetryAfter.ComputeDeadlineTicks(response));
                }
                throw new DandanplayApiException(
                    $"弹弹play 请求失败: HTTP {(int)response.StatusCode}",
                    (int)response.StatusCode)
                {
                    Transient = !backoff && response.StatusCode is HttpStatusCode.BadGateway or
                        HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout,
                };
            }
            if (response.Content.Headers.ContentLength is long length)
            {
                if (length > MaxResponseBytes) throw new DandanplayApiException("弹弹play 响应过大");
                if (length == 0) return [];
            }
            await using var stream = await response.Content
                .ReadAsStreamAsync(timeoutCts.Token)
                .ConfigureAwait(false);
            return await ReadLimitedAsync(stream, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(DandanplayClient));
        }
        catch (OperationCanceledException)
        {
            throw new DandanplayApiException("弹弹play 请求超时") { Transient = true };
        }
        catch (HttpRequestException ex)
        {
            throw new DandanplayApiException("弹弹play 网络请求失败", (int?)ex.StatusCode, ex)
            {
                Transient = ex.StatusCode is null && ex.InnerException is not System.Security.Authentication.AuthenticationException &&
                    ex.HttpRequestError is HttpRequestError.Unknown or HttpRequestError.ConnectionError or
                        HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded,
            };
        }
        catch (IOException ex)
        {
            throw new DandanplayApiException("弹弹play 网络请求失败", inner: ex) { Transient = true };
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(DandanplayClient));
        }
        finally
        {
            if (Interlocked.Decrement(ref _inFlight) == 0 && Volatile.Read(ref _disposed) != 0)
            {
                DisposeOwnedClient();
            }
        }
    }

    private async Task WaitForRequestSlotAsync(CancellationToken ct)
    {
        // 即便调用方关闭常规间隔，也保留服务端要求的 Retry-After 退避。
        if (_requestIntervalMs <= 0 && Interlocked.Read(ref _nextRequestAtTicks) <= Environment.TickCount64) return;
        var gate = _useSharedGate ? SharedRequestGate : _requestGate;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            while (true)
            {
                var now = Environment.TickCount64;
                var next = _useSharedGate
                    ? Volatile.Read(ref SharedNextRequestAtTicks)
                    : Interlocked.Read(ref _nextRequestAtTicks);
                var wait = next - now;
                if (wait > 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(wait), ct).ConfigureAwait(false);
                    continue;
                }
                ExtendNextRequestAt(now + _requestIntervalMs);
                break;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private void ExtendNextRequestAt(long deadline)
    {
        if (_useSharedGate)
        {
            var current = Volatile.Read(ref SharedNextRequestAtTicks);
            while (deadline > current)
            {
                var previous = Interlocked.CompareExchange(ref SharedNextRequestAtTicks, deadline, current);
                if (previous == current) break;
                current = previous;
            }
        }
        else
        {
            var current = Interlocked.Read(ref _nextRequestAtTicks);
            while (deadline > current)
            {
                var previous = Interlocked.CompareExchange(ref _nextRequestAtTicks, deadline, current);
                if (previous == current) break;
                current = previous;
            }
        }
    }

    private static async Task<byte[]> ReadLimitedAsync(Stream stream, CancellationToken ct)
    {
        using var memory = new MemoryStream();
        var buffer = new byte[16 * 1024];
        long total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read <= 0) break;
            total += read;
            if (total > MaxResponseBytes) throw new DandanplayApiException("弹弹play 响应过大");
            memory.Write(buffer, 0, read);
        }
        return memory.ToArray();
    }

    private static IReadOnlyList<DandanplayEpisode> ParseEpisodes(JsonElement parent)
    {
        var episodes = new List<DandanplayEpisode>();
        if (!parent.TryGetProperty("episodes", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return episodes;
        }
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var episodeId = GetLong(item, "episodeId");
            if (episodeId is null or <= 0) continue;
            string? episodeNumber = null;
            if (item.TryGetProperty("episodeNumber", out var numberProperty))
            {
                if (numberProperty.ValueKind == JsonValueKind.String)
                {
                    episodeNumber = numberProperty.GetString()?.Trim();
                }
                else if (numberProperty.ValueKind == JsonValueKind.Number &&
                    numberProperty.TryGetInt32(out var numberValue))
                {
                    episodeNumber = numberValue.ToString(CultureInfo.InvariantCulture);
                }
                if (string.IsNullOrEmpty(episodeNumber)) episodeNumber = null;
            }
            episodes.Add(new DandanplayEpisode(
                episodeId.Value,
                GetString(item, "episodeTitle") ?? string.Empty,
                episodeNumber,
                GetString(item, "airDate")));
        }
        return episodes;
    }

    private static bool IsMd5Hex(string value)
    {
        if (value.Length != 32) return false;
        foreach (var ch in value)
        {
            if (ch is >= '0' and <= '9' or >= 'a' and <= 'f') continue;
            return false;
        }
        return true;
    }

    private static string? GetString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var property) ||
            property.ValueKind != JsonValueKind.String)
        {
            return null;
        }
        var value = property.GetString()?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static string? GetRawString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static bool GetBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.True;

    private static int? GetInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) &&
        property.ValueKind == JsonValueKind.Number &&
        property.TryGetInt32(out var value)
            ? value
            : null;

    private static long? GetLong(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) &&
        property.ValueKind == JsonValueKind.Number &&
        property.TryGetInt64(out var value)
            ? value
            : null;

    private static double? GetDouble(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) &&
        property.ValueKind == JsonValueKind.Number &&
        property.TryGetDouble(out var value) &&
        double.IsFinite(value)
            ? value
            : null;

    private void EnsureUsable()
    {
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(DandanplayClient));
    }
}

internal sealed class DandanplayMatchRequestBody
{
    public string FileName { get; set; } = string.Empty;
    public string FileHash { get; set; } = string.Empty;
    public long FileSize { get; set; }
    public string MatchMode { get; set; } = "hashAndFileName";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DandanplayMatchRequestBody))]
internal partial class DandanplayJsonContext : JsonSerializerContext
{
}
