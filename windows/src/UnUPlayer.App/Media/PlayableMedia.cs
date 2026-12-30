using UnUPlayer.App.MediaServer;

namespace UnUPlayer.App.Media;

/// <summary>可播放媒体；播放器只认该模型，不关心来源是本地、WebDAV 还是媒体服务器。FollowRedirects 仅对 HTTP(S) 生效，默认 false 表示禁止重定向。</summary>
public sealed record PlayableMedia(
    string Url,
    string Title,
    MediaSourceKind SourceKind,
    string? MediaKey = null,
    IReadOnlyDictionary<string, string>? Headers = null,
    long? TmdbId = null,
    long? SeasonNumber = null,
    long? EpisodeNumber = null,
    bool FollowRedirects = false,
    double? InitialPositionSeconds = null,
    MediaServerPlaybackBinding? MediaServerPlayback = null,
    IReadOnlyList<PlayableExternalSubtitle>? ExternalSubtitles = null,
    int? PreferredSubtitleStreamIndex = null,
    string? DanmakuFileName = null,
    MediaServerDanmakuHint? DanmakuHint = null,
    string? ShowOverrideKey = null,
    PlaybackQueue? Queue = null)
{
    // 仅由已解析的来源绑定，用于弹幕取样前复核连接和挂载路径，队列不持有口令或请求头。
    internal string? RemoteHashIdentity { get; init; }
    internal MediaServerPreparedFile? ServerFile { get; init; }
    // 已随目录页返回的简介仅供播放侧栏使用，不写入历史或诊断日志。
    internal string? ServerOverview { get; init; }

    public override string ToString() =>
        $"PlayableMedia(url=<redacted>, headers=<redacted>, title={Title}, sourceKind={SourceKind}, mediaKey={MediaKey}, followRedirects={FollowRedirects}, externalSubtitles={ExternalSubtitles?.Count ?? 0}, preferredSubtitleStreamIndex={PreferredSubtitleStreamIndex}, queueSize={Queue?.Items.Count ?? 0})";
}
