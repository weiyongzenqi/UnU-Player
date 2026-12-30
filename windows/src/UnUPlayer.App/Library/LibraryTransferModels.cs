using System.Text.Json;
using System.Text.Json.Serialization;

namespace UnUPlayer.App.Library;

/// <summary>
/// 媒体库导出/导入 DTO（与 Android <c>LibraryExportModels.kt</c> 的 v3 格式兼容）。
///
/// 导出包 zip 结构:
///   manifest.json         描述文件(导入先解析做格式校验/预览)
///   data/library.json     全部结构化数据
///   images/...            可选: online/&lt;key&gt;/&lt;role&gt;-&lt;basename&gt; 与 ep/&lt;key&gt;/s&lt;N&gt;e&lt;M&gt;.jpg
///
/// 设备特定路径不导出: 海报/头图/季海报/集照的设备本地路径一律丢弃。
/// Kotlin 侧 kotlinx.serialization 默认 encodeDefaults=false，带默认值的字段可能缺省，
/// 因此这里每个字段的默认值必须与 Android 模型一致。
/// </summary>
internal sealed class LibraryExportManifest
{
    public const int CurrentFormatVersion = 3;

    public int FormatVersion { get; set; } = CurrentFormatVersion;
    public long ExportedAt { get; set; }
    public string? AppVersion { get; set; }
    public ManifestConnection? Connection { get; set; }
    public ManifestLibrary? Library { get; set; }
    public ManifestContent? Content { get; set; }
    public ManifestDataFiles? DataFiles { get; set; }
}

internal sealed class ManifestConnection
{
    public string? Type { get; set; }
    public string? Name { get; set; }
}

internal sealed class ManifestLibrary
{
    public string? Name { get; set; }
    public string? RootPath { get; set; }
    public string? ScanMode { get; set; }
}

internal sealed class ManifestContent
{
    public int Shows { get; set; }
    public int Episodes { get; set; }
    public bool HasImages { get; set; }
    public bool HasPlayback { get; set; }
    public bool HasOverrides { get; set; }
    public bool HasBlocked { get; set; }
    public bool IncludePassword { get; set; }
}

internal sealed class ManifestDataFiles
{
    public const string DefaultLibrary = "data/library.json";

    public string Library { get; set; } = DefaultLibrary;
}

internal sealed class LibraryExportData
{
    public ConnectionExport? Connection { get; set; }
    public LibraryExport? Library { get; set; }
    public List<ShowExport>? Shows { get; set; }
    public List<BlockedExport>? Blocked { get; set; }
    public List<PlaybackExport>? Playback { get; set; }
    public List<EpisodeProgressExport>? EpisodeProgress { get; set; }
}

internal sealed class ConnectionExport
{
    public string? Type { get; set; }
    public string? Name { get; set; }
    public string? BaseUrl { get; set; }
    public string? Host { get; set; }
    public int? Port { get; set; }
    public string? Share { get; set; }
    public string? Domain { get; set; }
    public bool? RequireEncryption { get; set; }
    public string? Username { get; set; }
    /// <summary>旧 v1 明文密码字段；导入时直接拒绝含此字段的包。</summary>
    public string? Password { get; set; }
    public string? PasswordEnvelope { get; set; }
    public bool IncludePassword { get; set; }

    public override string ToString() =>
        $"ConnectionExport(Type={Type}, Name={Name}, BaseUrl={BaseUrl}, Host={Host}, Port={Port}, " +
        $"Share={Share}, Username={Username}, Password=<redacted>, IncludePassword={IncludePassword})";
}

internal sealed class LibraryExport
{
    public long? LibraryId { get; set; }
    public string? Name { get; set; }
    public string? RootPath { get; set; }
    public int ScanDepth { get; set; }
    public string? ScanMode { get; set; }
    public List<string>? AnchorFilenames { get; set; }
    public long? LastScannedAt { get; set; }
}

internal sealed class ShowExport
{
    public string SourceKind { get; set; } = "WEBDAV";
    public long? TmdbId { get; set; }
    public string? FolderName { get; set; }
    public string? ShowPath { get; set; }
    public string? Title { get; set; }
    public string? OriginalTitle { get; set; }
    public int? Year { get; set; }
    public string? Plot { get; set; }
    public double? Rating { get; set; }
    public string? ReleaseDate { get; set; }
    public string? Genres { get; set; }
    public string? Studios { get; set; }
    public string? PosterPath { get; set; }
    public string? FanartPath { get; set; }
    public string? ClearlogoPath { get; set; }
    public long IsFavorite { get; set; }
    public long? FavoritedAt { get; set; }
    public long FavoriteSortOrder { get; set; }
    public long IsHidden { get; set; }
    public long ScannedAt { get; set; }
    public string? ExportShowCacheKey { get; set; }
    public string? ExportOnlineCacheKey { get; set; }
    public List<SeasonExport>? Seasons { get; set; }
    public OnlineMetaExport? OnlineMeta { get; set; }
    public List<BangumiLinkExport>? BangumiLinks { get; set; }
    public string? OverrideJson { get; set; }
    public long? OverrideUpdatedAt { get; set; }
}

internal sealed class SeasonExport
{
    public int SeasonNumber { get; set; }
    public string? SeasonPath { get; set; }
    public string? Title { get; set; }
    public int? Year { get; set; }
    public string? ReleaseDate { get; set; }
    public long? BangumiId { get; set; }
    public int BangumiOffset { get; set; }
    public string? SeasonPosterPath { get; set; }
    public long EpisodeCount { get; set; }
    public List<EpisodeExport>? Episodes { get; set; }
    public OnlineMetaExport? OnlineMeta { get; set; }
}

internal sealed class EpisodeExport
{
    public int EpisodeNumber { get; set; }
    public string? Title { get; set; }
    public string? Plot { get; set; }
    public string? Aired { get; set; }
    public int? Year { get; set; }
    public long? Runtime { get; set; }
    public double? Rating { get; set; }
    public string? VideoPath { get; set; }
    public string? VideoName { get; set; }
    public string? ThumbPath { get; set; }
    public string? MediaKey { get; set; }
    public long? FileSize { get; set; }
}

/// <summary>在线刮削 meta。Windows 无独立在线 meta 表，仅保留可映射的文本/身份字段。</summary>
internal sealed class OnlineMetaExport
{
    public int SeasonNumber { get; set; }
    public string? ScrapeSource { get; set; }
    public bool OverwriteTitle { get; set; }
    public long? TmdbId { get; set; }
    public long? DandanplayId { get; set; }
    public long? BangumiId { get; set; }
    public string? RemotePosterUrl { get; set; }
    public string? PosterSource { get; set; }
    public string? Title { get; set; }
    public string? OriginalTitle { get; set; }
    public int? Year { get; set; }
    public string? Plot { get; set; }
    public double? Rating { get; set; }
    public string? ReleaseDate { get; set; }
    public string? Genres { get; set; }
    public string? Studios { get; set; }
    public List<JsonElement>? Episodes { get; set; }
    public int? TmdbSeasonNumber { get; set; }
    public int? TmdbEpisodeOffset { get; set; }
    public JsonElement? TmdbMappingEvidence { get; set; }
    public string? RemoteFanartUrl { get; set; }
    public long ScrapedAt { get; set; }
}

internal sealed class BangumiLinkExport
{
    public string? IdentityKey { get; set; }
    public long? SubjectId { get; set; }
    public string? State { get; set; }
    public string? Source { get; set; }
    public string? Evidence { get; set; }
    public long UpdatedAt { get; set; }
    public long? VerifiedAt { get; set; }
}

internal sealed class BlockedExport
{
    public string? ShowPath { get; set; }
    public string? Title { get; set; }
    public long? TmdbId { get; set; }
    public long BlockedAt { get; set; }
}

internal sealed class PlaybackExport
{
    public string? MediaKey { get; set; }
    public string? SourceKind { get; set; }
    public string? Url { get; set; }
    public string? Title { get; set; }
    public long PositionMs { get; set; }
    public long DurationMs { get; set; }
    public double WatchProgress { get; set; }
    public long IsCompleted { get; set; }
    public long? TmdbId { get; set; }
    public long? SeasonNumber { get; set; }
    public long? EpisodeNumber { get; set; }
    public long? DanmakuEpisodeId { get; set; }
    public long? DanmakuAnimeId { get; set; }
    public string? DanmakuAnimeTitle { get; set; }
    public string? DanmakuEpisodeTitle { get; set; }
    public string? DanmakuMatchMethod { get; set; }
    public long DanmakuSyncVersion { get; set; }
    public long DanmakuUpdatedAt { get; set; }
    public long LastPlayedAt { get; set; }
    public long SyncStatus { get; set; }
    public long SyncVersion { get; set; }
}

internal sealed class EpisodeProgressExport
{
    public long TmdbId { get; set; }
    public long SeasonNumber { get; set; }
    public long EpisodeNumber { get; set; }
    public string? MediaKey { get; set; }
    public long PositionMs { get; set; }
    public long DurationMs { get; set; }
    public double WatchProgress { get; set; }
    public long IsCompleted { get; set; }
    public long LastPlayedAt { get; set; }
    public long SyncStatus { get; set; }
    public long SyncVersion { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(LibraryExportManifest))]
[JsonSerializable(typeof(LibraryExportData))]
internal partial class LibraryTransferJsonContext : JsonSerializerContext
{
}

internal static class LibraryTransferCodec
{
    internal static string EncodeManifest(LibraryExportManifest manifest) =>
        JsonSerializer.Serialize(manifest, LibraryTransferJsonContext.Default.LibraryExportManifest);

    internal static LibraryExportManifest? DecodeManifest(string text)
    {
        try
        {
            return JsonSerializer.Deserialize(text, LibraryTransferJsonContext.Default.LibraryExportManifest);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string EncodeData(LibraryExportData data) =>
        JsonSerializer.Serialize(data, LibraryTransferJsonContext.Default.LibraryExportData);

    internal static LibraryExportData? DecodeData(string text)
    {
        try
        {
            return JsonSerializer.Deserialize(text, LibraryTransferJsonContext.Default.LibraryExportData);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
