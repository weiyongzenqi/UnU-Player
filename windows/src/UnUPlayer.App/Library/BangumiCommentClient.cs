using System.Net;
using System.Net.Http;
using System.Text.Json;
using UnUPlayer.App.Network;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Library;

public interface IBangumiCommentApi
{
    Task<BangumiSubjectCommentPage> GetSubjectCommentsAsync(
        long subjectId,
        int limit = BangumiCommentClient.DefaultPageSize,
        int offset = 0,
        CancellationToken ct = default);

    Task<BangumiTopicPage> GetSubjectTopicsAsync(
        long subjectId,
        int limit = BangumiCommentClient.DefaultTopicPageSize,
        int offset = 0,
        CancellationToken ct = default);

    Task<BangumiTopicDetail> GetTopicDetailAsync(
        long topicId,
        CancellationToken ct = default);

    Task<BangumiReviewPage> GetSubjectReviewsAsync(
        long subjectId,
        int limit = BangumiCommentClient.DefaultReviewPageSize,
        int offset = 0,
        CancellationToken ct = default);

    Task<BangumiReviewDetail> GetReviewDetailAsync(
        long blogId,
        CancellationToken ct = default);

    Task<IReadOnlyList<BangumiEpisodeCommentThread>> GetEpisodeCommentsAsync(
        long episodeId,
        CancellationToken ct = default);
}

/// <summary>
/// Bangumi Next 公开条目社区客户端：读取条目评论/讨论版分页、讨论详情、长评的分页与详情以及单集评论。
/// 使用禁自动重定向 HttpClient、请求限流、15s 超时、分接口响应上限与严格字段归一化；不记录内容或查询参数。
/// </summary>
public sealed class BangumiCommentClient : IBangumiCommentApi, IDisposable
{
    public const string DefaultBaseUrl = "https://next.bgm.tv/p1";
    public const int DefaultPageSize = 20;
    public const int MaxPageSize = 50;
    public const int DefaultTopicPageSize = 20;
    public const int MaxTopicPageSize = 50;
    public const int DefaultReviewPageSize = 20;
    public const int MaxReviewPageSize = 50;
    public const long MaxResponseBytes = 1L * 1024 * 1024;
    public const long MaxTopicDetailResponseBytes = 4L * 1024 * 1024;
    public const long MaxReviewDetailResponseBytes = 4L * 1024 * 1024;
    public const long MaxEpisodeCommentsResponseBytes = 4L * 1024 * 1024;
    private const int MaxAuthorNameChars = 80;
    private const int MaxAuthorSignatureChars = 280;
    private const int MaxTopicTitleChars = 200;
    private const int MaxReviewTitleChars = 200;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultRequestInterval = TimeSpan.FromMilliseconds(275);
    private static readonly SemaphoreSlim SharedRequestGate = new(1, 1);
    private static long SharedNextRequestAtTicks;

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _baseUrl;
    private readonly GatewayRuntimeSnapshot? _gateway;
    private readonly BangumiEndpointConfig _endpoints;
    private readonly string _userAgent;
    private readonly int _requestIntervalMs;
    private readonly TimeSpan _requestTimeout;
    private readonly bool _useSharedGate;
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private long _nextRequestAtTicks;
    private int _inFlight;
    private int _ownedClientDisposed;
    private int _disposed;

    private sealed record DefaultClientOptions(string BaseUrl, GatewayRuntimeSnapshot? Gateway, BangumiEndpointConfig Endpoints);

    private static DefaultClientOptions ResolveDefaultOptions()
    {
        var endpoints = BangumiEndpointPolicy.ResolveCurrent(out var gateway);
        return new DefaultClientOptions(
            endpoints.NextApiBaseUrl,
            endpoints.IsGateway ? gateway : null,
            endpoints);
    }

    public BangumiCommentClient() : this(ResolveDefaultOptions())
    {
    }

    private BangumiCommentClient(DefaultClientOptions options)
        : this(null, options.BaseUrl, null, null, options.Gateway, options.Endpoints)
    {
    }

    public BangumiCommentClient(
        HttpClient? httpClient,
        string baseUrl = DefaultBaseUrl,
        TimeSpan? minRequestInterval = null,
        TimeSpan? requestTimeout = null,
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
            throw new ArgumentException("Bangumi 评论服务地址无效", nameof(baseUrl));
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
        var timeout = requestTimeout ?? RequestTimeout;
        _requestTimeout = TimeSpan.FromMilliseconds(Math.Clamp(timeout.TotalMilliseconds, 1, 120_000));
    }

    public async Task<BangumiSubjectCommentPage> GetSubjectCommentsAsync(
        long subjectId,
        int limit = DefaultPageSize,
        int offset = 0,
        CancellationToken ct = default)
    {
        EnsureUsable();
        if (subjectId <= 0) throw new ArgumentOutOfRangeException(nameof(subjectId));
        var safeLimit = Math.Clamp(limit, 1, MaxPageSize);
        var safeOffset = Math.Max(0, offset);
        var body = await SendAsync(
            _gateway is not null
                ? $"/c/{subjectId}?limit={safeLimit}&offset={safeOffset}"
                : $"/subjects/{subjectId}/comments?limit={safeLimit}&offset={safeOffset}",
            MaxResponseBytes,
            ct).ConfigureAwait(false);
        try
        {
            return ParsePage(body, safeOffset, safeLimit);
        }
        catch (JsonException ex)
        {
            throw new BangumiCommentApiException("Bangumi 评论响应解析失败", inner: ex);
        }
    }

    public async Task<BangumiTopicPage> GetSubjectTopicsAsync(
        long subjectId,
        int limit = DefaultTopicPageSize,
        int offset = 0,
        CancellationToken ct = default)
    {
        EnsureUsable();
        if (subjectId <= 0) throw new ArgumentOutOfRangeException(nameof(subjectId));
        var safeLimit = Math.Clamp(limit, 1, MaxTopicPageSize);
        var safeOffset = Math.Max(0, offset);
        var body = await SendAsync(
            _gateway is not null
                ? $"/t/{subjectId}?limit={safeLimit}&offset={safeOffset}"
                : $"/subjects/{subjectId}/topics?limit={safeLimit}&offset={safeOffset}",
            MaxResponseBytes,
            ct).ConfigureAwait(false);
        try
        {
            return ParseTopicPage(body, safeOffset, safeLimit);
        }
        catch (JsonException ex)
        {
            throw new BangumiCommentApiException("Bangumi 讨论版响应解析失败", inner: ex);
        }
    }

    public async Task<BangumiTopicDetail> GetTopicDetailAsync(long topicId, CancellationToken ct = default)
    {
        EnsureUsable();
        if (topicId <= 0) throw new ArgumentOutOfRangeException(nameof(topicId));
        var body = await SendAsync(
            _gateway is not null ? $"/d/{topicId}" : $"/subjects/-/topics/{topicId}",
            MaxTopicDetailResponseBytes,
            ct).ConfigureAwait(false);
        try
        {
            return ParseTopicDetail(body, topicId);
        }
        catch (JsonException ex)
        {
            throw new BangumiCommentApiException("Bangumi 讨论详情响应解析失败", inner: ex);
        }
    }

    public async Task<BangumiReviewPage> GetSubjectReviewsAsync(
        long subjectId,
        int limit = DefaultReviewPageSize,
        int offset = 0,
        CancellationToken ct = default)
    {
        EnsureUsable();
        if (subjectId <= 0) throw new ArgumentOutOfRangeException(nameof(subjectId));
        var safeLimit = Math.Clamp(limit, 1, MaxReviewPageSize);
        var safeOffset = Math.Max(0, offset);
        var body = await SendAsync(
            _gateway is not null
                ? $"/rv/{subjectId}?limit={safeLimit}&offset={safeOffset}"
                : $"/subjects/{subjectId}/reviews?limit={safeLimit}&offset={safeOffset}",
            MaxResponseBytes,
            ct).ConfigureAwait(false);
        try
        {
            return ParseReviewPage(body, safeOffset, safeLimit);
        }
        catch (JsonException ex)
        {
            throw new BangumiCommentApiException("Bangumi 长评响应解析失败", inner: ex);
        }
    }

    public async Task<BangumiReviewDetail> GetReviewDetailAsync(long blogId, CancellationToken ct = default)
    {
        EnsureUsable();
        if (blogId <= 0) throw new ArgumentOutOfRangeException(nameof(blogId));
        var blogBody = await SendAsync(
            _gateway is not null ? $"/rd/{blogId}" : $"/blogs/{blogId}",
            MaxReviewDetailResponseBytes,
            ct).ConfigureAwait(false);
        (string Title, BangumiTopicReply MainPost) blog;
        try
        {
            blog = ParseReviewBlog(blogBody, blogId);
        }
        catch (JsonException ex)
        {
            throw new BangumiCommentApiException("Bangumi 长评详情响应解析失败", inner: ex);
        }
        var commentsBody = await SendAsync(
            _gateway is not null ? $"/rdc/{blogId}" : $"/blogs/{blogId}/comments",
            MaxReviewDetailResponseBytes,
            ct).ConfigureAwait(false);
        try
        {
            var replies = ParseReviewReplies(commentsBody, blogId);
            return new BangumiReviewDetail(blogId, blog.Title, blog.MainPost, replies);
        }
        catch (JsonException ex)
        {
            throw new BangumiCommentApiException("Bangumi 长评回帖响应解析失败", inner: ex);
        }
    }

    public async Task<IReadOnlyList<BangumiEpisodeCommentThread>> GetEpisodeCommentsAsync(
        long episodeId,
        CancellationToken ct = default)
    {
        EnsureUsable();
        if (episodeId <= 0) throw new ArgumentOutOfRangeException(nameof(episodeId));
        var body = await SendAsync(
            _gateway is not null ? $"/ec/{episodeId}" : $"/episodes/{episodeId}/comments",
            MaxEpisodeCommentsResponseBytes,
            ct).ConfigureAwait(false);
        try
        {
            return ParseEpisodeComments(body, episodeId);
        }
        catch (JsonException ex)
        {
            throw new BangumiCommentApiException("Bangumi 单集评论响应解析失败", inner: ex);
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

    private void EnsureUsable()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(BangumiCommentClient));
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
            timeoutCts.CancelAfter(_requestTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, _baseUrl + pathAndQuery);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
            if (_gateway is not null)
            {
                GatewayRequestAuth.Apply(request, _gateway);
            }
            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests || response.Headers.RetryAfter is not null)
            {
                RecordRateLimit(response);
            }
            if (!response.IsSuccessStatusCode)
            {
                throw new BangumiCommentApiException(
                    $"Bangumi 请求失败: HTTP {(int)response.StatusCode}",
                    (int)response.StatusCode);
            }
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (!string.IsNullOrWhiteSpace(mediaType) &&
                !mediaType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
            {
                throw new BangumiCommentApiException("Bangumi 返回了非 JSON 内容", (int)response.StatusCode);
            }
            if (response.Content.Headers.ContentLength is long length && length > maxResponseBytes)
            {
                throw new BangumiCommentApiException("Bangumi 响应过大", (int)response.StatusCode);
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
            throw new ObjectDisposedException(nameof(BangumiCommentClient));
        }
        catch (OperationCanceledException)
        {
            throw new BangumiCommentApiException("Bangumi 请求超时");
        }
        catch (HttpRequestException ex)
        {
            throw new BangumiCommentApiException("Bangumi 网络请求失败", inner: ex);
        }
        catch (IOException ex)
        {
            throw new BangumiCommentApiException("Bangumi 网络请求失败", inner: ex);
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(BangumiCommentClient));
        }
        finally
        {
            if (Interlocked.Decrement(ref _inFlight) == 0 && Volatile.Read(ref _disposed) != 0)
            {
                DisposeOwnedClient();
            }
        }
    }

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
            if (total > maxBytes) throw new BangumiCommentApiException("Bangumi 响应过大");
            memory.Write(buffer, 0, read);
        }
        return memory.ToArray();
    }

    private BangumiSubjectCommentPage ParsePage(byte[] body, int offset, int limit)
    {
        using var document = JsonDocument.Parse(body);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array ||
            data.GetArrayLength() > MaxPageSize)
        {
            throw InvalidResponse();
        }
        var totalValue = GetLong(document.RootElement, "total");
        if (totalValue is null or < 0 or > int.MaxValue)
        {
            throw InvalidResponse();
        }
        var comments = new List<BangumiSubjectComment>();
        var seenIds = new HashSet<long>();
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var id = GetLong(item, "id");
            if (id is null or <= 0) continue;
            var rawContent = GetString(item, "comment");
            var content = BangumiCommentText.Normalize(rawContent);
            if (content.Length == 0) continue;
            if (!seenIds.Add(id.Value)) continue;
            var author = ParseAuthor(item);
            var rate = GetIntInRange(item, "rate", 1, 10);
            var collectType = GetIntInRange(item, "type", 1, 5);
            var updatedAt = GetLong(item, "updatedAt") ?? GetLong(item, "updated_at") ?? 0;
            if (updatedAt < 0) updatedAt = 0;
            comments.Add(new BangumiSubjectComment(
                id.Value,
                author,
                rate,
                collectType,
                updatedAt,
                content,
                ParseRichContent(rawContent, content)));
        }
        return new BangumiSubjectCommentPage(comments, (int)totalValue.Value, offset, limit);
    }

    private BangumiCommentAuthor ParseAuthor(JsonElement item)
    {
        if (!TryGetObject(item, "user", out var user) &&
            !TryGetObject(item, "creator", out user))
        {
            return new BangumiCommentAuthor(0, string.Empty, string.Empty, null);
        }
        return ParseAuthorObject(user, 0);
    }

    private BangumiCommentAuthor ParseAuthorObject(JsonElement user, long fallbackId)
    {
        var id = GetLong(user, "id") ?? 0;
        if (id <= 0) id = fallbackId;
        if (id < 0) id = 0;
        var username = SanitizeLine(GetString(user, "username"), MaxAuthorNameChars);
        var nickname = SanitizeLine(GetString(user, "nickname"), MaxAuthorNameChars);
        var signatureRaw = SanitizeLine(GetString(user, "sign"), MaxAuthorSignatureChars);
        string? avatarUrl = null;
        if (TryGetObject(user, "avatar", out var avatar))
        {
            var small = GetString(avatar, "small");
            var medium = GetString(avatar, "medium");
            var large = GetString(avatar, "large");
            if (_gateway is not null || _endpoints.Preset == BangumiSourcePreset.Custom)
            {
                var snapshot = _gateway ?? GatewayConnectionPolicy.Snapshot;
                small = BangumiEndpointPolicy.MapImageUrl(small, _endpoints, snapshot);
                medium = BangumiEndpointPolicy.MapImageUrl(medium, _endpoints, snapshot);
                large = BangumiEndpointPolicy.MapImageUrl(large, _endpoints, snapshot);
            }
            avatarUrl = BangumiAvatarPolicy.SelectAvatarUrl(
                small,
                medium,
                large,
                _gateway ?? GatewayConnectionPolicy.Snapshot,
                _endpoints);
        }
        return new BangumiCommentAuthor(
            id,
            username,
            nickname,
            signatureRaw.Length > 0 ? signatureRaw : null,
            avatarUrl);
    }

    private BangumiTopicPage ParseTopicPage(byte[] body, int offset, int limit)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array ||
            data.GetArrayLength() > MaxTopicPageSize)
        {
            throw InvalidResponse();
        }
        var totalValue = GetLong(root, "total");
        if (totalValue is null or < 0 or > int.MaxValue)
        {
            throw InvalidResponse();
        }
        var topics = new List<BangumiTopic>();
        var seenIds = new HashSet<long>();
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var idRead = ReadLong(item, "id");
            if (idRead.State != JsonLongState.Valid || idRead.Value <= 0) continue;
            var stateRead = ReadLong(item, "state");
            if (stateRead.State == JsonLongState.Invalid) continue;
            var displayRead = ReadLong(item, "display");
            if (displayRead.State == JsonLongState.Invalid) continue;
            var state = stateRead.State == JsonLongState.Valid ? stateRead.Value : 0;
            var display = displayRead.State == JsonLongState.Valid ? displayRead.Value : 1;
            if (state != 0 || display != 1) continue;
            var title = SanitizeLine(GetString(item, "title"), MaxTopicTitleChars);
            if (title.Length == 0 || !seenIds.Add(idRead.Value)) continue;
            var creatorIdRead = ReadLong(item, "creatorID", "creator_id");
            var creatorId = creatorIdRead.State == JsonLongState.Valid ? creatorIdRead.Value : 0;
            if (creatorId < 0) creatorId = 0;
            var author = TryGetObject(item, "creator", out var creator)
                ? ParseAuthorObject(creator, creatorId)
                : new BangumiCommentAuthor(creatorId, string.Empty, string.Empty, null);
            var replyCountRead = ReadLong(item, "replyCount", "reply_count");
            var replyCountValue = replyCountRead.State == JsonLongState.Valid ? replyCountRead.Value : 0;
            var replyCount = replyCountValue >= int.MaxValue
                ? int.MaxValue
                : (replyCountValue <= 0 ? 0 : (int)replyCountValue);
            var createdAtRead = ReadLong(item, "createdAt", "created_at");
            var updatedAtRead = ReadLong(item, "updatedAt", "updated_at");
            var createdAt = createdAtRead.State == JsonLongState.Valid ? createdAtRead.Value : 0;
            var updatedAt = updatedAtRead.State == JsonLongState.Valid ? updatedAtRead.Value : 0;
            topics.Add(new BangumiTopic(
                idRead.Value,
                title,
                author,
                replyCount,
                Math.Max(0, createdAt),
                Math.Max(0, updatedAt)));
        }
        return new BangumiTopicPage(topics, (int)totalValue.Value, offset, limit);
    }

    private BangumiTopicDetail ParseTopicDetail(byte[] body, long topicId)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("replies", out var repliesElement) ||
            repliesElement.ValueKind != JsonValueKind.Array ||
            repliesElement.GetArrayLength() == 0)
        {
            throw InvalidResponse();
        }
        var detailIdRead = ReadLong(root, "id");
        if (detailIdRead.State != JsonLongState.Valid || detailIdRead.Value <= 0)
        {
            throw InvalidResponse();
        }
        if (detailIdRead.Value != topicId)
        {
            throw new BangumiCommentApiException("Bangumi 讨论主题 ID 不一致");
        }
        var rootReplies = repliesElement.EnumerateArray().ToList();
        if (rootReplies[0].ValueKind != JsonValueKind.Object)
        {
            throw InvalidResponse();
        }
        var firstIdRead = ReadLong(rootReplies[0], "id");
        if (firstIdRead.State != JsonLongState.Valid || firstIdRead.Value <= 0)
        {
            throw InvalidResponse();
        }
        var mainId = firstIdRead.Value;
        JsonElement? detailCreator = TryGetObject(root, "creator", out var creatorElement)
            ? creatorElement
            : null;
        var flattened = FlattenReplies(
            rootReplies,
            mainId,
            topicId,
            mainId,
            detailCreator,
            "Bangumi 讨论主题回帖 mainID 不一致");
        if (flattened.Count == 0 || flattened[0].Reply.Id != mainId)
        {
            throw InvalidResponse();
        }
        var mapped = MapReplyRelations(flattened, mainId, mainId);
        return new BangumiTopicDetail(topicId, mapped[0], mapped.Skip(1).ToList());
    }

    private List<FlatTopicReply> FlattenReplies(
        IReadOnlyList<JsonElement> rootReplies,
        long rootParentId,
        long expectedOwnerId,
        long mainReplyId,
        JsonElement? detailCreator,
        string mainIdMismatchMessage)
    {
        var flattened = new List<FlatTopicReply>();
        var visited = new HashSet<long>();
        var stack = new Stack<(JsonElement Node, long ParentId)>();
        for (var index = rootReplies.Count - 1; index >= 0; index--)
        {
            stack.Push((rootReplies[index], rootParentId));
        }
        void PushNestedReplies(JsonElement node, long parentId)
        {
            if (node.ValueKind != JsonValueKind.Object) return;
            if (!node.TryGetProperty("replies", out var nested) ||
                nested.ValueKind != JsonValueKind.Array)
            {
                return;
            }
            var nestedItems = nested.EnumerateArray().ToList();
            for (var index = nestedItems.Count - 1; index >= 0; index--)
            {
                stack.Push((nestedItems[index], parentId));
            }
        }
        while (stack.Count > 0)
        {
            var (node, parentId) = stack.Pop();
            if (node.ValueKind != JsonValueKind.Object) continue;
            var mainIdRead = ReadLong(node, "mainID", "main_id");
            if (mainIdRead.State == JsonLongState.Invalid) throw InvalidResponse();
            if (mainIdRead.State == JsonLongState.Valid)
            {
                if (mainIdRead.Value < 0) throw InvalidResponse();
                if (mainIdRead.Value > 0 && mainIdRead.Value != expectedOwnerId)
                {
                    throw new BangumiCommentApiException(mainIdMismatchMessage);
                }
            }
            var idRead = ReadLong(node, "id");
            if (idRead.State != JsonLongState.Valid || idRead.Value <= 0)
            {
                PushNestedReplies(node, parentId);
                continue;
            }
            var id = idRead.Value;
            if (!visited.Add(id))
            {
                PushNestedReplies(node, id);
                continue;
            }
            var creatorIdRead = ReadLong(node, "creatorID", "creator_id");
            var creatorId = creatorIdRead.State == JsonLongState.Valid ? creatorIdRead.Value : 0;
            if (creatorId < 0) creatorId = 0;
            BangumiCommentAuthor author;
            if (TryGetObject(node, "user", out var user) ||
                TryGetObject(node, "creator", out user))
            {
                author = ParseAuthorObject(user, creatorId);
            }
            else if (mainReplyId > 0 && id == mainReplyId && detailCreator is { } detailCreatorValue)
            {
                author = ParseAuthorObject(detailCreatorValue, creatorId);
            }
            else
            {
                author = new BangumiCommentAuthor(creatorId, string.Empty, string.Empty, null);
            }
            var relatedRead = ReadLong(node, "relatedID", "related_id");
            var relatedRaw = relatedRead.State == JsonLongState.Valid ? relatedRead.Value : 0;
            var createdAtRead = ReadLong(node, "createdAt", "created_at");
            var createdAt = createdAtRead.State == JsonLongState.Valid ? createdAtRead.Value : 0;
            var rawContent = GetString(node, "content");
            var content = BangumiCommentText.Normalize(rawContent);
            flattened.Add(new FlatTopicReply(
                new BangumiTopicReply(
                    id,
                    author,
                    Math.Max(0, createdAt),
                    content,
                    relatedRaw,
                    null,
                    ParseRichContent(rawContent, content)),
                parentId));
            PushNestedReplies(node, id);
        }
        return flattened;
    }

    private static List<BangumiTopicReply> MapReplyRelations(
        IReadOnlyList<FlatTopicReply> flattened,
        long treeRootId,
        long rootTargetId)
    {
        var authorsById = new Dictionary<long, string>();
        foreach (var item in flattened)
        {
            authorsById.TryAdd(item.Reply.Id, item.Reply.Author.DisplayName);
        }
        // 同号评论存在时，数值相同的 relatedID 优先指向真实评论；仅当没有同号评论时才解释为主楼目标。
        var rootTargetIsReply = rootTargetId != treeRootId && authorsById.ContainsKey(rootTargetId);
        var candidateParentById = new Dictionary<long, long>(flattened.Count);
        foreach (var item in flattened)
        {
            var id = item.Reply.Id;
            if (id == treeRootId) continue;
            var rawOriginal = item.Reply.RelatedCommentId;
            var pointsToRoot = rawOriginal == rootTargetId && !rootTargetIsReply;
            var rawRelated = pointsToRoot ? treeRootId : rawOriginal;
            candidateParentById[id] = pointsToRoot ||
                (rawRelated > 0 &&
                    rawRelated != id &&
                    authorsById.ContainsKey(rawRelated))
                    ? rawRelated
                    : item.ParentId;
        }
        var reachState = new Dictionary<long, byte>(flattened.Count) { [treeRootId] = 2 };
        foreach (var item in flattened)
        {
            var start = item.Reply.Id;
            if (start == treeRootId || reachState.ContainsKey(start)) continue;
            var path = new List<long>();
            var current = start;
            var reachesMain = false;
            while (true)
            {
                if (current == treeRootId)
                {
                    reachesMain = true;
                    break;
                }
                if (reachState.TryGetValue(current, out var knownState))
                {
                    reachesMain = knownState == 2;
                    break;
                }
                reachState[current] = 1;
                path.Add(current);
                if (!candidateParentById.TryGetValue(current, out var next))
                {
                    reachesMain = false;
                    break;
                }
                current = next;
            }
            var finalState = (byte)(reachesMain ? 2 : 3);
            foreach (var nodeId in path) reachState[nodeId] = finalState;
        }
        var mapped = new List<BangumiTopicReply>(flattened.Count);
        foreach (var item in flattened)
        {
            var id = item.Reply.Id;
            if (id == treeRootId)
            {
                mapped.Add(item.Reply with
                {
                    RelatedCommentId = treeRootId,
                    ReplyToAuthorName = null,
                });
                continue;
            }
            var rawOriginal = item.Reply.RelatedCommentId;
            var pointsToRoot = rawOriginal == rootTargetId && !rootTargetIsReply;
            var rawRelated = pointsToRoot ? treeRootId : rawOriginal;
            var useRaw = (pointsToRoot ||
                (rawRelated > 0 &&
                    rawRelated != id &&
                    authorsById.ContainsKey(rawRelated))) &&
                reachState.TryGetValue(id, out var state) &&
                state == 2;
            var relatedId = useRaw ? rawRelated : item.ParentId;
            var replyTo = relatedId != treeRootId &&
                authorsById.TryGetValue(relatedId, out var replyToName)
                    ? replyToName
                    : null;
            mapped.Add(item.Reply with
            {
                RelatedCommentId = relatedId,
                ReplyToAuthorName = replyTo,
            });
        }
        return mapped;
    }

    private BangumiReviewPage ParseReviewPage(byte[] body, int offset, int limit)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array ||
            data.GetArrayLength() > MaxReviewPageSize)
        {
            throw InvalidResponse();
        }
        var totalValue = GetLong(root, "total");
        if (totalValue is null or < 0 or > int.MaxValue)
        {
            throw InvalidResponse();
        }
        var reviews = new List<BangumiReview>();
        var seenIds = new HashSet<long>();
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var idRead = ReadLong(item, "id");
            if (idRead.State != JsonLongState.Valid || idRead.Value <= 0) continue;
            if (!TryGetObject(item, "entry", out var entry)) continue;
            var entryIdRead = ReadLong(entry, "id");
            if (entryIdRead.State != JsonLongState.Valid || entryIdRead.Value <= 0) continue;
            if (!seenIds.Add(idRead.Value)) continue;
            var title = SanitizeLine(GetString(entry, "title"), MaxReviewTitleChars);
            var summary = BangumiCommentText.Normalize(GetString(entry, "summary"));
            var author = TryGetObject(item, "user", out var user)
                ? ParseAuthorObject(user, 0)
                : new BangumiCommentAuthor(0, string.Empty, string.Empty, null);
            var replyCountRead = ReadLong(entry, "replies");
            var replyCountValue = replyCountRead.State == JsonLongState.Valid ? replyCountRead.Value : 0;
            var replyCount = replyCountValue >= int.MaxValue
                ? int.MaxValue
                : (replyCountValue <= 0 ? 0 : (int)replyCountValue);
            var createdRead = ReadLong(entry, "createdAt", "created_at");
            var createdAt = createdRead.State == JsonLongState.Valid ? createdRead.Value : 0;
            reviews.Add(new BangumiReview(
                idRead.Value,
                entryIdRead.Value,
                title,
                author,
                summary,
                replyCount,
                Math.Max(0, createdAt)));
        }
        return new BangumiReviewPage(reviews, (int)totalValue.Value, offset, limit);
    }

    private (string Title, BangumiTopicReply MainPost) ParseReviewBlog(byte[] body, long blogId)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw InvalidResponse();
        var idRead = ReadLong(root, "id");
        if (idRead.State != JsonLongState.Valid || idRead.Value <= 0) throw InvalidResponse();
        if (idRead.Value != blogId)
        {
            throw new BangumiCommentApiException("Bangumi 长评 ID 不一致");
        }
        var title = SanitizeLine(GetString(root, "title"), MaxReviewTitleChars);
        var rawContent = GetString(root, "content");
        var content = BangumiCommentText.Normalize(rawContent);
        var uidRead = ReadLong(root, "uid");
        var uid = uidRead.State == JsonLongState.Valid ? uidRead.Value : 0;
        if (uid < 0) uid = 0;
        var author = TryGetObject(root, "user", out var user)
            ? ParseAuthorObject(user, uid)
            : new BangumiCommentAuthor(uid, string.Empty, string.Empty, null);
        var createdRead = ReadLong(root, "createdAt", "created_at");
        var createdAt = createdRead.State == JsonLongState.Valid ? createdRead.Value : 0;
        var mainPost = new BangumiTopicReply(
            blogId,
            author,
            Math.Max(0, createdAt),
            content,
            blogId,
            null,
            ParseRichContent(rawContent, content));
        return (title, mainPost);
    }

    private List<BangumiTopicReply> ParseReviewReplies(byte[] body, long blogId)
    {
        using var document = JsonDocument.Parse(body);
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw InvalidResponse();
        var rootReplies = document.RootElement.EnumerateArray().ToList();
        var flattened = FlattenReplies(
            rootReplies,
            BangumiTopicTree.RootParentId,
            blogId,
            mainReplyId: 0,
            detailCreator: null,
            "Bangumi 长评回帖 mainID 不一致");
        return MapReplyRelations(flattened, BangumiTopicTree.RootParentId, blogId);
    }

    private static bool TryGetObject(JsonElement item, string name, out JsonElement value)
    {
        if (item.ValueKind == JsonValueKind.Object &&
            item.TryGetProperty(name, out var candidate) &&
            candidate.ValueKind == JsonValueKind.Object)
        {
            value = candidate;
            return true;
        }
        value = default;
        return false;
    }

    private static BangumiCommentApiException InvalidResponse() =>
        new("Bangumi 响应格式无效");

    private enum JsonLongState
    {
        Missing,
        Valid,
        Invalid,
    }

    private static (JsonLongState State, long Value) ReadLong(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
        {
            return (JsonLongState.Missing, 0);
        }
        return ReadLongValue(value);
    }

    private static (JsonLongState State, long Value) ReadLong(JsonElement element, string name, string alias)
    {
        if (element.ValueKind != JsonValueKind.Object) return (JsonLongState.Missing, 0);
        var primary = element.TryGetProperty(name, out var primaryElement)
            ? ReadLongValue(primaryElement)
            : (JsonLongState.Missing, 0);
        if (primary.State == JsonLongState.Valid) return primary;
        if (element.TryGetProperty(alias, out var aliasElement))
        {
            var secondary = ReadLongValue(aliasElement);
            if (secondary.State == JsonLongState.Valid) return secondary;
            if (secondary.State == JsonLongState.Invalid) return (JsonLongState.Invalid, 0);
        }
        return primary;
    }

    private static (JsonLongState State, long Value) ReadLongValue(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Number) return (JsonLongState.Invalid, 0);
        if (value.TryGetInt64(out var intValue)) return (JsonLongState.Valid, intValue);
        if (value.TryGetDecimal(out var decimalValue) &&
            decimalValue >= long.MinValue &&
            decimalValue <= long.MaxValue &&
            decimal.Truncate(decimalValue) == decimalValue)
        {
            return (JsonLongState.Valid, (long)decimalValue);
        }
        return (JsonLongState.Invalid, 0);
    }

    private static string? GetString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static long? GetLong(JsonElement element, string name)
    {
        var read = ReadLong(element, name);
        return read.State == JsonLongState.Valid ? read.Value : null;
    }

    private static int? GetIntInRange(JsonElement element, string name, int min, int max)
    {
        var value = GetLong(element, name);
        if (value is null || value < min || value > max) return null;
        return (int)value.Value;
    }

    private static string SanitizeLine(string? value, int maxChars)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var builder = new System.Text.StringBuilder(Math.Min(value.Length, maxChars));
        for (var index = 0; index < value.Length && builder.Length < maxChars; index++)
        {
            var ch = value[index];
            if (char.IsControl(ch)) continue;
            if (char.IsHighSurrogate(ch))
            {
                if (index + 1 >= value.Length || !char.IsLowSurrogate(value[index + 1])) continue;
                if (builder.Length + 2 > maxChars) break;
                builder.Append(ch);
                builder.Append(value[++index]);
                continue;
            }
            if (char.IsLowSurrogate(ch)) continue;
            builder.Append(ch);
        }
        return builder.ToString().Trim();
    }

    private readonly record struct FlatTopicReply(BangumiTopicReply Reply, long ParentId);

    private List<BangumiEpisodeCommentThread> ParseEpisodeComments(byte[] body, long episodeId)
    {
        using var document = JsonDocument.Parse(body);
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw InvalidResponse();
        var threads = new List<BangumiEpisodeCommentThread>();
        var seenThreadIds = new HashSet<long>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            RequireEpisodeOwner(item, episodeId, "Bangumi 单集评论 mainID 不一致");
            var parsedReplies = ParseEpisodeReplies(item, episodeId);
            var idRead = ReadLong(item, "id");
            if (idRead.State != JsonLongState.Valid || idRead.Value <= 0) continue;
            if (!seenThreadIds.Add(idRead.Value)) continue;
            var creatorIdRead = ReadLong(item, "creatorID", "creator_id");
            var creatorId = creatorIdRead.State == JsonLongState.Valid && creatorIdRead.Value > 0
                ? creatorIdRead.Value
                : 0;
            var author = ParseEpisodeAuthor(item, creatorId);
            var createdRead = ReadLong(item, "createdAt", "created_at");
            var createdAt = createdRead.State == JsonLongState.Valid ? Math.Max(0, createdRead.Value) : 0;
            var rawContent = GetString(item, "content");
            var content = BangumiCommentText.Normalize(rawContent);
            var authorsByCommentId = new Dictionary<long, string> { [idRead.Value] = author.DisplayName };
            foreach (var reply in parsedReplies)
            {
                authorsByCommentId[reply.Id] = reply.Author.DisplayName;
            }
            var replies = parsedReplies.Select(reply => new BangumiEpisodeCommentReply(
                reply.Id,
                reply.Author,
                reply.CreatedAtSeconds,
                reply.Content,
                reply.RelatedCommentId,
                reply.RelatedCommentId != idRead.Value &&
                    reply.RelatedCommentId != reply.Id &&
                    authorsByCommentId.TryGetValue(reply.RelatedCommentId, out var replyToName)
                        ? replyToName
                        : null,
                reply.RichContent)).ToList();
            threads.Add(new BangumiEpisodeCommentThread(
                idRead.Value,
                author,
                createdAt,
                content,
                replies,
                ParseEpisodeReactionCount(item),
                ParseRichContent(rawContent, content)));
        }
        return threads;
    }

    private List<EpisodeCommentReplyParts> ParseEpisodeReplies(JsonElement item, long episodeId)
    {
        var replies = new List<EpisodeCommentReplyParts>();
        if (!item.TryGetProperty("replies", out var nested) ||
            nested.ValueKind != JsonValueKind.Array)
        {
            return replies;
        }
        var seenReplyIds = new HashSet<long>();
        foreach (var reply in nested.EnumerateArray())
        {
            if (reply.ValueKind != JsonValueKind.Object) continue;
            RequireEpisodeOwner(reply, episodeId, "Bangumi 单集评论回帖 mainID 不一致");
            var idRead = ReadLong(reply, "id");
            if (idRead.State != JsonLongState.Valid || idRead.Value <= 0) continue;
            if (!seenReplyIds.Add(idRead.Value)) continue;
            var creatorIdRead = ReadLong(reply, "creatorID", "creator_id");
            var creatorId = creatorIdRead.State == JsonLongState.Valid && creatorIdRead.Value > 0
                ? creatorIdRead.Value
                : 0;
            var author = ParseEpisodeAuthor(reply, creatorId);
            var createdRead = ReadLong(reply, "createdAt", "created_at");
            var createdAt = createdRead.State == JsonLongState.Valid ? Math.Max(0, createdRead.Value) : 0;
            var relatedRead = ReadLong(reply, "relatedID", "related_id");
            var relatedId = relatedRead.State == JsonLongState.Valid && relatedRead.Value > 0
                ? relatedRead.Value
                : 0;
            var rawContent = GetString(reply, "content");
            var content = BangumiCommentText.Normalize(rawContent);
            replies.Add(new EpisodeCommentReplyParts(
                idRead.Value,
                author,
                createdAt,
                content,
                relatedId,
                ParseRichContent(rawContent, content)));
        }
        return replies;
    }

    private BangumiCommentAuthor ParseEpisodeAuthor(JsonElement item, long creatorId)
    {
        if (TryGetObject(item, "user", out var user) || TryGetObject(item, "creator", out user))
        {
            return ParseAuthorObject(user, creatorId);
        }
        return new BangumiCommentAuthor(creatorId, string.Empty, string.Empty, null);
    }

    private static void RequireEpisodeOwner(JsonElement item, long episodeId, string mismatchMessage)
    {
        var mainIdRead = ReadLong(item, "mainID", "main_id");
        if (mainIdRead.State != JsonLongState.Valid) throw InvalidResponse();
        if (mainIdRead.Value != episodeId) throw new BangumiCommentApiException(mismatchMessage);
    }

    private static int ParseEpisodeReactionCount(JsonElement item)
    {
        if (!item.TryGetProperty("reactions", out var reactions) ||
            reactions.ValueKind != JsonValueKind.Array)
        {
            return 0;
        }
        long total = 0;
        foreach (var reaction in reactions.EnumerateArray())
        {
            if (reaction.ValueKind != JsonValueKind.Object) continue;
            if (!reaction.TryGetProperty("users", out var users) ||
                users.ValueKind != JsonValueKind.Array)
            {
                continue;
            }
            total += users.GetArrayLength();
            if (total >= int.MaxValue) return int.MaxValue;
        }
        return (int)total;
    }

    private BangumiRichText? ParseRichContent(string? rawContent, string normalizedContent)
    {
        if (normalizedContent.Length == 0 || string.IsNullOrEmpty(rawContent)) return null;
        if (_gateway is null && _endpoints.Preset != BangumiSourcePreset.Custom)
            return BangumiBbCodeParser.Parse(rawContent);
        var snapshot = _gateway ?? GatewayConnectionPolicy.Snapshot;
        return BangumiBbCodeParser.Parse(
            rawContent,
            _endpoints.ImageBaseUrl,
            value => BangumiEndpointPolicy.MapImageUrl(value, _endpoints, snapshot));
    }

    private readonly record struct EpisodeCommentReplyParts(
        long Id,
        BangumiCommentAuthor Author,
        long CreatedAtSeconds,
        string Content,
        long RelatedCommentId,
        BangumiRichText? RichContent);
}
