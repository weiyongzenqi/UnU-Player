using System.IO;
using UnUPlayer.App.Media;

namespace UnUPlayer.App.MediaServer;

/// <summary>媒体服务器外部字幕下载器：校验字幕地址、按内容类型选择扩展名并通过专用传输原子写入独立临时文件。</summary>
public sealed class MediaServerExternalSubtitleLoader
{
    public const long DefaultMaxSubtitleBytes = 16 * 1024 * 1024;
    public const string TempFilePrefix = "sub-";

    private static readonly HashSet<string> SubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".srt", ".ass", ".ssa", ".vtt", ".sub", ".idx", ".sup",
    };

    private readonly IMediaServerTransport _transport;

    public MediaServerExternalSubtitleLoader(IMediaServerTransport transport)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
    }

    public async Task<string> DownloadAsync(
        PlayableExternalSubtitle subtitle,
        IReadOnlyDictionary<string, string>? headers,
        string directory,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(subtitle);
        if (!IsValidSubtitleUrl(subtitle.Url))
        {
            throw new ArgumentException("媒体服务器字幕地址无效", nameof(subtitle));
        }
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("字幕缓存目录不能为空", nameof(directory));
        }
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        var fileName = TempFilePrefix + Guid.NewGuid().ToString("N") + ChooseExtension(subtitle.Codec, subtitle.Url);
        var destination = Path.Combine(directory, fileName);
        var request = new MediaServerHttpRequest(
            "subtitle",
            MediaServerHttpMethod.Get,
            subtitle.Url,
            headers ?? new Dictionary<string, string>()) { ApiBaseUrl = subtitle.ApiBaseUrl };
        await _transport.DownloadToFileAsync(request, destination, DefaultMaxSubtitleBytes, ct).ConfigureAwait(false);
        return destination;
    }

    public static bool IsValidSubtitleUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            url.Any(char.IsControl) ||
            url.Contains('\\') ||
            url.Contains('#'))
        {
            return false;
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment)) return false;
        return MediaServerUrlPolicy.CredentialFreeUrlOrNull(url, string.Empty) is not null;
    }

    /// <summary>清理临时目录中超过截止时间的字幕下载残留（含 .part）；目录不存在返回 0。</summary>
    public static int CleanupStaleFiles(string directory, DateTime cutoffUtc)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return 0;
        var removed = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, TempFilePrefix + "*"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoffUtc)
                    {
                        File.Delete(file);
                        removed++;
                    }
                }
                catch
                {
                    // 单个残留文件清理失败不影响启动。
                }
            }
        }
        catch
        {
            // 目录枚举失败不阻断启动。
        }
        return removed;
    }

    public static string ChooseExtension(string? codec, string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var pathExtension = Path.GetExtension(uri.AbsolutePath);
            if (SubtitleExtensions.Contains(pathExtension)) return pathExtension.ToLowerInvariant();
        }
        return (codec ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "subrip" or "srt" => ".srt",
            "ass" => ".ass",
            "ssa" => ".ssa",
            "webvtt" or "vtt" => ".vtt",
            "sup" or "pgs" => ".sup",
            "microdvd" or "sub" => ".sub",
            "vobsub" or "idx" => ".idx",
            _ => ".srt",
        };
    }
}
