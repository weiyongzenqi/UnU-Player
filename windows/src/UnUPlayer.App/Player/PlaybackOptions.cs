using System.Globalization;
using System.IO;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Player;

/// <summary>播放选项规范化与 mpv 初始化参数映射；解码/音频后端/缓存修改在关闭并重新打开播放器窗口后生效。</summary>
public static class PlaybackOptions
{
    public const string DefaultHwdec = "auto-safe";
    public const string DefaultAudioOutput = "";
    public const string DefaultAudioDevice = "";
    public const int DefaultCacheSizeMiB = 32;
    public const int DefaultCacheSecs = 20;

    private static readonly string[] HwdecValues = ["auto-safe", "d3d11va", "d3d11va-copy", "no"];
    private static readonly string[] AudioOutputValues = [DefaultAudioOutput, "wasapi"];
    private static readonly int[] CacheSizeOptions = [16, 32, 64, 128, 256, 512];
    private static readonly int[] CacheSecsOptions = [10, 20, 30, 60, 120];

    public static string NormalizeHwdec(string? value)
    {
        var normalized = (value ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized == "auto") normalized = DefaultHwdec;
        return HwdecValues.Contains(normalized, StringComparer.Ordinal)
            ? normalized
            : DefaultHwdec;
    }

    public static string NormalizeAudioOutput(string? value)
    {
        var normalized = (value ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized == "auto") normalized = DefaultAudioOutput;
        return AudioOutputValues.Contains(normalized, StringComparer.Ordinal)
            ? normalized
            : DefaultAudioOutput;
    }

    /// <summary>设置页下拉使用的音频后端标签：空值以显式 auto 标签表示，避免依赖空字符串 Tag。</summary>
    public static string AudioOutputTag(string? value)
    {
        var normalized = NormalizeAudioOutput(value);
        return normalized.Length == 0 ? "auto" : normalized;
    }

    /// <summary>规范化 mpv audio-device 设备名：空/auto 表示自动，拒绝控制字符与超长值。</summary>
    public static string NormalizeAudioDevice(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        if (text.Length == 0) return DefaultAudioDevice;
        if (text.Equals("auto", StringComparison.OrdinalIgnoreCase)) return DefaultAudioDevice;
        if (text.Length > 256 || text.Any(char.IsControl)) return DefaultAudioDevice;
        return text;
    }

    /// <summary>设置页下拉使用的音频设备标签：空值以显式 auto 标签表示。</summary>
    public static string AudioDeviceTag(string? value)
    {
        var normalized = NormalizeAudioDevice(value);
        return normalized.Length == 0 ? "auto" : normalized;
    }

    /// <summary>判断设备名是否属于指定音频后端；自动后端（空）接受全部设备，显式后端只接受同名或“后端/”前缀设备。</summary>
    public static bool IsAudioDeviceCompatible(string? audioOutput, string? audioDevice)
    {
        var output = NormalizeAudioOutput(audioOutput);
        var device = NormalizeAudioDevice(audioDevice);
        if (output.Length == 0 || device.Length == 0) return true;
        return device.Equals(output, StringComparison.OrdinalIgnoreCase) ||
               device.StartsWith(output + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>按音频后端过滤设备列表，避免展示会被 ao 选项静默忽略的设备。</summary>
    public static IReadOnlyList<AudioDeviceOption> FilterAudioDevicesForOutput(
        IReadOnlyList<AudioDeviceOption> devices,
        string? audioOutput)
    {
        var output = NormalizeAudioOutput(audioOutput);
        if (output.Length == 0) return devices;
        var filtered = new List<AudioDeviceOption>(devices.Count);
        foreach (var device in devices)
        {
            if (IsAudioDeviceCompatible(output, device.Name)) filtered.Add(device);
        }
        return filtered;
    }

    /// <summary>规范化与当前音频后端匹配的设备名；不匹配时回落为空（自动）。</summary>
    public static string NormalizeAudioDeviceForOutput(string? audioOutput, string? audioDevice)
    {
        var output = NormalizeAudioOutput(audioOutput);
        var device = NormalizeAudioDevice(audioDevice);
        return IsAudioDeviceCompatible(output, device) ? device : DefaultAudioDevice;
    }

    public static int NormalizeCacheSize(int value) =>
        Nearest(CacheSizeOptions, value, DefaultCacheSizeMiB);

    public static int NormalizeCacheSecs(int value) =>
        Nearest(CacheSecsOptions, value, DefaultCacheSecs);

    /// <summary>把选定缓存总量拆成前向 3/4 与回缓存 1/4，保证两者合计不超过用户预算。</summary>
    public static void SplitCacheBudget(int cacheSizeMiB, out int forwardMiB, out int backMiB)
    {
        var total = NormalizeCacheSize(cacheSizeMiB);
        forwardMiB = total * 3 / 4;
        backMiB = total - forwardMiB;
    }

    /// <summary>构造 mpv_initialize 之前的初始化选项；默认自动音频后端不显式设置 ao。</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> BuildMpvInitOptions(PlaybackSettings settings)
    {
        var hwdec = NormalizeHwdec(settings.Hwdec);
        var audioOutput = NormalizeAudioOutput(settings.AudioOutput);
        var audioDevice = NormalizeAudioDeviceForOutput(audioOutput, settings.AudioDevice);
        SplitCacheBudget(settings.CacheSizeMiB, out var forwardMiB, out var backMiB);
        var cacheSecs = NormalizeCacheSecs(settings.CacheSecs);
        var options = new List<KeyValuePair<string, string>>
        {
            new("hwdec", hwdec),
            new("cache", "yes"),
            new("demuxer-max-bytes", $"{forwardMiB}MiB"),
            new("demuxer-max-back-bytes", $"{backMiB}MiB"),
            new("demuxer-seekable-cache", "yes"),
            new("cache-secs", cacheSecs.ToString(CultureInfo.InvariantCulture)),
            new("cache-on-disk", "no"),
        };
        if (audioOutput.Length > 0)
        {
            options.Add(new("ao", audioOutput));
        }
        if (audioDevice.Length > 0)
        {
            options.Add(new("audio-device", audioDevice));
        }
        return options;
    }

    // 在初始化时保存预算。后续文件选项只属于当前播放项，切到网络来源后 mpv 自动恢复初始化预算。
    internal static bool CanReduceLocalReadAhead(PlaybackSettings settings) =>
        settings.ReduceLocalReadAhead && settings.CacheSizeMiB == DefaultCacheSizeMiB &&
        settings.CacheSecs == DefaultCacheSecs;

    // 从 mpv 事件线程调用。UNC、映射网络盘、可移动设备、网络协议和无法判定的路径保持原缓存。
    internal static bool IsFixedLocalFile(string path, Func<string, DriveType>? getDriveType = null,
        Func<string, FileAttributes>? getAttributes = null)
    {
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
            path[2] is not ('\\' or '/')) return false;
        try
        {
            var file = Path.GetFullPath(path);
            var root = file[..3];
            if ((getDriveType is null ? new DriveInfo(root).DriveType : getDriveType(root)) != DriveType.Fixed)
                return false;
            // 从盘根逐层检查，遇到连接点、挂载卷或符号链接即停止，避免探测链接指向的网络文件。
            getAttributes ??= File.GetAttributes;
            for (var start = root.Length; start < file.Length;)
            {
                var end = file.IndexOf('\\', start);
                var attributes = getAttributes(end < 0 ? file : file[..end]);
                if ((attributes & FileAttributes.ReparsePoint) != 0) return false;
                if (end < 0) return (attributes & FileAttributes.Directory) == 0;
                start = end + 1;
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    internal static string? FileOptions(double startSeconds, bool reduceLocalReadAhead)
    {
        var start = double.IsFinite(startSeconds) && startSeconds > 0.5
            ? "start=" + startSeconds.ToString("0.###", CultureInfo.InvariantCulture) : null;
        if (!reduceLocalReadAhead) return start;
        // 保留可回退的预读缓存。高码率视频按字节限制，普通片源按时长限制。
        const string cache = "cache-secs=3,demuxer-max-bytes=8MiB,demuxer-max-back-bytes=2MiB";
        return start is null ? cache : start + "," + cache;
    }

    private static int Nearest(int[] options, int value, int fallback)
    {
        if (options.Length == 0) return fallback;
        var best = options[0];
        var bestDiff = Math.Abs((long)value - best);
        for (var i = 1; i < options.Length; i++)
        {
            var candidate = options[i];
            var diff = Math.Abs((long)value - candidate);
            if (diff < bestDiff || (diff == bestDiff && candidate < best))
            {
                best = candidate;
                bestDiff = diff;
            }
        }
        return best;
    }
}
