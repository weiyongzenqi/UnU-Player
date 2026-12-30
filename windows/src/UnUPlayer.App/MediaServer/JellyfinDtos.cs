using System.Text.Json.Serialization;

namespace UnUPlayer.App.MediaServer;

internal sealed class JellyfinPublicInfoDto
{
    [JsonPropertyName("Id")] public string? Id { get; set; }
    [JsonPropertyName("ServerName")] public string? ServerName { get; set; }
    [JsonPropertyName("Version")] public string? Version { get; set; }
    [JsonPropertyName("ProductName")] public string? ProductName { get; set; }
}

internal sealed class JellyfinAuthenticateRequestDto
{
    [JsonPropertyName("Username")] public string Username { get; set; } = string.Empty;
    [JsonPropertyName("Pw")] public string Pw { get; set; } = string.Empty;
}

internal sealed class JellyfinAuthenticationResultDto
{
    [JsonPropertyName("AccessToken")] public string? AccessToken { get; set; }
    [JsonPropertyName("ServerId")] public string? ServerId { get; set; }
    [JsonPropertyName("User")] public JellyfinUserDto? User { get; set; }
}

internal sealed class JellyfinUserDto
{
    [JsonPropertyName("Id")] public string? Id { get; set; }
    [JsonPropertyName("Name")] public string? Name { get; set; }
}

internal sealed class JellyfinItemsResultDto
{
    [JsonPropertyName("Items")] public List<JellyfinItemDto>? Items { get; set; }
    [JsonPropertyName("TotalRecordCount")] public int? TotalRecordCount { get; set; }
    [JsonPropertyName("StartIndex")] public int? StartIndex { get; set; }
}

internal sealed class JellyfinItemDto
{
    [JsonPropertyName("Id")] public string? Id { get; set; }
    [JsonPropertyName("Name")] public string? Name { get; set; }
    [JsonPropertyName("Type")] public string? Type { get; set; }
    [JsonPropertyName("CollectionType")] public string? CollectionType { get; set; }
    [JsonPropertyName("IsFolder")] public bool IsFolder { get; set; }
    [JsonPropertyName("MediaType")] public string? MediaType { get; set; }
    [JsonPropertyName("Container")] public string? Container { get; set; }
    [JsonPropertyName("RunTimeTicks")] public long? RunTimeTicks { get; set; }
    [JsonPropertyName("Overview")] public string? Overview { get; set; }
    [JsonPropertyName("ProductionYear")] public int? ProductionYear { get; set; }
    [JsonPropertyName("SeriesName")] public string? SeriesName { get; set; }
    [JsonPropertyName("IndexNumber")] public int? IndexNumber { get; set; }
    [JsonPropertyName("ParentIndexNumber")] public int? ParentIndexNumber { get; set; }
    [JsonPropertyName("ProviderIds")] public Dictionary<string, string>? ProviderIds { get; set; }
    [JsonPropertyName("SeriesId")] public string? SeriesId { get; set; }
    [JsonPropertyName("SeasonId")] public string? SeasonId { get; set; }
    [JsonPropertyName("ImageTags")] public Dictionary<string, string>? ImageTags { get; set; }
    [JsonPropertyName("UserData")] public JellyfinUserDataDto? UserData { get; set; }
}

internal sealed class JellyfinUserDataDto
{
    [JsonPropertyName("PlaybackPositionTicks")] public long PlaybackPositionTicks { get; set; }
    [JsonPropertyName("Played")] public bool Played { get; set; }
    [JsonPropertyName("PlayedPercentage")] public double? PlayedPercentage { get; set; }
}

internal sealed class JellyfinPlaybackRequestDto
{
    [JsonPropertyName("UserId")] public string UserId { get; set; } = string.Empty;
    [JsonPropertyName("MediaSourceId")] public string? MediaSourceId { get; set; }
    [JsonPropertyName("StartTimeTicks")] public long StartTimeTicks { get; set; }
    [JsonPropertyName("AudioStreamIndex")] public int? AudioStreamIndex { get; set; }
    [JsonPropertyName("SubtitleStreamIndex")] public int? SubtitleStreamIndex { get; set; }
    [JsonPropertyName("MaxStreamingBitrate")] public long? MaxStreamingBitrate { get; set; }
    [JsonPropertyName("EnableDirectPlay")] public bool EnableDirectPlay { get; set; } = true;
    [JsonPropertyName("EnableDirectStream")] public bool EnableDirectStream { get; set; }
    [JsonPropertyName("EnableTranscoding")] public bool EnableTranscoding { get; set; }
    [JsonPropertyName("IsPlayback")] public bool IsPlayback { get; set; } = true;
}

internal sealed class JellyfinPlaybackInfoDto
{
    [JsonPropertyName("PlaySessionId")] public string? PlaySessionId { get; set; }
    [JsonPropertyName("ErrorCode")] public string? ErrorCode { get; set; }
    [JsonPropertyName("MediaSources")] public List<JellyfinMediaSourceDto>? MediaSources { get; set; }
}

internal sealed class JellyfinMediaSourceDto
{
    [JsonPropertyName("Id")] public string? Id { get; set; }
    [JsonPropertyName("Name")] public string? Name { get; set; }
    [JsonPropertyName("Container")] public string? Container { get; set; }
    [JsonPropertyName("RunTimeTicks")] public long? RunTimeTicks { get; set; }
    [JsonPropertyName("SupportsDirectPlay")] public bool SupportsDirectPlay { get; set; }
    [JsonPropertyName("SupportsDirectStream")] public bool SupportsDirectStream { get; set; }
    [JsonPropertyName("SupportsTranscoding")] public bool SupportsTranscoding { get; set; }
    [JsonPropertyName("DirectStreamUrl")] public string? DirectStreamUrl { get; set; }
    [JsonPropertyName("TranscodingUrl")] public string? TranscodingUrl { get; set; }
    [JsonPropertyName("RequiredHttpHeaders")] public Dictionary<string, string>? RequiredHttpHeaders { get; set; }
    [JsonPropertyName("DefaultAudioStreamIndex")] public int? DefaultAudioStreamIndex { get; set; }
    [JsonPropertyName("DefaultSubtitleStreamIndex")] public int? DefaultSubtitleStreamIndex { get; set; }
    [JsonPropertyName("MediaStreams")] public List<JellyfinMediaStreamDto>? MediaStreams { get; set; }
}

internal sealed class JellyfinMediaStreamDto
{
    [JsonPropertyName("Index")] public int Index { get; set; } = -1;
    [JsonPropertyName("Type")] public string? Type { get; set; }
    [JsonPropertyName("Codec")] public string? Codec { get; set; }
    [JsonPropertyName("Language")] public string? Language { get; set; }
    [JsonPropertyName("DisplayTitle")] public string? DisplayTitle { get; set; }
    [JsonPropertyName("IsExternal")] public bool IsExternal { get; set; }
    [JsonPropertyName("DeliveryMethod")] public string? DeliveryMethod { get; set; }
    [JsonPropertyName("DeliveryUrl")] public string? DeliveryUrl { get; set; }
    [JsonPropertyName("SupportsExternalStream")] public bool SupportsExternalStream { get; set; }
}

internal sealed class JellyfinPlaybackProgressDto
{
    [JsonPropertyName("ItemId")] public string ItemId { get; set; } = string.Empty;
    [JsonPropertyName("MediaSourceId")] public string MediaSourceId { get; set; } = string.Empty;
    [JsonPropertyName("PlaySessionId")] public string? PlaySessionId { get; set; }
    [JsonPropertyName("PositionTicks")] public long PositionTicks { get; set; }
    [JsonPropertyName("AudioStreamIndex")] public int? AudioStreamIndex { get; set; }
    [JsonPropertyName("SubtitleStreamIndex")] public int? SubtitleStreamIndex { get; set; }
    [JsonPropertyName("PlayMethod")] public string PlayMethod { get; set; } = string.Empty;
    [JsonPropertyName("IsPaused")] public bool IsPaused { get; set; }
    [JsonPropertyName("IsMuted")] public bool IsMuted { get; set; }
    [JsonPropertyName("CanSeek")] public bool CanSeek { get; set; } = true;
}

internal sealed class JellyfinPlaybackStoppedDto
{
    [JsonPropertyName("ItemId")] public string ItemId { get; set; } = string.Empty;
    [JsonPropertyName("MediaSourceId")] public string MediaSourceId { get; set; } = string.Empty;
    [JsonPropertyName("PlaySessionId")] public string? PlaySessionId { get; set; }
    [JsonPropertyName("PositionTicks")] public long PositionTicks { get; set; }
    [JsonPropertyName("Failed")] public bool Failed { get; set; }
}
