namespace UnUPlayer.App.Player;

/// <summary>mpv track-list 中的一条轨道摘要（仅保留播放器 UI/状态需要的字段）。</summary>
public sealed record PlayerTrackInfo(
    long Id,
    string Type,
    string Title,
    string Language,
    string Codec,
    bool IsDefault,
    bool IsSelected,
    bool IsExternal,
    bool IsAlbumArt,
    long? FfIndex = null)
{
    /// <summary>媒体服务器外挂字幕的原始流序号；仅由播放器加载外部字幕时关联，不来自 mpv track-list。</summary>
    internal int? ServerStreamIndex { get; init; }

    /// <summary>mpv 外挂字幕的文件路径；仅作内部字幕配对，不参与显示。</summary>
    internal string? ExternalPath { get; init; }

    public string DisplayLabel
    {
        get
        {
            var kind = Type switch
            {
                "audio" => "音轨",
                "sub" => "字幕",
                "video" => "视频",
                _ => Type,
            };
            var parts = new List<string> { $"{kind} {Id}" };
            if (!string.IsNullOrWhiteSpace(Title)) parts.Add(Title);
            if (!string.IsNullOrWhiteSpace(Language)) parts.Add(Language);
            if (!string.IsNullOrWhiteSpace(Codec)) parts.Add(Codec);
            if (IsExternal) parts.Add("外挂");
            if (IsDefault) parts.Add("默认");
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>把 MpvNodeReader 的托管对象树解析为轨道列表，纯逻辑便于单测。</summary>
public static class PlayerTrackListParser
{
    public static List<PlayerTrackInfo> Parse(object? node)
    {
        var result = new List<PlayerTrackInfo>();
        if (node is not List<object?> items) return result;
        foreach (var item in items)
        {
            if (item is not Dictionary<string, object?> map) continue;
            var id = GetLong(map, "id");
            var type = GetString(map, "type");
            if (id is null || string.IsNullOrEmpty(type)) continue;
            var externalPath = GetString(map, "external-filename");
            result.Add(new PlayerTrackInfo(
                id.Value,
                type,
                GetString(map, "title"),
                GetString(map, "lang"),
                GetString(map, "codec"),
                GetBool(map, "default"),
                GetBool(map, "selected"),
                GetBool(map, "external"),
                GetBool(map, "albumart"),
                GetLong(map, "ff-index"))
            {
                ExternalPath = externalPath.Length > 0 ? externalPath : null,
            });
        }
        return result;
    }

    private static string GetString(Dictionary<string, object?> map, string key) =>
        map.TryGetValue(key, out var value) && value is string s ? s : string.Empty;

    private static bool GetBool(Dictionary<string, object?> map, string key) =>
        map.TryGetValue(key, out var value) && value is bool b && b;

    private static long? GetLong(Dictionary<string, object?> map, string key)
    {
        if (!map.TryGetValue(key, out var value)) return null;
        return value switch
        {
            long l => l,
            int i => i,
            double d => (long)d,
            _ => null,
        };
    }
}
