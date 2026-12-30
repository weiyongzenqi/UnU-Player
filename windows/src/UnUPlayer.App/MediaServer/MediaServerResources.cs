using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace UnUPlayer.App.MediaServer;

/// <summary>媒体服务器播放计划与图片请求构建：DirectPlay 源选择、请求头过滤、外链字幕与安全缓存键。</summary>
public static partial class MediaServerResources
{
    private const int MaxImageDimension = 4096;
    private const char CacheKeySeparator = '\u001f';

    private static readonly HashSet<string> ReservedPlaybackHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "authorization",
        "connection",
        "content-length",
        "host",
        "keep-alive",
        "proxy-authorization",
        "proxy-connection",
        "range",
        "accept-encoding",
        "te",
        "trailer",
        "transfer-encoding",
        "upgrade",
        "x-emby-authorization",
        "x-emby-token",
    };

    [GeneratedRegex(@"^[!#$%&'*+\-.^_`|~0-9A-Za-z]+\z")]
    private static partial Regex HeaderNamePattern();

    [GeneratedRegex(@"^[A-Za-z0-9]+\z")]
    private static partial Regex ContainerPattern();

    public static MediaServerPlaybackPlan BuildDirectPlayPlan(
        MediaServerSession session,
        MediaServerPlaybackRequest request,
        MediaServerPlaybackInfo playbackInfo,
        IReadOnlyDictionary<string, string> authenticationHeaders)
    {
        request.Validate();
        session.Validate();
        if (string.IsNullOrWhiteSpace(session.ConnectionId))
        {
            throw new InvalidOperationException("媒体服务器会话缺少连接 ID");
        }

        MediaServerMediaSource? source;
        if (request.MediaSourceId is null)
        {
            source = playbackInfo.MediaSources.FirstOrDefault(s => s.SupportsDirectPlay);
        }
        else
        {
            source = playbackInfo.MediaSources.FirstOrDefault(s =>
                s.Id == request.MediaSourceId && s.SupportsDirectPlay);
        }
        if (source is null)
        {
            throw new MediaServerPlaybackUnavailableException(playbackInfo.ErrorCode);
        }

        var container = source.Container;
        var streamName = container is not null && ContainerPattern().IsMatch(container)
            ? $"stream.{container}"
            : "stream";
        var url = MediaServerUrlPolicy.BuildUrl(
            session.ApiBaseUrl,
            ["Videos", request.ItemId, streamName],
            new Dictionary<string, string?>
            {
                ["Static"] = "true",
                ["MediaSourceId"] = source.Id,
                ["PlaySessionId"] = playbackInfo.PlaySessionId,
                ["DeviceId"] = session.Client.DeviceId,
            });
        if (!string.Equals(
                MediaServerUrlPolicy.ResolveResourceUrl(session.ApiBaseUrl, url, session.AccessToken),
                url,
                StringComparison.Ordinal))
        {
            throw new MediaServerException("媒体服务器播放地址无效");
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in source.RequiredHttpHeaders)
        {
            if (string.IsNullOrWhiteSpace(name) || value is null ||
                !HeaderNamePattern().IsMatch(name) ||
                value.Any(char.IsControl) || value.Contains(',') ||
                ReservedPlaybackHeaders.Contains(name))
            {
                continue;
            }
            headers[name] = value;
        }
        foreach (var (name, value) in authenticationHeaders)
        {
            if (string.IsNullOrWhiteSpace(name) ||
                !HeaderNamePattern().IsMatch(name) ||
                string.IsNullOrEmpty(value) ||
                value.Any(char.IsControl) || value.Contains(','))
            {
                throw new MediaServerException("媒体服务器认证头无效");
            }
            headers[name] = value;
        }

        var subtitles = new List<MediaServerExternalSubtitle>();
        foreach (var stream in source.MediaStreams)
        {
            if (!stream.IsExternal || stream.Index < 0) continue;
            var subtitleUrl = MediaServerUrlPolicy.ResolveResourceUrl(
                session.ApiBaseUrl,
                stream.DeliveryUrl,
                session.AccessToken);
            if (subtitleUrl is null) continue;
            subtitles.Add(new MediaServerExternalSubtitle(
                stream.Index,
                subtitleUrl,
                stream.DisplayTitle,
                stream.Language,
                stream.Codec));
        }

        return new MediaServerPlaybackPlan(
            Vendor: session.Vendor,
            ConnectionId: session.ConnectionId,
            ServerId: session.ServerId,
            UserId: session.UserId,
            ItemId: request.ItemId,
            MediaSourceId: source.Id,
            PlaySessionId: playbackInfo.PlaySessionId,
            PlayMethod: MediaServerPlayMethod.DirectPlay,
            Url: url,
            Headers: headers,
            ExternalSubtitles: subtitles,
            DefaultSubtitleStreamIndex: source.DefaultSubtitleStreamIndex,
            InitialPositionMs: request.StartPositionMs)
        {
            FileOrigin = new MediaServerFileOrigin(session, request.ItemId, url, headers),
            TrackMap = new MediaServerTrackMap(source.MediaStreams),
        };
    }

    public static MediaServerImageRequest BuildImageRequest(
        MediaServerSession session,
        string itemId,
        MediaServerImageType imageType,
        int? imageIndex,
        string? imageTag,
        int? maxWidth,
        int? maxHeight,
        IReadOnlyDictionary<string, string> authenticationHeaders)
    {
        session.Validate();
        ValidateImageParameters(itemId, imageIndex, maxWidth, maxHeight);
        var path = new List<string> { "Items", itemId, "Images", imageType.WireName() };
        if (imageIndex is not null) path.Add(imageIndex.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var url = MediaServerUrlPolicy.BuildUrl(
            session.ApiBaseUrl,
            path,
            new Dictionary<string, string?>
            {
                ["tag"] = string.IsNullOrWhiteSpace(imageTag) ? null : imageTag,
                ["maxWidth"] = maxWidth?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["maxHeight"] = maxHeight?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
        return new MediaServerImageRequest(
            url,
            authenticationHeaders,
            BuildImageCacheKey(session.Vendor, session.ServerId, itemId, imageType, imageIndex, imageTag, maxWidth, maxHeight));
    }

    public static MediaServerImageReference BuildImageReference(
        MediaServerVendor vendor,
        string serverId,
        string itemId,
        MediaServerImageType imageType,
        int? imageIndex,
        string? imageTag,
        int? maxWidth,
        int? maxHeight)
    {
        ValidateImageParameters(itemId, imageIndex, maxWidth, maxHeight);
        return new MediaServerImageReference(
            itemId,
            imageType,
            imageIndex,
            imageTag,
            maxWidth,
            maxHeight,
            BuildImageCacheKey(vendor, serverId, itemId, imageType, imageIndex, imageTag, maxWidth, maxHeight));
    }

    private static void ValidateImageParameters(string itemId, int? imageIndex, int? maxWidth, int? maxHeight)
    {
        if (string.IsNullOrWhiteSpace(itemId)) throw new ArgumentException("图片 item ID 不能为空", nameof(itemId));
        if (itemId.Any(char.IsControl)) throw new ArgumentException("图片 item ID 包含非法字符", nameof(itemId));
        if (imageIndex is < 0) throw new ArgumentException("图片序号不能为负数", nameof(imageIndex));
        if (maxWidth is < 1 or > MaxImageDimension)
        {
            throw new ArgumentException($"图片宽度超出范围(1..{MaxImageDimension})", nameof(maxWidth));
        }
        if (maxHeight is < 1 or > MaxImageDimension)
        {
            throw new ArgumentException($"图片高度超出范围(1..{MaxImageDimension})", nameof(maxHeight));
        }
    }

    private static string BuildImageCacheKey(
        MediaServerVendor vendor,
        string serverId,
        string itemId,
        MediaServerImageType imageType,
        int? imageIndex,
        string? imageTag,
        int? maxWidth,
        int? maxHeight)
    {
        var material = string.Join(
            CacheKeySeparator,
            vendor.ToString().ToUpperInvariant(),
            serverId,
            itemId,
            imageType.WireName(),
            imageIndex?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
            imageTag ?? string.Empty,
            maxWidth?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
            maxHeight?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return Convert.ToBase64String(hash).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }
}
