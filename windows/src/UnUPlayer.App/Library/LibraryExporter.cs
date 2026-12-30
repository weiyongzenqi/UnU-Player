using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using UnUPlayer.App.Data;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using UnUPlayer.App.Smb;

namespace UnUPlayer.App.Library;

internal sealed record LibraryExportOptions(
    bool IncludePassword = false,
    string? ExportPassword = null,
    bool IncludeImages = false,
    bool IncludePlayback = true,
    bool IncludeOverrides = true,
    bool IncludeBlocked = true)
{
    public override string ToString() =>
        $"LibraryExportOptions(IncludePassword={IncludePassword}, ExportPassword=<redacted>, " +
        $"IncludeImages={IncludeImages}, IncludePlayback={IncludePlayback}, " +
        $"IncludeOverrides={IncludeOverrides}, IncludeBlocked={IncludeBlocked})";
}

internal sealed record LibraryExportResult(int Shows, int Episodes, int Images, string DestinationPath);

/// <summary>
/// 媒体库导出（仅 WebDAV / SMB 库）：生成与 Android v3 兼容的 manifest/data JSON 与图片条目，
/// 写入 zip 后原子发布。调用方应在后台线程执行。
/// </summary>
internal static class LibraryExporter
{
    internal static IReadOnlyList<LibraryScanTarget> ListExportableLibraries() =>
        LibraryScanTarget.Load()
            .Where(target => target.Kind is MediaSourceKind.WebDav or MediaSourceKind.Smb)
            .ToArray();

    internal static LibraryExportResult ExportToFile(
        LibraryScanTarget target,
        LibraryExportOptions options,
        string destinationPath,
        string? posterCacheDir = null,
        string? dataRoot = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        var cacheDir = string.IsNullOrWhiteSpace(posterCacheDir) ? AppPaths.LibraryPosterCacheDir : posterCacheDir!;
        var dataRootPath = string.IsNullOrWhiteSpace(dataRoot) ? AppPaths.DataRoot : dataRoot!;
        ArgumentNullException.ThrowIfNull(options);
        if (options.IncludePassword &&
            (options.ExportPassword?.Length ?? 0) < LibraryExportCrypto.MinPasswordLength)
        {
            throw new ArgumentException($"导出密码至少需要 {LibraryExportCrypto.MinPasswordLength} 个字符");
        }
        if (target.Kind is not (MediaSourceKind.WebDav or MediaSourceKind.Smb))
            throw new ArgumentException("仅支持 WebDAV/SMB 媒体库导出");
        var source = SourcesStore.GetSource(target.SourceId)
            ?? throw new ArgumentException("媒体库所属连接不存在");
        if (source.Kind != target.Kind)
            throw new ArgumentException("媒体库来源类型已变更，请刷新后重试");

        var connection = BuildConnectionExport(target, source, options);
        var shows = new List<(LibraryShowSummary Summary, LibraryShowRecord Show)>();
        foreach (var summary in SourcesStore.ListLibraryShows(target.SourceId, preferSeason: false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(summary.ShowPath) || !target.Contains(summary)) continue;
            if (SourcesStore.GetLibraryShow(summary.Id) is { } show) shows.Add((summary, show));
        }

        var showExports = new List<ShowExport>(shows.Count);
        var images = new List<ExportImage>();
        var seenEntries = new HashSet<string>(StringComparer.Ordinal);
        var episodeMediaKeys = new HashSet<string>(StringComparer.Ordinal);
        var episodeInfoByMediaKey = new Dictionary<string, EpisodeTriple>(StringComparer.Ordinal);
        var totalEpisodes = 0;
        foreach (var (summary, show) in shows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var showCacheKey = "show-" + show.Id;
            var onlineCacheKey = "online-" + show.Id;
            var seasons = new List<SeasonExport>();
            foreach (var season in show.Seasons)
            {
                var episodes = new List<EpisodeExport>(season.Episodes.Count);
                foreach (var episode in season.Episodes)
                {
                    totalEpisodes++;
                    if (episode.MediaKey is { Length: > 0 } mediaKey)
                    {
                        episodeMediaKeys.Add(mediaKey);
                        episodeInfoByMediaKey[mediaKey] = new EpisodeTriple(
                            show.TmdbId is > 0 ? show.TmdbId : null,
                            season.SeasonNumber,
                            episode.EpisodeNumber);
                    }
                    episodes.Add(new EpisodeExport
                    {
                        EpisodeNumber = episode.EpisodeNumber,
                        Title = episode.Title,
                        Plot = episode.Plot,
                        Aired = episode.Aired,
                        Year = episode.Year,
                        Runtime = episode.Runtime,
                        Rating = episode.Rating,
                        VideoPath = episode.VideoPath,
                        VideoName = episode.VideoName,
                        ThumbPath = null,
                        MediaKey = episode.MediaKey,
                        FileSize = episode.FileSize,
                    });
                }
                seasons.Add(new SeasonExport
                {
                    SeasonNumber = season.SeasonNumber,
                    SeasonPath = season.SeasonPath,
                    Title = season.Title,
                    Year = season.Year,
                    ReleaseDate = season.ReleaseDate,
                    BangumiId = season.ScannedBangumiSubjectId,
                    BangumiOffset = season.BangumiLinkOffset,
                    SeasonPosterPath = null,
                    EpisodeCount = episodes.Count,
                    Episodes = episodes,
                });
            }
            var overrideRow = options.IncludeOverrides
                ? SourcesStore.GetShowOverrideRow(
                    ShowOverrideIdentity.KeyFor(show.TmdbId, show.LibraryId, show.ShowPath))
                : null;
            var overrideJson = overrideRow is { } row ? LibraryOverrideBridge.ToAndroidJson(row.Json) : null;
            var links = BuildBangumiLinks(show);
            showExports.Add(new ShowExport
            {
                SourceKind = target.Kind == MediaSourceKind.WebDav ? "WEBDAV" : "SMB",
                TmdbId = show.TmdbId is > 0 ? show.TmdbId : null,
                FolderName = show.FolderName,
                ShowPath = show.ShowPath,
                Title = show.Title,
                OriginalTitle = show.OriginalTitle,
                Year = show.Year,
                Plot = show.Plot,
                Rating = show.Rating,
                ReleaseDate = show.ReleaseDate,
                Genres = show.Genres.Count == 0 ? null : string.Join(",", show.Genres),
                Studios = show.Studios.Count == 0 ? null : string.Join(",", show.Studios),
                PosterPath = null,
                FanartPath = null,
                ClearlogoPath = null,
                IsFavorite = summary.IsFavorite ? 1 : 0,
                IsHidden = summary.IsHidden ? 1 : 0,
                FavoritedAt = null,
                FavoriteSortOrder = 0,
                ScannedAt = show.ScannedAtMs,
                ExportShowCacheKey = showCacheKey,
                ExportOnlineCacheKey = onlineCacheKey,
                Seasons = seasons,
                OnlineMeta = BuildOnlineMeta(show),
                BangumiLinks = links,
                OverrideJson = overrideJson,
                OverrideUpdatedAt = overrideJson is null ? null : Math.Max(0, overrideRow!.Value.UpdatedAtMs),
            });
            if (options.IncludeImages)
            {
                CollectImages(show, showCacheKey, onlineCacheKey, images, seenEntries, dataRootPath, cacheDir,
                    cancellationToken);
            }
        }

        var playback = new List<PlaybackExport>();
        var episodeProgress = new List<EpisodeProgressExport>();
        if (options.IncludePlayback)
        {
            CollectPlayback(target, source.Kind, episodeMediaKeys, episodeInfoByMediaKey, playback, episodeProgress);
        }
        var blocked = new List<BlockedExport>();
        if (options.IncludeBlocked)
        {
            foreach (var item in SourcesStore.ListBlockedLibraryShows(target.SourceId))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!target.Contains(target.SourceId, item.ShowPath)) continue;
                blocked.Add(new BlockedExport
                {
                    ShowPath = item.ShowPath,
                    Title = item.Title,
                    TmdbId = item.TmdbId is > 0 ? item.TmdbId : null,
                    BlockedAt = item.BlockedAtMs,
                });
            }
        }

        var data = new LibraryExportData
        {
            Connection = connection,
            Library = new LibraryExport
            {
                LibraryId = null,
                Name = target.Name,
                RootPath = target.RootPath,
                ScanDepth = 16,
                ScanMode = target.Mode switch
                {
                    LibraryScanMode.Anchor => "ANCHOR",
                    _ => "NFO",
                },
                AnchorFilenames = target.AnchorFilenames.Count == 0 ? null : target.AnchorFilenames.ToList(),
                LastScannedAt = shows.Count == 0 ? null : shows.Max(item => item.Show.ScannedAtMs),
            },
            Shows = showExports,
            Blocked = blocked,
            Playback = playback,
            EpisodeProgress = episodeProgress,
        };
        var manifest = new LibraryExportManifest
        {
            FormatVersion = LibraryExportManifest.CurrentFormatVersion,
            ExportedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            AppVersion = ResolveVersion(),
            Connection = new ManifestConnection { Type = connection.Type, Name = connection.Name },
            Library = new ManifestLibrary
            {
                Name = target.Name,
                RootPath = target.RootPath,
                ScanMode = data.Library.ScanMode,
            },
            Content = new ManifestContent
            {
                Shows = showExports.Count,
                Episodes = totalEpisodes,
                HasImages = options.IncludeImages && images.Count > 0,
                HasPlayback = options.IncludePlayback && playback.Count > 0,
                HasOverrides = options.IncludeOverrides && showExports.Any(show => show.OverrideJson is not null),
                HasBlocked = blocked.Count > 0,
                IncludePassword = options.IncludePassword,
            },
            DataFiles = new ManifestDataFiles(),
        };

        var manifestJson = LibraryTransferCodec.EncodeManifest(manifest);
        var dataJson = LibraryTransferCodec.EncodeData(data);
        using var writer = new LibraryTransferZipWriter(destinationPath);
        writer.PutText("manifest.json", manifestJson);
        writer.PutText("data/library.json", dataJson);
        var writtenImages = 0;
        foreach (var image in images)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(image.SourcePath)) continue;
            writer.PutFile(image.EntryName, image.SourcePath);
            writtenImages++;
        }
        writer.Complete();
        return new LibraryExportResult(showExports.Count, totalEpisodes, writtenImages, destinationPath);
    }

    private static ConnectionExport BuildConnectionExport(
        LibraryScanTarget target, MediaSourceRecord source, LibraryExportOptions options)
    {
        switch (target.Kind)
        {
            case MediaSourceKind.WebDav:
            {
                var credentials = SourcesStore.GetWebDavSourceCredentials(source.Id)
                    ?? throw new ArgumentException("WebDAV 连接不存在");
                if (options.IncludePassword && credentials.CredentialUnavailable)
                    throw new InvalidOperationException("WebDAV 凭据已失效，无法带入密码");
                return new ConnectionExport
                {
                    Type = "WEBDAV",
                    Name = credentials.Record.DisplayName,
                    BaseUrl = credentials.Record.Address,
                    Username = credentials.Record.Username,
                    PasswordEnvelope = ProtectPassword(credentials.Password, options),
                    IncludePassword = options.IncludePassword,
                };
            }
            case MediaSourceKind.Smb:
            {
                var credentials = SourcesStore.GetSmbSourceCredentials(source.Id)
                    ?? throw new ArgumentException("SMB 连接不存在");
                if (options.IncludePassword && credentials.CredentialUnavailable)
                    throw new InvalidOperationException("SMB 凭据已失效，无法带入密码");
                var validation = SmbPathPolicy.ValidateShareRoot(credentials.Record.Address);
                var root = validation.NormalizedRoot ?? throw new ArgumentException("SMB 共享地址无效");
                var parts = root[2..].Split('\\');
                return new ConnectionExport
                {
                    Type = "SMB",
                    Name = credentials.Record.DisplayName,
                    Host = parts[0],
                    Port = 445,
                    Share = parts[1],
                    Username = credentials.Record.Username,
                    PasswordEnvelope = ProtectPassword(credentials.Password, options),
                    IncludePassword = options.IncludePassword,
                };
            }
            default:
                throw new ArgumentException("仅支持 WebDAV/SMB 媒体库导出");
        }
    }

    private static string? ProtectPassword(string password, LibraryExportOptions options) =>
        options.IncludePassword && password.Length > 0
            ? LibraryExportCrypto.Protect(options.ExportPassword!, password)
            : null;

    private static OnlineMetaExport BuildOnlineMeta(LibraryShowRecord show)
    {
        var scrapedAt = show.ScrapedAtMs > 0 ? show.ScrapedAtMs : show.ScannedAtMs;
        return new OnlineMetaExport
        {
            SeasonNumber = 0,
            ScrapeSource = MapScrapeSource(show),
            OverwriteTitle = false,
            TmdbId = show.TmdbId is > 0 ? show.TmdbId : null,
            DandanplayId = null,
            BangumiId = show.BangumiSubjectId is > 0 ? show.BangumiSubjectId : null,
            RemotePosterUrl = show.PosterUrl,
            PosterSource = show.PosterSource,
            Title = show.Title,
            OriginalTitle = show.OriginalTitle,
            Year = show.Year,
            Plot = show.Plot,
            Rating = show.Rating,
            ReleaseDate = show.ReleaseDate,
            Genres = show.Genres.Count == 0 ? null : string.Join(",", show.Genres),
            Studios = show.Studios.Count == 0 ? null : string.Join(",", show.Studios),
            ScrapedAt = Math.Max(0, scrapedAt),
        };
    }

    private static string MapScrapeSource(LibraryShowRecord show)
    {
        if (show.ScrapedAtMs <= 0) return "NFO";
        var manual = show.MatchLocked;
        var posterSource = (show.PosterSource ?? string.Empty).ToLowerInvariant();
        if (posterSource == "tmdb" || (show.TmdbId is > 0 && show.BangumiSubjectId is null))
            return manual ? "MANUAL_TMDB" : "TMDB";
        if (show.BangumiSubjectId is > 0)
            return manual ? "MANUAL_BANGUMI" : "BANGUMI";
        return posterSource == "bangumi" ? "BANGUMI" : "NFO";
    }

    /// <summary>
    /// 导出 Bangumi 关联：使用 Android 早期通用键，导入端会按当前库/TMDB 身份提升为规范键。
    /// 无 TMDB 的路径型键依赖来源库数字 ID，Windows 端没有该 ID，跳过而不是写错键。
    /// </summary>
    private static List<BangumiLinkExport> BuildBangumiLinks(LibraryShowRecord show)
    {
        var links = new List<BangumiLinkExport>();
        if (show.TmdbId is not > 0) return links;
        var updatedAt = show.ScrapedAtMs > 0 ? show.ScrapedAtMs : show.ScannedAtMs;
        foreach (var season in show.Seasons)
        {
            var identityKey = string.Create(
                CultureInfo.InvariantCulture,
                $"tmdb-tv:{show.TmdbId}:season:{season.SeasonNumber}");
            if (string.Equals(season.BangumiLinkSource, LibrarySeasonBangumiLinkPolicy.SourceDisabled,
                    StringComparison.Ordinal))
            {
                links.Add(new BangumiLinkExport
                {
                    IdentityKey = identityKey,
                    SubjectId = null,
                    State = "DISABLED",
                    Source = "MANUAL",
                    Evidence = "user-disabled",
                    UpdatedAt = Math.Max(0, season.BangumiLinkUpdatedAtMs),
                    VerifiedAt = null,
                });
                continue;
            }
            if (string.Equals(season.BangumiLinkSource, LibrarySeasonBangumiLinkPolicy.SourceManual,
                    StringComparison.Ordinal) && season.OverrideBangumiSubjectId is > 0)
            {
                var linkedAt = Math.Max(0, season.BangumiLinkUpdatedAtMs);
                links.Add(new BangumiLinkExport
                {
                    IdentityKey = identityKey,
                    SubjectId = season.OverrideBangumiSubjectId,
                    State = "CONFIRMED",
                    Source = "MANUAL",
                    Evidence = "user-confirmed",
                    UpdatedAt = linkedAt,
                    VerifiedAt = linkedAt,
                });
                continue;
            }
            if (string.Equals(season.BangumiLinkSource, LibrarySeasonBangumiLinkPolicy.SourceAuto,
                    StringComparison.Ordinal) && season.OverrideBangumiSubjectId is > 0)
            {
                links.Add(new BangumiLinkExport
                {
                    IdentityKey = identityKey,
                    SubjectId = season.OverrideBangumiSubjectId,
                    State = "CONFIRMED",
                    Source = "AUTO",
                    Evidence = null,
                    UpdatedAt = Math.Max(0, season.BangumiLinkUpdatedAtMs),
                    VerifiedAt = null,
                });
                continue;
            }
            if (season.ScannedBangumiSubjectId is not > 0) continue;
            links.Add(new BangumiLinkExport
            {
                IdentityKey = identityKey,
                SubjectId = season.ScannedBangumiSubjectId,
                State = "CONFIRMED",
                Source = "AUTO",
                Evidence = null,
                UpdatedAt = Math.Max(0, updatedAt),
                VerifiedAt = null,
            });
        }
        return links;
    }

    private static void CollectImages(
        LibraryShowRecord show,
        string showCacheKey,
        string onlineCacheKey,
        List<ExportImage> images,
        HashSet<string> seenEntries,
        string dataRoot,
        string posterCacheDir,
        CancellationToken cancellationToken)
    {
        void AddOnline(string role, string? verifiedPath, string fallbackName)
        {
            if (verifiedPath is null) return;
            var basename = LibraryTransferImageNaming.SafeBasename(verifiedPath, fallbackName);
            var name = LibraryTransferImageNaming.OnlineImageEntryName(onlineCacheKey, role, basename);
            images.Add(new ExportImage(UniqueEntryName(name, seenEntries), verifiedPath));
        }

        cancellationToken.ThrowIfCancellationRequested();
        AddOnline("poster", ResolvePoster(show, null, backdrop: false, dataRoot, posterCacheDir), "poster.jpg");
        AddOnline("fanart", ResolvePoster(show, null, backdrop: true, dataRoot, posterCacheDir), "fanart.jpg");
        foreach (var season in show.Seasons)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddOnline($"season{season.SeasonNumber}-poster",
                ResolvePoster(show, season, backdrop: false, dataRoot, posterCacheDir), "poster.jpg");
            foreach (var episode in season.Episodes)
            {
                if (!string.IsNullOrWhiteSpace(episode.TmdbStillPath))
                {
                    var still = LibraryDetailPosterResolver.ResolveEpisodeStill(
                        episode.TmdbStillPath, show, episode, dataRoot, posterCacheDir);
                    if (still is not null)
                    {
                        AddOnline($"season{season.SeasonNumber}-episode{episode.EpisodeNumber}", still, "still.jpg");
                    }
                }
                var thumb = ResolveEpisodeThumb(show, season, episode, posterCacheDir);
                if (thumb is null) continue;
                var name = LibraryTransferImageNaming.EpisodeImageEntryName(
                    showCacheKey, season.SeasonNumber, episode.EpisodeNumber);
                if (!seenEntries.Add(name))
                    throw new InvalidDataException($"导出集照条目冲突: {name}");
                images.Add(new ExportImage(name, thumb));
            }
        }
    }

    private static string? ResolvePoster(LibraryShowRecord show, LibrarySeasonRecord? season, bool backdrop,
        string dataRoot, string posterCacheDir)
    {
        var path = backdrop ? show.FanartPath : season?.SeasonPosterPath ?? show.PosterPath;
        if (string.IsNullOrWhiteSpace(path)) return null;
        return LibraryDetailPosterResolver.ResolveFile(
            path, show, season, backdrop, localRoot: null, dataRoot, posterCacheDir);
    }

    private static string? ResolveEpisodeThumb(LibraryShowRecord show, LibrarySeasonRecord season,
        LibraryEpisodeRecord episode, string posterCacheDir)
    {
        var path = episode.ThumbPath;
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
        try
        {
            var full = Path.GetFullPath(path);
            var cacheDir = Path.GetFullPath(posterCacheDir);
            if (!LocalPathUtil.IsWithinRoot(cacheDir, full)) return null;
            var name = Path.GetFileName(full);
            var slot = $"s{season.SeasonNumber}e{episode.EpisodeNumber}";
            if (PosterCacheDirectory.IsOwned(name))
            {
                return RemoteLibraryArtwork.Resolve(cacheDir, full, show.LibraryId, show.ShowPath, slot);
            }
            // 本地抽帧集照（ep_<hash>.jpg）：仅接受缓存目录内普通文件。
            if (!name.StartsWith("ep_", StringComparison.OrdinalIgnoreCase) ||
                !name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)) return null;
            var file = new FileInfo(full);
            if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                file.Length <= 0 || file.Length > LibraryPosterCache.MaxPosterBytes) return null;
            return full;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static string UniqueEntryName(string name, HashSet<string> seen)
    {
        if (seen.Add(name)) return name;
        var dot = name.LastIndexOf('.');
        var stem = dot > 0 ? name[..dot] : name;
        var extension = dot > 0 ? name[dot..] : string.Empty;
        for (var suffix = 2; ; suffix++)
        {
            var candidate = $"{stem}-{suffix}{extension}";
            if (seen.Add(candidate)) return candidate;
        }
    }

    private static void CollectPlayback(
        LibraryScanTarget target,
        MediaSourceKind kind,
        HashSet<string> episodeMediaKeys,
        Dictionary<string, EpisodeTriple> episodeInfoByMediaKey,
        List<PlaybackExport> playback,
        List<EpisodeProgressExport> progress)
    {
        var connectionId = target.SourceId;
        var sourceKind = kind == MediaSourceKind.WebDav ? "WEBDAV" : "SMB";
        foreach (var entry in PlaybackHistoryStore.Snapshot())
        {
            if (!MediaKeyMatchesConnection(kind, entry.Path, connectionId) ||
                !episodeMediaKeys.Contains(entry.Path)) continue;
            var positionMs = PlaybackHistoryStore.ToMilliseconds(entry.Position);
            var durationMs = PlaybackHistoryStore.ToMilliseconds(entry.Duration);
            var watchProgress = durationMs > 0 && double.IsFinite(entry.Position) && double.IsFinite(entry.Duration)
                ? Math.Clamp(entry.Position / entry.Duration, 0, 1)
                : 0;
            var completed = durationMs > 0 && entry.Position >= 0 &&
                (entry.Position >= entry.Duration * 0.9 || entry.Duration - entry.Position <= 15);
            var lastPlayedAt = Math.Clamp(entry.UpdatedAtMs, 0, DateTimeOffset.MaxValue.ToUnixTimeMilliseconds());
            var triple = episodeInfoByMediaKey.TryGetValue(entry.Path, out var info) && info.TmdbId is > 0
                ? info
                : null;
            playback.Add(new PlaybackExport
            {
                MediaKey = entry.Path,
                SourceKind = sourceKind,
                Url = string.Empty,
                Title = entry.Title,
                PositionMs = positionMs,
                DurationMs = durationMs,
                WatchProgress = watchProgress,
                IsCompleted = completed ? 1 : 0,
                TmdbId = triple?.TmdbId,
                SeasonNumber = triple?.SeasonNumber,
                EpisodeNumber = triple?.EpisodeNumber,
                LastPlayedAt = lastPlayedAt,
            });
            if (triple is null) continue;
            progress.Add(new EpisodeProgressExport
            {
                TmdbId = triple.TmdbId!.Value,
                SeasonNumber = triple.SeasonNumber,
                EpisodeNumber = triple.EpisodeNumber,
                MediaKey = entry.Path,
                PositionMs = positionMs,
                DurationMs = durationMs,
                WatchProgress = watchProgress,
                IsCompleted = completed ? 1 : 0,
                LastPlayedAt = lastPlayedAt,
            });
        }
    }

    private static bool MediaKeyMatchesConnection(MediaSourceKind kind, string mediaKey, string connectionId) =>
        kind == MediaSourceKind.WebDav
            ? MediaKeys.TryParseWebDav(mediaKey, out var webDavId, out _) && webDavId == connectionId
            : MediaKeys.TryParseSmb(mediaKey, out var smbId, out _) && smbId == connectionId;

    private static string? ResolveVersion()
    {
        var version = MediaServerClientIdentityProvider.ResolveClientVersion();
        return string.IsNullOrWhiteSpace(version) ? typeof(LibraryExporter).Assembly.GetName().Version?.ToString() : version;
    }

    private sealed record ExportImage(string EntryName, string SourcePath);

    private sealed record EpisodeTriple(long? TmdbId, int SeasonNumber, int EpisodeNumber);
}
