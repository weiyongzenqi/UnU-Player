using System.Net.Http.Headers;
using System.Text;
using UnUPlayer.App.Danmaku;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.WebDav;

public sealed record WebDavPlaybackRequest(
    string Url,
    IReadOnlyDictionary<string, string> Headers,
    bool FollowRedirects = false)
{
    public override string ToString() =>
        $"WebDavPlaybackRequest(url=<redacted>, headers=<redacted>, followRedirects={FollowRedirects})";
}

internal sealed record WebDavPropfindCandidate(
    string BaseUrl,
    string Depth,
    string ContentType,
    bool IncludeBody)
{
    public string Description => $"{BaseUrl} [Depth={Depth}, Content-Type={ContentType}, body={IncludeBody}]";
}

/// <summary>
/// WebDAV 客户端：标准 PROPFIND + 有限同源兼容候选链、同源安全重定向、
/// 基本认证头、限量文本/下载、删除与播放地址/重定向解析。
/// 仅文件读取可匿名跟随跨源重定向，目录和删除请求始终限制同源。
/// </summary>
public sealed class WebDavClient
{
    private const long MaxTextBytes = 8L * 1024 * 1024;
    private const int MaxPropfindCandidates = 15;
    private const int MaxRedirects = 5;

    private static readonly HttpMethod PropfindMethod = new("PROPFIND");
    private static readonly HashSet<int> RetryablePropfindStatusCodes = [400, 404, 405, 415, 501];
    private static readonly HashSet<int> RedirectStatusCodes = [301, 302, 303, 307, 308];

    private const string PropfindBody = """
        <?xml version="1.0" encoding="utf-8" ?>
        <D:propfind xmlns:D="DAV:">
          <D:prop>
            <D:displayname/>
            <D:getcontentlength/>
            <D:getlastmodified/>
            <D:resourcetype/>
          </D:prop>
        </D:propfind>
        """;

    private static readonly (string Depth, string ContentType, bool IncludeBody)[] PropfindVariants =
    [
        ("1", "text/xml; charset=\"utf-8\"", true),
        ("0", "text/xml; charset=\"utf-8\"", true),
        ("1", "text/xml; charset=\"utf-8\"", false),
        ("1", "application/xml", true),
        ("0", "application/xml", true),
    ];

    private readonly WebDavHttpTransport _transport;
    private readonly string _baseUrl;
    private readonly string _username;
    private readonly string _password;
    private readonly TimeSpan _fallbackRequestInterval;
    private readonly TimeSpan _readTimeout;
    private readonly object _preferredGate = new();
    private WebDavPropfindCandidate? _preferredCandidate;

    public WebDavClient(
        WebDavHttpTransport transport,
        string baseUrl,
        string username,
        string password,
        TimeSpan? fallbackRequestInterval = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _transport = transport;
        _readTimeout = transport.Timeout;
        var validation = WebDavUrlPolicy.ValidateWebDavBaseUrl(baseUrl);
        if (!validation.IsValid)
        {
            throw new ArgumentException(validation.ErrorMessage ?? "WebDAV 服务器地址无效", nameof(baseUrl));
        }
        _baseUrl = validation.NormalizedUrl!;
        _username = username ?? string.Empty;
        _password = password ?? string.Empty;
        _fallbackRequestInterval = fallbackRequestInterval ?? TimeSpan.FromMilliseconds(75);
    }

    internal string BaseUrl => _baseUrl;
    internal string Username => _username;

    public string ResolvePlayUrl(string path) => WebDavUrlPolicy.ResolveWebDavUrl(_baseUrl, path);

    /// <summary>弹幕哈希从挂载内的原文件重新签发 Range 请求，不复用播放器的一次性地址。</summary>
    internal async Task<(long FileSize, string FileHash)?> ReadHashPrefixAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!RemoteLibraryPath.Contains(MediaSourceKind.WebDav, "/", path) ||
            RemoteDanmakuHash.HasNestedEscapes(path) || !VideoFileFilter.IsVideoFile(path))
            return null;
        var url = ResolvePlayUrl(path);
        if (!url.Equals(_baseUrl + path, StringComparison.Ordinal)) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_readTimeout);
        using var result = await MediaFileGet.SendAsync(_transport.Client, _transport.AnonymousClient, url,
            _baseUrl, PlayHeaders(), MediaFileGet.Purpose.Hash, timeout.Token).ConfigureAwait(false);
        return await RemoteDanmakuHash.ReadResponseAsync(result.Response!, timeout.Token).ConfigureAwait(false);
    }

    public IReadOnlyDictionary<string, string> PlayHeaders()
    {
        var auth = AuthHeader();
        return auth.Length == 0
            ? new Dictionary<string, string>()
            : new Dictionary<string, string> { ["Authorization"] = auth };
    }

    public async Task<IReadOnlyList<MediaEntry>> ListDirectoryAsync(string path, CancellationToken ct = default)
    {
        var entries = await PropfindAsync(path, ct).ConfigureAwait(false);
        return entries
            .Where(entry => entry.IsDirectory || VideoFileFilter.IsVideoFile(entry.Name))
            .ToList();
    }

    public Task<IReadOnlyList<MediaEntry>> ListDirectoryAllAsync(string path, CancellationToken ct = default) =>
        PropfindAsync(path, ct);

    internal Task<IReadOnlyList<MediaEntry>> ListForScanAsync(string path, CancellationToken ct) =>
        PropfindAsync(path, ct, strict: true);

    public async Task<bool> TestConnectionAsync(CancellationToken ct = default)
    {
        try
        {
            await ListDirectoryAsync("/", ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    // 此处只发起完整文件 GET。分片或无正文的成功状态不能被当作完整元数据，也不能覆盖已有文件。
    private static bool IsCompleteFile(HttpResponseMessage response) =>
        response.StatusCode == System.Net.HttpStatusCode.OK && !response.Content.Headers.Contains("Content-Range");

    public async Task<string?> ReadTextFileAsync(string path, CancellationToken ct = default)
    {
        try
        {
            var url = ResolvePlayUrl(path);
            using var response = await SendAsync(HttpMethod.Get, url, ct: ct).ConfigureAwait(false);
            if (!IsCompleteFile(response)) return null;
            return await ReadLimitedTextAsync(response.Content, MaxTextBytes, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public Task<bool> DownloadToFileAsync(
        string path,
        string destinationPath,
        long maxBytes = long.MaxValue,
        CancellationToken ct = default) =>
        DownloadToFileAsync(path, destinationPath, maxBytes, ct, null);

    internal async Task<bool> DownloadToFileAsync(
        string path, string destinationPath, long maxBytes, CancellationToken ct, DownloadMeter? meter)
    {
        if (maxBytes < 0 || string.IsNullOrWhiteSpace(destinationPath)) return false;
        string destination;
        try
        {
            destination = Path.GetFullPath(destinationPath);
        }
        catch
        {
            return false;
        }
        var temp = $"{destination}.{Guid.NewGuid():N}.part";
        try
        {
            var url = ResolvePlayUrl(path);
            using var response = await SendAsync(HttpMethod.Get, url, ct: ct).ConfigureAwait(false);
            if (!IsCompleteFile(response)) return false;
            if (response.Content.Headers.ContentLength is long contentLength && contentLength > maxBytes)
            {
                return false;
            }
            var directory = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            var exceeded = false;
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ArmReadTimeout(readCts, _readTimeout);
            using var input = await response.Content.ReadAsStreamAsync(readCts.Token).ConfigureAwait(false);
            using (var output = new FileStream(
                       temp,
                       FileMode.Create,
                       FileAccess.Write,
                       FileShare.None,
                       81920,
                       FileOptions.Asynchronous))
            {
                var buffer = new byte[81920];
                long total = 0;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    ArmReadTimeout(readCts, _readTimeout);
                    var count = meter?.ReadSize(buffer.Length) ?? buffer.Length;
                    if (count == 0)
                    {
                        // 全库剩余额度刚好读完时，只有明确的响应长度能证明文件完整。
                        exceeded = response.Content.Headers.ContentLength != total;
                        break;
                    }
                    var read = await input.ReadAsync(buffer.AsMemory(0, count), readCts.Token).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        exceeded = response.Content.Headers.ContentLength is long expected && expected != total;
                        break;
                    }
                    meter?.Record(read);
                    if (read > maxBytes - total)
                    {
                        exceeded = true;
                        break;
                    }
                    total += read;
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
            }
            if (exceeded)
            {
                TryDeleteFile(temp);
                return false;
            }
            File.Move(temp, destination, overwrite: true);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDeleteFile(temp);
            throw;
        }
        catch
        {
            TryDeleteFile(temp);
            return false;
        }
    }

    public async Task<bool> DeleteFileAsync(string path, CancellationToken ct = default)
    {
        try
        {
            var url = ResolvePlayUrl(path);
            using var response = await SendAsync(HttpMethod.Delete, url, ct: ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    public async Task<WebDavPlaybackRequest> ResolvePlaybackRequestAsync(string path, CancellationToken ct = default)
    {
        var initialUrl = ResolvePlayUrl(path);
        var headers = PlayHeaders();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_readTimeout);
        try
        {
            using var result = await MediaFileGet.SendAsync(_transport.Client, _transport.AnonymousClient, initialUrl,
                _baseUrl, headers, MediaFileGet.Purpose.Playback, timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            if (result.Response is { } response && (int)response.StatusCode is not (200 or 206 or 416))
                throw new WebDavException($"WebDAV 播放地址探测返回 HTTP {(int)response.StatusCode}",
                    statusCode: (int)response.StatusCode);
            return new WebDavPlaybackRequest(result.Url,
                result.Anonymous ? new Dictionary<string, string>() : headers, FollowRedirects: result.Anonymous);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (WebDavException) { throw; }
        catch (Exception ex) { throw new WebDavException("WebDAV 播放地址探测失败", ex); }
    }

    internal static IReadOnlyList<WebDavPropfindCandidate> BuildPropfindCandidates(string baseUrl)
    {
        var normalizedBase = baseUrl.Trim().TrimEnd('/');
        var bases = new List<string> { normalizedBase };
        var schemeEnd = normalizedBase.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd > 0)
        {
            var afterScheme = normalizedBase[(schemeEnd + 3)..];
            if (!afterScheme.Contains('/'))
            {
                bases.Add(normalizedBase + "/dav");
                bases.Add(normalizedBase + "/webdav");
            }
        }
        return bases
            .Distinct(StringComparer.Ordinal)
            .SelectMany(candidateBase => PropfindVariants.Select(variant => new WebDavPropfindCandidate(
                candidateBase,
                variant.Depth,
                variant.ContentType,
                variant.IncludeBody)))
            .Take(MaxPropfindCandidates)
            .ToList();
    }

    private async Task<IReadOnlyList<MediaEntry>> PropfindAsync(string path, CancellationToken ct, bool strict = false)
    {
        var candidates = BuildPropfindCandidates(_baseUrl);
        WebDavPropfindCandidate? preferred;
        lock (_preferredGate)
        {
            preferred = _preferredCandidate;
        }
        var ordered = preferred is null
            ? candidates
            : new[] { preferred }.Concat(candidates.Where(candidate => candidate != preferred)).ToList();
        var lastFailure = "没有可用候选";
        int? lastStatusCode = null;
        for (var index = 0; index < ordered.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            // Depth 0 可能只返回目录自身，不能用作清理旧索引的完整目录快照。
            if (strict && ordered[index].Depth != "1") continue;
            if (index > 0 && _fallbackRequestInterval > TimeSpan.Zero)
            {
                await Task.Delay(_fallbackRequestInterval, ct).ConfigureAwait(false);
            }
            var candidate = ordered[index];
            var url = WebDavUrlPolicy.BuildWebDavRequestUrl(candidate.BaseUrl, path);
            HttpResponseMessage response;
            try
            {
                response = await SendAsync(
                    PropfindMethod,
                    url,
                    depth: candidate.Depth,
                    contentType: candidate.ContentType,
                    body: candidate.IncludeBody ? PropfindBody : null,
                    ct: ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (WebDavException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new WebDavException($"PROPFIND 连接失败: {candidate.Description}", ex);
            }

            using (response)
            {
                var statusCode = (int)response.StatusCode;
                if (statusCode is 401 or 403)
                {
                    throw new WebDavException($"PROPFIND 认证失败: {statusCode}; 已终止兼容回退", statusCode: statusCode);
                }
                if (!response.IsSuccessStatusCode)
                {
                    lastFailure = $"{candidate.Description} 返回 {statusCode}";
                    lastStatusCode = statusCode;
                    if (!RetryablePropfindStatusCodes.Contains(statusCode))
                    {
                        throw new WebDavException($"PROPFIND 失败: {lastFailure}", statusCode: statusCode);
                    }
                    continue;
                }

                // 分段结果也可能是完整的 XML，不能据此清除未返回的番剧。普通浏览保留原兼容行为。
                if (strict && (statusCode is not (200 or 207) || response.Content.Headers.Contains("Content-Range")))
                    throw new WebDavException("远程目录未返回完整列表", statusCode: statusCode);

                IReadOnlyList<MediaEntry> parsed;
                string body;
                try
                {
                    body = await ReadLimitedTextAsync(response.Content, MaxTextBytes, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (WebDavException)
                {
                    throw;
                }
                catch
                {
                    lastFailure = $"{candidate.Description} 响应读取失败";
                    continue;
                }
                try
                {
                    parsed = strict ? PropfindParser.ParseForScan(body) : PropfindParser.Parse(body);
                }
                catch when (!strict)
                {
                    lastFailure = $"{candidate.Description} 响应解析失败";
                    continue;
                }

                var normalizedEntries = new List<MediaEntry>(parsed.Count);
                var skippedEntries = 0;
                foreach (var entry in parsed)
                {
                    try
                    {
                        var originPath = WebDavUrlPolicy.NormalizeWebDavEntryPath(
                            candidate.BaseUrl,
                            path,
                            entry.Path,
                            entry.IsDirectory);
                        var mountPath = WebDavUrlPolicy.TryToMountRelativeWebDavPath(_baseUrl, originPath);
                        if (mountPath is null)
                        {
                            skippedEntries++;
                            continue;
                        }
                        normalizedEntries.Add(entry with { Path = mountPath });
                    }
                    catch (WebDavException ex) when (!ex.IsSecurityViolation)
                    {
                        skippedEntries++;
                    }
                }
                if (skippedEntries > 0)
                {
                    if (strict) throw new WebDavException("远程目录条目不完整");
                    AppLog.Warn($"忽略 {skippedEntries} 个无法解析或超出挂载前缀的 WebDAV 条目");
                }
                var result = WebDavUrlPolicy.FilterWebDavSelfEntry(candidate.BaseUrl, path, normalizedEntries);

                lock (_preferredGate)
                {
                    _preferredCandidate = candidate == candidates[0] ? null : candidate;
                }
                return result;
            }
        }

        throw new WebDavException(
            $"PROPFIND 兼容回退失败: 已尝试 {ordered.Count} 个同源候选; 最后错误: {lastFailure}",
            statusCode: lastStatusCode);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string url,
        string? depth = null,
        string? contentType = null,
        string? body = null,
        CancellationToken ct = default)
    {
        var anonymous = false;
        var currentUrl = url;
        var currentMethod = method;
        var currentDepth = depth;
        var currentContentType = contentType;
        var currentBody = body;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            ct.ThrowIfCancellationRequested();
            if (!visited.Add(CanonicalLoopKey(currentUrl)))
            {
                throw new WebDavException("WebDAV 请求存在重定向循环");
            }
            var response = anonymous
                ? await _transport.SendAnonymousGetAsync(currentUrl, ct).ConfigureAwait(false)
                : await SendSourceRequestAsync(currentMethod, currentUrl, currentDepth, currentContentType, currentBody, ct)
                    .ConfigureAwait(false);
            var statusCode = (int)response.StatusCode;
            if (!RedirectStatusCodes.Contains(statusCode))
            {
                return response;
            }

            var location = response.Headers.Location?.OriginalString;
            response.Dispose();
            if (hop == MaxRedirects)
            {
                throw new WebDavException("WebDAV 请求重定向次数超过上限");
            }
            var redirected = WebDavUrlPolicy.ResolveWebDavRedirectUrl(currentUrl, location);
            if (redirected is null)
            {
                throw new WebDavException("WebDAV 请求重定向目标无效", statusCode: statusCode);
            }
            if (!WebDavUrlPolicy.WebDavUrlsHaveSameOrigin(currentUrl, redirected) ||
                method == HttpMethod.Get && !MediaFileGet.InScope(new Uri(_baseUrl), new Uri(redirected)))
            {
                // 按初始方法判断，避免 PROPFIND/DELETE 经 303 改写成 GET 后获得跨源权限。
                if (method != HttpMethod.Get)
                    throw new WebDavException("WebDAV 请求被重定向到其他源，已拒绝以保护凭据");
                // 签名地址可能只允许读取一次，直接匿名 GET，后续即使跳回原站也不再恢复凭据。
                anonymous = true;
            }
            currentUrl = redirected;
            if (statusCode == 303)
            {
                currentMethod = HttpMethod.Get;
                currentBody = null;
                currentDepth = null;
                currentContentType = null;
            }
        }
        throw new WebDavException("WebDAV 请求重定向次数超过上限");
    }

    private async Task<HttpResponseMessage> SendSourceRequestAsync(
        HttpMethod method, string url, string? depth, string? contentType, string? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, url);
        var auth = AuthHeader();
        if (auth.Length > 0) request.Headers.TryAddWithoutValidation("Authorization", auth);
        if (depth is not null) request.Headers.TryAddWithoutValidation("Depth", depth);
        if (body is not null || contentType is not null)
        {
            var content = new ByteArrayContent(body is null ? [] : Encoding.UTF8.GetBytes(body));
            content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType ?? "text/xml; charset=\"utf-8\"");
            request.Content = content;
        }
        return await _transport.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
    }

    private string AuthHeader()
    {
        if (_username.Length == 0) return string.Empty;
        var bytes = Encoding.UTF8.GetBytes(_username + ":" + _password);
        return "Basic " + Convert.ToBase64String(bytes);
    }

    private async Task<string> ReadLimitedTextAsync(HttpContent content, long maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength is long contentLength && contentLength > maxBytes)
        {
            throw new WebDavException($"响应超过 {maxBytes / 1024 / 1024}MiB 上限");
        }
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Stream stream;
        try
        {
            ArmReadTimeout(readCts, _readTimeout);
            stream = await content.ReadAsStreamAsync(readCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new WebDavException("WebDAV 响应读取超时", ex);
        }
        using (stream)
        using (var buffer = new MemoryStream())
        {
            var chunk = new byte[64 * 1024];
            long total = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int read;
                try
                {
                    ArmReadTimeout(readCts, _readTimeout);
                    read = await stream.ReadAsync(chunk, readCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                {
                    throw new WebDavException("WebDAV 响应读取超时", ex);
                }
                if (read <= 0) break;
                if (read > maxBytes - total)
                {
                    throw new WebDavException($"响应超过 {maxBytes / 1024 / 1024}MiB 上限");
                }
                total += read;
                buffer.Write(chunk, 0, read);
            }
            // BOM 计入响应字节上限，解码前只跳过开头的一份，避免干扰 XML 和 INI 首行。
            var bytes = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
            var preamble = Encoding.UTF8.Preamble;
            if (bytes.StartsWith(preamble)) bytes = bytes[preamble.Length..];
            return Encoding.UTF8.GetString(bytes);
        }
    }

    private static void ArmReadTimeout(CancellationTokenSource cts, TimeSpan timeout)
    {
        if (timeout > TimeSpan.Zero)
        {
            cts.CancelAfter(timeout);
        }
    }

    private static string CanonicalLoopKey(string url)
    {
        var fragmentIndex = url.IndexOf('#');
        return fragmentIndex < 0 ? url : url[..fragmentIndex];
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 清理临时文件失败不影响结果。
        }
    }
}
