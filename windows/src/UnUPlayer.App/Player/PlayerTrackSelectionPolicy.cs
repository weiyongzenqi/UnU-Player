namespace UnUPlayer.App.Player;

/// <summary>媒体服务器默认内嵌字幕轨选择策略：按 demuxer 流序号匹配 mpv track-list 的非外挂字幕轨。</summary>
public static class PlayerTrackSelectionPolicy
{
    /// <summary>在轨道列表中查找 ff-index 等于指定流序号的非外挂字幕轨；无匹配返回 null。</summary>
    public static PlayerTrackInfo? FindInternalSubtitleByStreamIndex(
        IReadOnlyList<PlayerTrackInfo> tracks,
        int? streamIndex)
    {
        if (tracks is null || streamIndex is not int target || target < 0) return null;
        foreach (var track in tracks)
        {
            if (!string.Equals(track.Type, "sub", StringComparison.Ordinal)) continue;
            if (track.IsExternal || track.IsAlbumArt) continue;
            if (track.FfIndex == target) return track;
        }
        return null;
    }
}
