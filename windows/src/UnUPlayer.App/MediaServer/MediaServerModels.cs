using System.Globalization;
using UnUPlayer.App.Media;

namespace UnUPlayer.App.MediaServer;

public enum MediaServerVendor
{
    Jellyfin,
    Emby,
}

public static class MediaServerVendorExtensions
{
    public static MediaSourceKind SourceKind(this MediaServerVendor vendor) => vendor switch
    {
        MediaServerVendor.Jellyfin => MediaSourceKind.Jellyfin,
        MediaServerVendor.Emby => MediaSourceKind.Emby,
        _ => throw new ArgumentOutOfRangeException(nameof(vendor)),
    };

    public static string DisplayName(this MediaServerVendor vendor) => vendor switch
    {
        MediaServerVendor.Jellyfin => "Jellyfin",
        MediaServerVendor.Emby => "Emby",
        _ => throw new ArgumentOutOfRangeException(nameof(vendor)),
    };
}

/// <summary>媒体服务器客户端身份；用于 MediaBrowser/Emby 认证头与设备识别。</summary>
public sealed record MediaServerClientIdentity(
    string ClientName,
    string ClientVersion,
    string DeviceName,
    string DeviceId)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ClientName)) throw new ArgumentException("客户端名称不能为空", nameof(ClientName));
        if (string.IsNullOrWhiteSpace(ClientVersion)) throw new ArgumentException("客户端版本不能为空", nameof(ClientVersion));
        if (string.IsNullOrWhiteSpace(DeviceName)) throw new ArgumentException("设备名称不能为空", nameof(DeviceName));
        if (string.IsNullOrWhiteSpace(DeviceId)) throw new ArgumentException("设备 ID 不能为空", nameof(DeviceId));
    }
}

public sealed record MediaServerPublicInfo(
    MediaServerVendor Vendor,
    string ServerId,
    string ServerName,
    string Version,
    string? ProductName,
    string ApiBaseUrl)
{
    public override string ToString() =>
        $"MediaServerPublicInfo(Vendor={Vendor}, ServerId={ServerId}, ServerName={ServerName}, Version={Version}, " +
        $"ProductName={ProductName}, ApiBaseUrl=<redacted>)";
}

/// <summary>已登录会话；ToString 不输出 access token 与带凭据地址。</summary>
public sealed record MediaServerSession(
    MediaServerVendor Vendor,
    string ApiBaseUrl,
    string ServerId,
    string? ServerVersion,
    string UserId,
    string Username,
    string AccessToken,
    MediaServerClientIdentity Client,
    string? ConnectionId = null)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ServerId)) throw new ArgumentException("服务器 ID 不能为空", nameof(ServerId));
        if (string.IsNullOrWhiteSpace(UserId)) throw new ArgumentException("用户 ID 不能为空", nameof(UserId));
        if (string.IsNullOrWhiteSpace(AccessToken)) throw new ArgumentException("访问令牌不能为空", nameof(AccessToken));
        if (AccessToken.Length > 8192 || AccessToken.Any(c => char.IsControl(c) || c == ','))
        {
            throw new ArgumentException("访问令牌包含非法字符", nameof(AccessToken));
        }
        Client.Validate();
    }

    public override string ToString() =>
        $"MediaServerSession(Vendor={Vendor}, ConnectionId={ConnectionId}, ApiBaseUrl=<redacted>, " +
        $"ServerId={ServerId}, ServerVersion={ServerVersion}, UserId={UserId}, Username={Username}, " +
        $"AccessToken=<redacted>, Client={Client})";
}

public sealed record MediaServerLibrary(
    string Id,
    string Name,
    string? CollectionType,
    string? PrimaryImageTag);

public enum MediaServerItemKind
{
    Folder,
    Movie,
    Series,
    Season,
    Episode,
    Video,
    Unknown,
}

public sealed record MediaServerItemsQuery(
    string? ParentId = null,
    int StartIndex = 0,
    int Limit = 100,
    bool Recursive = false,
    IReadOnlySet<MediaServerItemKind>? IncludeItemTypes = null,
    string? SearchTerm = null)
{
    public const int MaxPageSize = 500;

    public void Validate()
    {
        if (StartIndex < 0) throw new ArgumentException("分页起点不能为负数", nameof(StartIndex));
        if (Limit is < 1 or > MaxPageSize) throw new ArgumentException($"分页大小必须在 1..{MaxPageSize}", nameof(Limit));
        if (!string.IsNullOrEmpty(ParentId) && ParentId.Any(char.IsControl))
        {
            throw new ArgumentException("父级 ID 包含非法字符", nameof(ParentId));
        }
    }
}

public sealed record MediaServerPage<T>(
    IReadOnlyList<T> Items,
    int StartIndex,
    int Limit,
    int? TotalRecordCount,
    int ReturnedItemCount)
{
    public int NextStartIndex => (int)Math.Min((long)StartIndex + ReturnedItemCount, int.MaxValue);

    public bool HasMore => ReturnedItemCount > 0 &&
        (TotalRecordCount is not null
            ? (long)NextStartIndex < TotalRecordCount.Value
            : ReturnedItemCount >= Limit);
}

public sealed record MediaServerUserData(
    long PlaybackPositionMs,
    bool Played,
    double? PlayedPercentage);

public sealed record MediaServerItem(
    string Id,
    string Name,
    MediaServerItemKind Kind,
    bool IsFolder,
    string? MediaType,
    string? Container,
    long? RunTimeMs,
    string? Overview,
    int? ProductionYear,
    string? SeriesName,
    int? IndexNumber,
    int? ParentIndexNumber,
    string? PrimaryImageTag,
    MediaServerUserData? UserData)
{
    public string? SeriesId { get; init; }
    public string? SeasonId { get; init; }
}

public sealed record MediaServerItemDetail(
    string Id,
    MediaServerItemKind Kind,
    IReadOnlyDictionary<string, string> ProviderIds,
    string? SeriesId,
    string? SeasonId,
    string? SeriesName,
    int? IndexNumber,
    int? ParentIndexNumber);

public sealed record MediaServerDanmakuHint(
    long? TmdbId = null,
    int? SeasonNumber = null,
    int? EpisodeNumber = null,
    string? SeriesName = null);

public sealed record MediaServerPlaybackRequest(
    string ItemId,
    string? MediaSourceId = null,
    long StartPositionMs = 0,
    int? AudioStreamIndex = null,
    int? SubtitleStreamIndex = null,
    long? MaxStreamingBitrate = null)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ItemId)) throw new ArgumentException("媒体 item ID 不能为空", nameof(ItemId));
        if (ItemId.Any(char.IsControl)) throw new ArgumentException("媒体 item ID 包含非法字符", nameof(ItemId));
        if (StartPositionMs < 0) throw new ArgumentException("播放起点不能为负数", nameof(StartPositionMs));
        if (MaxStreamingBitrate is <= 0) throw new ArgumentException("最大码率必须大于 0", nameof(MaxStreamingBitrate));
    }
}

public sealed record MediaServerPlaybackInfo(
    string? PlaySessionId,
    string? ErrorCode,
    IReadOnlyList<MediaServerMediaSource> MediaSources)
{
    public override string ToString() =>
        $"MediaServerPlaybackInfo(PlaySessionId=<redacted>, ErrorCode={ErrorCode}, MediaSources={MediaSources.Count})";
}

public enum MediaServerPlayMethod
{
    DirectPlay,
    DirectStream,
    Transcode,
}

public static class MediaServerPlayMethodExtensions
{
    public static string WireName(this MediaServerPlayMethod method) => method switch
    {
        MediaServerPlayMethod.DirectPlay => "DirectPlay",
        MediaServerPlayMethod.DirectStream => "DirectStream",
        MediaServerPlayMethod.Transcode => "Transcode",
        _ => throw new ArgumentOutOfRangeException(nameof(method)),
    };
}

public sealed record MediaServerExternalSubtitle(
    int StreamIndex,
    string Url,
    string? Title,
    string? Language,
    string? Codec)
{
    public override string ToString() =>
        $"MediaServerExternalSubtitle(StreamIndex={StreamIndex}, Url=<redacted>, Title={Title}, Language={Language}, Codec={Codec})";
}

public sealed record MediaServerPlaybackPlan(
    MediaServerVendor Vendor,
    string ConnectionId,
    string ServerId,
    string UserId,
    string ItemId,
    string MediaSourceId,
    string? PlaySessionId,
    MediaServerPlayMethod PlayMethod,
    string Url,
    IReadOnlyDictionary<string, string> Headers,
    IReadOnlyList<MediaServerExternalSubtitle> ExternalSubtitles,
    int? DefaultSubtitleStreamIndex,
    long InitialPositionMs,
    MediaServerDanmakuHint? DanmakuHint = null)
{
    internal MediaServerFileOrigin? FileOrigin { get; init; }
    internal MediaServerTrackMap? TrackMap { get; init; }

    public override string ToString() =>
        $"MediaServerPlaybackPlan(Vendor={Vendor}, ConnectionId={ConnectionId}, ServerId={ServerId}, UserId={UserId}, " +
        $"ItemId={ItemId}, MediaSourceId={MediaSourceId}, PlaySessionId=<redacted>, PlayMethod={PlayMethod}, " +
        $"Url=<redacted>, Headers=<redacted>, ExternalSubtitles={ExternalSubtitles.Count}, " +
        $"DefaultSubtitleStreamIndex={DefaultSubtitleStreamIndex}, InitialPositionMs={InitialPositionMs}, DanmakuHint={DanmakuHint})";
}

public enum MediaServerImageType
{
    Primary,
    Backdrop,
    Thumb,
    Logo,
}

public static class MediaServerImageTypeExtensions
{
    public static string WireName(this MediaServerImageType type) => type switch
    {
        MediaServerImageType.Primary => "Primary",
        MediaServerImageType.Backdrop => "Backdrop",
        MediaServerImageType.Thumb => "Thumb",
        MediaServerImageType.Logo => "Logo",
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };
}

public sealed record MediaServerImageRequest(
    string Url,
    IReadOnlyDictionary<string, string> Headers,
    string CacheKey)
{
    public override string ToString() =>
        $"MediaServerImageRequest(Url=<redacted>, Headers=<redacted>, CacheKey={CacheKey})";
}

public sealed record MediaServerImageReference(
    string ItemId,
    MediaServerImageType ImageType,
    int? ImageIndex,
    string? ImageTag,
    int? MaxWidth,
    int? MaxHeight,
    string CacheKey);

public sealed record MediaServerPlaybackState(
    string ItemId,
    string MediaSourceId,
    string? PlaySessionId,
    MediaServerPlayMethod PlayMethod,
    long PositionMs,
    int? AudioStreamIndex,
    int? SubtitleStreamIndex,
    bool IsPaused,
    bool IsMuted,
    bool CanSeek = true)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ItemId)) throw new ArgumentException("媒体 item ID 不能为空", nameof(ItemId));
        if (string.IsNullOrWhiteSpace(MediaSourceId)) throw new ArgumentException("媒体源 ID 不能为空", nameof(MediaSourceId));
        if (PositionMs < 0) throw new ArgumentException("播放位置不能为负数", nameof(PositionMs));
    }

    public override string ToString() =>
        $"MediaServerPlaybackState(ItemId={ItemId}, MediaSourceId={MediaSourceId}, PlaySessionId=<redacted>, " +
        $"PlayMethod={PlayMethod}, PositionMs={PositionMs}, AudioStreamIndex={AudioStreamIndex}, " +
        $"SubtitleStreamIndex={SubtitleStreamIndex}, IsPaused={IsPaused}, IsMuted={IsMuted}, CanSeek={CanSeek})";
}

public sealed record MediaServerMediaSource(
    string Id,
    string? Name,
    string? Container,
    long? RunTimeMs,
    bool SupportsDirectPlay,
    bool SupportsDirectStream,
    bool SupportsTranscoding,
    string? DirectStreamUrl,
    string? TranscodingUrl,
    IReadOnlyDictionary<string, string> RequiredHttpHeaders,
    int? DefaultAudioStreamIndex,
    int? DefaultSubtitleStreamIndex,
    IReadOnlyList<MediaServerMediaStream> MediaStreams)
{
    public override string ToString() =>
        $"MediaServerMediaSource(Id={Id}, Name={Name}, Container={Container}, RunTimeMs={RunTimeMs}, " +
        $"SupportsDirectPlay={SupportsDirectPlay}, SupportsDirectStream={SupportsDirectStream}, " +
        $"SupportsTranscoding={SupportsTranscoding}, DirectStreamUrl=<redacted>, TranscodingUrl=<redacted>, " +
        $"RequiredHttpHeaders=<redacted>, DefaultAudioStreamIndex={DefaultAudioStreamIndex}, " +
        $"DefaultSubtitleStreamIndex={DefaultSubtitleStreamIndex}, MediaStreams={MediaStreams.Count})";
}

public sealed record MediaServerMediaStream(
    int Index,
    string? Type,
    string? Codec,
    string? Language,
    string? DisplayTitle,
    bool IsExternal,
    string? DeliveryMethod,
    string? DeliveryUrl,
    bool SupportsExternalStream)
{
    public override string ToString() =>
        $"MediaServerMediaStream(Index={Index}, Type={Type}, Codec={Codec}, Language={Language}, " +
        $"DisplayTitle={DisplayTitle}, IsExternal={IsExternal}, DeliveryMethod={DeliveryMethod}, " +
        $"DeliveryUrl=<redacted>, SupportsExternalStream={SupportsExternalStream})";
}

public static class MediaServerConversions
{
    private const long TicksPerMillisecond = 10_000L;

    public static long? TicksToMilliseconds(long? ticks) => ticks is null ? null : Math.Max(0, ticks.Value) / TicksPerMillisecond;

    public static long MillisecondsToTicks(long milliseconds)
    {
        if (milliseconds < 0) throw new ArgumentOutOfRangeException(nameof(milliseconds), "毫秒值不能为负数");
        if (milliseconds > long.MaxValue / TicksPerMillisecond)
        {
            throw new ArgumentOutOfRangeException(nameof(milliseconds), "毫秒值超出 ticks 范围");
        }
        return milliseconds * TicksPerMillisecond;
    }

    public static MediaServerItemKind ItemKindFromWire(string? type, bool isFolder)
    {
        if (string.Equals(type, "Movie", StringComparison.OrdinalIgnoreCase)) return MediaServerItemKind.Movie;
        if (string.Equals(type, "Series", StringComparison.OrdinalIgnoreCase)) return MediaServerItemKind.Series;
        if (string.Equals(type, "Season", StringComparison.OrdinalIgnoreCase)) return MediaServerItemKind.Season;
        if (string.Equals(type, "Episode", StringComparison.OrdinalIgnoreCase)) return MediaServerItemKind.Episode;
        if (string.Equals(type, "Video", StringComparison.OrdinalIgnoreCase)) return MediaServerItemKind.Video;
        return isFolder ? MediaServerItemKind.Folder : MediaServerItemKind.Unknown;
    }

    public static string? WireName(this MediaServerItemKind kind) => kind switch
    {
        MediaServerItemKind.Folder => "Folder",
        MediaServerItemKind.Movie => "Movie",
        MediaServerItemKind.Series => "Series",
        MediaServerItemKind.Season => "Season",
        MediaServerItemKind.Episode => "Episode",
        MediaServerItemKind.Video => "Video",
        MediaServerItemKind.Unknown => null,
        _ => null,
    };

    public static string FormatDuration(long? milliseconds)
    {
        if (milliseconds is null or <= 0) return string.Empty;
        var total = milliseconds.Value / 1000;
        return total >= 3600
            ? string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00}", total / 3600, total % 3600 / 60, total % 60)
            : string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}", total / 60, total % 60);
    }
}
