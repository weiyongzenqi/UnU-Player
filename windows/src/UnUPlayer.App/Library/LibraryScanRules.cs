using UnUPlayer.App.Media;

namespace UnUPlayer.App.Library;

/// <summary>
/// 刮削库扫描纯规则（与 Android ScrapedLibraryScanner 语义一致）：
/// 缺少 season.nfo 时的季推断、明确集号优先的稳定唯一集号分配与播放 media_key 构造。
/// </summary>
public static class LibraryScanRules
{
    /// <summary>缺少 season.nfo 时，只有能与父番剧标题建立归属关系的显式季目录才允许合成季度。</summary>
    public static bool CanInferSeasonNfoForShow(IReadOnlyList<string>? parentTitleHints, string? directoryName)
    {
        var marker = SeasonDirectoryParser.Parse(directoryName);
        if (marker is null) return false;
        if (parentTitleHints is null) return false;
        foreach (var parentTitleHint in parentTitleHints)
        {
            if (SeasonDirectoryParser.IsLikelySeasonOfShow(parentTitleHint, marker)) return true;
        }
        return false;
    }

    /// <summary>
    /// 缺少季度 NFO 时，严格模式要求每个视频均有与目录一致的 SxxExx。
    /// 自动模式可按锚点规则接纳未写季号的文件，已标明的季号仍须与目录一致。
    /// </summary>
    public static SeasonNfo? InferSeasonNfoFromDirectoryAndVideos(
        string? directoryName,
        IReadOnlyList<MediaEntry>? videoFiles,
        bool allowMissingVideoSeason = false)
    {
        var directorySeason = SeasonDirectoryParser.Parse(directoryName)?.InheritedSeasonNumber;
        if (directorySeason is null) return null;
        if (videoFiles is null || videoFiles.Count == 0) return null;
        if (ResolveVideoSeason(directorySeason, videoFiles, allowMissingVideoSeason) is null) return null;
        return new SeasonNfo(directorySeason.Value, $"第 {directorySeason.Value} 季", null, null);
    }

    // 无显式目录季号时优先使用唯一的文件季号。任何两条明确证据相互矛盾都不猜测。
    internal static int? ResolveVideoSeason(int? directorySeason, IReadOnlyList<MediaEntry> videoFiles,
        bool allowMissingVideoSeason = true, int fallbackSeason = 1)
    {
        var season = directorySeason;
        foreach (var video in videoFiles)
        {
            var videoSeason = EpisodeNumberExtractor.ExtractSeason(video.Name);
            if (videoSeason is null && allowMissingVideoSeason) continue;
            if (videoSeason is null || (season.HasValue && videoSeason != season)) return null;
            season = videoSeason;
        }
        return season ?? fallbackSeason;
    }

    /// <summary>
    /// 保留第一次出现的明确集号；重复或缺失集号从所有保留备选之后分配稳定唯一值，
    /// 避免唯一约束冲突导致整部番剧事务回滚。
    /// </summary>
    public static IReadOnlyList<int> AssignStableEpisodeNumbers(
        IReadOnlyList<int?> candidates,
        IReadOnlyList<bool>? preferred = null)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        preferred ??= new bool[candidates.Count];
        if (preferred.Count != candidates.Count)
        {
            throw new ArgumentException("preferred 长度必须与 candidates 一致", nameof(preferred));
        }
        var reserved = new HashSet<int>();
        foreach (var candidate in candidates)
        {
            if (candidate.HasValue) reserved.Add(candidate.Value);
        }
        var used = new HashSet<int>();
        var assigned = new int?[candidates.Count];
        for (var i = 0; i < candidates.Count; i++)
        {
            if (preferred[i] && candidates[i] is int value && used.Add(value))
            {
                assigned[i] = value;
            }
        }
        for (var i = 0; i < candidates.Count; i++)
        {
            if (assigned[i] is null && candidates[i] is int value && used.Add(value))
            {
                assigned[i] = value;
            }
        }
        var maxReserved = 0;
        foreach (var value in reserved)
        {
            if (value > maxReserved) maxReserved = value;
        }
        var fallback = Math.Max(0, maxReserved) + 1;
        var result = new int[candidates.Count];
        for (var i = 0; i < candidates.Count; i++)
        {
            if (assigned[i] is int existing)
            {
                result[i] = existing;
                continue;
            }
            while (reserved.Contains(fallback) || used.Contains(fallback)) fallback++;
            result[i] = fallback;
            used.Add(fallback);
            fallback++;
        }
        return result;
    }

    /// <summary>按来源类型构造与播放记录一致的稳定 media_key；连接 Id 无效时返回 null。</summary>
    public static string? ComputeMediaKey(MediaSourceKind sourceKind, string? connectionId, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        switch (sourceKind)
        {
            case MediaSourceKind.Local:
                try
                {
                    return MediaKeys.Local(path);
                }
                catch
                {
                    return null;
                }
            case MediaSourceKind.WebDav:
                return MediaKeys.TryCreateWebDav(connectionId, path, out var webDavKey) ? webDavKey : null;
            case MediaSourceKind.Smb:
                if (string.IsNullOrWhiteSpace(connectionId)) return null;
                var key = MediaKeys.Smb(connectionId, path);
                return MediaKeys.TryParseSmb(key, out _, out _) ? key : null;
            default:
                return null;
        }
    }
}
