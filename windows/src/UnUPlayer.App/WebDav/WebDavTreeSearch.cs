using System.Net.Http;
using System.Runtime.CompilerServices;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;

namespace UnUPlayer.App.WebDav;

/// <summary>搜索选项与 Android 设置语义一致；默认值保留旧版浏览器搜索行为供测试直接构造。</summary>
internal sealed record WebDavSearchOptions(
    int TimeoutSeconds = 30,
    int RequestIntervalMs = 0,
    int MaxResults = WebDavTreeSearch.MaxResults,
    bool IncludeFolders = true,
    bool IncludeVideos = true)
{
    internal WebDavSearchOptions Normalize()
    {
        var folders = IncludeFolders || !IncludeVideos;
        var videos = IncludeVideos || !IncludeFolders;
        return this with
        {
            TimeoutSeconds = Math.Clamp(TimeoutSeconds, 0, 3600),
            RequestIntervalMs = Math.Clamp(RequestIntervalMs, 0, 5000),
            MaxResults = Math.Clamp(MaxResults, 1, 2000),
            IncludeFolders = folders,
            IncludeVideos = videos,
        };
    }
}

/// <summary>只列目录。当前目录为第 0 层，按队列分派，先完成的目录先返回。</summary>
internal sealed class WebDavTreeSearch(Func<string, CancellationToken, Task<IReadOnlyList<MediaEntry>>> list)
{
    internal const int MaxResults = 500;
    internal const int MaxDirectories = 512;
    private const int MaxEntries = 50000;
    private const int Parallelism = 3;

    internal sealed record Batch(List<MediaEntry> Matches, int Directories, int Skipped, bool Limited);

    internal IAsyncEnumerable<Batch> SearchAsync(string root, string query, int depth,
        BrowserDirectory? loadedRoot = null, CancellationToken ct = default) =>
        SearchAsync(root, query, depth, new WebDavSearchOptions(), loadedRoot, ct);

    internal async IAsyncEnumerable<Batch> SearchAsync(string root, string query, int depth,
        WebDavSearchOptions options, BrowserDirectory? loadedRoot = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        root = RemoteLibraryPath.NormalizeRoot(MediaSourceKind.WebDav, root);
        query = query.Trim();
        options = (options ?? new WebDavSearchOptions()).Normalize();
        if (query.Length is 0 or > 256 || depth is < 0 or > 10) throw new ArgumentOutOfRangeException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (options.TimeoutSeconds > 0) timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        var token = timeout.Token;
        var pacer = options.RequestIntervalMs > 0 ? new RequestPacer(options.RequestIntervalMs) : null;
        var pending = new Queue<(string Path, int Level)>();
        pending.Enqueue((root, 0));
        var scheduled = 1;
        var directories = 0;
        var skipped = 0;
        var entries = 0;
        var hits = 0;
        var limited = false;
        var work = new List<Task<(string Path, int Level, IReadOnlyList<MediaEntry>? Children)>>(Parallelism);
        try
        {
            while (pending.Count > 0 || work.Count > 0)
            {
                // 同步命中缓存时，路径校验与字符串匹配也不占用 UI 线程。
                var batch = await Task.Run(NextBatchAsync, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                yield return batch;
                if (hits >= options.MaxResults || entries > MaxEntries) yield break;
            }
        }
        finally
        {
            // 达到上限、搜索失败或调用方提前退出时，先结束所有在途读取再归还来源。
            if (work.Count > 0)
            {
                timeout.Cancel();
                Task remaining = Task.WhenAll(work);
                await remaining.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        async Task<Batch> NextBatchAsync()
        {
            while (work.Count < Parallelism && !work.Any(task => task.IsFaulted || task.IsCanceled) &&
                   pending.TryDequeue(out var folder))
                work.Add(ReadAsync(folder.Path, folder.Level));
            List<MediaEntry> matches = [];
            var completed = await Task.WhenAny(work).ConfigureAwait(false);
            work.Remove(completed);
            var (path, level, children) = await completed.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            directories++;
            if (children is null)
            {
                skipped++;
                return new Batch(matches, directories, skipped, limited);
            }
            // 每个已接受的路径只有一个直接父目录，因此只需在本目录去重。
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in children)
            {
                token.ThrowIfCancellationRequested();
                if (++entries > MaxEntries) return new Batch(matches, directories, skipped, true);
                var isVideo = !entry.IsDirectory && !entry.Path.EndsWith('/') && VideoFileFilter.IsVideoFile(entry.Name);
                if (entry.Path.Length > 4096 || (entry.IsDirectory && entry.Path.TrimEnd('/').Length >= 4096) ||
                    WebDavUrlPolicy.GetParentWebDavPath(entry.Path) != path ||
                    !RemoteLibraryPath.Contains(MediaSourceKind.WebDav, path, entry.Path) ||
                    (!entry.IsDirectory && !isVideo) ||
                    !seen.Add(entry.Path.TrimEnd('/'))) continue;
                if (entry.IsDirectory && level < depth)
                {
                    if (scheduled >= MaxDirectories)
                        limited = true;
                    else
                    {
                        scheduled++;
                        pending.Enqueue((RemoteLibraryPath.NormalizeRoot(MediaSourceKind.WebDav, entry.Path), level + 1));
                    }
                }
                if (entry.IsDirectory ? !options.IncludeFolders : !options.IncludeVideos) continue;
                if (!entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                matches.Add(entry with { DetailOverride = Uri.UnescapeDataString(path) });
                if (++hits >= options.MaxResults) return new Batch(matches, directories, skipped, true);
            }
            return new Batch(matches, directories, skipped, limited);
        }

        async Task<(string, int, IReadOnlyList<MediaEntry>?)> ReadAsync(string path, int level)
        {
            token.ThrowIfCancellationRequested();
            if (level == 0 && loadedRoot is not null)
                return (path, level, loadedRoot.Project(loadedRoot.Sort, "", token).Visible);
            if (level > 0 && pacer is not null) await pacer.WaitAsync(token).ConfigureAwait(false);
            try { return (path, level, await list(path, token).ConfigureAwait(false)); }
            catch (Exception ex) when (level > 0 && !token.IsCancellationRequested && Skippable(ex))
            {
                return (path, level, null);
            }
        }
    }

    // 只跳过失效或暂时不可访问的子目录。认证、证书、来源和协议校验错误仍终止搜索。
    private static bool Skippable(Exception error)
    {
        if (error is WebDavException dav)
        {
            if (dav.IsSecurityViolation) return false;
            // 403 在子目录表示该分支无权访问，401 和 407 要求重新认证，必须停止。
            if (dav.StatusCode is { } status) return status is 403 or 404 or 408 or 410 or >= 500 and <= 599;
            if (dav.InnerException is null) return false;
            error = dav.InnerException;
        }
        return error is TimeoutException or OperationCanceledException ||
            error is HttpRequestException { StatusCode: null, HttpRequestError: HttpRequestError.ConnectionError
                or HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded };
    }

    /// <summary>按请求间隔顺序放行子目录读取；并发读取仍保留上限，但请求起点不早于预留时隙。</summary>
    private sealed class RequestPacer(int intervalMs)
    {
        private readonly object _gate = new();
        private long _nextRequestAt = Environment.TickCount64 + intervalMs;

        public async Task WaitAsync(CancellationToken ct)
        {
            long waitMs;
            lock (_gate)
            {
                var now = Environment.TickCount64;
                var scheduled = Math.Max(now, _nextRequestAt);
                waitMs = scheduled - now;
                _nextRequestAt = scheduled + intervalMs;
            }
            if (waitMs > 0) await Task.Delay(TimeSpan.FromMilliseconds(waitMs), ct).ConfigureAwait(false);
        }
    }
}
