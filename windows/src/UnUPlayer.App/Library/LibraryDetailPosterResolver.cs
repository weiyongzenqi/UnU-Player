using UnUPlayer.App.Media;

namespace UnUPlayer.App.Library;

/// <summary>本地番剧详情海报路径选择与候选加载：季海报优先，缺失或加载失败时回退总海报。</summary>
public static class LibraryDetailPosterResolver
{
    /// <summary>按原比例缩小到解码预算，不放大原图。异常尺寸在创建位图前拒绝。</summary>
    internal static (int Width, int Height)? DecodeSize(uint width, uint height, bool backdrop)
    {
        if (width == 0 || height == 0 || (ulong)width * height > 64_000_000) return null;
        var scale = Math.Min(1, Math.Min((backdrop ? 1280d : 340d) / width, (backdrop ? 720d : 510d) / height));
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    /// <summary>
    /// 仅在后台线程调用。重匹配失败可能保留旧缓存路径，展示前要再次核对条目和季度。
    /// 本地文件必须仍属于已添加的库；缓存从数据根向下检查，拒绝重解析点。
    /// </summary>
    internal static string? ResolveFile(
        string path, LibraryShowRecord show, LibrarySeasonRecord? season, bool backdrop,
        string? localRoot, string dataRoot, string cacheDir)
    {
        if (!Path.IsPathFullyQualified(path)) return null;
        var full = Path.GetFullPath(path);
        var extension = Path.GetExtension(full).ToLowerInvariant();
        if (extension is not (".jpg" or ".jpeg" or ".png" or ".webp")) return null;
        if (LocalPathUtil.IsWithinRoot(cacheDir, full))
        {
            if (!LocalPathUtil.IsWithinRoot(dataRoot, cacheDir) ||
                !string.Equals(Path.GetDirectoryName(full), LocalPathUtil.Normalize(cacheDir), StringComparison.OrdinalIgnoreCase)) return null;
            // 数据库路径只证明原图身份。淘汰后重新下载或替换扩展名时，同键最新文件才是展示候选。
            var key = Path.GetFileNameWithoutExtension(full);
            string? current;
            if (show.SourceKind is "webdav" or "smb" && key.StartsWith("source-", StringComparison.Ordinal))
            {
                current = RemoteLibraryArtwork.Resolve(cacheDir, full, show.LibraryId, show.ShowPath,
                    backdrop ? "backdrop" : "poster");
                if (current is null && !backdrop && season is not null && season.ShowId == show.Id)
                    current = RemoteLibraryArtwork.Resolve(cacheDir, full, show.LibraryId, show.ShowPath,
                        $"s{season.SeasonNumber}");
                if (current is null) return null;
            }
            else if (!backdrop && show.BangumiSubjectId is > 0 && key == $"bangumi-{show.BangumiSubjectId}")
            {
                current = LibraryPosterCache.TryGetCachedPath(cacheDir, show.BangumiSubjectId.Value);
            }
            else if (show.TmdbId is > 0 and <= 10_000_000_000)
            {
                var id = show.TmdbId.Value;
                if (key == (backdrop ? $"tmdb-{id}-backdrop" : $"tmdb-{id}-poster"))
                    current = LibraryPosterCache.TryGetCachedTmdbPath(cacheDir, id, backdrop);
                else if (!backdrop && season is { SeasonNumber: >= 0 and <= 99 } &&
                         season.ShowId == show.Id && key == $"tmdb-{id}-s{season.SeasonNumber}")
                    current = LibraryPosterCache.TryGetCachedTmdbPath(cacheDir, id, seasonNumber: season.SeasonNumber);
                else return null;
            }
            else return null;
            using var cache = new LocalMediaSource(dataRoot);
            if (current is not null) return cache.SafeExistingPath(current);
            // 旧版离线 .jpeg 仅允许使用已核验的原路径，不扩展自动清理的文件范围。
            if (extension != ".jpeg") return null;
            try
            {
                PosterCacheDirectory.EnsureSafeDirectory(cacheDir);
                var legacy = new FileInfo(full);
                return legacy.Exists && legacy.Length is > 0 and <= LibraryPosterCache.MaxPosterBytes
                    ? cache.SafeExistingPath(full) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
        if (localRoot is null || !Path.IsPathFullyQualified(show.ShowPath) ||
            !LocalPathUtil.IsWithinRoot(show.ShowPath, full)) return null;
        if (backdrop && !LocalLibraryScanner.IsLocalFanartPath(show.SourceKind, show.ShowPath, full)) return null;
        using var source = new LocalMediaSource(localRoot);
        return source.SafeExistingPath(full);
    }

    /// <summary>
    /// 校验单集 TMDB 在线剧照缓存路径：支持按 TMDB 坐标命名的缓存文件与导入时生成的来源归属缓存文件；
    /// 展示、另存与大图预览都必须通过此校验，季/集坐标不匹配时拒绝。
    /// </summary>
    internal static string? ResolveEpisodeStill(
        string path, LibraryShowRecord show, LibraryEpisodeRecord episode, string dataRoot, string cacheDir)
    {
        if (show.IsScanPreview || show.TmdbId is not (long tmdbId and > 0 and <= 10_000_000_000)) return null;
        if (episode.SeasonNumber is < 0 or > 99 || episode.EpisodeNumber is < 0 or > 99_999) return null;
        if (!Path.IsPathFullyQualified(path)) return null;
        var full = Path.GetFullPath(path);
        var extension = Path.GetExtension(full).ToLowerInvariant();
        if (extension is not (".jpg" or ".jpeg" or ".png" or ".webp")) return null;
        if (!LocalPathUtil.IsWithinRoot(dataRoot, cacheDir) ||
            !LocalPathUtil.IsWithinRoot(cacheDir, full) ||
            !string.Equals(Path.GetDirectoryName(full), LocalPathUtil.Normalize(cacheDir), StringComparison.OrdinalIgnoreCase))
            return null;
        var key = Path.GetFileNameWithoutExtension(full);
        string? current;
        if (key == $"tmdb-{tmdbId}-s{episode.SeasonNumber}e{episode.EpisodeNumber}")
        {
            current = LibraryPosterCache.TryGetCachedTmdbEpisodeStillPath(cacheDir, tmdbId,
                episode.SeasonNumber, episode.EpisodeNumber);
        }
        else if (key.StartsWith("source-", StringComparison.Ordinal) &&
                 episode.TmdbStillPath is { Length: > 0 } stored &&
                 string.Equals(Path.GetFullPath(stored), full, StringComparison.OrdinalIgnoreCase))
        {
            current = RemoteLibraryArtwork.Resolve(cacheDir, full, show.LibraryId, show.ShowPath,
                $"s{episode.SeasonNumber}e{episode.EpisodeNumber}");
        }
        else
        {
            return null;
        }
        if (current is null) return null;
        using var cache = new LocalMediaSource(dataRoot);
        return cache.SafeExistingPath(current);
    }

    public static IReadOnlyList<string> ResolvePaths(string? showPosterPath, string? seasonPosterPath)
    {
        var season = Normalize(seasonPosterPath);
        var show = Normalize(showPosterPath);
        var paths = new List<string>(2);
        if (season is not null) paths.Add(season);
        if (show is not null && !string.Equals(show, season, StringComparison.OrdinalIgnoreCase))
        {
            paths.Add(show);
        }
        return paths;
    }

    /// <summary>按顺序尝试候选加载器，返回首个可用结果；请求失效时提前结束并丢弃过期结果。</summary>
    public static async Task<T?> LoadFirstAvailableAsync<T>(
        IReadOnlyList<string>? paths,
        Func<string, Task<T?>> loadAsync,
        Func<bool> isCurrent,
        Action<Exception>? onFailure = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(loadAsync);
        ArgumentNullException.ThrowIfNull(isCurrent);
        if (paths is null) return null;
        foreach (var path in paths)
        {
            if (!isCurrent()) return null;
            T? value;
            try
            {
                value = await loadAsync(path);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                onFailure?.Invoke(ex);
                continue;
            }
            if (value is null) continue;
            return isCurrent() ? value : null;
        }
        return null;
    }

    private static string? Normalize(string? path)
    {
        var trimmed = path?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }
}
