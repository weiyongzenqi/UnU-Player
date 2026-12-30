using System.Globalization;
using System.IO;
using UnUPlayer.App.Library;
using UnUPlayer.App.MediaServer;

namespace UnUPlayer.App.Services;

/// <summary>单个应用缓存分类的占用信息；Available=false 表示目录节点存在重解析点/不可安全访问，未纳入统计与清理。</summary>
public sealed record AppCacheAreaUsage(string Id, string Label, long Bytes, int Files, bool Available);

/// <summary>应用缓存占用汇总，仅包含数据根 cache/ 下可安全重建的固定缓存分类。</summary>
public sealed record AppCacheUsage(long TotalBytes, int TotalFiles, IReadOnlyList<AppCacheAreaUsage> Areas);

/// <summary>清理应用缓存的结果；FailedFiles 为删除失败的顶层文件数，SkippedEntries 为跳过的重解析点/不可读目录数。</summary>
public sealed record AppCacheClearResult(
    long RemovedBytes,
    int RemovedFiles,
    int FailedFiles,
    int SkippedEntries);

/// <summary>
/// 应用磁盘缓存统计与清理：仅处理数据根 cache/ 下本应用管理的 5 个固定子目录顶层普通文件，
/// 不跟随目录联接/符号链接，不删除设置、播放记录、字幕字体、来源凭据、数据库与弹幕手动匹配缓存。
/// 所有磁盘操作同步执行，调用方必须在后台线程调用。
/// </summary>
public static class AppCacheManager
{
    private sealed record CacheArea(string Id, string Label, string[] Segments);

    private static readonly CacheArea[] Areas =
    [
        new("posters", "番剧海报", ["library", "posters"]),
        new("media-server-images", "媒体服务器图片", [MediaServerImageCache.DirectoryName]),
        new("danmaku", "弹幕", ["danmaku"]),
        new("schedule", "时间表快照", ["schedule"]),
        new("mpv", "mpv 着色器", ["mpv"]),
    ];

    private static readonly string[] ByteUnits = ["KiB", "MiB", "GiB", "TiB"];

    /// <summary>统计各缓存分类顶层普通文件数量与逻辑字节数；缺失目录按 0 处理，异常节点跳过。</summary>
    public static AppCacheUsage Inspect(string dataRoot)
    {
        var cacheRoot = ResolveCacheRoot(dataRoot);
        var areas = new List<AppCacheAreaUsage>(Areas.Length);
        long totalBytes = 0;
        var totalFiles = 0;
        foreach (var area in Areas)
        {
            var directory = GetAreaDirectory(cacheRoot, area);
            var available = IsSafeAreaDirectory(cacheRoot, area);
            long bytes = 0;
            var files = 0;
            if (available && Directory.Exists(directory))
            {
                try
                {
                    foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
                    {
                        if (area.Id == "posters" && !PosterCacheDirectory.IsOwned(Path.GetFileName(path))) continue;
                        if (!TryMeasureFile(path, out var length)) continue;
                        bytes += length;
                        files++;
                    }
                }
                catch (Exception ex) when (IsFileSystemException(ex))
                {
                    // 目录不可读或无权限时将该分类标记为不可用，避免 UI 误显示为无缓存。
                    available = false;
                    bytes = 0;
                    files = 0;
                }
            }
            areas.Add(new AppCacheAreaUsage(area.Id, area.Label, bytes, files, available));
            totalBytes += bytes;
            totalFiles += files;
        }
        return new AppCacheUsage(totalBytes, totalFiles, areas);
    }

    /// <summary>
    /// 清理固定缓存分类下的顶层普通文件；跳过目录/文件重解析点，单项删除失败继续处理其余文件。
    /// 未知文件、嵌套子目录与缓存目录之外的数据不删除。
    /// </summary>
    public static AppCacheClearResult ClearAll(string dataRoot) => Clear(dataRoot, Areas);

    /// <summary>先验证全部分类标识，再按固定目录表清理。空集合不执行任何操作。</summary>
    public static AppCacheClearResult ClearSelected(string dataRoot, IEnumerable<string> areaIds)
    {
        ArgumentNullException.ThrowIfNull(areaIds);
        var selected = areaIds.ToHashSet(StringComparer.Ordinal);
        var targets = Areas.Where(area => selected.Contains(area.Id)).ToArray();
        if (targets.Length != selected.Count) throw new ArgumentException("未知缓存分类", nameof(areaIds));
        return Clear(dataRoot, targets);
    }

    private static AppCacheClearResult Clear(string dataRoot, CacheArea[] targets)
    {
        var cacheRoot = ResolveCacheRoot(dataRoot);
        if (targets.Length == 0) return new AppCacheClearResult(0, 0, 0, 0);
        if (!IsSafeDirectory(cacheRoot))
        {
            // 缓存根整体是目录联接/符号链接：整体跳过并只计 1 个跳过项。
            return new AppCacheClearResult(0, 0, 0, 1);
        }
        long removedBytes = 0;
        var removedFiles = 0;
        var failedFiles = 0;
        var skippedEntries = 0;
        foreach (var area in targets)
        {
            var directory = GetAreaDirectory(cacheRoot, area);
            // 首次下载可能尚未创建目录，清理也需作废正在等待响应的旧请求。
            if (area.Id == "posters") PosterCacheDirectory.For(directory).Clear(() => ClearArea(area, directory));
            else ClearArea(area, directory);
        }
        return new AppCacheClearResult(removedBytes, removedFiles, failedFiles, skippedEntries);

        void ClearArea(CacheArea area, string directory)
        {
            if (!IsSafeAreaDirectory(cacheRoot, area))
            {
                skippedEntries++;
                return;
            }
            if (!Directory.Exists(directory)) return;
            try
            {
                foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
                {
                    if (area.Id == "posters" && !PosterCacheDirectory.IsOwned(Path.GetFileName(path))) continue;
                    try
                    {
                        var info = new FileInfo(path);
                        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            skippedEntries++;
                            continue;
                        }
                        var length = info.Length;
                        info.Delete();
                        removedFiles++;
                        removedBytes += length;
                    }
                    catch (Exception ex) when (IsFileSystemException(ex))
                    {
                        failedFiles++;
                    }
                }
            }
            catch (Exception ex) when (IsFileSystemException(ex))
            {
                skippedEntries++;
            }
        }
    }

    /// <summary>界面展示用字节格式化（B/KiB/MiB/GiB/TiB，非正值按 0 B）。</summary>
    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        if (bytes < 1024) return $"{bytes} B";
        var value = (double)bytes;
        var unit = 0;
        value /= 1024;
        while (value >= 1024 && unit < ByteUnits.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        while (Math.Round(value, 1, MidpointRounding.AwayFromZero) >= 1024 && unit < ByteUnits.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return value.ToString("0.0", CultureInfo.InvariantCulture) + " " + ByteUnits[unit];
    }

    private static string ResolveCacheRoot(string dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot)) throw new ArgumentException("数据根不能为空", nameof(dataRoot));
        var trimmed = dataRoot.Trim();
        if (trimmed.Any(char.IsControl)) throw new ArgumentException("数据根包含非法字符", nameof(dataRoot));
        return Path.Combine(Path.GetFullPath(trimmed), "cache");
    }

    private static string GetAreaDirectory(string cacheRoot, CacheArea area)
    {
        var path = cacheRoot;
        foreach (var segment in area.Segments)
        {
            path = Path.Combine(path, segment);
        }
        return path;
    }

    private static bool IsSafeAreaDirectory(string cacheRoot, CacheArea area) =>
        IsSafeDirectory(GetAreaDirectory(cacheRoot, area));

    private static bool IsSafeDirectory(string directory)
    {
        try
        {
            // 所有分类共用逐级检查，覆盖数据根或其父目录是联接点的情形。
            PosterCacheDirectory.EnsureSafeDirectory(directory);
            return true;
        }
        catch (Exception ex) when (IsFileSystemException(ex))
        {
            return false;
        }
    }

    private static bool TryMeasureFile(string path, out long length)
    {
        length = 0;
        try
        {
            var info = new FileInfo(path);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            length = info.Length;
            return true;
        }
        catch (Exception ex) when (IsFileSystemException(ex))
        {
            return false;
        }
    }

    private static bool IsFileSystemException(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or NotSupportedException or ArgumentException;
}
