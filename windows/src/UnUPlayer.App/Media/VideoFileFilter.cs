namespace UnUPlayer.App.Media;

/// <summary>视频文件扩展名白名单过滤（URL 顶级域如 .com/.tv 不在白名单内，自然不会误判）。</summary>
public static class VideoFileFilter
{
    public static readonly IReadOnlyList<string> Extensions =
    [
        "mp4", "mkv", "webm", "avi", "mov", "flv", "m4v",
        "mpg", "mpeg", "m2ts", "ts", "mts", "vob", "ogv",
        "3gp", "wmv", "rm", "rmvb",
    ];

    private static readonly HashSet<string> VideoExtensions = new(Extensions, StringComparer.OrdinalIgnoreCase);

    public static bool IsVideoFile(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        var dot = name.LastIndexOf('.');
        if (dot < 0 || dot == name.Length - 1) return false;
        var ext = name[(dot + 1)..];
        return VideoExtensions.Contains(ext);
    }
}
