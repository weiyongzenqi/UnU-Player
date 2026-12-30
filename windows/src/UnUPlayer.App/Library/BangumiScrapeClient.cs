using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using UnUPlayer.App.Network;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Library;

public sealed class BangumiApiException : Exception
{
    public int? StatusCode { get; }

    public BangumiApiException(string message, int? statusCode = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>
/// Bangumi 公开刮削 API 客户端：搜索动画条目（type=2）、读取条目详情、正片剧集与每日放送日历。
/// 使用禁自动重定向的 HttpClient、限流间隔、请求超时、4MiB 响应上限与严格 URL/字段校验；
/// 网络请求全部异步，不记录敏感查询内容；解析失败抛出固定中文错误。
/// </summary>
public sealed class BangumiScrapeClient : IBangumiScrapeApi, IDisposable
{
    public const string DefaultBaseUrl = "https://api.bgm.tv";
    public const int MaxKeywordChars = 100;
    public const int MaxSearchLimit = 20;
    public const int EpisodePageSize = 100;
    public const int MaxEpisodePages = 3;
    public const int SeasonPageSize = 100;
    public const int SeasonPageLimitCount = 4;
    private static readonly TimeSpan SeasonFetchTimeout = TimeSpan.FromSeconds(90);
    private const int MaxEpisodeTitleChars = 500;
    private const int MaxEpisodePlotChars = 2000;
    private const int MaxSubjectTitleChars = 500;
    private const int MaxSubjectSummaryChars = 4000;
    private const int MaxSubjectTagChars = 100;
    private const int MaxSubjectStudioChars = 200;
    private const int MaxSubjectDateChars = 32;
    private const long MaxResponseBytes = 4L * 1024 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultRequestInterval = TimeSpan.FromMilliseconds(275);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _baseUrl;
    private readonly GatewayRuntimeSnapshot? _gateway;
    private readonly BangumiEndpointConfig _endpoints;
    private readonly string _userAgent;
    private readonly int _requestIntervalMs;
    private readonly bool _useSharedGate;
    private readonly TimeSpan _seasonFetchTimeout;
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private long _nextRequestAtTicks;
    private int _inFlight;
    private int _ownedClientDisposed;
    private int _disposed;

    private static readonly SemaphoreSlim SharedRequestGate = new(1, 1);
    private static long SharedNextRequestAtTicks;

    private sealed record DefaultClientOptions(string BaseUrl, GatewayRuntimeSnapshot? Gateway, BangumiEndpointConfig Endpoints);

    private static DefaultClientOptions ResolveDefaultOptions()
    {
        var endpoints = BangumiEndpointPolicy.ResolveCurrent(out var gateway);
        return new DefaultClientOptions(
            endpoints.ApiBaseUrl,
            endpoints.IsGateway ? gateway : null,
            endpoints);
    }

    public BangumiScrapeClient() : this(ResolveDefaultOptions())
    {
    }

    private BangumiScrapeClient(DefaultClientOptions options)
        : this(null, options.BaseUrl, null, null, options.Gateway, options.Endpoints)
    {
    }

    public BangumiScrapeClient(
        HttpClient? httpClient,
        string baseUrl = DefaultBaseUrl,
        TimeSpan? minRequestInterval = null,
        TimeSpan? seasonFetchTimeout = null,
        GatewayRuntimeSnapshot? gateway = null,
        BangumiEndpointConfig? endpoints = null)
    {
        _gateway = gateway;
        _endpoints = endpoints ?? (gateway is not null ? BangumiEndpointPolicy.GatewayConfig(gateway) : BangumiEndpointConfig.Official);
        var effectiveBaseUrl = gateway is not null ? GatewayEndpointResolver.BangumiApiBaseUrl(gateway) : baseUrl;
        var normalizedBase = (effectiveBaseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (!Uri.TryCreate(normalizedBase, UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp) ||
            !string.IsNullOrEmpty(baseUri.UserInfo) ||
            !string.IsNullOrEmpty(baseUri.Query) ||
            !string.IsNullOrEmpty(baseUri.Fragment))
        {
            throw new ArgumentException("Bangumi 服务地址无效", nameof(baseUrl));
        }
        _baseUrl = normalizedBase;
        if (httpClient is null)
        {
            if (gateway is not null)
            {
                _httpClient = GatewayHttpTransport.CreateClient(gateway);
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
        _seasonFetchTimeout = seasonFetchTimeout is { } custom && custom > TimeSpan.Zero
            ? custom
            : SeasonFetchTimeout;
    }

    public async Task<IReadOnlyList<BangumiScrapeSubject>> SearchAsync(
        string? keyword,
        int limit = 10,
        CancellationToken ct = default)
    {
        EnsureUsable();
        var normalizedKeyword = (keyword ?? string.Empty).Trim();
        if (normalizedKeyword.Length == 0) return [];
        if (normalizedKeyword.Length > MaxKeywordChars) normalizedKeyword = normalizedKeyword[..MaxKeywordChars];
        var safeLimit = Math.Clamp(limit, 1, MaxSearchLimit);
        string pathAndQuery;
        string requestBody;
        if (_gateway is not null)
        {
            pathAndQuery = "/q";
            requestBody = JsonSerializer.Serialize(
                new GatewaySearchRequest
                {
                    K = normalizedKeyword,
                    Limit = safeLimit,
                    Offset = 0,
                    Sort = "match",
                },
                BangumiSearchJsonContext.Default.GatewaySearchRequest);
        }
        else
        {
            pathAndQuery = $"/v0/search/subjects?limit={safeLimit}&offset=0";
            requestBody = JsonSerializer.Serialize(
                new BangumiSearchRequest
                {
                    Keyword = normalizedKeyword,
                    Filter = new BangumiSearchFilter { Type = [2] },
                },
                BangumiSearchJsonContext.Default.BangumiSearchRequest);
        }
        var body = await SendAsync(
            HttpMethod.Post,
            pathAndQuery,
            requestBody,
            allowNotFound: false,
            ct).ConfigureAwait(false);
        if (body is null) return [];
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Array)
            {
                return [];
            }
            var result = new List<BangumiScrapeSubject>();
            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var type = GetInt(item, "type");
                if (type is not null && type != 2) continue;
                var subject = ParseSubject(item);
                if (subject is not null) result.Add(subject);
            }
            return result;
        }
        catch (JsonException ex)
        {
            throw new BangumiApiException("Bangumi 响应解析失败", inner: ex);
        }
    }

    public async Task<BangumiScrapeSubject?> GetSubjectAsync(long subjectId, CancellationToken ct = default)
    {
        EnsureUsable();
        if (subjectId <= 0) return null;
        var body = await SendAsync(
            HttpMethod.Get,
            _gateway is not null ? $"/s/{subjectId}" : $"/v0/subjects/{subjectId}",
            requestBody: null,
            allowNotFound: true,
            ct).ConfigureAwait(false);
        if (body is null) return null;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            var type = GetInt(document.RootElement, "type");
            if (type != 2) return null;
            return ParseSubject(document.RootElement);
        }
        catch (JsonException ex)
        {
            throw new BangumiApiException("Bangumi 响应解析失败", inner: ex);
        }
    }

    /// <summary>获取条目正片剧集列表（type=0、整数 sort，分页最多 3 页共 300 集）。</summary>
    public async Task<IReadOnlyList<BangumiScrapeEpisode>> GetEpisodesAsync(
        long subjectId,
        CancellationToken ct = default)
    {
        EnsureUsable();
        if (subjectId <= 0) return [];
        var result = new List<BangumiScrapeEpisode>();
        var seenEpisodeIds = new HashSet<long>();
        for (var page = 0; page < MaxEpisodePages; page++)
        {
            var offset = page * EpisodePageSize;
            var body = await SendAsync(
                HttpMethod.Get,
                _gateway is not null
                    ? $"/e/{subjectId}?type=0&limit={EpisodePageSize}&offset={offset}"
                    : $"/v0/episodes?subject_id={subjectId}&type=0&limit={EpisodePageSize}&offset={offset}",
                requestBody: null,
                allowNotFound: false,
                ct).ConfigureAwait(false);
            if (body is null) break;
            int rawCount;
            List<BangumiScrapeEpisode> pageItems;
            try
            {
                (rawCount, pageItems) = ParseEpisodesPage(body, subjectId);
            }
            catch (JsonException ex)
            {
                throw new BangumiApiException("Bangumi 响应解析失败", inner: ex);
            }
            if (rawCount == 0) break;
            foreach (var item in pageItems)
            {
                if (seenEpisodeIds.Add(item.EpisodeId)) result.Add(item);
            }
            if (rawCount < EpisodePageSize) break;
        }
        return result;
    }

    private static (int RawCount, List<BangumiScrapeEpisode> Items) ParseEpisodesPage(
        byte[] body,
        long expectedSubjectId)
    {
        using var document = JsonDocument.Parse(body);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array)
        {
            throw new BangumiApiException("Bangumi 响应格式无效");
        }
        if (data.GetArrayLength() > EpisodePageSize)
        {
            throw new BangumiApiException("Bangumi 响应格式无效");
        }
        var rawCount = 0;
        var items = new List<BangumiScrapeEpisode>();
        foreach (var item in data.EnumerateArray())
        {
            rawCount++;
            if (item.ValueKind != JsonValueKind.Object) continue;
            var episodeId = GetLong(item, "id");
            if (episodeId is null or <= 0) continue;
            if (item.TryGetProperty("subject_id", out _) && GetLong(item, "subject_id") != expectedSubjectId)
            {
                continue;
            }
            if (GetDouble(item, "type") != 0d) continue;
            var sort = GetDouble(item, "sort");
            if (sort is not double sortValue || sortValue <= 0 || sortValue % 1 != 0 ||
                sortValue > int.MaxValue)
            {
                continue;
            }
            var episode = GetDouble(item, "ep");
            double? episodeNumber = episode is double epValue && epValue > 0 &&
                epValue % 1 == 0 && epValue <= int.MaxValue
                ? epValue
                : null;
            var title = SanitizeText(GetString(item, "name_cn"), MaxEpisodeTitleChars);
            if (title.Length == 0)
            {
                title = SanitizeText(GetString(item, "name"), MaxEpisodeTitleChars);
            }
            var airDate = SanitizeText(GetString(item, "airdate"), 32);
            var plot = SanitizeMultilineText(GetString(item, "desc"), MaxEpisodePlotChars);
            items.Add(new BangumiScrapeEpisode(
                episodeId.Value,
                sortValue,
                episodeNumber,
                title.Length > 0 ? title : null,
                airDate.Length > 0 ? airDate : null,
                plot.Length > 0 ? plot : null));
        }
        return (rawCount, items);
    }

    private static string SanitizeText(string? value, int maxChars)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var buffer = new char[maxChars];
        var count = 0;
        for (var i = 0; i < value.Length && count < maxChars; i++)
        {
            var ch = value[i];
            if (char.IsControl(ch)) continue;
            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1])) continue;
                if (count + 2 > maxChars) break;
                buffer[count++] = ch;
                buffer[count++] = value[++i];
                continue;
            }
            if (char.IsLowSurrogate(ch)) continue;
            buffer[count++] = ch;
        }
        return new string(buffer, 0, count).Trim();
    }

    private static string SanitizeMultilineText(string? value, int maxChars)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var builder = new StringBuilder(Math.Min(value.Length, maxChars));
        var lastWasCarriageReturn = false;
        for (var i = 0; i < value.Length && builder.Length < maxChars; i++)
        {
            var ch = value[i];
            if (ch == '\r')
            {
                builder.Append('\n');
                lastWasCarriageReturn = true;
                continue;
            }
            if (ch == '\n')
            {
                if (!lastWasCarriageReturn) builder.Append('\n');
                lastWasCarriageReturn = false;
                continue;
            }
            lastWasCarriageReturn = false;
            if (char.IsControl(ch)) continue;
            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1])) continue;
                if (builder.Length + 2 > maxChars) break;
                builder.Append(ch);
                builder.Append(value[++i]);
                continue;
            }
            if (char.IsLowSurrogate(ch)) continue;
            builder.Append(ch);
        }
        return builder.ToString().Trim();
    }

    /// <summary>获取每日放送日历原始 JSON（GET /calendar，公开接口）；响应大小/超时/限流与其他请求共用。</summary>
    public async Task<string> GetCalendarJsonAsync(CancellationToken ct = default)
    {
        EnsureUsable();
        var body = await SendAsync(
            HttpMethod.Get,
            _gateway is not null ? "/cal" : "/calendar",
            requestBody: null,
            allowNotFound: false,
            ct).ConfigureAwait(false);
        if (body is null || body.Length == 0) return string.Empty;
        var span = body.AsSpan();
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
        {
            span = span[3..];
        }
        return Encoding.UTF8.GetString(span);
    }

    // /bd 是客户端配置的网关扩展。直连 Bangumi 时仅使用官方日历。
    internal async Task<byte[]?> GetBroadcastDataAsync(int year, int quarterMonth, CancellationToken ct = default)
    {
        EnsureUsable();
        if (!Schedule.ScheduleSeason.IsValidQuarter(year, quarterMonth))
            throw new ArgumentOutOfRangeException(nameof(quarterMonth));
        if (_gateway is null) return null;
        return await SendAsync(HttpMethod.Get, FormattableString.Invariant($"/bd/{year}/{quarterMonth:D2}"),
            requestBody: null, allowNotFound: true, ct, TimeSpan.FromSeconds(6)).ConfigureAwait(false);
    }

    /// <summary>
    /// 获取历史季度条目（官方目录 GET /v0/subjects?type=2&amp;year&amp;month）：三个月并发，月内按需翻页，按月序合并去重，
    /// 每月最多 4 页 ×100 条；任意月达页数上限即标记 Truncated。与 Android 网关 /sn 返回的上游字段同构；
    /// 抓取层仅保留 type=2、合法 id 与非空标题条目，nsfw 与首播日期有效性由 ScheduleSeason.BuildEntries 统一剔除。
    /// </summary>
    public async Task<BangumiSeasonFetchResult> GetSeasonSubjectsAsync(
        int year,
        int quarterMonth,
        CancellationToken ct = default)
    {
        EnsureUsable();
        if (year is < 2000 or > 2100)
        {
            throw new ArgumentException("非法季度年份", nameof(year));
        }
        if (quarterMonth is not (1 or 4 or 7 or 10))
        {
            throw new ArgumentException("非法季度月份", nameof(quarterMonth));
        }
        var subjects = new List<BangumiScrapeSubject>();
        var seen = new HashSet<long>();
        var truncated = false;
        using var seasonCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        seasonCts.CancelAfter(_seasonFetchTimeout);
        try
        {
            if (_gateway is not null)
            {
                var body = await SendAsync(
                    HttpMethod.Get,
                    $"/sn/{year}/{quarterMonth}",
                    requestBody: null,
                    allowNotFound: false,
                    seasonCts.Token,
                    _seasonFetchTimeout).ConfigureAwait(false);
                if (body is null || body.Length == 0) throw new BangumiApiException("Bangumi 响应解析失败");
                try
                {
                    using var document = JsonDocument.Parse(body);
                    if (document.RootElement.ValueKind != JsonValueKind.Object ||
                        !document.RootElement.TryGetProperty("data", out var data) ||
                        data.ValueKind != JsonValueKind.Array)
                    {
                        throw new BangumiApiException("Bangumi 响应解析失败");
                    }
                    var gatewayTruncated = document.RootElement.TryGetProperty("truncated", out var truncatedElement) &&
                                           truncatedElement.ValueKind == JsonValueKind.True;
                    foreach (var item in data.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        var type = GetInt(item, "type");
                        if (type is not null && type != 2) continue;
                        var subject = ParseSubject(item);
                        if (subject is null || subject.SubjectId <= 0) continue;
                        if (!seen.Add(subject.SubjectId)) continue;
                        subjects.Add(subject);
                    }
                    return new BangumiSeasonFetchResult(subjects, gatewayTruncated);
                }
                catch (JsonException ex)
                {
                    throw new BangumiApiException("Bangumi 响应解析失败", inner: ex);
                }
            }
            // 保留共享请求间隔及 Retry-After。每月仅在上页满额时取下一页，任一月失败取消其余请求。
            var months = await Task.WhenAll(Enumerable.Range(quarterMonth, 3).Select(FetchMonthAsync))
                .ConfigureAwait(false);
            seasonCts.Token.ThrowIfCancellationRequested();
            foreach (var month in months)
            {
                truncated |= month.Truncated;
                foreach (var subject in month.Subjects)
                    if (seen.Add(subject.SubjectId)) subjects.Add(subject);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BangumiApiException("Bangumi 请求超时");
        }
        return new BangumiSeasonFetchResult(subjects, truncated);

        async Task<BangumiSeasonFetchResult> FetchMonthAsync(int month)
        {
            var entries = new List<BangumiScrapeSubject>();
            try
            {
                for (var page = 0; page < SeasonPageLimitCount; page++)
                {
                    seasonCts.Token.ThrowIfCancellationRequested();
                    var body = (await SendAsync(
                        HttpMethod.Get,
                        $"/v0/subjects?type=2&year={year}&month={month}&limit={SeasonPageSize}&offset={page * SeasonPageSize}",
                        requestBody: null,
                        allowNotFound: false,
                        seasonCts.Token).ConfigureAwait(false))!;
                    // allowNotFound=false 时 SendAsync 不会返回 null；空响应体在解析前显式拒绝。
                    if (body.Length == 0) throw new BangumiApiException("Bangumi 响应解析失败");
                    int pageCount;
                    try
                    {
                        using var document = JsonDocument.Parse(body);
                        if (document.RootElement.ValueKind != JsonValueKind.Object ||
                            !document.RootElement.TryGetProperty("data", out var data) ||
                            data.ValueKind != JsonValueKind.Array ||
                            data.GetArrayLength() > SeasonPageSize)
                        {
                            throw new BangumiApiException("Bangumi 响应解析失败");
                        }
                        pageCount = 0;
                        foreach (var item in data.EnumerateArray())
                        {
                            pageCount++;
                            if (item.ValueKind != JsonValueKind.Object) continue;
                            var type = GetInt(item, "type");
                            if (type is not null && type != 2) continue;
                            var subject = ParseSubject(item);
                            if (subject is null || subject.SubjectId <= 0) continue;
                            entries.Add(subject);
                        }
                    }
                    catch (JsonException ex)
                    {
                        throw new BangumiApiException("Bangumi 响应解析失败", inner: ex);
                    }
                    if (pageCount < SeasonPageSize) return new BangumiSeasonFetchResult(entries, false);
                }
                return new BangumiSeasonFetchResult(entries, true);
            }
            catch
            {
                await seasonCts.CancelAsync().ConfigureAwait(false);
                throw;
            }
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

    private async Task<byte[]?> SendAsync(
        HttpMethod method,
        string pathAndQuery,
        string? requestBody,
        bool allowNotFound,
        CancellationToken ct,
        TimeSpan? requestTimeout = null)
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
            timeoutCts.CancelAfter(requestTimeout ?? RequestTimeout);
            using var request = new HttpRequestMessage(method, _baseUrl + pathAndQuery);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
            if (_gateway is not null)
            {
                GatewayRequestAuth.Apply(request, _gateway);
            }
            if (requestBody is not null)
            {
                request.Content = new StringContent(requestBody, Encoding.UTF8, "application/json");
            }
            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests || response.Headers.RetryAfter is not null)
            {
                RecordRateLimit(response);
            }
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                throw new BangumiApiException(
                    $"Bangumi 请求失败: HTTP {(int)response.StatusCode}",
                    (int)response.StatusCode);
            }
            if (response.Content.Headers.ContentLength is long length && length > MaxResponseBytes)
            {
                throw new BangumiApiException("Bangumi 响应过大");
            }
            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            return await ReadLimitedAsync(stream, MaxResponseBytes, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(BangumiScrapeClient));
        }
        catch (OperationCanceledException)
        {
            throw new BangumiApiException("Bangumi 请求超时");
        }
        catch (HttpRequestException ex)
        {
            throw new BangumiApiException("Bangumi 网络请求失败", inner: ex);
        }
        catch (IOException ex)
        {
            throw new BangumiApiException("Bangumi 网络请求失败", inner: ex);
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(BangumiScrapeClient));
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

    private static async Task<byte[]> ReadLimitedAsync(Stream stream, long maxBytes, CancellationToken ct)
    {
        using var memory = new MemoryStream();
        var buffer = new byte[16 * 1024];
        long total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read <= 0) break;
            total += read;
            if (total > maxBytes) throw new BangumiApiException("Bangumi 响应过大");
            memory.Write(buffer, 0, read);
        }
        return memory.ToArray();
    }

    private BangumiScrapeSubject? ParseSubject(JsonElement element)
    {
        var id = GetLong(element, "id");
        if (id is null or <= 0) return null;
        var name = SanitizeText(GetString(element, "name"), MaxSubjectTitleChars);
        var nameCn = SanitizeText(GetString(element, "name_cn"), MaxSubjectTitleChars);
        var title = nameCn.Length > 0 ? nameCn : name;
        if (title.Length == 0) return null;
        var originalTitle = nameCn.Length > 0 && name.Length > 0 &&
            !string.Equals(name, nameCn, StringComparison.Ordinal)
            ? name
            : null;
        var dateRaw = SanitizeText(GetString(element, "date"), MaxSubjectDateChars);
        string? date = dateRaw.Length > 0 ? dateRaw : null;
        var summaryRaw = SanitizeMultilineText(GetString(element, "summary"), MaxSubjectSummaryChars);
        string? summary = summaryRaw.Length > 0 ? summaryRaw : null;
        double? rating = null;
        int? rank = null;
        if (element.TryGetProperty("rating", out var ratingElement) &&
            ratingElement.ValueKind == JsonValueKind.Object)
        {
            var score = GetDouble(ratingElement, "score");
            if (score is > 0) rating = score;
            var rankValue = GetInt(ratingElement, "rank");
            if (rankValue is > 0) rank = rankValue;
        }
        if (rank is null)
        {
            var topLevelRank = GetInt(element, "rank");
            if (topLevelRank is > 0) rank = topLevelRank;
        }
        int? watchingCount = null;
        if (element.TryGetProperty("collection", out var collection) &&
            collection.ValueKind == JsonValueKind.Object)
        {
            var doing = GetInt(collection, "doing");
            if (doing is > 0) watchingCount = doing;
        }
        string? posterUrl = null;
        if (element.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Object)
        {
            var candidate = GetString(images, "large");
            if (string.IsNullOrWhiteSpace(candidate)) candidate = GetString(images, "common");
            if (_gateway is not null || _endpoints.Preset == BangumiSourcePreset.Custom)
            {
                candidate = BangumiEndpointPolicy.MapImageUrl(
                    candidate, _endpoints, _gateway ?? GatewayConnectionPolicy.Snapshot);
            }
            posterUrl = NormalizePosterUrl(candidate);
        }
        int? episodeCount = null;
        var totalEpisodes = GetInt(element, "total_episodes");
        if (totalEpisodes is > 0) episodeCount = totalEpisodes;
        else
        {
            var eps = GetInt(element, "eps");
            if (eps is > 0) episodeCount = eps;
        }
        var tags = new List<string>();
        if (element.TryGetProperty("tags", out var tagsElement) && tagsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var tag in tagsElement.EnumerateArray())
            {
                if (tag.ValueKind != JsonValueKind.Object) continue;
                var tagName = SanitizeText(GetString(tag, "name"), MaxSubjectTagChars);
                if (tagName.Length == 0) continue;
                if (!tags.Contains(tagName, StringComparer.Ordinal)) tags.Add(tagName);
                if (tags.Count >= 32) break;
            }
        }
        var studios = new List<string>();
        if (element.TryGetProperty("infobox", out var infobox) && infobox.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in infobox.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var key = GetString(item, "key");
                if (key is null || !key.Contains("制作", StringComparison.Ordinal)) continue;
                if (!item.TryGetProperty("value", out var value)) continue;
                foreach (var rawStudio in ExtractStudioValues(value))
                {
                    var studio = SanitizeText(rawStudio, MaxSubjectStudioChars);
                    if (studio.Length == 0) continue;
                    if (!studios.Contains(studio, StringComparer.Ordinal)) studios.Add(studio);
                    if (studios.Count >= 16) break;
                }
                if (studios.Count >= 16) break;
            }
        }
        var platformRaw = SanitizeText(GetString(element, "platform"), 32);
        var platform = platformRaw.Length > 0 ? platformRaw : null;
        var isNsfw = GetBool(element, "nsfw") ?? false;
        return new BangumiScrapeSubject(
            id.Value,
            title,
            originalTitle,
            date,
            summary,
            rating,
            posterUrl,
            episodeCount,
            tags,
            studios,
            rank,
            watchingCount,
            platform,
            isNsfw);
    }

    private static IEnumerable<string> ExtractStudioValues(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()?.Trim();
            if (!string.IsNullOrEmpty(text)) yield return text!;
            yield break;
        }
        if (value.ValueKind != JsonValueKind.Array) yield break;
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var text = item.GetString()?.Trim();
                if (!string.IsNullOrEmpty(text)) yield return text!;
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                var text = GetString(item, "v");
                if (!string.IsNullOrEmpty(text)) yield return text!;
            }
        }
    }

    private static string? NormalizePosterUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)) return null;
        if ((uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return null;
        }
        return uri.AbsoluteUri;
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

    private static bool? GetBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) &&
        property.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? property.GetBoolean()
            : null;

    private void RecordRateLimit(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        TimeSpan? delay = retryAfter?.Delta;
        if (delay is null && retryAfter?.Date is { } date)
        {
            delay = date - DateTimeOffset.UtcNow;
        }
        var seconds = Math.Clamp(delay?.TotalSeconds ?? 30, 1, 60);
        ExtendNextRequestAt(Environment.TickCount64 + (long)(seconds * 1000));
    }

    private void EnsureUsable()
    {
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(BangumiScrapeClient));
    }
}

internal sealed class GatewaySearchRequest
{
    public string K { get; set; } = string.Empty;
    public int Limit { get; set; }
    public int Offset { get; set; }
    public string Sort { get; set; } = "match";
}

internal sealed class BangumiSearchRequest
{
    public string Keyword { get; set; } = string.Empty;
    public BangumiSearchFilter Filter { get; set; } = new();
}

internal sealed class BangumiSearchFilter
{
    public int[] Type { get; set; } = [2];
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(BangumiSearchRequest))]
[JsonSerializable(typeof(GatewaySearchRequest))]
internal partial class BangumiSearchJsonContext : JsonSerializerContext
{
}
