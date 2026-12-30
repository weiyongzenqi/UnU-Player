namespace UnUPlayer.App.Player;

/// <summary>
/// 关联媒体服务器外挂字幕流序号与 mpv 外挂字幕轨 ID。
/// 所有 sub-add 按加入顺序登记待匹配项；新轨优先按 mpv 暴露的外挂文件路径配对，
/// 避免同标题/同语言的本地与服务器字幕相互抢占；路径缺失时才回退到标题/语言与先后顺序。
/// 本地字幕登记项不携带流号，只消耗自身登记项；不匹配时保留待匹配项，避免误绑。
/// </summary>
internal sealed class PlayerServerSubtitleTracker
{
    private const int MaxPending = 32;
    private sealed record Pending(int? StreamIndex, string Title, string Language, string Path);

    private readonly Dictionary<long, int> _streamByTrack = [];
    private readonly HashSet<long> _knownTracks = [];
    private readonly List<Pending> _pending = [];

    internal bool HasPending => _pending.Count > 0;
    internal int TrackCount => _streamByTrack.Count;

    internal void Reset()
    {
        _streamByTrack.Clear();
        _knownTracks.Clear();
        _pending.Clear();
    }

    /// <summary>本地/手动外挂字幕新增成功后调用：登记本地项并配对当前已出现的新轨。</summary>
    internal void RecordLocalAdded(
        IReadOnlyList<PlayerTrackInfo> before,
        IReadOnlyList<PlayerTrackInfo> after,
        string? title = null,
        string? language = null,
        string? path = null)
    {
        Enqueue(null, title, language, path);
        MapNewTracks(NewExternalTracks(before, after));
    }

    /// <summary>服务器外挂字幕新增成功后调用：登记服务器项并尝试与当前已出现的新轨配对。</summary>
    internal void RecordServerAdded(
        int streamIndex,
        string? title,
        string? language,
        IReadOnlyList<PlayerTrackInfo> before,
        IReadOnlyList<PlayerTrackInfo> after,
        string? path = null)
    {
        Enqueue(streamIndex, title, language, path);
        MapNewTracks(NewExternalTracks(before, after));
    }

    /// <summary>轨道列表刷新时调用：处理尚未出现在 track-list 的新轨，随后把所有外挂轨标为已知。</summary>
    internal void ObserveTracks(IReadOnlyList<PlayerTrackInfo> tracks)
    {
        var newTracks = tracks
            .Where(IsExternalSubtitle)
            .Where(track => !_knownTracks.Contains(track.Id))
            .OrderBy(track => track.Id)
            .ToList();
        MapNewTracks(newTracks);
        foreach (var track in tracks)
            if (IsExternalSubtitle(track)) _knownTracks.Add(track.Id);
    }

    internal bool TryGetStreamIndex(long trackId, out int streamIndex) =>
        _streamByTrack.TryGetValue(trackId, out streamIndex);

    private void Enqueue(int? streamIndex, string? title, string? language, string? path)
    {
        var safeTitle = PlayerSubtitleCommand.Sanitize(title, PlayerSubtitleCommand.MaxTitleLength);
        var safeLanguage = PlayerSubtitleCommand.Sanitize(language, PlayerSubtitleCommand.MaxLanguageLength);
        // 与 PlayerSubtitleCommand 一致：仅传语言时 mpv 会收到默认标题。
        if (safeTitle.Length == 0 && safeLanguage.Length > 0) safeTitle = "外挂字幕";
        var normalizedPath = NormalizePath(path);
        if (normalizedPath.Length > 0)
            _pending.RemoveAll(pending => string.Equals(pending.Path, normalizedPath, StringComparison.OrdinalIgnoreCase));
        if (_pending.Count >= MaxPending) _pending.RemoveRange(0, _pending.Count - MaxPending + 1);
        _pending.Add(new Pending(streamIndex, safeTitle, safeLanguage, normalizedPath));
    }

    private void MapNewTracks(IReadOnlyList<PlayerTrackInfo> tracks)
    {
        foreach (var track in tracks)
        {
            var trackPath = NormalizePath(track.ExternalPath);
            int index;
            if (trackPath.Length > 0)
            {
                // 路径是字幕来源的强身份；有路径时不按元数据或顺序猜测，防止本地/服务器同名字幕错绑。
                index = _pending.FindIndex(pending =>
                    pending.Path.Length > 0 &&
                    string.Equals(pending.Path, trackPath, StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                index = _pending.FindIndex(pending => MetadataMatches(pending, track));
                if (index < 0)
                    index = _pending.FindIndex(pending => pending.Title.Length == 0 && pending.Language.Length == 0);
            }
            if (index >= 0)
            {
                var pending = _pending[index];
                _pending.RemoveAt(index);
                if (pending.StreamIndex is int streamIndex) _streamByTrack[track.Id] = streamIndex;
            }
            _knownTracks.Add(track.Id);
        }
    }

    private static bool MetadataMatches(Pending pending, PlayerTrackInfo track)
    {
        if (pending.Title.Length == 0 && pending.Language.Length == 0) return false;
        if (pending.Title.Length > 0 &&
            !string.Equals(pending.Title, (track.Title ?? string.Empty).Trim(), StringComparison.Ordinal)) return false;
        if (pending.Language.Length > 0 &&
            !string.Equals(pending.Language, (track.Language ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    private static string NormalizePath(string? path)
    {
        var trimmed = (path ?? string.Empty).Trim();
        if (trimmed.Length == 0) return string.Empty;
        try
        {
            return Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return trimmed;
        }
    }

    private static List<PlayerTrackInfo> NewExternalTracks(
        IReadOnlyList<PlayerTrackInfo> before, IReadOnlyList<PlayerTrackInfo> after)
    {
        var beforeIds = new HashSet<long>();
        foreach (var track in before)
            if (IsExternalSubtitle(track)) beforeIds.Add(track.Id);
        return after
            .Where(IsExternalSubtitle)
            .Where(track => !beforeIds.Contains(track.Id))
            .OrderBy(track => track.Id)
            .ToList();
    }

    private static bool IsExternalSubtitle(PlayerTrackInfo track) =>
        track.Type == "sub" && track.IsExternal;
}
