namespace UnUPlayer.App.Media;

/// <summary>媒体服务器外部字幕条目，认证来自源站，与播放器的匿名地址解耦。</summary>
public sealed record PlayableExternalSubtitle(
    string Url,
    string? Title,
    string? Language,
    string? Codec,
    bool IsDefault = false)
{
    internal string? ApiBaseUrl { get; init; }

    /// <summary>媒体服务器原始字幕流序号，仅用于回传服务器播放状态；空值表示本地/同目录字幕。</summary>
    internal int? ServerStreamIndex { get; init; }

    public override string ToString() =>
        $"PlayableExternalSubtitle(Url=<redacted>, Title={Title}, Language={Language}, Codec={Codec}, IsDefault={IsDefault}, " +
        $"ServerStreamIndex={ServerStreamIndex})";
}
