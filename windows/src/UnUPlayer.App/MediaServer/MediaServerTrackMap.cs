using UnUPlayer.App.Player;

namespace UnUPlayer.App.MediaServer;

/// <summary>
/// DirectPlay 保留容器轨道序号：内嵌轨道按已核对类型的 ff-index 映射，外挂字幕按播放器关联的
/// 服务器字幕流序号映射；不把 mpv 的局部 ID 当成服务端索引，元数据有歧义时不猜测。
/// </summary>
internal sealed class MediaServerTrackMap
{
    private enum TrackKind { Unknown, Audio, Subtitle, ExternalSubtitle }

    private readonly Dictionary<int, TrackKind> _tracks = [];

    internal MediaServerTrackMap(IReadOnlyList<MediaServerMediaStream> streams)
    {
        foreach (var stream in streams)
        {
            if (stream.Index < 0) continue;
            var type = stream.Type?.ToLowerInvariant();
            var kind = stream.IsExternal
                ? type == "subtitle" ? TrackKind.ExternalSubtitle : TrackKind.Unknown
                : type switch
                {
                    "audio" => TrackKind.Audio,
                    "subtitle" => TrackKind.Subtitle,
                    _ => TrackKind.Unknown,
                };
            // 服务器元数据有歧义时不猜测。索引 0 是有效音轨，不能误作未选择。
            if (!_tracks.TryAdd(stream.Index, kind)) _tracks[stream.Index] = TrackKind.Unknown;
        }
    }

    internal (int? Audio, int? Subtitle) Resolve(IReadOnlyList<PlayerTrackInfo> tracks)
    {
        int? audio = null, subtitle = null;
        foreach (var track in tracks)
        {
            if (!track.IsSelected || track.IsAlbumArt) continue;
            if (track.Type == "sub" && track.IsExternal)
            {
                if (track.ServerStreamIndex is int externalIndex &&
                    _tracks.GetValueOrDefault(externalIndex) == TrackKind.ExternalSubtitle)
                {
                    subtitle = externalIndex;
                }
                continue;
            }
            if (track.IsExternal || track.FfIndex is not long ffIndex || ffIndex is < 0 or > int.MaxValue) continue;
            var index = (int)ffIndex;
            var expected = track.Type == "audio" ? TrackKind.Audio :
                track.Type == "sub" ? TrackKind.Subtitle : TrackKind.Unknown;
            if (expected == TrackKind.Unknown || _tracks.GetValueOrDefault(index) != expected) continue;
            if (track.Type == "audio") audio = index;
            if (track.Type == "sub") subtitle = index;
        }
        return (audio, subtitle);
    }
}
