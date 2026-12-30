using UnUPlayer.App.Media;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Library;

internal sealed record LibraryShowCacheClearResult(int RemovedFiles, int FailedFiles);

/// <summary>
/// 单番剧图片缓存清理：删除该番剧引用的在线海报键、TMDB 季海报/单集剧照键、远程源缓存槽位
/// 与本地抽帧集照缓存；跳过 keepShow 仍引用的文件，不删除来源目录内的本地图片或重解析点。
/// </summary>
internal static class LibraryShowCacheCleaner
{
    internal static LibraryShowCacheClearResult ClearShowFiles(
        LibraryShowRecord show,
        string cacheDir,
        string dataRoot,
        LibraryShowRecord? keepShow = null)
    {
        if (string.IsNullOrWhiteSpace(cacheDir) || !Path.IsPathFullyQualified(cacheDir)) return new(0, 0);
        string normalizedCache;
        try
        {
            normalizedCache = LocalPathUtil.Normalize(cacheDir);
            PosterCacheDirectory.EnsureSafeDirectory(normalizedCache);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new(0, 0);
        }
        if (!Directory.Exists(normalizedCache)) return new(0, 0);

        var keep = CollectReferencedPaths(keepShow, normalizedCache);
        var removed = 0;
        var failed = 0;
        var cacheKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (show.BangumiSubjectId is > 0)
            cacheKeys.Add($"bangumi-{show.BangumiSubjectId.Value}");
        if (show.TmdbId is > 0 and <= 10_000_000_000)
        {
            var tmdbId = show.TmdbId.Value;
            cacheKeys.Add($"tmdb-{tmdbId}-poster");
            cacheKeys.Add($"tmdb-{tmdbId}-backdrop");
            foreach (var season in show.Seasons)
            {
                cacheKeys.Add($"tmdb-{tmdbId}-s{season.SeasonNumber}");
                foreach (var episode in season.Episodes)
                    cacheKeys.Add($"tmdb-{tmdbId}-s{season.SeasonNumber}e{episode.EpisodeNumber}");
            }
        }
        foreach (var key in cacheKeys)
        {
            foreach (var extension in LibraryPosterCache.KnownExtensions)
            {
                var path = Path.Combine(normalizedCache, $"{key}.{extension}");
                DeleteRegularFile(path, keep, ref removed, ref failed);
            }
        }

        // 本地抽帧集照与海报共用海报缓存目录；按当前抽帧设置计算稳定缓存路径并清理。
        if (show.SourceKind == "local" && !string.IsNullOrWhiteSpace(dataRoot))
        {
            var library = SettingsStore.Current.Library;
            foreach (var season in show.Seasons)
            {
                foreach (var episode in season.Episodes)
                {
                    if (string.IsNullOrWhiteSpace(episode.VideoPath)) continue;
                    string thumbPath;
                    try
                    {
                        thumbPath = EpisodeThumbnailPolicy.BuildCachePath(
                            dataRoot,
                            episode.VideoPath,
                            episode.FileSize,
                            library.EpisodeThumbnailPositionMode,
                            library.EpisodeThumbnailPercent,
                            library.EpisodeThumbnailSeconds);
                        if (!LocalPathUtil.IsWithinRoot(normalizedCache, thumbPath)) continue;
                    }
                    catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
                    {
                        continue;
                    }
                    DeleteRegularFile(thumbPath, keep, ref removed, ref failed);
                }
            }
        }

        removed += RemoteLibraryArtwork.ClearShowCacheFiles(normalizedCache, show, keep, out var sourceFailed);
        failed += sourceFailed;
        return new LibraryShowCacheClearResult(removed, failed);
    }

    private static HashSet<string> CollectReferencedPaths(LibraryShowRecord? show, string cacheDir)
    {
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (show is null) return keep;
        void Keep(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return;
            try
            {
                var full = Path.GetFullPath(path);
                if (LocalPathUtil.IsWithinRoot(cacheDir, full)) keep.Add(full);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
            {
                // 非本地路径或格式异常忽略
            }
        }
        Keep(show.PosterPath);
        Keep(show.FanartPath);
        Keep(show.ClearlogoPath);
        foreach (var season in show.Seasons)
        {
            Keep(season.SeasonPosterPath);
            foreach (var episode in season.Episodes)
            {
                Keep(episode.ThumbPath);
                Keep(episode.TmdbStillPath);
            }
        }
        return keep;
    }

    private static void DeleteRegularFile(
        string path,
        IReadOnlySet<string> keep,
        ref int removed,
        ref int failed)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return;
            var full = info.FullName;
            if (keep.Contains(full) || (info.Attributes & FileAttributes.ReparsePoint) != 0) return;
            info.Delete();
            removed++;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failed++;
        }
    }
}
