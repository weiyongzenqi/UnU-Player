using System.IO;

namespace UnUPlayer.App.MediaServer;

/// <summary>
/// 媒体服务器图片磁盘缓存规则与管理：
/// 缓存键为 43 位 Base64Url SHA-256，禁止路径穿越；
/// 按 cache key 提供单飞串行门、原子发布后的容量/条目上限淘汰（近似 LRU，按最后修改时间）、
/// 过期 .part 清理与按来源整体清理。所有磁盘操作由调用方在后台线程执行。
/// </summary>
public static class MediaServerImageCache
{
    public const int CacheKeyLength = 43;
    public const string DirectoryName = "media-server-images";
    public const long DefaultMaxCacheBytes = 128L * 1024 * 1024;
    public const int DefaultMaxCacheEntries = 1024;

    private sealed class KeyGate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int Waiters;
    }

    private sealed class KeyLease : IDisposable
    {
        private readonly string _cacheKey;
        private readonly KeyGate _gate;
        private int _disposed;

        public KeyLease(string cacheKey, KeyGate gate)
        {
            _cacheKey = cacheKey;
            _gate = gate;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _gate.Semaphore.Release();
            ReleaseWaiter(_cacheKey, _gate);
        }
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, KeyGate> Gates = new(StringComparer.Ordinal);

    public static string CacheDirectory(string cacheRoot)
    {
        if (string.IsNullOrWhiteSpace(cacheRoot)) throw new ArgumentException("缓存根目录不能为空", nameof(cacheRoot));
        return Path.Combine(cacheRoot, DirectoryName);
    }

    public static string PathForCacheKey(string cacheRoot, string cacheKey)
    {
        if (!IsValidCacheKey(cacheKey))
        {
            throw new ArgumentException("媒体服务器图片缓存键无效", nameof(cacheKey));
        }
        return Path.Combine(CacheDirectory(cacheRoot), cacheKey + ".img");
    }

    public static bool IsValidCacheKey(string? cacheKey) =>
        !string.IsNullOrEmpty(cacheKey) &&
        cacheKey.Length == CacheKeyLength &&
        cacheKey.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-' || ch == '_');

    /// <summary>按图片缓存键获取单飞门；同一键串行执行下载/发布，不同键互不阻塞。</summary>
    public static async Task<IDisposable> AcquireKeyAsync(string cacheKey, CancellationToken ct = default)
    {
        if (!IsValidCacheKey(cacheKey))
        {
            throw new ArgumentException("媒体服务器图片缓存键无效", nameof(cacheKey));
        }
        KeyGate gate;
        lock (Gate)
        {
            if (!Gates.TryGetValue(cacheKey, out var existing))
            {
                existing = new KeyGate();
                Gates[cacheKey] = existing;
            }
            gate = existing;
            gate.Waiters++;
        }
        try
        {
            await gate.Semaphore.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            ReleaseWaiter(cacheKey, gate);
            throw;
        }
        return new KeyLease(cacheKey, gate);
    }

    private static void ReleaseWaiter(string cacheKey, KeyGate gate)
    {
        lock (Gate)
        {
            gate.Waiters--;
            if (gate.Waiters <= 0 &&
                Gates.TryGetValue(cacheKey, out var current) &&
                ReferenceEquals(current, gate))
            {
                Gates.Remove(cacheKey);
                gate.Semaphore.Dispose();
            }
        }
    }

    /// <summary>命中缓存时刷新最后修改时间，作为近似 LRU 依据。</summary>
    public static void Touch(string path)
    {
        try
        {
            if (File.Exists(path)) File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch
        {
            // 时间戳无法更新不影响读取缓存。
        }
    }

    public static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 清理坏缓存或临时文件失败时忽略，后续启动清理兜底。
        }
    }

    /// <summary>清理缓存目录下超过 cutoffUtc 的 .part 临时文件，返回删除数量。</summary>
    public static int CleanupOrphanedParts(string cacheRoot, DateTime cutoffUtc)
    {
        var directory = CacheDirectory(cacheRoot);
        if (!Directory.Exists(directory)) return 0;
        var removed = 0;
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*.part", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var info = new FileInfo(path);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (info.LastWriteTimeUtc >= cutoffUtc) continue;
                    info.Delete();
                    removed++;
                }
                catch
                {
                    // 单个临时文件清理失败继续处理其余文件。
                }
            }
        }
        catch
        {
            // 目录不可读时跳过清理。
        }
        return removed;
    }

    /// <summary>
    /// 扫描缓存目录中的 {43位key}.img，删除零字节文件并按最后修改时间从旧到新淘汰，
    /// 直到总字节数不超过 maxBytes 且条目数不超过 maxEntries。返回删除数量。
    /// </summary>
    public static int EnforceLimits(
        string cacheRoot,
        long maxBytes = DefaultMaxCacheBytes,
        int maxEntries = DefaultMaxCacheEntries)
    {
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        if (maxEntries <= 0) throw new ArgumentOutOfRangeException(nameof(maxEntries));
        var directory = CacheDirectory(cacheRoot);
        if (!Directory.Exists(directory)) return 0;

        var entries = new List<(string Path, long Length, DateTime LastWrite)>();
        var removed = 0;
        long totalBytes = 0;
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*.img", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var name = Path.GetFileName(path);
                    if (!name.EndsWith(".img", StringComparison.OrdinalIgnoreCase)) continue;
                    var key = name[..^".img".Length];
                    if (!IsValidCacheKey(key)) continue;
                    var info = new FileInfo(path);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (info.Length <= 0)
                    {
                        info.Delete();
                        removed++;
                        continue;
                    }
                    entries.Add((path, info.Length, info.LastWriteTimeUtc));
                    totalBytes += info.Length;
                }
                catch
                {
                    // 单个文件读取失败跳过。
                }
            }
        }
        catch
        {
            return removed;
        }

        if (totalBytes <= maxBytes && entries.Count <= maxEntries) return removed;
        entries.Sort(static (left, right) => left.LastWrite.CompareTo(right.LastWrite));
        var index = 0;
        while (index < entries.Count && (totalBytes > maxBytes || entries.Count > maxEntries))
        {
            var entry = entries[index];
            try
            {
                File.Delete(entry.Path);
                totalBytes -= entry.Length;
                entries.RemoveAt(index);
                removed++;
            }
            catch
            {
                // 删除失败的条目继续保留，后续清理重试。
                index++;
            }
        }
        return removed;
    }

    /// <summary>按来源清理时删除全部媒体服务器图片缓存与临时文件（只命中本应用缓存文件）。</summary>
    public static int ClearCache(string cacheRoot)
    {
        var directory = CacheDirectory(cacheRoot);
        if (!Directory.Exists(directory)) return 0;
        var removed = 0;
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var name = Path.GetFileName(path);
                    var isCacheImage = name.EndsWith(".img", StringComparison.OrdinalIgnoreCase) &&
                                       IsValidCacheKey(name[..^".img".Length]);
                    var isPart = name.EndsWith(".part", StringComparison.OrdinalIgnoreCase);
                    if (!isCacheImage && !isPart) continue;
                    var info = new FileInfo(path);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    info.Delete();
                    removed++;
                }
                catch
                {
                    // 单个文件清理失败不影响整体。
                }
            }
        }
        catch
        {
            // 目录不可读时跳过。
        }
        return removed;
    }

    /// <summary>启动后台清理：过期 .part 与容量/条目上限淘汰。</summary>
    public static int CleanupAtStartup(string cacheRoot, DateTime partCutoffUtc)
    {
        var removed = CleanupOrphanedParts(cacheRoot, partCutoffUtc);
        return removed + EnforceLimits(cacheRoot);
    }
}
