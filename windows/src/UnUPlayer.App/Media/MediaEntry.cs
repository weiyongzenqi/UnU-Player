using System.Globalization;

namespace UnUPlayer.App.Media;

/// <summary>目录项（WebDAV/SMB/本地等媒体源列出的文件或子目录）。</summary>
public sealed record MediaEntry(
    string Name,
    string Path,
    bool IsDirectory,
    long Size = 0,
    long LastModified = 0,
    string? MimeType = null,
    long? TmdbId = null,
    long? SeasonNumber = null,
    long? EpisodeNumber = null)
{
    public string? KindLabelOverride { get; init; }
    public string? DetailOverride { get; init; }
    public string? ImageUrl { get; init; }
    public double? ResumePositionSeconds { get; init; }

    public string KindLabel => !string.IsNullOrWhiteSpace(KindLabelOverride)
        ? KindLabelOverride!
        : IsDirectory
            ? "目录"
            : System.IO.Path.GetExtension(Name).TrimStart('.').ToUpperInvariant() is { Length: > 0 } ext ? ext : "文件";

    public string DetailText
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(DetailOverride)) return DetailOverride!;
            if (IsDirectory) return "文件夹";
            var size = FormatSize(Size);
            // 远端时间可能误填为微秒或 ticks。绑定阶段不得因单条异常时间中断整个目录。
            if (LastModified is <= 0 or > 253402300799999L) return size;
            var time = DateTimeOffset.FromUnixTimeMilliseconds(LastModified).ToLocalTime();
            return $"{size} · {time:yyyy-MM-dd HH:mm}";
        }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 0) return "0 B";
        if (bytes < 1024) return $"{bytes} B";
        double value = bytes;
        string[] units = ["KB", "MB", "GB", "TB"];
        var unitIndex = -1;
        do
        {
            value /= 1024;
            unitIndex++;
        } while (value >= 1024 && unitIndex < units.Length - 1);
        return (value >= 100
            ? value.ToString("0", CultureInfo.InvariantCulture)
            : value.ToString("0.#", CultureInfo.InvariantCulture)) + " " + units[unitIndex];
    }
}
