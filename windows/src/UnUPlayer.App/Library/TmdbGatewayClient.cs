using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using UnUPlayer.App.Network;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Library;

public sealed class TmdbApiException : Exception
{
    public int? StatusCode { get; }
    public string? ErrorCode { get; }
    public string? RequestId { get; }
    public long? RetryAfterSeconds { get; }

    public TmdbApiException(
        string message,
        int? statusCode = null,
        string? errorCode = null,
        string? requestId = null,
        long? retryAfterSeconds = null,
        Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
        RequestId = requestId;
        RetryAfterSeconds = retryAfterSeconds;
    }

    internal static TmdbApiException FromStatus(
        int statusCode,
        string? errorCode,
        string? requestId,
        long? retryAfterSeconds,
        Exception? inner = null)
    {
        var message = new StringBuilder("TMDB Gateway 请求失败");
        message.Append(" (HTTP ").Append(statusCode).Append(')');
        if (!string.IsNullOrWhiteSpace(errorCode)) message.Append(": ").Append(errorCode);
        return new TmdbApiException(
            message.ToString(),
            statusCode,
            errorCode,
            requestId,
            retryAfterSeconds,
            inner);
    }
}

public sealed record TmdbTvCandidate(
    long TmdbId,
    string Name,
    string? OriginalName,
    string? FirstAirDate,
    string? BackdropPath);

public sealed record TmdbTvDetails(
    long TmdbId,
    string Name,
    string? OriginalName,
    string? Overview,
    double? VoteAverage,
    string? FirstAirDate,
    string? PosterPath,
    string? BackdropPath,
    IReadOnlyList<string> Genres);

public sealed record TmdbTvImagePaths(string? BackdropPath, string? PosterPath);

public sealed record TmdbSeasonEpisode(int EpisodeNumber, string? Name, string? AirDate);

public sealed record TmdbSeasonImages(
    IReadOnlyDictionary<int, string> StillPaths,
    string? PosterPath,
    IReadOnlyList<TmdbSeasonEpisode> Episodes);

/// <summary>
/// TMDB 网关客户端：只访问网关窄协议路由（搜索/TV 详情/图片/季度剧照），
/// 使用 X-API-Key 鉴权、禁自动重定向、请求节流、15 秒超时与有界响应读取；
/// 网关失败不静默回退官方直连，错误信息不回显响应体或密钥。
/// </summary>
public sealed class TmdbGatewayClient : ITmdbScrapeApi, IDisposable
{
    public const string DefaultImageBaseUrl = "https://image.tmdb.org/t/p";
    public const int MaxKeywordChars = 120;
    public const long MaxResponseBytes = 1L * 1024 * 1024;
    public const long MaxErrorResponseBytes = 64L * 1024;
    private const long MaxTvId = 10_000_000_000;
    private const int MaxSeasonNumber = 99;
    private static readonly HashSet<string> AllowedImageSizes = new(StringComparer.Ordinal)
    {
        "original", "w92", "w154", "w185", "w300", "w342", "w500", "w780", "w1280", "h632",
    };
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultRequestInterval = TimeSpan.FromMilliseconds(1050);
    private static readonly SemaphoreSlim SharedRequestGate = new(1, 1);
    private static long SharedNextRequestAtTicks;

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _baseUrl;
    private readonly string _apiKey;
    private readonly string? _imageBaseUrl;
    private readonly string _userAgent;
    private readonly int _requestIntervalMs;
    private readonly bool _useSharedGate;
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private long _nextRequestAtTicks;
    private int _inFlight;
    private int _ownedClientDisposed;
    private int _disposed;

    public TmdbGatewayClient()
        : this(null, null, null, null, null)
    {
    }

    public TmdbGatewayClient(
        HttpClient? httpClient,
        string? baseUrl = null,
        string? apiKey = null,
        string? imageBaseUrl = null,
        TimeSpan? minRequestInterval = null)
    {
        var snapshot = GatewayConnectionPolicy.Snapshot;
        var effectiveBase = (baseUrl ?? GatewayEndpointResolver.TmdbBaseUrl(snapshot)).Trim().TrimEnd('/');
        if (!Uri.TryCreate(effectiveBase, UriKind.Absolute, out var baseUri) ||
            baseUri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(baseUri.UserInfo) ||
            !string.IsNullOrEmpty(baseUri.Query) ||
            !string.IsNullOrEmpty(baseUri.Fragment))
        {
            throw new ArgumentException("TMDB Gateway 服务地址无效（需为 HTTPS）", nameof(baseUrl));
        }
        _baseUrl = effectiveBase;
        var effectiveKey = (apiKey ?? string.Empty).Trim();
        if (effectiveKey.Length == 0)
        {
            if (!IsSnapshotTmdbBase(baseUri, snapshot))
            {
                throw new ArgumentException("自定义 TMDB 地址必须显式提供 API key", nameof(apiKey));
            }
            effectiveKey = GatewayBuiltinConfig.ApiKey(snapshot).Trim();
        }
        if (effectiveKey.Length == 0)
        {
            throw new ArgumentException("TMDB Gateway API key 不能为空", nameof(apiKey));
        }
        if (effectiveKey.Any(char.IsControl))
        {
            throw new ArgumentException("TMDB Gateway API key 无效", nameof(apiKey));
        }
        _apiKey = effectiveKey;
        if (!string.IsNullOrWhiteSpace(imageBaseUrl))
        {
            var normalizedImageBase = imageBaseUrl.Trim().TrimEnd('/');
            if (!Uri.TryCreate(normalizedImageBase, UriKind.Absolute, out var imageUri) ||
                (imageUri.Scheme != Uri.UriSchemeHttps && imageUri.Scheme != Uri.UriSchemeHttp) ||
                !string.IsNullOrEmpty(imageUri.UserInfo) ||
                !string.IsNullOrEmpty(imageUri.Query) ||
                !string.IsNullOrEmpty(imageUri.Fragment))
            {
                throw new ArgumentException("TMDB 图片服务地址无效", nameof(imageBaseUrl));
            }
            _imageBaseUrl = normalizedImageBase;
        }
        if (httpClient is null)
        {
            _httpClient = GatewayHttpTransport.CreateClient(snapshot);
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

    /// <summary>搜索 TV；简体结果没有中文时再尝试繁体，首个请求失败则直接上抛。</summary>
    public async Task<IReadOnlyList<TmdbTvCandidate>> SearchTvAsync(
        string? query,
        int? year = null,
        CancellationToken ct = default)
    {
        EnsureUsable();
        var normalized = (query ?? string.Empty).Trim();
        if (normalized.Length == 0) return [];
        if (normalized.Length > MaxKeywordChars) normalized = normalized[..MaxKeywordChars];
        var simplified = await SearchTvInLanguageAsync(normalized, year, "zh-CN", ct).ConfigureAwait(false);
        if (simplified.Any(candidate => IsLikelyChineseName(candidate.Name)))
        {
            return simplified;
        }
        try
        {
            var traditional = await SearchTvInLanguageAsync(normalized, year, "zh-TW", ct).ConfigureAwait(false);
            return traditional.Count > 0 ? traditional : simplified;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (Exception)
        {
            return simplified;
        }
    }

    public async Task<TmdbTvDetails?> FetchTvDetailsAsync(long tvId, CancellationToken ct = default)
    {
        EnsureUsable();
        if (tvId <= 0 || tvId > MaxTvId) return null;
        var body = await SendAsync(
            $"/api/v1/tmdb/tv/{tvId}?language=zh-CN",
            MaxResponseBytes,
            ct).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw InvalidResponse();
            var responseId = GetLong(root, "tvId");
            if (responseId is null) throw InvalidResponse();
            if (responseId.Value != tvId) return null;
            var name = GetString(root, "name");
            if (string.IsNullOrWhiteSpace(name)) return null;
            var originalName = GetString(root, "originalName");
            if (string.Equals(originalName, name, StringComparison.Ordinal)) originalName = null;
            var voteAverage = GetDouble(root, "voteAverage");
            if (voteAverage is <= 0 or > 10) voteAverage = null;
            var genres = new List<string>();
            if (root.TryGetProperty("genres", out var genresElement) && genresElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in genresElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) continue;
                    var genre = item.GetString()?.Trim();
                    if (string.IsNullOrEmpty(genre) || genres.Contains(genre, StringComparer.Ordinal)) continue;
                    genres.Add(genre);
                }
            }
            return new TmdbTvDetails(
                tvId,
                name!,
                originalName,
                GetString(root, "overview"),
                voteAverage,
                GetString(root, "firstAirDate"),
                GetString(root, "posterPath"),
                GetString(root, "backdropPath"),
                genres);
        }
        catch (JsonException ex)
        {
            throw new TmdbApiException("TMDB Gateway 响应格式无效", inner: ex);
        }
    }

    public async Task<TmdbTvImagePaths> FetchTvImagePathsAsync(long tvId, CancellationToken ct = default)
    {
        EnsureUsable();
        if (tvId <= 0 || tvId > MaxTvId) return new TmdbTvImagePaths(null, null);
        var body = await SendAsync(
            $"/api/v1/tmdb/tv/{tvId}/images?language=zh-CN",
            MaxResponseBytes,
            ct).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw InvalidResponse();
            var responseId = GetLong(root, "tvId");
            if (responseId is null) throw InvalidResponse();
            if (responseId.Value != tvId)
            {
                throw new TmdbApiException("TMDB Gateway 图片响应身份不匹配");
            }
            if (!root.TryGetProperty("backdrops", out var backdrops) || backdrops.ValueKind != JsonValueKind.Array)
            {
                throw InvalidResponse();
            }
            var backdropPath = SelectImagePath(backdrops);
            var posterPath = root.TryGetProperty("posters", out var posters) && posters.ValueKind == JsonValueKind.Array
                ? SelectImagePath(posters)
                : null;
            return new TmdbTvImagePaths(backdropPath, posterPath);
        }
        catch (JsonException ex)
        {
            throw new TmdbApiException("TMDB Gateway 响应格式无效", inner: ex);
        }
    }

    public async Task<TmdbSeasonImages> FetchSeasonImagesAsync(
        long tvId,
        int seasonNumber,
        CancellationToken ct = default)
    {
        EnsureUsable();
        if (tvId <= 0 || tvId > MaxTvId || seasonNumber < 0 || seasonNumber > MaxSeasonNumber)
        {
            return new TmdbSeasonImages(new Dictionary<int, string>(), null, []);
        }
        var body = await SendAsync(
            $"/api/v1/tmdb/tv/{tvId}/season/{seasonNumber}/episodes?language=zh-CN",
            MaxResponseBytes,
            ct).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw InvalidResponse();
            var responseId = GetLong(root, "tvId");
            var responseSeason = GetLong(root, "seasonNumber");
            if (responseId is null || responseSeason is null) throw InvalidResponse();
            if (responseId.Value != tvId || responseSeason.Value != seasonNumber)
            {
                throw new TmdbApiException("TMDB Gateway 季度响应身份不匹配");
            }
            if (!root.TryGetProperty("episodes", out var episodesElement) ||
                episodesElement.ValueKind != JsonValueKind.Array)
            {
                throw InvalidResponse();
            }
            var stillPaths = new Dictionary<int, string>();
            var episodes = new List<TmdbSeasonEpisode>();
            foreach (var item in episodesElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var number = GetInt(item, "episodeNumber");
                if (number is null or <= 0) continue;
                var stillPath = GetString(item, "stillPath");
                if (!string.IsNullOrWhiteSpace(stillPath)) stillPaths[number.Value] = stillPath!;
                episodes.Add(new TmdbSeasonEpisode(
                    number.Value,
                    GetString(item, "name"),
                    GetString(item, "airDate")));
            }
            return new TmdbSeasonImages(stillPaths, GetString(root, "posterPath"), episodes);
        }
        catch (JsonException ex)
        {
            throw new TmdbApiException("TMDB Gateway 响应格式无效", inner: ex);
        }
    }

    /// <summary>默认使用网关固定图床入口；显式注入 imageBaseUrl 时保留直连/测试能力。</summary>
    public string ImageUrl(string path, string size = "w780")
    {
        if (!IsValidImagePath(path))
        {
            throw new ArgumentException("TMDB 图片路径无效", nameof(path));
        }
        if (string.IsNullOrEmpty(size) || !AllowedImageSizes.Contains(size))
        {
            throw new ArgumentException("TMDB 图片尺寸无效", nameof(size));
        }
        if (_imageBaseUrl is not null)
        {
            return $"{_imageBaseUrl}/{size}{path}";
        }
        var assetPath = $"/t/p/{size}{path}";
        return _baseUrl.TrimEnd('/') + "/asset/tmdb?path=" + Uri.EscapeDataString(assetPath);
    }

    private static bool IsValidImagePath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length is < 5 or > 256 || path[0] != '/') return false;
        var name = path[1..];
        if (name.Contains('/') || name.Contains('\\')) return false;
        var dot = name.LastIndexOf('.');
        if (dot <= 0) return false;
        var extension = name[(dot + 1)..];
        if (extension is not ("jpg" or "png" or "webp")) return false;
        for (var index = 0; index < dot; index++)
        {
            var ch = name[index];
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_')) return false;
        }
        return true;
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

    private async Task<IReadOnlyList<TmdbTvCandidate>> SearchTvInLanguageAsync(
        string keyword,
        int? year,
        string language,
        CancellationToken ct)
    {
        var query = $"query={Uri.EscapeDataString(keyword)}&language={Uri.EscapeDataString(language)}&page=1";
        if (year is int yearValue) query += $"&year={yearValue}";
        var body = await SendAsync($"/api/v1/tmdb/search/tv?{query}", MaxResponseBytes, ct).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("candidates", out var candidates) ||
                candidates.ValueKind != JsonValueKind.Array)
            {
                throw InvalidResponse();
            }
            var result = new List<TmdbTvCandidate>();
            foreach (var item in candidates.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var tmdbId = GetLong(item, "tmdbId");
                var name = GetString(item, "name");
                if (tmdbId is null or <= 0 || string.IsNullOrWhiteSpace(name)) continue;
                var originalName = GetString(item, "originalName");
                if (string.Equals(originalName, name, StringComparison.Ordinal)) originalName = null;
                result.Add(new TmdbTvCandidate(
                    tmdbId.Value,
                    name!,
                    originalName,
                    GetString(item, "firstAirDate"),
                    GetString(item, "backdropPath")));
            }
            return result;
        }
        catch (JsonException ex)
        {
            throw new TmdbApiException("TMDB Gateway 响应格式无效", inner: ex);
        }
    }

    private async Task<byte[]> SendAsync(string pathAndQuery, long maxResponseBytes, CancellationToken ct)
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
            using var request = new HttpRequestMessage(HttpMethod.Get, _baseUrl + pathAndQuery);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
            request.Headers.TryAddWithoutValidation("X-API-Key", _apiKey);
            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);
            EnsureSameOrigin(response, request.RequestUri);
            if (!response.IsSuccessStatusCode)
            {
                var headerRetryAfter = RetryAfterSeconds(response);
                if (response.StatusCode == HttpStatusCode.TooManyRequests || headerRetryAfter is not null)
                {
                    RecordRateLimit(response, headerRetryAfter);
                }
                byte[]? errorBody;
                try
                {
                    errorBody = await TryReadErrorBodyAsync(response, timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                {
                    errorBody = null;
                }
                var envelope = ParseErrorEnvelope(errorBody);
                var retryAfter = envelope?.RetryAfterSeconds ?? headerRetryAfter;
                if (envelope?.RetryAfterSeconds is { } envelopeRetryAfter)
                {
                    RecordRateLimit(response, envelopeRetryAfter);
                }
                throw TmdbApiException.FromStatus(
                    (int)response.StatusCode,
                    envelope?.Code,
                    envelope?.RequestId ?? HeaderValue(response, "X-Request-Id"),
                    retryAfter);
            }
            if (response.Content.Headers.ContentLength is long length && length > maxResponseBytes)
            {
                throw new TmdbApiException("TMDB Gateway 响应超过大小上限");
            }
            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            return await ReadLimitedAsync(stream, maxResponseBytes, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(TmdbGatewayClient));
        }
        catch (OperationCanceledException)
        {
            throw new TmdbApiException("TMDB Gateway 请求超时");
        }
        catch (HttpRequestException ex)
        {
            throw new TmdbApiException("TMDB Gateway 网络请求失败", inner: ex);
        }
        catch (IOException ex)
        {
            throw new TmdbApiException("TMDB Gateway 网络请求失败", inner: ex);
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(TmdbGatewayClient));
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
        if (_requestIntervalMs <= 0) return;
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

    private void RecordRateLimit(HttpResponseMessage response, long? envelopeRetryAfterSeconds)
    {
        var seconds = envelopeRetryAfterSeconds ?? RetryAfterSeconds(response) ?? 30;
        seconds = Math.Clamp(seconds, 1, 60);
        ExtendNextRequestAt(Environment.TickCount64 + seconds * 1000);
    }

    private static string? HeaderValue(HttpResponseMessage response, string name)
    {
        if (!response.Headers.TryGetValues(name, out var values)) return null;
        var value = values.FirstOrDefault()?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static long? RetryAfterSeconds(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta)
        {
            return Math.Max(1, (long)Math.Ceiling(delta.TotalSeconds));
        }
        if (retryAfter?.Date is { } date)
        {
            return Math.Max(1, (long)Math.Ceiling((date - DateTimeOffset.UtcNow).TotalSeconds));
        }
        return null;
    }

    private static async Task<byte[]?> TryReadErrorBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            if (response.Content.Headers.ContentLength is long length && length > MaxErrorResponseBytes) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return await ReadLimitedAsync(stream, MaxErrorResponseBytes, ct).ConfigureAwait(false);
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

    private static TmdbErrorEnvelope? ParseErrorEnvelope(byte[]? body)
    {
        if (body is null || body.Length == 0) return null;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("error", out var error) ||
                error.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            return new TmdbErrorEnvelope(
                GetString(error, "code"),
                GetString(error, "requestId"),
                GetLong(error, "retryAfterSeconds"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<byte[]> ReadLimitedAsync(Stream stream, long maxBytes, CancellationToken ct)
    {
        using var memory = new MemoryStream();
        var buffer = new byte[8 * 1024];
        long total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read <= 0) break;
            total += read;
            if (total > maxBytes) throw new TmdbApiException("TMDB Gateway 响应超过大小上限");
            memory.Write(buffer, 0, read);
        }
        return memory.ToArray();
    }

    private static string? SelectImagePath(JsonElement array)
    {
        var candidates = new List<(int Priority, string FilePath)>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var filePath = GetString(item, "filePath");
            if (string.IsNullOrWhiteSpace(filePath)) continue;
            var language = GetString(item, "language");
            var priority = language switch
            {
                "zh" or "zh-CN" or "zh-TW" => 0,
                null => 1,
                "en" => 2,
                _ => 3,
            };
            candidates.Add((priority, filePath!));
        }
        return candidates.OrderBy(candidate => candidate.Priority).Select(candidate => candidate.FilePath).FirstOrDefault();
    }

    private static bool IsSnapshotTmdbBase(Uri baseUri, GatewayRuntimeSnapshot snapshot)
    {
        if (!Uri.TryCreate(GatewayEndpointResolver.TmdbBaseUrl(snapshot), UriKind.Absolute, out var snapshotUri))
        {
            return false;
        }
        return string.Equals(baseUri.Scheme, snapshotUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(baseUri.Host, snapshotUri.Host, StringComparison.OrdinalIgnoreCase) &&
               baseUri.Port == snapshotUri.Port &&
               string.Equals(
                   baseUri.AbsolutePath.TrimEnd('/'),
                   snapshotUri.AbsolutePath.TrimEnd('/'),
                   StringComparison.Ordinal);
    }

    private static void EnsureSameOrigin(HttpResponseMessage response, Uri? requestUri)
    {
        if (requestUri is null) return;
        var finalUri = response.RequestMessage?.RequestUri;
        if (finalUri is null) return;
        if (!finalUri.IsAbsoluteUri ||
            !string.Equals(finalUri.Scheme, requestUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(finalUri.Host, requestUri.Host, StringComparison.OrdinalIgnoreCase) ||
            finalUri.Port != requestUri.Port)
        {
            throw new TmdbApiException("TMDB Gateway 响应来源与请求不一致");
        }
    }

    private static bool IsLikelyChineseName(string? value) =>
        ContainsChinese(value) && !ContainsKana(value);

    private static bool ContainsChinese(string? value) =>
        !string.IsNullOrEmpty(value) && value.Any(ch => ch is >= '\u4E00' and <= '\u9FFF');

    private static bool ContainsKana(string? value) =>
        !string.IsNullOrEmpty(value) &&
        value.Any(ch => ch is >= '\u3040' and <= '\u30FF' or >= '\u31F0' and <= '\u31FF');

    private static string? GetString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String)
        {
            return null;
        }
        var value = property.GetString()?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static long? GetLong(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.Number)
        {
            return null;
        }
        return property.TryGetInt64(out var value) ? value : null;
    }

    private static int? GetInt(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.Number)
        {
            return null;
        }
        return property.TryGetInt32(out var value) ? value : null;
    }

    private static double? GetDouble(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.Number)
        {
            return null;
        }
        return property.TryGetDouble(out var value) && double.IsFinite(value) ? value : null;
    }

    private static TmdbApiException InvalidResponse() => new("TMDB Gateway 响应格式无效");

    private void EnsureUsable()
    {
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(TmdbGatewayClient));
    }

    private void DisposeOwnedClient()
    {
        if (Interlocked.Exchange(ref _ownedClientDisposed, 1) != 0) return;
        if (_ownsHttpClient) _httpClient.Dispose();
    }

    private sealed record TmdbErrorEnvelope(string? Code, string? RequestId, long? RetryAfterSeconds);
}
