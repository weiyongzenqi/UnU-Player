using System.Text.RegularExpressions;

namespace UnUPlayer.App.Library;

/// <summary>同目录所有页面共用请求与磁盘预算。网络传输不占磁盘锁，查找命中不枚举目录。</summary>
internal sealed partial class PosterCacheDirectory(string directory)
{
    private static readonly Dictionary<string, WeakReference<PosterCacheDirectory>> Roots =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Flight> _requests = new(StringComparer.Ordinal);
    private readonly object _disk = new();
    private long? _upperBound;

    internal static PosterCacheDirectory For(string directory)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        lock (Roots)
        {
            if (Roots.TryGetValue(path, out var entry) && entry.TryGetTarget(out var existing)) return existing;
            if (Roots.Count >= 16)
            {
                foreach (var key in Roots.Where(pair => !pair.Value.TryGetTarget(out _)).Select(pair => pair.Key).ToArray())
                    Roots.Remove(key);
            }
            var created = new PosterCacheDirectory(path);
            Roots[path] = new(created);
            return created;
        }
    }

    internal sealed class Flight(string key, string url, long version)
    {
        private readonly CancellationTokenSource _source = new();
        internal string Key => key;
        internal CancellationToken Token => _source.Token;
        internal int Waiters;
        internal Task<LibraryPosterDownloadResult> Work = null!;
        internal bool Matches(string otherUrl, long otherVersion) => url == otherUrl && version == otherVersion;
        internal void Invalidate() => _ = _source.CancelAsync();
    }

    internal async Task<LibraryPosterDownloadResult> JoinAsync(
        string key, string url, long version, Func<Flight, Task<LibraryPosterDownloadResult>> start, CancellationToken ct)
    {
        Flight current;
        lock (_requests)
        {
            ct.ThrowIfCancellationRequested();
            if (_requests.TryGetValue(key, out var previous) &&
                !previous.Work.IsCompleted && previous.Matches(url, version))
            {
                current = previous;
            }
            else
            {
                // 换图或网关切换后，迟到的旧请求不得覆盖新文件。
                previous?.Invalidate();
                current = new(key, url, version);
                _requests[key] = current;
                current.Work = start(current);
            }
            current.Waiters++;
        }
        try
        {
            return await current.Work.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_requests)
            {
                if (--current.Waiters == 0 && _requests.GetValueOrDefault(key) == current)
                {
                    _requests.Remove(key);
                    if (!current.Work.IsCompleted) current.Invalidate();
                }
            }
        }
    }

    internal void Clear(Action clearFiles)
    {
        lock (_disk)
        {
            lock (_requests)
            {
                foreach (var request in _requests.Values) request.Invalidate();
                _requests.Clear();
            }
            _upperBound = null;
            clearFiles();
        }
    }

    internal void Publish(
        Flight flight, string temp, string destination, long size, Func<long> getCacheLimit, CancellationToken ct)
    {
        lock (_disk)
        {
            ct.ThrowIfCancellationRequested();
            // 取消通过异步回调传播到超时令牌，先复核源令牌，避免过期响应参与淘汰。
            flight.Token.ThrowIfCancellationRequested();
            EnsureSafeDirectory(directory);
            RejectLink(temp);
            RejectLink(destination);
            // 在磁盘锁内取最新预算，排队或正在下载的旧实例也服从新的容量上限。
            var limit = getCacheLimit();
            if (size > limit) throw new IOException("图片超过缓存容量");
            var projected = ReserveSpace(flight.Key, flight, destination, size, limit, ct);
            lock (_requests)
            {
                ct.ThrowIfCancellationRequested();
                if (_requests.GetValueOrDefault(flight.Key) != flight) throw new OperationCanceledException();
            }
            // 确认发布后一直持有磁盘锁，新请求只能在本次发布之后落盘。
            // 不让界面注册等待者的短锁覆盖文件系统调用。
            File.Move(temp, destination, overwrite: true);
            var residual = DeleteOtherExtensions(flight.Key, destination);
            _upperBound = checked(projected + residual);
        }
    }

    /// <summary>
    /// 导入还原图片走同一磁盘锁、容量预算与同键旧扩展名清理；本地导入覆盖同键在途下载并使其失效，
    /// 避免迟到的网络响应回写覆盖导入结果。
    /// </summary>
    internal void PublishImported(
        string key, string temp, string destination, long size, Func<long> getCacheLimit, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(key) ||
            !string.Equals(Path.GetFullPath(destination), Path.Combine(directory, $"{key}{Path.GetExtension(destination)}"),
                StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("导入图片缓存键与目标路径不一致", nameof(key));
        if (size <= 0 || size > LibraryPosterCache.MaxPosterBytes) throw new IOException("图片大小无效");
        lock (_disk)
        {
            ct.ThrowIfCancellationRequested();
            EnsureSafeDirectory(directory, create: true);
            RejectLink(temp);
            RejectLink(destination);
            var limit = getCacheLimit();
            if (size > limit) throw new IOException("图片超过缓存容量");
            var projected = ReserveSpace(key, null, destination, size, limit, ct);
            lock (_requests)
            {
                if (_requests.Remove(key, out var active)) active.Invalidate();
            }
            File.Move(temp, destination, overwrite: true);
            var residual = DeleteOtherExtensions(key, destination);
            _upperBound = checked(projected + residual);
        }
    }

    private long DeleteOtherExtensions(string key, string destination)
    {
        long residual = 0;
        foreach (var extension in LibraryPosterCache.KnownExtensions)
        {
            var path = Path.Combine(directory, $"{key}.{extension}");
            if (string.Equals(path, destination, StringComparison.OrdinalIgnoreCase)) continue;
            if (TryDeleteRegularFile(path)) continue;
            // 旧扩展名被占用等情况删除失败时，仍占用缓存空间，必须计入上界，避免后续发布低估。
            try
            {
                var file = new FileInfo(path);
                if (file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0)
                    residual = checked(residual + file.Length);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return residual;
    }

    // 仅首次发布及上界可能超限时精算。覆盖、外部删除只会高估，用低水位摊薄下次扫描成本。
    private long ReserveSpace(
        string key, Flight? flight, string destination, long size, long limit, CancellationToken ct)
    {
        if (_upperBound is long used && used <= limit - size) return used + size;
        var candidates = new List<FileInfo>();
        long projected = size;
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
        {
            ct.ThrowIfCancellationRequested();
            if (!IsOwned(file.Name) || (file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                string.Equals(file.FullName, destination, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetFileNameWithoutExtension(file.Name), key, StringComparison.Ordinal)) continue;
            projected = checked(projected + file.Length);
            candidates.Add(file);
        }
        if (projected <= limit) return projected;
        var target = limit - limit / 8;
        foreach (var file in candidates.OrderBy(file => file.LastWriteTimeUtc))
        {
            ct.ThrowIfCancellationRequested();
            flight?.Token.ThrowIfCancellationRequested();
            if (TryDeleteRegularFile(file.FullName)) projected -= file.Length;
            if (projected <= target) break;
        }
        if (projected > limit) throw new IOException("海报缓存空间不足");
        return projected;
    }

    [GeneratedRegex(@"\A(?:bangumi-([1-9][0-9]{0,18})|tmdb-(?:[1-9][0-9]{0,9}|10000000000)-(?:poster|backdrop|s(?:0|[1-9][0-9]?)(?:e(?:0|[1-9][0-9]{0,4}))?)|source-[A-F0-9]{32}-[A-F0-9]{32})\.(?:jpg|png|webp)\z")]
    private static partial Regex OwnedName();

    internal static bool IsOwned(string name)
    {
        var match = OwnedName().Match(name);
        return match.Success && (!match.Groups[1].Success || long.TryParse(match.Groups[1].ValueSpan, out _));
    }

    internal static void EnsureSafeDirectory(string path, bool create = false)
    {
        for (var node = new DirectoryInfo(path); node is not null; node = node.Parent)
            RejectLink(node.FullName);
        if (create) Directory.CreateDirectory(path);
    }

    private static void RejectLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("海报缓存路径包含重解析点");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    internal static bool TryDeleteRegularFile(string path)
    {
        try
        {
            RejectLink(path);
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
