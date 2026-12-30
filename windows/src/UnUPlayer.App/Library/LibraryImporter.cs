using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using UnUPlayer.App.Data;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using UnUPlayer.App.Smb;
using UnUPlayer.App.WebDav;

namespace UnUPlayer.App.Library;

internal sealed record LibraryImportReuseCandidate(string ConnectionId, string Name, string Type);

internal sealed record LibraryImportConnectionEdit(
    string Type,
    string Name,
    string? BaseUrl,
    string? Host,
    int Port,
    string? Share,
    string? Domain,
    bool RequireEncryption,
    string Username,
    string Password,
    bool AllowCleartext)
{
    public override string ToString() =>
        $"LibraryImportConnectionEdit(Type={Type}, Name={Name}, BaseUrl={BaseUrl}, Host={Host}, Port={Port}, " +
        $"Share={Share}, Domain={Domain}, RequireEncryption={RequireEncryption}, Username={Username}, " +
        $"Password=<redacted>, AllowCleartext={AllowCleartext})";
}

internal sealed record LibraryImportCreateCandidate(
    string Type, LibraryImportConnectionEdit Edit, bool PasswordProtected);

/// <summary>连接候选：Reuse 与 Create 均非空表示同端点不同账号，必须由用户选择。</summary>
internal sealed record LibraryImportConnectionCandidate(
    LibraryImportReuseCandidate? Reuse, LibraryImportCreateCandidate? Create, bool MustChoose);

internal sealed record LibraryImportPreview(
    string ZipPath,
    LibraryExportManifest Manifest,
    LibraryExportData Data,
    LibraryImportConnectionCandidate Candidate);

internal abstract record LibraryImportConnectionDecision;

internal sealed record ReuseLibraryConnection(string ConnectionId) : LibraryImportConnectionDecision;

internal sealed record CreateLibraryConnection(LibraryImportConnectionEdit Edit) : LibraryImportConnectionDecision;

internal sealed record LibraryImportOptions(
    bool IncludeImages = true,
    bool IncludePlayback = true,
    bool IncludeOverrides = true,
    bool IncludeBlocked = true,
    bool ScanAfterImport = false);

internal sealed record LibraryImportRequest(
    string TargetLibraryName,
    LibraryImportConnectionDecision Connection,
    string? ExportPassword,
    LibraryImportOptions Options);

internal sealed record LibraryImportOutcome(
    LibraryScanTarget Target,
    int Shows,
    int Episodes,
    int PlaybackImported,
    int PlaybackSkipped,
    bool PlaybackFailed,
    int ImagesRestored,
    int ImagesSkipped,
    bool ImagesFailed);

/// <summary>
/// 媒体库导入（Android v3 导出包兼容）：读取 zip → 连接复用或新建 → 新建库根并写库 →
/// 合并播放进度 → 还原缓存图片。单事务写库失败会回滚新建的库根与连接；
/// 进度与图片为独立后置阶段，失败不回滚已导入的库。
/// </summary>
internal static partial class LibraryImporter
{
    private const long MaxSyncVersionExclusive = 1_000_000_000_000L;

    internal static LibraryImportPreview ReadPreview(string zipPath, CancellationToken cancellationToken = default)
    {
        var payload = LibraryTransferZipReader.ReadPayload(zipPath, cancellationToken);
        var candidate = ResolveConnectionCandidate(payload.Data, exportPassword: null);
        return new LibraryImportPreview(zipPath, payload.Manifest, payload.Data, candidate);
    }

    /// <summary>解开迁移口令保护的连接密码；未带密码或未提供口令返回 null。</summary>
    internal static string? TryDecryptExportedPassword(LibraryExportData data, string? exportPassword)
    {
        var envelope = data.Connection?.PasswordEnvelope;
        if (envelope is null || string.IsNullOrEmpty(exportPassword)) return null;
        return LibraryExportCrypto.Unprotect(exportPassword, envelope);
    }

    internal static LibraryImportConnectionCandidate ResolveConnectionCandidate(
        LibraryExportData data, string? exportPassword)
    {
        var connection = data.Connection ?? throw new InvalidDataException("导入包缺少连接信息");
        var type = (connection.Type ?? string.Empty).Trim().ToUpperInvariant();
        if (type is not ("WEBDAV" or "SMB")) throw new InvalidDataException($"未知连接类型: {connection.Type}");
        var password = TryDecryptExportedPassword(data, exportPassword) ?? string.Empty;
        return type == "WEBDAV"
            ? ResolveWebDavCandidate(connection, password)
            : ResolveSmbCandidate(connection, password);
    }

    private static LibraryImportConnectionCandidate ResolveWebDavCandidate(
        ConnectionExport connection, string password)
    {
        var rawBaseUrl = (connection.BaseUrl ?? string.Empty).Trim();
        var validation = WebDavUrlPolicy.ValidateWebDavBaseUrl(rawBaseUrl);
        var normalized = validation.IsValid ? validation.NormalizedUrl! : rawBaseUrl;
        var username = (connection.Username ?? string.Empty).Trim();
        var name = (connection.Name ?? string.Empty).Trim();
        if (name.Length == 0) name = normalized.Length == 0 ? "WebDAV" : normalized;
        var create = new LibraryImportCreateCandidate("WEBDAV", new LibraryImportConnectionEdit(
            "WEBDAV", name, normalized, null, 0, null, null, false, username, password,
            AllowCleartext: false),
            PasswordProtected: connection.PasswordEnvelope is not null);
        if (normalized.Length == 0) return new LibraryImportConnectionCandidate(null, create, false);
        var compare = NormalizeBaseUrlForCompare(normalized);
        var matches = SourcesStore.ListSources()
            .Where(source => source.Kind == MediaSourceKind.WebDav &&
                NormalizeBaseUrlForCompare(source.Address) == compare)
            .ToList();
        var exact = matches.FirstOrDefault(source =>
            CredentialsAvailable(source) && string.Equals(source.Username.Trim(), username, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
            return new LibraryImportConnectionCandidate(
                new LibraryImportReuseCandidate(exact.Id, exact.DisplayName, "WEBDAV"), null, false);
        var reusable = matches.FirstOrDefault(CredentialsAvailable);
        return reusable is null
            ? new LibraryImportConnectionCandidate(null, create, false)
            : new LibraryImportConnectionCandidate(
                new LibraryImportReuseCandidate(reusable.Id, reusable.DisplayName, "WEBDAV"), create, true);
    }

    private static LibraryImportConnectionCandidate ResolveSmbCandidate(
        ConnectionExport connection, string password)
    {
        var host = (connection.Host ?? string.Empty).Trim();
        var share = (connection.Share ?? string.Empty).Trim();
        var port = connection.Port ?? 445;
        var domain = (connection.Domain ?? string.Empty).Trim();
        var requireEncryption = connection.RequireEncryption ?? false;
        var username = (connection.Username ?? string.Empty).Trim();
        var combinedUser = CombineSmbUsername(domain, username);
        var name = (connection.Name ?? string.Empty).Trim();
        if (name.Length == 0) name = host.Length == 0 || share.Length == 0 ? "SMB" : $"{host}/{share}";
        var create = new LibraryImportCreateCandidate("SMB", new LibraryImportConnectionEdit(
            "SMB", name, null, host, port, share, domain, requireEncryption, combinedUser, password,
            AllowCleartext: false), PasswordProtected: connection.PasswordEnvelope is not null);
        if (host.Length == 0 || share.Length == 0) return new LibraryImportConnectionCandidate(null, create, false);
        var shareRoot = $"\\\\{host}\\{share}";
        var address = SmbAddressCompare(shareRoot);
        var matches = SourcesStore.ListSources()
            .Where(source => source.Kind == MediaSourceKind.Smb &&
                string.Equals(SmbAddressCompare(source.Address), address, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var exact = matches.FirstOrDefault(source =>
            CredentialsAvailable(source) && string.Equals(source.Username.Trim(), combinedUser, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
            return new LibraryImportConnectionCandidate(
                new LibraryImportReuseCandidate(exact.Id, exact.DisplayName, "SMB"), null, false);
        var reusable = matches.FirstOrDefault(CredentialsAvailable);
        return reusable is null
            ? new LibraryImportConnectionCandidate(null, create, false)
            : new LibraryImportConnectionCandidate(
                new LibraryImportReuseCandidate(reusable.Id, reusable.DisplayName, "SMB"), create, true);
    }

    private static bool CredentialsAvailable(MediaSourceRecord source) =>
        source.Kind == MediaSourceKind.WebDav
            ? SourcesStore.GetWebDavSourceCredentials(source.Id) is { CredentialUnavailable: false }
            : SourceCredentialsAvailableSmb(source.Id);

    private static bool SourceCredentialsAvailableSmb(string id) =>
        SourcesStore.GetSmbSourceCredentials(id) is { CredentialUnavailable: false };

    private static string CombineSmbUsername(string domain, string username)
    {
        if (domain.Length == 0) return username;
        if (username.Length == 0) return domain + "\\";
        return username.Contains('\\') ? username : $"{domain}\\{username}";
    }

    internal static LibraryImportOutcome Import(
        LibraryImportPreview preview,
        LibraryImportRequest request,
        Action<double>? onProgress = null,
        string? posterCacheDir = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        ArgumentNullException.ThrowIfNull(request);
        var data = preview.Data;
        var connection = data.Connection ?? throw new InvalidDataException("导入包缺少连接信息");
        var library = data.Library ?? throw new InvalidDataException("导入包缺少媒体库配置");
        var type = (connection.Type ?? string.Empty).Trim().ToUpperInvariant();
        if (type is not ("WEBDAV" or "SMB")) throw new InvalidDataException($"未知连接类型: {connection.Type}");
        var kind = type == "WEBDAV" ? MediaSourceKind.WebDav : MediaSourceKind.Smb;
        var sourceKindDb = type == "WEBDAV" ? "webdav" : "smb";
        var targetName = (request.TargetLibraryName ?? string.Empty).Trim();
        if (targetName.Length == 0 || targetName.Length > 200 || targetName.Any(char.IsControl))
            throw new ArgumentException("媒体库名称应为 1 至 200 个字符");
        if (LibraryScanTarget.Load().Any(target =>
                string.Equals(target.Name.Trim(), targetName, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("已存在同名媒体库，请换一个名称");

        string? createdSourceId = null;
        string connectionId;
        if (request.Connection is ReuseLibraryConnection reuse)
        {
            var source = SourcesStore.GetSource(reuse.ConnectionId)
                ?? throw new InvalidOperationException("所选连接已不存在");
            if (source.Kind != kind) throw new InvalidOperationException("所选连接类型与导入包不一致");
            connectionId = source.Id;
        }
        else if (request.Connection is CreateLibraryConnection create)
        {
            var edit = create.Edit;
            if (!string.Equals(edit.Type, type, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("连接类型与导入包不一致");
            var password = edit.Password;
            if (string.IsNullOrEmpty(password) && connection.PasswordEnvelope is not null)
            {
                password = TryDecryptExportedPassword(data, request.ExportPassword)
                    ?? throw new InvalidOperationException("请输入导出包密码");
            }
            if (type == "WEBDAV")
            {
                var (record, added) = SourcesStore.AddWebDavSource(
                    edit.Name, edit.BaseUrl ?? string.Empty, edit.Username, password, edit.AllowCleartext);
                connectionId = record.Id;
                if (added) createdSourceId = record.Id;
            }
            else
            {
                if (edit.Port != 445)
                    throw new NotSupportedException("当前 Windows 版 SMB 仅支持默认端口 445");
                if (edit.RequireEncryption)
                    throw new NotSupportedException("当前 Windows 版 SMB 暂不支持强制加密选项");
                var (record, added) = SourcesStore.AddSmbSource(
                    edit.Name, $"\\\\{edit.Host}\\{edit.Share}", edit.Username, password);
                connectionId = record.Id;
                if (added) createdSourceId = record.Id;
            }
        }
        else
        {
            throw new ArgumentException("未指定连接处理方式");
        }

        LibraryScanTarget? target = null;
        try
        {
            onProgress?.Invoke(0.05);
            var shows = data.Shows ?? [];
            var mediaKeys = new List<string>();
            foreach (var show in shows)
            {
                foreach (var season in show.Seasons ?? [])
                {
                    foreach (var episode in season.Episodes ?? [])
                    {
                        if (!string.IsNullOrEmpty(episode.MediaKey)) mediaKeys.Add(episode.MediaKey);
                    }
                }
            }
            var oldConnectionId = UniqueExportConnectionId(type, mediaKeys);
            if (mediaKeys.Count > 0 && oldConnectionId is null)
                throw new InvalidDataException("导入包媒体键连接不一致");
            var normalizedRootPath = NormalizeImportRootPath(kind, library.RootPath);
            var prepared = PrepareShows(data, kind, normalizedRootPath, connectionId, oldConnectionId, request.Options);
            onProgress?.Invoke(0.2);
            cancellationToken.ThrowIfCancellationRequested();
            var source = SourcesStore.GetSource(connectionId)
                ?? throw new InvalidOperationException("导入目标连接不存在");
            target = LibraryScanTarget.Add(
                source, normalizedRootPath, targetName,
                ParseScanMode(library.ScanMode),
                SanitizeImportAnchors(library.AnchorFilenames));
            var summary = SourcesStore.ImportLibraryShows(connectionId, sourceKindDb, prepared.Writes, prepared.Blocked);
            onProgress?.Invoke(0.45);

            var playbackImported = 0;
            var playbackSkipped = 0;
            var playbackFailed = false;
            if (request.Options.IncludePlayback)
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    (playbackImported, playbackSkipped) = ImportPlayback(
                        preview, data, kind, connectionId, oldConnectionId, connectionTypeUpper: type);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    playbackFailed = true;
                    AppLog.Warn($"媒体库导入播放进度失败: {ex.GetType().Name}");
                }
                onProgress?.Invoke(0.65);
            }

            var imagesRestored = 0;
            var imagesSkipped = 0;
            var imagesFailed = false;
            if (request.Options.IncludeImages)
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    (imagesRestored, imagesSkipped) = RestoreImages(
                        preview, data, prepared, summary, connectionId, kind,
                        string.IsNullOrWhiteSpace(posterCacheDir) ? AppPaths.LibraryPosterCacheDir : posterCacheDir!,
                        cancellationToken);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    imagesFailed = true;
                    AppLog.Warn($"媒体库导入还原图片失败: {ex.GetType().Name}");
                }
                onProgress?.Invoke(0.95);
            }

            onProgress?.Invoke(1.0);
            return new LibraryImportOutcome(
                target, prepared.Writes.Count, prepared.EpisodeCount,
                playbackImported, playbackSkipped, playbackFailed,
                imagesRestored, imagesSkipped, imagesFailed);
        }
        catch (OperationCanceledException)
        {
            RollbackCreated(target, createdSourceId);
            throw;
        }
        catch
        {
            RollbackCreated(target, createdSourceId);
            throw;
        }
    }

    private static void RollbackCreated(LibraryScanTarget? target, string? createdSourceId)
    {
        if (target is not null)
        {
            try { target.Remove(); }
            catch (Exception ex) { AppLog.Warn($"媒体库导入回滚库根失败: {ex.GetType().Name}"); }
        }
        if (createdSourceId is not null)
        {
            try { SourcesStore.RemoveSource(createdSourceId); }
            catch (Exception ex) { AppLog.Warn($"媒体库导入回滚连接失败: {ex.GetType().Name}"); }
        }
    }

    private static PreparedShows PrepareShows(
        LibraryExportData data,
        MediaSourceKind kind,
        string normalizedRootPath,
        string connectionId,
        string? oldConnectionId,
        LibraryImportOptions options)
    {
        var writes = new List<LibraryImportShowWrite>();
        var contexts = new List<ShowImportContext>();
        var episodeCount = 0;
        foreach (var show in data.Shows ?? [])
        {
            var showPath = ValidateMountPath(kind, normalizedRootPath, show.ShowPath, "番剧路径");
            var online = show.OnlineMeta;
            var tmdbId = ValidTmdbId(show.TmdbId) ?? ValidTmdbId(online?.TmdbId);
            var bangumiId = online?.BangumiId is > 0 ? online.BangumiId : null;
            var folderName = (show.FolderName ?? string.Empty).Trim();
            if (folderName.Length == 0)
            {
                var leaf = showPath.TrimEnd('/');
                leaf = leaf[(leaf.LastIndexOf('/') + 1)..];
                folderName = leaf.Length == 0 ? showPath : leaf;
            }
            var title = (show.Title ?? string.Empty).Trim();
            if (title.Length == 0) title = folderName;
            var scrapedAt = online?.ScrapedAt ?? 0;
            var links = ParseBangumiLinks(show, showPath, tmdbId);
            var seasons = new List<LibraryImportSeasonWrite>();
            var seenSeasons = new HashSet<int>();
            foreach (var season in show.Seasons ?? [])
            {
                if (season.SeasonNumber is < 0 or > 99 || !seenSeasons.Add(season.SeasonNumber))
                    throw new InvalidDataException($"导入季度号无效或重复: {season.SeasonNumber}");
                if (season.OnlineMeta is { ScrapedAt: > 0 } seasonMeta)
                    scrapedAt = Math.Max(scrapedAt, seasonMeta.ScrapedAt);
                var seasonPath = (season.SeasonPath ?? string.Empty).Trim();
                if (seasonPath.Length == 0) seasonPath = showPath;
                seasonPath = ValidateMountPath(kind, normalizedRootPath, seasonPath, "季度路径");
                var onlineTexts = ReadOnlineEpisodeTexts(season.OnlineMeta);
                var episodes = new List<LibraryImportEpisodeWrite>();
                var seenEpisodes = new HashSet<int>();
                foreach (var episode in season.Episodes ?? [])
                {
                    if (episode.EpisodeNumber is < 0 or > 9999 || !seenEpisodes.Add(episode.EpisodeNumber))
                        throw new InvalidDataException($"导入集号无效或重复: {episode.EpisodeNumber}");
                    var videoPath = (episode.VideoPath ?? string.Empty).Trim();
                    if (videoPath.Length == 0)
                        throw new InvalidDataException($"导入集缺少视频路径: {season.SeasonNumber}-{episode.EpisodeNumber}");
                    if (!videoPath.StartsWith('/'))
                        videoPath = seasonPath.TrimEnd('/') + "/" + videoPath;
                    videoPath = ValidateMountPath(kind, normalizedRootPath, videoPath, "剧集路径");
                    string? mediaKey = episode.MediaKey;
                    if (!string.IsNullOrEmpty(mediaKey))
                    {
                        mediaKey = RemapMediaKey(mediaKey, oldConnectionId, connectionId);
                        if (!MediaKeyMatchesConnection(kind, mediaKey, connectionId))
                            throw new InvalidDataException("导入包媒体键连接不一致");
                    }
                    onlineTexts.TryGetValue(episode.EpisodeNumber, out var onlineText);
                    episodes.Add(new LibraryImportEpisodeWrite(
                        episode.EpisodeNumber,
                        NonBlank(episode.Title) ?? onlineText.Title,
                        NonBlank(episode.Plot) ?? onlineText.Plot,
                        NonBlank(episode.Aired) ?? onlineText.Aired,
                        episode.Year,
                        episode.Runtime,
                        episode.Rating,
                        videoPath,
                        NonBlank(episode.VideoName) ?? FallbackFileName(videoPath),
                        mediaKey,
                        Math.Max(0, episode.FileSize ?? 0)));
                    episodeCount++;
                }
                var bangumiOffset = links.TryGetValue(season.SeasonNumber, out var linkInfo) && linkInfo.Offset is { } offset
                    ? offset
                    : season.BangumiOffset;
                seasons.Add(new LibraryImportSeasonWrite(
                    season.SeasonNumber, seasonPath, season.Title, season.Year, season.ReleaseDate,
                    season.BangumiId is > 0 ? season.BangumiId : null, bangumiOffset, episodes));
            }
            var linkWrites = new List<LibraryImportBangumiLinkWrite>();
            foreach (var (seasonNumber, info) in links)
            {
                if (!seenSeasons.Contains(seasonNumber)) continue;
                linkWrites.Add(new LibraryImportBangumiLinkWrite(
                    seasonNumber, info.SubjectId, info.State, info.Source, info.UpdatedAtMs));
            }
            var overrideJson = options.IncludeOverrides
                ? LibraryOverrideBridge.ToWindowsJson(show.OverrideJson)
                : null;
            var scrapeSource = (online?.ScrapeSource ?? string.Empty).Trim();
            var manual = scrapeSource.StartsWith("MANUAL", StringComparison.OrdinalIgnoreCase);
            var tmdbLocked = scrapeSource.Equals("MANUAL_TMDB", StringComparison.OrdinalIgnoreCase) && tmdbId is not null;
            var writesItem = new LibraryImportShowWrite(
                kind == MediaSourceKind.WebDav ? "webdav" : "smb",
                tmdbId,
                folderName,
                showPath,
                title,
                show.OriginalTitle,
                show.Year,
                show.Plot,
                show.Rating,
                show.ReleaseDate,
                NormalizeImportList(show.Genres),
                NormalizeImportList(show.Studios),
                Favorite: show.IsFavorite != 0,
                Hidden: show.IsHidden != 0,
                ScannedAtMs: show.ScannedAt,
                BangumiSubjectId: bangumiId,
                PosterSource: online?.PosterSource,
                PosterUrl: online?.RemotePosterUrl,
                ScrapedAtMs: scrapedAt,
                MatchLocked: manual && bangumiId is > 0,
                TmdbLocked: tmdbLocked,
                TmdbScrapedAtMs: tmdbId is not null ? Math.Max(scrapedAt, show.ScannedAt) : 0,
                Seasons: seasons,
                OverrideJson: overrideJson,
                OverrideUpdatedAtMs: overrideJson is null ? 0 : Math.Max(0, show.OverrideUpdatedAt ?? 0),
                BangumiLinks: linkWrites.Count == 0 ? null : linkWrites);
            writes.Add(writesItem);
            contexts.Add(new ShowImportContext(show, writesItem));
        }
        var blocked = new List<LibraryImportBlockedWrite>();
        if (options.IncludeBlocked)
        {
            foreach (var item in data.Blocked ?? [])
            {
                if (item is null || string.IsNullOrWhiteSpace(item.ShowPath)) continue;
                var blockedPath = ValidateMountPath(kind, normalizedRootPath, item.ShowPath, "屏蔽番剧路径");
                var blockedTitle = NonBlank(item.Title) ?? FallbackFileName(blockedPath);
                blocked.Add(new LibraryImportBlockedWrite(
                    blockedPath, blockedTitle, ValidTmdbId(item.TmdbId), Math.Max(0, item.BlockedAt)));
            }
        }
        return new PreparedShows(writes, contexts, episodeCount, blocked);
    }

    private sealed record PreparedShows(
        List<LibraryImportShowWrite> Writes, List<ShowImportContext> Contexts, int EpisodeCount,
        List<LibraryImportBlockedWrite> Blocked);

    private sealed record ShowImportContext(ShowExport Export, LibraryImportShowWrite Write);

    private static string ValidateMountPath(MediaSourceKind kind, string rootPath, string? rawPath, string label)
    {
        var raw = (rawPath ?? string.Empty).Trim();
        if (raw.Length == 0 || raw.Length > 4096 || raw.Any(char.IsControl))
            throw new InvalidDataException($"导入包{label}无效");
        string path;
        try
        {
            path = kind == MediaSourceKind.WebDav
                ? WebDavUrlPolicy.NormalizeWebDavPath(raw)
                : SmbPathPolicy.TryNormalizeMountPath(raw, out var normalizedSmb)
                    ? normalizedSmb
                    : throw new InvalidDataException($"导入包{label}无效");
        }
        catch (WebDavException)
        {
            throw new InvalidDataException($"导入包{label}无效");
        }
        if (!RemoteLibraryPath.Contains(kind, rootPath, path))
            throw new InvalidDataException($"导入包{label}不在媒体库根目录下: {path}");
        return path;
    }

    private static string NormalizeImportRootPath(MediaSourceKind kind, string? rootPath)
    {
        var raw = (rootPath ?? string.Empty).Trim();
        if (raw.Length == 0) raw = "/";
        if (kind == MediaSourceKind.WebDav)
        {
            if (raw.Contains('?') || raw.Contains('#') || raw.Contains('\\'))
                throw new InvalidDataException("导入包媒体库根目录无效");
            try
            {
                var normalized = WebDavUrlPolicy.NormalizeWebDavPath(raw);
                return RemoteLibraryPath.NormalizeRoot(kind, normalized);
            }
            catch (WebDavException)
            {
                throw new InvalidDataException("导入包媒体库根目录无效");
            }
        }
        if (!SmbPathPolicy.TryNormalizeMountPath(raw, out var normalizedSmb))
            throw new InvalidDataException("导入包媒体库根目录无效");
        return RemoteLibraryPath.NormalizeRoot(kind, normalizedSmb);
    }

    private static LibraryScanMode ParseScanMode(string? value) =>
        (value ?? string.Empty).Trim().ToUpperInvariant() switch
        {
            "ANCHOR" => LibraryScanMode.Anchor,
            "AUTOMATIC" => LibraryScanMode.Automatic,
            _ => LibraryScanMode.Nfo,
        };

    private static List<string> SanitizeImportAnchors(List<string>? anchors)
    {
        var result = new List<string>();
        if (anchors is null) return result;
        foreach (var anchor in anchors)
        {
            var name = (anchor ?? string.Empty).Trim();
            if (name.Length == 0 || name.Length > 255 || name.Contains(',') ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) continue;
            if (Path.GetExtension(name).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png" or ".webp")) continue;
            if (string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(name))) continue;
            if (!result.Contains(name, StringComparer.OrdinalIgnoreCase)) result.Add(name);
            if (result.Count >= 32) break;
        }
        return result;
    }

    private static long? ValidTmdbId(long? value) =>
        value is > 0 and <= 10_000_000_000 ? value : null;

    private static string? NonBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string FallbackFileName(string mountPath)
    {
        var trimmed = mountPath.TrimEnd('/');
        var index = trimmed.LastIndexOf('/');
        var name = index >= 0 ? trimmed[(index + 1)..] : trimmed;
        return name.Length == 0 ? mountPath : name;
    }

    /// <summary>Android 导出列表为逗号分隔，Windows 库内存储为换行分隔；同时兼容换行输入。</summary>
    private static string? NormalizeImportList(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var items = value.Split([',', '\n', '\r'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return items.Length == 0 ? null : string.Join('\n', items);
    }

    private static Dictionary<int, (string? Title, string? Plot, string? Aired)> ReadOnlineEpisodeTexts(
        OnlineMetaExport? meta)
    {
        var result = new Dictionary<int, (string?, string?, string?)>();
        if (meta?.Episodes is null) return result;
        foreach (var element in meta.Episodes)
        {
            if (element.ValueKind != JsonValueKind.Object) continue;
            if (!element.TryGetProperty("episodeNumber", out var numberElement) ||
                !numberElement.TryGetInt32(out var number) || number <= 0) continue;
            result[number] = (
                ReadJsonString(element, "title"),
                ReadJsonString(element, "plot"),
                ReadJsonString(element, "aired"));
        }
        return result;
    }

    private static string? ReadJsonString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private sealed record BangumiLinkInfo(
        long? SubjectId, string State, string Source, int? Offset, long UpdatedAtMs);

    /// <summary>
    /// 从 Bangumi 关联提取季度 subject/offset 与状态；仅接受可解析且与当前节目匹配的键。
    /// 禁用、手动与自动关联均保留到覆盖表，重扫时仍按扫描语义解析优先级。
    /// </summary>
    private static Dictionary<int, BangumiLinkInfo> ParseBangumiLinks(ShowExport show, string showPath, long? tmdbId)
    {
        var result = new Dictionary<int, BangumiLinkInfo>();
        if (show.BangumiLinks is null) return result;
        foreach (var link in show.BangumiLinks)
        {
            if (link is null) continue;
            var state = (link.State ?? string.Empty).Trim().ToUpperInvariant();
            if (state is not ("CONFIRMED" or "DISABLED")) continue;
            if (state == "CONFIRMED" && link.SubjectId is not > 0) continue;
            var source = (link.Source ?? string.Empty).Trim().ToUpperInvariant();
            if (source is not ("MANUAL" or "AUTO" or "EXT_LINKER")) continue;
            var normalizedSource = source == "MANUAL" ? "manual" : "auto";
            long? subjectId = state == "CONFIRMED" ? link.SubjectId : null;
            var key = (link.IdentityKey ?? string.Empty).Trim();
            if (key.Length == 0) continue;
            int season;
            int? offset = null;
            var tmdbMatch = TmdbSeasonKeyRegex().Match(key);
            if (tmdbMatch.Success)
            {
                if (!long.TryParse(tmdbMatch.Groups[1].Value, out var tmdb) || tmdbId != tmdb) continue;
                if (!int.TryParse(tmdbMatch.Groups[2].Value, out season)) continue;
                if (tmdbMatch.Groups[3].Success && int.TryParse(tmdbMatch.Groups[3].Value, out var parsedOffset))
                    offset = parsedOffset;
            }
            else
            {
                var showMatch = ShowSeasonKeyRegex().Match(key);
                if (!showMatch.Success) continue;
                if (!int.TryParse(showMatch.Groups[2].Value, out season)) continue;
                if (!string.Equals(showMatch.Groups[1].Value, showPath, StringComparison.Ordinal)) continue;
            }
            var candidate = new BangumiLinkInfo(
                subjectId, state.ToLowerInvariant(), normalizedSource, offset, Math.Max(0, link.UpdatedAt));
            if (!result.TryGetValue(season, out var current) || ShouldReplaceBangumiLink(current, candidate))
                result[season] = candidate;
        }
        return result;
    }

    private static bool ShouldReplaceBangumiLink(BangumiLinkInfo current, BangumiLinkInfo candidate)
    {
        static int Priority(BangumiLinkInfo link) => link.State == "disabled" ? 4 : link.Source == "manual" ? 3 : 1;
        var currentPriority = Priority(current);
        var candidatePriority = Priority(candidate);
        return candidatePriority > currentPriority ||
            (candidatePriority == currentPriority && candidate.UpdatedAtMs > current.UpdatedAtMs);
    }

    private static string? UniqueExportConnectionId(string connectionTypeUpper, IReadOnlyList<string> mediaKeys)
    {
        if (mediaKeys.Count == 0) return null;
        var prefix = connectionTypeUpper == "WEBDAV" ? "webdav:" : connectionTypeUpper == "SMB" ? "smb:" : null;
        if (prefix is null) return null;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in mediaKeys)
        {
            if (string.IsNullOrEmpty(key) || !key.StartsWith(prefix, StringComparison.Ordinal)) return null;
            var rest = key[prefix.Length..];
            var colon = rest.IndexOf(':');
            if (colon <= 0 || colon == rest.Length - 1) return null;
            ids.Add(rest[..colon]);
            if (ids.Count > 1) return null;
        }
        return ids.Count == 1 ? ids.First() : null;
    }

    private static bool MediaKeyMatchesConnection(MediaSourceKind kind, string mediaKey, string connectionId) =>
        kind == MediaSourceKind.WebDav
            ? MediaKeys.TryParseWebDav(mediaKey, out var webDavId, out _) && webDavId == connectionId
            : MediaKeys.TryParseSmb(mediaKey, out var smbId, out _) && smbId == connectionId;

    private static string RemapMediaKey(string? mediaKey, string? oldConnectionId, string newConnectionId)
    {
        var key = mediaKey ?? string.Empty;
        if (string.IsNullOrEmpty(oldConnectionId)) return key;
        var webDavPrefix = $"webdav:{oldConnectionId}:";
        if (key.StartsWith(webDavPrefix, StringComparison.Ordinal))
            return $"webdav:{newConnectionId}:" + key[webDavPrefix.Length..];
        var smbPrefix = $"smb:{oldConnectionId}:";
        if (key.StartsWith(smbPrefix, StringComparison.Ordinal))
            return $"smb:{newConnectionId}:" + key[smbPrefix.Length..];
        return key;
    }

    private static string NormalizeBaseUrlForCompare(string value)
    {
        var trimmed = (value ?? string.Empty).Trim().TrimEnd('/');
        var schemeEnd = trimmed.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0) return trimmed;
        var authorityStart = schemeEnd + 3;
        var slash = trimmed.IndexOf('/', authorityStart);
        var query = trimmed.IndexOf('?', authorityStart);
        var fragment = trimmed.IndexOf('#', authorityStart);
        var authorityEnd = trimmed.Length;
        foreach (var index in new[] { slash, query, fragment })
        {
            if (index >= 0 && index < authorityEnd) authorityEnd = index;
        }
        return trimmed[..schemeEnd].ToLowerInvariant() + "://" +
            trimmed[authorityStart..authorityEnd].ToLowerInvariant() + trimmed[authorityEnd..];
    }

    private static string SmbAddressCompare(string address)
    {
        var validation = SmbPathPolicy.ValidateShareRoot(address);
        return validation.NormalizedRoot ?? (address ?? string.Empty).Trim();
    }

    // ===== 播放进度合并 =====

    private sealed record EpisodeTriple(long TmdbId, long SeasonNumber, long EpisodeNumber);

    private static (int Imported, int Skipped) ImportPlayback(
        LibraryImportPreview preview,
        LibraryExportData data,
        MediaSourceKind kind,
        string connectionId,
        string? oldConnectionId,
        string connectionTypeUpper)
    {
        var sourceKindLower = kind == MediaSourceKind.WebDav
            ? PlaybackHistoryStore.WebDavSourceKind : PlaybackHistoryStore.SmbSourceKind;
        var prefix = sourceKindLower + ":" + connectionId + ":";
        var allowedKeys = new HashSet<string>(StringComparer.Ordinal);
        var triplesByKey = new Dictionary<string, HashSet<EpisodeTriple>>(StringComparer.Ordinal);
        var metaByKey = new Dictionary<string, PlaybackMeta>(StringComparer.Ordinal);
        foreach (var show in data.Shows ?? [])
        {
            var tmdbId = ValidTmdbId(show.TmdbId) ?? ValidTmdbId(show.OnlineMeta?.TmdbId);
            var overrideKey = tmdbId is { } id ? ShowOverrideIdentity.Tmdb(id) : null;
            foreach (var season in show.Seasons ?? [])
            {
                var mapping = ResolveTmdbMapping(season);
                foreach (var episode in season.Episodes ?? [])
                {
                    if (string.IsNullOrEmpty(episode.MediaKey)) continue;
                    var remapped = RemapMediaKey(episode.MediaKey, oldConnectionId, connectionId);
                    if (!remapped.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    allowedKeys.Add(remapped);
                    EpisodeTriple? triple = null;
                    if (tmdbId is { } tmdb && episode.EpisodeNumber > 0)
                    {
                        var mappedSeason = mapping?.SeasonNumber ?? season.SeasonNumber;
                        var mappedEpisode = mapping is { } m
                            ? episode.EpisodeNumber - m.EpisodeOffset
                            : episode.EpisodeNumber;
                        if (mappedSeason >= 0 && mappedEpisode > 0)
                            triple = new EpisodeTriple(tmdb, mappedSeason, mappedEpisode);
                    }
                    if (triple is not null)
                    {
                        if (!triplesByKey.TryGetValue(remapped, out var set))
                            triplesByKey[remapped] = set = [];
                        set.Add(triple);
                    }
                    var entryPath = kind == MediaSourceKind.WebDav
                        ? (MediaKeys.TryParseWebDav(remapped, out _, out var webDavPath) ? webDavPath : null)
                        : (MediaKeys.TryParseSmb(remapped, out _, out var smbPath) ? smbPath : null);
                    if (entryPath is null) continue;
                    metaByKey[remapped] = new PlaybackMeta(
                        BuildEpisodeTitle(show.Title, episode), sourceKindLower, connectionId, entryPath,
                        overrideKey);
                }
            }
        }

        var imported = 0;
        var skipped = 0;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var record in data.Playback ?? [])
        {
            if (!IsSyncVersionSafe(record.SyncVersion) || !IsSyncVersionSafe(record.DanmakuSyncVersion))
            {
                skipped++;
                continue;
            }
            if (!string.Equals((record.SourceKind ?? string.Empty).Trim(), connectionTypeUpper,
                    StringComparison.OrdinalIgnoreCase))
            {
                skipped++;
                continue;
            }
            if (string.IsNullOrEmpty(record.MediaKey))
            {
                skipped++;
                continue;
            }
            var remappedKey = RemapMediaKey(record.MediaKey, oldConnectionId, connectionId);
            if (!allowedKeys.Contains(remappedKey))
            {
                skipped++;
                continue;
            }
            EpisodeTriple? triple;
            var hasAll = record.TmdbId is not null && record.SeasonNumber is not null && record.EpisodeNumber is not null;
            var hasNone = record.TmdbId is null && record.SeasonNumber is null && record.EpisodeNumber is null;
            if (hasAll)
                triple = new EpisodeTriple(record.TmdbId!.Value, record.SeasonNumber!.Value, record.EpisodeNumber!.Value);
            else if (hasNone)
                triple = null;
            else
            {
                skipped++;
                continue;
            }
            if (triple is not null &&
                !(triplesByKey.TryGetValue(remappedKey, out var allowedTriples) && allowedTriples.Contains(triple)))
            {
                skipped++;
                continue;
            }
            var meta = metaByKey.GetValueOrDefault(remappedKey);
            var title = string.IsNullOrWhiteSpace(record.Title) ? meta?.Title ?? remappedKey : record.Title!;
            var lastPlayedAt = Math.Clamp(record.LastPlayedAt, 0, nowMs);
            var merged = PlaybackHistoryStore.MergeImportedRemote(
                remappedKey, title, sourceKindLower, connectionId,
                meta?.EntryPath ?? EntryPathFor(kind, remappedKey),
                record.PositionMs / 1000.0, record.DurationMs / 1000.0, lastPlayedAt,
                meta?.OverrideKey);
            if (merged) imported++; else skipped++;
        }
        foreach (var progress in data.EpisodeProgress ?? [])
        {
            if (!IsSyncVersionSafe(progress.SyncVersion))
            {
                skipped++;
                continue;
            }
            if (string.IsNullOrEmpty(progress.MediaKey))
            {
                skipped++;
                continue;
            }
            var remappedKey = RemapMediaKey(progress.MediaKey, oldConnectionId, connectionId);
            if (!allowedKeys.Contains(remappedKey))
            {
                skipped++;
                continue;
            }
            var triple = new EpisodeTriple(progress.TmdbId, progress.SeasonNumber, progress.EpisodeNumber);
            if (!(triplesByKey.TryGetValue(remappedKey, out var allowedTriples) &&
                  allowedTriples.Contains(triple)))
            {
                skipped++;
                continue;
            }
            if (!metaByKey.TryGetValue(remappedKey, out var meta))
            {
                skipped++;
                continue;
            }
            var lastPlayedAt = Math.Clamp(progress.LastPlayedAt, 0, nowMs);
            var merged = PlaybackHistoryStore.MergeImportedRemote(
                remappedKey, meta.Title, sourceKindLower, connectionId, meta.EntryPath,
                progress.PositionMs / 1000.0, progress.DurationMs / 1000.0, lastPlayedAt, meta.OverrideKey);
            if (merged) imported++; else skipped++;
        }
        return (imported, skipped);
    }

    private sealed record PlaybackMeta(
        string Title, string SourceKind, string ConnectionId, string EntryPath, string? OverrideKey);

    private sealed record TmdbMapping(int SeasonNumber, int EpisodeOffset);

    private static TmdbMapping? ResolveTmdbMapping(SeasonExport season)
    {
        var meta = season.OnlineMeta;
        if (meta?.TmdbSeasonNumber is not (>= 0 and <= 999)) return null;
        if (meta.TmdbEpisodeOffset is not (>= -100_000 and <= 100_000)) return null;
        var offset = meta.TmdbEpisodeOffset.Value;
        if ((season.Episodes ?? []).Any(episode => (long)episode.EpisodeNumber - offset <= 0)) return null;
        return new TmdbMapping(meta.TmdbSeasonNumber.Value, offset);
    }

    private static bool IsSyncVersionSafe(long value) => value is >= 0 and < MaxSyncVersionExclusive;

    private static string BuildEpisodeTitle(string? showTitle, EpisodeExport episode)
    {
        var title = (showTitle ?? string.Empty).Trim();
        var episodeTitle = NonBlank(episode.Title) ?? NonBlank(episode.VideoName);
        if (title.Length == 0) return episodeTitle ?? $"S{episode.EpisodeNumber}";
        return episodeTitle is null ? title : $"{title} · {episodeTitle}";
    }

    private static string EntryPathFor(MediaSourceKind kind, string remappedKey) =>
        kind == MediaSourceKind.WebDav
            ? (MediaKeys.TryParseWebDav(remappedKey, out _, out var path) ? path : remappedKey)
            : (MediaKeys.TryParseSmb(remappedKey, out _, out var smbPath) ? smbPath : remappedKey);

    // ===== 图片还原 =====

    private sealed record ImageTarget(
        string ShowId,
        string ConnectionId,
        string ShowPath,
        IReadOnlyDictionary<int, IReadOnlyDictionary<int, string>> Seasons);

    private static (int Restored, int Skipped) RestoreImages(
        LibraryImportPreview preview,
        LibraryExportData data,
        PreparedShows prepared,
        IReadOnlyDictionary<string, LibraryImportShowResult> summary,
        string connectionId,
        MediaSourceKind kind,
        string posterCacheDir,
        CancellationToken cancellationToken)
    {
        var byOnlineKey = new Dictionary<string, ImageTarget>(StringComparer.Ordinal);
        var byShowKey = new Dictionary<string, ImageTarget>(StringComparer.Ordinal);
        foreach (var context in prepared.Contexts)
        {
            var export = context.Export;
            if (!summary.TryGetValue(context.Write.ShowPath, out var result)) continue;
            var seasons = new Dictionary<int, IReadOnlyDictionary<int, string>>();
            foreach (var (number, seasonResult) in result.Seasons)
                seasons[number] = seasonResult.EpisodeIds;
            var target = new ImageTarget(result.ShowId, connectionId, result.ShowPath, seasons);
            if (!string.IsNullOrEmpty(export.ExportOnlineCacheKey))
                byOnlineKey[export.ExportOnlineCacheKey] = target;
            if (!string.IsNullOrEmpty(export.ExportShowCacheKey))
                byShowKey[export.ExportShowCacheKey] = target;
        }
        var entries = LibraryTransferZipReader.ListImageEntries(preview.ZipPath, cancellationToken);
        var restored = 0;
        var skipped = 0;
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var online = LibraryTransferImageNaming.ParseOnlineImageEntry(entry.EntryName);
            if (online is not null)
            {
                if (!byOnlineKey.TryGetValue(online.OnlineCacheKey, out var target))
                {
                    skipped++;
                    continue;
                }
                if (online.Role == "poster")
                {
                    if (RestoreImage(preview.ZipPath, entry.EntryName, target, "poster", "poster", null, null,
                            posterCacheDir, cancellationToken))
                        restored++;
                    else skipped++;
                    continue;
                }
                if (online.Role == "fanart")
                {
                    if (RestoreImage(preview.ZipPath, entry.EntryName, target, "backdrop", "fanart", null, null,
                            posterCacheDir, cancellationToken))
                        restored++;
                    else skipped++;
                    continue;
                }
                var episodeRole = LibraryTransferImageNaming.ParseOnlineEpisodeImageRole(online.Role);
                if (episodeRole is { } role)
                {
                    if (!target.Seasons.TryGetValue(role.SeasonNumber, out var seasonTarget) ||
                        !seasonTarget.TryGetValue(role.EpisodeNumber, out var episodeId))
                    {
                        skipped++;
                        continue;
                    }
                    if (RestoreImage(preview.ZipPath, entry.EntryName, target,
                            $"s{role.SeasonNumber}e{role.EpisodeNumber}",
                            $"{online.Role}-{online.Basename}", role.SeasonNumber, episodeId, posterCacheDir,
                            cancellationToken, tmdbStill: true))
                        restored++;
                    else skipped++;
                    continue;
                }
                if (online.Role.StartsWith("season", StringComparison.Ordinal) &&
                    online.Role.EndsWith("-poster", StringComparison.Ordinal))
                {
                    var numberText = online.Role["season".Length..^"-poster".Length];
                    if (!int.TryParse(numberText, NumberStyles.None, CultureInfo.InvariantCulture, out var seasonNumber) ||
                        !target.Seasons.ContainsKey(seasonNumber))
                    {
                        skipped++;
                        continue;
                    }
                    if (RestoreImage(preview.ZipPath, entry.EntryName, target, $"s{seasonNumber}",
                            $"{online.Role}-{online.Basename}", seasonNumber, null, posterCacheDir, cancellationToken))
                        restored++;
                    else skipped++;
                    continue;
                }
                skipped++;
                continue;
            }
            var episodeEntry = LibraryTransferImageNaming.ParseEpisodeImageEntry(entry.EntryName);
            if (episodeEntry is null)
            {
                skipped++;
                continue;
            }
            if (!byShowKey.TryGetValue(episodeEntry.ShowCacheKey, out var episodeTarget) ||
                !episodeTarget.Seasons.TryGetValue(episodeEntry.SeasonNumber, out var episodeSeason) ||
                !episodeSeason.TryGetValue(episodeEntry.EpisodeNumber, out var thumbEpisodeId))
            {
                skipped++;
                continue;
            }
            if (RestoreImage(preview.ZipPath, entry.EntryName, episodeTarget,
                    $"s{episodeEntry.SeasonNumber}e{episodeEntry.EpisodeNumber}",
                    $"s{episodeEntry.SeasonNumber}e{episodeEntry.EpisodeNumber}",
                    episodeEntry.SeasonNumber, thumbEpisodeId, posterCacheDir, cancellationToken))
                restored++;
            else skipped++;
        }
        return (restored, skipped);
    }

    /// <summary>读取单条图片并写入海报缓存，随后回写对应 DB 字段；失败时清理新建文件。</summary>
    private static bool RestoreImage(
        string zipPath,
        string entryName,
        ImageTarget target,
        string slot,
        string roleTag,
        int? seasonNumber,
        string? episodeId,
        string posterCacheDir,
        CancellationToken cancellationToken,
        bool tmdbStill = false)
    {
        byte[] bytes;
        try
        {
            bytes = LibraryTransferZipReader.ReadImageBytes(zipPath, entryName, cancellationToken);
        }
        catch (InvalidDataException)
        {
            return false;
        }
        if (bytes.Length == 0 || bytes.Length > LibraryPosterCache.MaxPosterBytes) return false;
        var fileName = BuildImportedImageFileName(target.ConnectionId, target.ShowPath, slot, roleTag, entryName);
        if (!TryWriteCacheImage(posterCacheDir, fileName, bytes, cancellationToken, out var fullPath, out var created))
            return false;
        try
        {
            if (episodeId is not null)
            {
                if (tmdbStill) SourcesStore.UpdateImportedEpisodeTmdbStill(episodeId, fullPath);
                else SourcesStore.UpdateImportedEpisodeThumb(episodeId, fullPath);
            }
            else if (seasonNumber is int season)
            {
                SourcesStore.UpdateImportedSeasonPoster(target.ShowId, season, fullPath);
            }
            else if (slot == "backdrop")
            {
                SourcesStore.UpdateImportedShowArtwork(target.ShowId, null, fullPath);
            }
            else
            {
                SourcesStore.UpdateImportedShowArtwork(target.ShowId, fullPath, null);
            }
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (created)
            {
                try { File.Delete(fullPath); } catch { /* 残留缓存由容量整理回收 */ }
            }
            AppLog.Warn($"媒体库导入回写图片路径失败: {ex.GetType().Name}");
            return false;
        }
    }

    private static string BuildImportedImageFileName(
        string connectionId, string showPath, string slot, string roleTag, string entryName)
    {
        var prefix = "source-" + HashHex(connectionId + "\n" + showPath + "\n" + slot) + "-";
        var suffix = HashHex("import\n" + roleTag + "\n" + showPath + "\n" + entryName);
        return prefix + suffix + "." + ImageExtension(entryName);
    }

    private static string HashHex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));

    private static string ImageExtension(string entryName)
    {
        var extension = Path.GetExtension(entryName).ToLowerInvariant();
        return extension switch
        {
            ".png" => "png",
            ".webp" => "webp",
            _ => "jpg",
        };
    }

    internal static bool TryWriteCacheImage(
        string cacheDir, string fileName, byte[] bytes, CancellationToken cancellationToken,
        out string fullPath, out bool created)
    {
        fullPath = Path.Combine(cacheDir, fileName);
        created = false;
        try
        {
            PosterCacheDirectory.EnsureSafeDirectory(cacheDir, create: true);
            var existing = new FileInfo(fullPath);
            var existed = false;
            if (existing.Exists)
            {
                if ((existing.Attributes & FileAttributes.ReparsePoint) != 0) return false;
                if (existing.Length <= 0 || existing.Length > LibraryPosterCache.MaxPosterBytes) return false;
                existed = true;
            }
            var temp = Path.Combine(cacheDir, $"{fileName}.{Guid.NewGuid():N}.part");
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    stream.Write(bytes);
                PosterCacheDirectory.For(cacheDir).PublishImported(
                    Path.GetFileNameWithoutExtension(fileName),
                    temp,
                    fullPath,
                    bytes.Length,
                    static () => SettingsStore.Current.Library.PosterCacheMiB * 1024L * 1024,
                    cancellationToken);
                created = !existed;
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (IOException)
            {
                var retry = new FileInfo(fullPath);
                if (!retry.Exists || (retry.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    retry.Length <= 0 || retry.Length > LibraryPosterCache.MaxPosterBytes) return false;
                return true;
            }
            finally
            {
                // 临时文件不在 IsOwned 归属内，失败、取消或被其它进程占用时都必须在这里清理。
                try { File.Delete(temp); } catch { /* 临时文件清理失败不阻断 */ }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    [GeneratedRegex(@"^tmdb-tv:(\d+):season:(\d+)(?::offset:(-?\d+))?$")]
    private static partial Regex TmdbSeasonKeyRegex();

    [GeneratedRegex(@"^show:\d+:(.+):season:(\d+)$")]
    private static partial Regex ShowSeasonKeyRegex();
}
