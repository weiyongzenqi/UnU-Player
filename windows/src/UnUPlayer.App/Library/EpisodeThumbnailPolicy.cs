using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace UnUPlayer.App.Library;

/// <summary>本地集照抽帧位置模式。</summary>
public enum EpisodeThumbnailPositionMode
{
    Percent,
    Seconds,
}

/// <summary>单集集照生成决策：已有源集照/缓存时跳过，缺少本地视频时记录不可用，否则抽帧。</summary>
public enum EpisodeThumbnailPlan
{
    Generate,
    SkipExisting,
    SkipUnavailable,
}

/// <summary>本地集照抽帧位置、缓存路径与设置归一化策略。</summary>
public static class EpisodeThumbnailPolicy
{
    public const string ModePercent = "percent";
    public const string ModeSeconds = "seconds";
    public const int DefaultPercent = 10;
    public const int DefaultSeconds = 30;
    public const int MaxPercent = 50;
    public const int MaxSeconds = 3600;
    public const int MaxFileSizeChars = 4096;

    public static string NormalizeMode(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        if (text.Equals(ModeSeconds, StringComparison.OrdinalIgnoreCase)) return ModeSeconds;
        return ModePercent;
    }

    public static EpisodeThumbnailPositionMode ParseMode(string? value) =>
        NormalizeMode(value) == ModeSeconds ? EpisodeThumbnailPositionMode.Seconds : EpisodeThumbnailPositionMode.Percent;

    public static string ModeTag(EpisodeThumbnailPositionMode mode) =>
        mode == EpisodeThumbnailPositionMode.Seconds ? ModeSeconds : ModePercent;

    public static int NormalizePercent(int value) => Math.Clamp(value, 0, MaxPercent);

    public static int NormalizeSeconds(int value) => Math.Clamp(value, 1, MaxSeconds);

    /// <summary>
    /// 源端/NFO 集照（ThumbPath 非空）始终优先且不抽帧；已有非空本地缓存也跳过；
    /// 无源集照且缺少本地视频路径时标记不可用；其余需要抽帧。
    /// </summary>
    public static EpisodeThumbnailPlan Plan(
        bool hasStoredThumbPath,
        bool hasVideoPath,
        bool cacheFileExists)
    {
        if (hasStoredThumbPath || cacheFileExists) return EpisodeThumbnailPlan.SkipExisting;
        if (!hasVideoPath) return EpisodeThumbnailPlan.SkipUnavailable;
        return EpisodeThumbnailPlan.Generate;
    }

    public static double ResolveSeconds(double durationSeconds, string? mode, int percent, int seconds) =>
        ResolveSeconds(durationSeconds, ParseMode(mode), percent, seconds);

    /// <summary>
    /// 抽帧位置换算（与 Android 端语义一致）：
    /// 百分比模式取 duration * percent / 100 并限制在 [0, duration]，未知时长回落 0；
    /// 秒数模式在未知时长时回落 0，短于目标秒数时回落 10% 时长，其余取目标秒数。
    /// </summary>
    public static double ResolveSeconds(
        double durationSeconds,
        EpisodeThumbnailPositionMode mode,
        int percent,
        int seconds)
    {
        var duration = double.IsFinite(durationSeconds) && durationSeconds > 0 ? durationSeconds : 0;
        double result;
        if (mode == EpisodeThumbnailPositionMode.Percent)
        {
            var normalizedPercent = NormalizePercent(percent);
            result = duration > 0 ? Math.Clamp(duration * normalizedPercent / 100d, 0, duration) : 0;
        }
        else if (duration <= 0)
        {
            result = 0;
        }
        else
        {
            var normalizedSeconds = NormalizeSeconds(seconds);
            result = normalizedSeconds >= duration ? duration * 0.1d : normalizedSeconds;
        }
        return double.IsFinite(result) && result > 0 ? Math.Min(result, duration) : 0;
    }

    /// <summary>
    /// 根据视频路径、文件大小与归一化抽帧位置生成稳定的集照缓存文件名；
    /// 修改位置模式或对应数值后会更换缓存键并重新抽帧。
    /// </summary>
    public static string BuildCacheFileName(
        string? videoPath,
        long fileSize,
        string? positionMode,
        int percent,
        int seconds)
    {
        var normalizedPath = (videoPath ?? string.Empty).Trim();
        if (normalizedPath.Length > MaxFileSizeChars) normalizedPath = normalizedPath[..MaxFileSizeChars];
        normalizedPath = normalizedPath.Replace('/', '\\').ToUpperInvariant();
        var size = Math.Max(0, fileSize).ToString(CultureInfo.InvariantCulture);
        var mode = NormalizeMode(positionMode);
        var positionKey = mode == ModeSeconds
            ? $"seconds:{NormalizeSeconds(seconds)}"
            : $"percent:{NormalizePercent(percent)}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedPath + "\n" + size + "\n" + positionKey));
        return $"ep_{Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant()}.jpg";
    }

    /// <summary>构造数据根 cache/library/posters 下的本地集照路径。</summary>
    public static string BuildCachePath(
        string dataRoot,
        string? videoPath,
        long fileSize,
        string? positionMode,
        int percent,
        int seconds)
    {
        if (string.IsNullOrWhiteSpace(dataRoot)) throw new ArgumentException("数据根不能为空", nameof(dataRoot));
        var trimmed = dataRoot.Trim();
        if (trimmed.Any(char.IsControl)) throw new ArgumentException("数据根包含非法字符", nameof(dataRoot));
        return Path.Combine(
            Path.GetFullPath(trimmed),
            "cache",
            "library",
            "posters",
            BuildCacheFileName(videoPath, fileSize, positionMode, percent, seconds));
    }
}
