using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using UnUPlayer.App.Library;

namespace UnUPlayer.App.Data;

/// <summary>
/// 番剧库持久化。所有数据库访问在调用线程同步执行并由调用方放到后台线程，
/// 复用 SourcesStore 的进程锁与连接创建；删除番剧/来源时依赖外键级联清理季与剧集。
/// </summary>
public static partial class SourcesStore
{
    private const int MaxLibraryPathChars = 4096;
    private const int MaxLibraryTitleChars = 512;
    private const int MaxLibraryPlotChars = 20000;
    private const int MaxLibraryDateChars = 64;
    private const int MaxLibraryListItems = 64;
    private const int MaxLibraryListItemChars = 128;

    // 库根的 ID 在编辑后变化。即使节目路径未变，旧的锚点授权也不能沿用到新配置。
    private const string AnchorScanProjection = """
        EXISTS(SELECT 1 FROM library_scan_anchors a JOIN library_roots r ON r.id = a.root_id
               WHERE a.show_id = s.id AND a.scanned_at = s.scanned_at AND r.source_id = s.library_id
                 AND r.scan_mode IN ('Anchor', 'Automatic'))
        """;

    /// <summary>
    /// 写入扫描到的番剧；不完整扫描仅在已有番剧时合并成功季（保留失败季旧数据），
    /// 全新番剧若扫描不完整则跳过等待下轮重试。requireSourceExists=true 时在同一锁内
    /// 校验来源仍存在，避免来源移除后的迟到扫描回写孤儿记录。
    /// </summary>
    public static LibraryShowRecord? UpsertScannedShow(
        string libraryId,
        string sourceKind,
        ScannedShow show,
        bool requireSourceExists = false)
    {
        ArgumentNullException.ThrowIfNull(show);
        var normalizedLibraryId = NormalizeRequiredLibraryField(libraryId, 128, "库 Id", nameof(libraryId));
        var normalizedSourceKind = NormalizeRequiredLibraryField(sourceKind, 64, "来源类型", nameof(sourceKind));
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            if (requireSourceExists && !SourceExistsLocked(connection, normalizedLibraryId)) return null;
            using var transaction = connection.BeginTransaction();
            var id = WriteScannedShow(connection, transaction, normalizedLibraryId, normalizedSourceKind, show, default);
            transaction.Commit();
            return id is null ? null : ReadLibraryShow(connection, id);
        }
    }

    private static string? WriteScannedShow(SqliteConnection connection, SqliteTransaction transaction,
        string normalizedLibraryId, string normalizedSourceKind, ScannedShow show, CancellationToken ct,
        bool insertOnly = false, string? rootId = null, List<string>? anchorIds = null,
        bool preserveScrapedOnline = false, bool forceRestoreNfo = false)
    {
        var showPath = NormalizeRequiredLibraryPath(show.ShowPath, nameof(show));
        var folderName = SanitizeLibraryText(show.FolderName, MaxLibraryTitleChars, allowNewlines: false);
        if (folderName.Length == 0) folderName = Path.GetFileName(showPath);
        if (folderName.Length == 0) folderName = showPath;
        var title = SanitizeLibraryText(show.Title, MaxLibraryTitleChars, allowNewlines: false);
        if (title.Length == 0) title = folderName;
        var originalTitle = SanitizeLibraryOptionalText(show.OriginalTitle, MaxLibraryTitleChars, allowNewlines: false);
        var plot = SanitizeLibraryOptionalText(show.Plot, MaxLibraryPlotChars, allowNewlines: true);
        var releaseDate = SanitizeLibraryOptionalText(show.ReleaseDate, MaxLibraryDateChars, allowNewlines: false);
        var posterPath = SanitizeLibraryOptionalPath(show.PosterPath);
        var fanartPath = SanitizeLibraryOptionalPath(show.FanartPath);
        var clearlogoPath = SanitizeLibraryOptionalPath(show.ClearlogoPath);
        var genres = NormalizeLibraryList(show.Genres);
        var studios = NormalizeLibraryList(show.Studios);
        var rating = show.Rating is double ratingValue && double.IsFinite(ratingValue) ? ratingValue : (double?)null;
        var tmdbId = show.TmdbId is long tmdb && tmdb > 0 ? tmdb : (long?)null;
        var scannedAt = show.ScannedAtMs > 0 ? show.ScannedAtMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var seasons = NormalizeScannedSeasons(show.Seasons);

        if (IsShowBlockedLocked(connection, transaction, normalizedLibraryId, showPath)) return null;
        {
            ExistingLibraryShow? existing;
            using (var find = connection.CreateCommand())
            {
                find.Transaction = transaction;
                find.CommandText = """
                    SELECT s.id, s.scraped_at, s.tmdb_scraped_at, s.fanart_path, s.match_locked, s.tmdb_match_locked,
                           n.tmdb_id
                    FROM library_shows s
                    LEFT JOIN library_scan_nfo n ON n.show_id = s.id AND n.scanned_at = s.scanned_at
                    WHERE s.library_id = @library AND s.show_path = @path
                    LIMIT 1;
                    """;
                find.Parameters.AddWithValue("@library", normalizedLibraryId);
                find.Parameters.AddWithValue("@path", showPath);
                using var reader = find.ExecuteReader();
                existing = reader.Read()
                    ? new ExistingLibraryShow(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2),
                        reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt64(4) != 0 || reader.GetInt64(5) != 0,
                        reader.IsDBNull(6) ? null : reader.GetInt64(6))
                    : null;
            }
            if (show.AppendTo is { } prior)
            {
                if (!insertOnly || !show.Complete || existing?.Id != prior.Id ||
                    !prior.SameSource(show.MetadataMode, show.NfoIdentity) || seasons.Any(item => !prior.Accepts(item)))
                    throw new InvalidOperationException("补集目标已变更，请刷新后重试");
                CheckLibraryIncrement(connection, transaction, prior, ct);
                InsertSeasons(prior.Id, null, null, prior);
                return prior.Id;
            }
            // 增量遍历期间若已有其他扫描先入库，拒绝用旧快照覆盖。
            if (insertOnly && existing is not null) throw new InvalidOperationException("番剧已入库，请刷新后重试");
            // 只用两次源 NFO 中明确且冲突的编号判定目录换剧。旧库无凭据、改名和手动改配均不触发。
            if (existing is { SourceTmdbId: > 0 } && show is { MetadataMode: LibraryScanMode.Nfo, NfoIdentity.TmdbId: > 0 }
                && existing.SourceTmdbId != show.NfoIdentity.TmdbId)
            {
                if (!show.Complete) return null;
                ct.ThrowIfCancellationRequested();
                using var replace = connection.CreateCommand();
                replace.Transaction = transaction;
                replace.CommandText = "DELETE FROM library_shows WHERE id = @id;";
                replace.Parameters.AddWithValue("@id", existing.Id);
                if (replace.ExecuteNonQuery() != 1) throw new InvalidOperationException("原节目已变更，请刷新后重试");
                // 只移除已不属于任何节目的目录级覆盖。其他库仍在使用的 TMDB 覆盖保持不变。
                replace.CommandText = "DELETE FROM show_overrides WHERE identity_key = @path;";
                replace.Parameters.Clear();
                replace.Parameters.AddWithValue("@path", ShowOverrideIdentity.Anchor(normalizedLibraryId, showPath));
                replace.ExecuteNonQuery();
                existing = null;
            }
            if (existing is null && !show.Complete)
            {
                return null;
            }
            var existingShowId = existing?.Id;
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var showId = existingShowId ?? Guid.NewGuid().ToString("N");
            // 完整 NFO 应覆盖旧版的自动识别结果，包括错误的在线身份、图片与失败退避。手动锁定保留。
            // 单番剧普通刷新（preserveScrapedOnline）保留已有在线刮削身份与文本；恢复 NFO 时强制覆盖并清除锁定。
            var restoreNfo = forceRestoreNfo ||
                (!preserveScrapedOnline && show is { Complete: true, MetadataMode: LibraryScanMode.Nfo } && existing is { Locked: false });
            var hasScrapedMetadata = !restoreNfo &&
                (existing is { ScrapedAtMs: > 0 } or { TmdbScrapedAtMs: > 0 } or { Locked: true });
            if (existing is not null && (normalizedSourceKind == "local" || fanartPath is null) &&
                !LocalLibraryScanner.IsLocalFanartPath(normalizedSourceKind, showPath, fanartPath))
            {
                // 只有完整重扫才能确认本地头图消失。未扫描到本地图时沿用在线缓存，避免抹掉已刮削的头图。
                var wasLocal = LocalLibraryScanner.IsLocalFanartPath(normalizedSourceKind, showPath, existing.FanartPath);
                if (wasLocal ? !show.Complete : hasScrapedMetadata)
                {
                    fanartPath = existing.FanartPath;
                }
            }
            var preservedSeasonPosters = existingShowId is null || restoreNfo
                ? new Dictionary<int, string>()
                : ReadSeasonPosterPathsLocked(connection, transaction, existingShowId);
            var preservedSeasonStillChecked = existingShowId is null || restoreNfo
                ? new Dictionary<int, long>()
                : ReadSeasonStillCheckedLocked(connection, transaction, existingShowId);
            var preservedEpisodeStills = existingShowId is null || restoreNfo
                ? new Dictionary<(int Season, int Episode), string>()
                : ReadEpisodeStillPathsLocked(connection, transaction, existingShowId);
            var posterSource = posterPath is null ? string.Empty : "local";
            if (existingShowId is null)
            {
                using var insertShow = connection.CreateCommand();
                insertShow.Transaction = transaction;
                insertShow.CommandText = """
                    INSERT INTO library_shows
                        (id, library_id, source_kind, folder_name, show_path, title, original_title, year, plot,
                         rating, release_date, tmdb_id, poster_path, poster_source, fanart_path, clearlogo_path,
                         genres, studios, scanned_at, created_at, updated_at)
                    VALUES
                        (@id, @library, @kind, @folder, @path, @title, @original, @year, @plot, @rating,
                         @releaseDate, @tmdb, @poster, @posterSource, @fanart, @clearlogo, @genres, @studios,
                         @scanned, @now, @now);
                    """;
                AddShowParameters(insertShow, showId, normalizedLibraryId, normalizedSourceKind, folderName, showPath,
                    title, originalTitle, show.Year, plot, rating, releaseDate, tmdbId, posterPath, posterSource,
                    fanartPath, clearlogoPath, genres, studios, scannedAt, now);
                insertShow.ExecuteNonQuery();
            }
            else if (hasScrapedMetadata)
            {
                // 重扫时合并头图，保留已刮削的元数据、身份和海报。
                using var updateScraped = connection.CreateCommand();
                updateScraped.Transaction = transaction;
                updateScraped.CommandText = """
                    UPDATE library_shows SET
                        source_kind = @kind, folder_name = @folder, fanart_path = @fanart,
                        poster_path = CASE WHEN @kind IN ('webdav','smb') AND
                            (poster_path IS NULL OR poster_source = 'local') THEN COALESCE(@poster,poster_path)
                            ELSE poster_path END,
                        scanned_at = @scanned, updated_at = @now
                    WHERE id = @id;
                    """;
                updateScraped.Parameters.AddWithValue("@id", showId);
                updateScraped.Parameters.AddWithValue("@kind", normalizedSourceKind);
                updateScraped.Parameters.AddWithValue("@folder", folderName);
                updateScraped.Parameters.AddWithValue("@fanart", (object?)fanartPath ?? DBNull.Value);
                updateScraped.Parameters.AddWithValue("@poster", (object?)posterPath ?? DBNull.Value);
                updateScraped.Parameters.AddWithValue("@scanned", scannedAt);
                updateScraped.Parameters.AddWithValue("@now", now);
                updateScraped.ExecuteNonQuery();
            }
            else
            {
                using var updateShow = connection.CreateCommand();
                updateShow.Transaction = transaction;
                updateShow.CommandText = """
                    UPDATE library_shows SET
                        source_kind = @kind, folder_name = @folder, title = @title, original_title = @original,
                        year = @year, plot = @plot, rating = @rating, release_date = @releaseDate, tmdb_id = @tmdb,
                        poster_path = @poster, poster_source = @posterSource, fanart_path = @fanart,
                        clearlogo_path = @clearlogo, genres = @genres, studios = @studios, scanned_at = @scanned,
                        bangumi_subject_id = CASE WHEN @nfo THEN NULL ELSE bangumi_subject_id END,
                        poster_url = CASE WHEN @nfo THEN NULL ELSE poster_url END,
                        scraped_at = CASE WHEN @nfo THEN 0 ELSE scraped_at END,
                        tmdb_scraped_at = CASE WHEN @nfo THEN 0 ELSE tmdb_scraped_at END,
                        tmdb_auto_match_failed_at = CASE WHEN @nfo THEN 0 ELSE tmdb_auto_match_failed_at END,
                        match_locked = CASE WHEN @nfo THEN 0 ELSE match_locked END,
                        tmdb_match_locked = CASE WHEN @nfo THEN 0 ELSE tmdb_match_locked END,
                        updated_at = @now
                    WHERE id = @id;
                    """;
                AddShowParameters(updateShow, showId, normalizedLibraryId, normalizedSourceKind, folderName, showPath,
                    title, originalTitle, show.Year, plot, rating, releaseDate, tmdbId, posterPath, posterSource,
                    fanartPath, clearlogoPath, genres, studios, scannedAt, now);
                updateShow.Parameters.AddWithValue("@nfo", restoreNfo);
                updateShow.ExecuteNonQuery();
            }

            // 完整重扫会重建季表。沿用同一远程节目下未变化的剧集身份，避免正常刷新打断播放队列。
            var previousEpisodes = existingShowId is not null && normalizedSourceKind is "webdav" or "smb"
                ? ReadRemoteEpisodeIds(connection, transaction, showId, ct) : null;
            if (show.Complete)
            {
                using var deleteSeasons = connection.CreateCommand();
                deleteSeasons.Transaction = transaction;
                deleteSeasons.CommandText = "DELETE FROM library_seasons WHERE show_id = @show;";
                deleteSeasons.Parameters.AddWithValue("@show", showId);
                deleteSeasons.ExecuteNonQuery();
            }
            else
            {
                // 不完全扫描只替换本次成功扫到的季，保留失败季的旧数据。
                foreach (var season in seasons)
                {
                    using var deleteSeason = connection.CreateCommand();
                    deleteSeason.Transaction = transaction;
                    deleteSeason.CommandText =
                        "DELETE FROM library_seasons WHERE show_id = @show AND season_number = @number;";
                    deleteSeason.Parameters.AddWithValue("@show", showId);
                    deleteSeason.Parameters.AddWithValue("@number", season.SeasonNumber);
                    deleteSeason.ExecuteNonQuery();
                }
            }

            InsertSeasons(showId, preservedSeasonPosters, previousEpisodes, null, preservedEpisodeStills, preservedSeasonStillChecked);
            var sourceNfo = show is { Complete: true, MetadataMode: LibraryScanMode.Nfo } ? show.NfoIdentity : null;
            if (sourceNfo is not null || existing is not null)
                SaveSourceNfoIdentity(connection, transaction, showId, scannedAt, sourceNfo);
            var anchor = rootId is not null && show is { Complete: true, MetadataMode: LibraryScanMode.Anchor };
            if (anchor || existing is not null)
            {
                using var provenance = connection.CreateCommand();
                provenance.Transaction = transaction;
                provenance.CommandText = anchor
                    ? "INSERT OR REPLACE INTO library_scan_anchors(show_id, root_id, scanned_at) VALUES (@show, @root, @at);"
                    : "DELETE FROM library_scan_anchors WHERE show_id = @show;";
                provenance.Parameters.AddWithValue("@show", showId);
                if (anchor)
                {
                    provenance.Parameters.AddWithValue("@root", rootId!);
                    provenance.Parameters.AddWithValue("@at", scannedAt);
                }
                provenance.ExecuteNonQuery();
                if (anchor) anchorIds?.Add(showId);
            }
            return showId;
        }

        void InsertSeasons(string showId, Dictionary<int, string>? preservedSeasonPosters,
            Dictionary<(int Season, int Episode, string Key), string>? previousEpisodes, LibraryIncrement.KnownShow? prior,
            Dictionary<(int Season, int Episode), string>? preservedEpisodeStills = null,
            Dictionary<int, long>? preservedSeasonStillChecked = null)
        {
            foreach (var season in seasons)
            {
                var oldSeason = prior?.Seasons.GetValueOrDefault(season.SeasonNumber);
                var seasonId = oldSeason?.Id ?? Guid.NewGuid().ToString("N");
                if (oldSeason is null)
                {
                    using var insertSeason = connection.CreateCommand();
                    insertSeason.Transaction = transaction;
                    insertSeason.CommandText = """
                        INSERT INTO library_seasons
                            (id, show_id, season_number, title, year, release_date, season_path, season_poster_path,
                             bangumi_id, bangumi_offset, tmdb_still_checked_at)
                        VALUES
                            (@id, @show, @number, @title, @year, @releaseDate, @path, @poster, @bangumiId, @bangumiOffset,
                             @stillChecked);
                        """;
                    insertSeason.Parameters.AddWithValue("@id", seasonId);
                    insertSeason.Parameters.AddWithValue("@show", showId);
                    insertSeason.Parameters.AddWithValue("@number", season.SeasonNumber);
                    insertSeason.Parameters.AddWithValue("@title", (object?)SanitizeLibraryOptionalText(
                        season.Title, MaxLibraryTitleChars, allowNewlines: false) ?? DBNull.Value);
                    insertSeason.Parameters.AddWithValue("@year", (object?)season.Year ?? DBNull.Value);
                    insertSeason.Parameters.AddWithValue("@releaseDate", (object?)SanitizeLibraryOptionalText(
                        season.ReleaseDate, MaxLibraryDateChars, allowNewlines: false) ?? DBNull.Value);
                    insertSeason.Parameters.AddWithValue("@path", NormalizeRequiredLibraryPath(
                        season.SeasonPath, nameof(season.SeasonPath)));
                    var seasonPoster = SanitizeLibraryOptionalPath(season.SeasonPosterPath)
                        ?? preservedSeasonPosters?.GetValueOrDefault(season.SeasonNumber);
                    insertSeason.Parameters.AddWithValue("@poster", (object?)seasonPoster ?? DBNull.Value);
                    insertSeason.Parameters.AddWithValue("@bangumiId",
                        (object?)season.Bangumi?.Id ?? DBNull.Value);
                    insertSeason.Parameters.AddWithValue("@bangumiOffset", season.Bangumi?.Offset ?? 0);
                    insertSeason.Parameters.AddWithValue("@stillChecked",
                        preservedSeasonStillChecked?.GetValueOrDefault(season.SeasonNumber) ?? 0);
                    insertSeason.ExecuteNonQuery();
                }
                var seenEpisodes = new HashSet<int>();
                foreach (var episode in season.Episodes)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!seenEpisodes.Add(episode.EpisodeNumber)) continue;
                    using var insertEpisode = connection.CreateCommand();
                    insertEpisode.Transaction = transaction;
                    insertEpisode.CommandText = """
                        INSERT INTO library_episodes
                            (id, season_id, episode_number, video_path, video_name, media_key, thumb_path, file_size,
                             title, plot, rating, year, aired, runtime, tmdb_still_path)
                        VALUES
                            (@id, @season, @number, @videoPath, @videoName, @mediaKey, @thumb, @fileSize,
                             @title, @plot, @rating, @year, @aired, @runtime, @tmdbStill);
                        """;
                    var previousId = previousEpisodes?.GetValueOrDefault(
                        (season.SeasonNumber, episode.EpisodeNumber, episode.MediaKey ?? string.Empty));
                    insertEpisode.Parameters.AddWithValue("@id", previousId ?? Guid.NewGuid().ToString("N"));
                    insertEpisode.Parameters.AddWithValue("@season", seasonId);
                    insertEpisode.Parameters.AddWithValue("@number", episode.EpisodeNumber);
                    insertEpisode.Parameters.AddWithValue("@videoPath", NormalizeRequiredLibraryPath(
                        episode.VideoPath, nameof(episode.VideoPath)));
                    insertEpisode.Parameters.AddWithValue("@videoName",
                        SanitizeLibraryText(episode.VideoName, MaxLibraryTitleChars, allowNewlines: false));
                    insertEpisode.Parameters.AddWithValue("@mediaKey",
                        (object?)SanitizeLibraryOptionalText(episode.MediaKey, MaxLibraryPathChars + 136, allowNewlines: false)
                        ?? DBNull.Value);
                    insertEpisode.Parameters.AddWithValue("@thumb",
                        (object?)SanitizeLibraryOptionalPath(episode.ThumbPath) ?? DBNull.Value);
                    insertEpisode.Parameters.AddWithValue("@fileSize", Math.Max(0, episode.FileSize));
                    insertEpisode.Parameters.AddWithValue("@title",
                        (object?)SanitizeLibraryOptionalText(episode.Title, MaxLibraryTitleChars, allowNewlines: false)
                        ?? DBNull.Value);
                    insertEpisode.Parameters.AddWithValue("@plot",
                        (object?)SanitizeLibraryOptionalText(episode.Plot, MaxLibraryPlotChars, allowNewlines: true)
                        ?? DBNull.Value);
                    insertEpisode.Parameters.AddWithValue("@rating",
                        episode.Rating is double epRating && double.IsFinite(epRating)
                            ? epRating
                            : DBNull.Value);
                    insertEpisode.Parameters.AddWithValue("@year", (object?)episode.Year ?? DBNull.Value);
                    insertEpisode.Parameters.AddWithValue("@aired",
                        (object?)SanitizeLibraryOptionalText(episode.Aired, MaxLibraryDateChars, allowNewlines: false)
                        ?? DBNull.Value);
                    insertEpisode.Parameters.AddWithValue("@runtime", (object?)episode.Runtime ?? DBNull.Value);
                    insertEpisode.Parameters.AddWithValue("@tmdbStill",
                        (object?)SanitizeLibraryOptionalPath(
                            preservedEpisodeStills?.GetValueOrDefault((season.SeasonNumber, episode.EpisodeNumber)))
                        ?? DBNull.Value);
                    insertEpisode.ExecuteNonQuery();
                }
            }
        }
    }

    /// <summary>
    /// 写回在线刮削元数据（Bangumi）。PosterPath 为空时保留已有本地海报；manual=true 时锁定匹配。
    /// 自动刮削遇到已锁定记录时返回 Locked 且不覆盖任何字段；记录不存在返回 NotFound。
    /// </summary>
    public static LibraryScrapeApplyOutcome ApplyLibraryScrapeChecked(string showId, LibraryScrapeUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (string.IsNullOrWhiteSpace(showId)) throw new ArgumentException("番剧 Id 不能为空", nameof(showId));
        if (update.BangumiSubjectId <= 0) throw new ArgumentException("Bangumi 条目 Id 无效", nameof(update));
        var title = SanitizeLibraryText(update.Title, MaxLibraryTitleChars, allowNewlines: false);
        if (title.Length == 0) throw new ArgumentException("番剧标题不能为空", nameof(update));
        var originalTitle = SanitizeLibraryOptionalText(update.OriginalTitle, MaxLibraryTitleChars, allowNewlines: false);
        var plot = SanitizeLibraryOptionalText(update.Plot, MaxLibraryPlotChars, allowNewlines: true);
        var releaseDate = SanitizeLibraryOptionalText(update.ReleaseDate, MaxLibraryDateChars, allowNewlines: false);
        var posterPath = SanitizeLibraryOptionalPath(update.PosterPath);
        var posterUrl = SanitizeLibraryOptionalText(update.PosterUrl, MaxLibraryPathChars, allowNewlines: false);
        var genres = NormalizeLibraryList(update.Genres);
        var studios = NormalizeLibraryList(update.Studios);
        var year = update.Year is int yearValue and >= 1800 and <= 2200 ? update.Year : null;
        var rating = update.Rating is double ratingValue && double.IsFinite(ratingValue) && ratingValue > 0
            ? update.Rating
            : null;
        var scrapedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var transaction = connection.BeginTransaction();
            bool? locked = null;
            using (var find = connection.CreateCommand())
            {
                find.Transaction = transaction;
                find.CommandText = "SELECT match_locked FROM library_shows WHERE id = @id LIMIT 1;";
                find.Parameters.AddWithValue("@id", showId.Trim());
                using var reader = find.ExecuteReader();
                if (reader.Read()) locked = reader.GetInt64(0) != 0;
            }
            if (locked is null)
            {
                transaction.Rollback();
                return new LibraryScrapeApplyOutcome(LibraryScrapeApplyStatus.NotFound, null);
            }
            if (!update.ManualMatch && locked.Value)
            {
                transaction.Rollback();
                return new LibraryScrapeApplyOutcome(LibraryScrapeApplyStatus.Locked, null);
            }
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    UPDATE library_shows SET
                        title = @title, original_title = @original, year = @year, plot = @plot, rating = @rating,
                        release_date = @releaseDate, poster_path = COALESCE(@poster, poster_path),
                        poster_source = CASE WHEN @poster IS NOT NULL THEN 'bangumi' ELSE poster_source END,
                        poster_url = @posterUrl, genres = @genres, studios = @studios,
                        bangumi_subject_id = @subject, scraped_at = @scraped,
                        match_locked = CASE WHEN @manual != 0 THEN 1 ELSE match_locked END,
                        updated_at = @scraped
                    WHERE id = @id AND (@manual != 0 OR match_locked = 0);
                    """;
                command.Parameters.AddWithValue("@id", showId.Trim());
                command.Parameters.AddWithValue("@title", title);
                command.Parameters.AddWithValue("@original", (object?)originalTitle ?? DBNull.Value);
                command.Parameters.AddWithValue("@year", (object?)year ?? DBNull.Value);
                command.Parameters.AddWithValue("@plot", (object?)plot ?? DBNull.Value);
                command.Parameters.AddWithValue("@rating", (object?)rating ?? DBNull.Value);
                command.Parameters.AddWithValue("@releaseDate", (object?)releaseDate ?? DBNull.Value);
                command.Parameters.AddWithValue("@poster", (object?)posterPath ?? DBNull.Value);
                command.Parameters.AddWithValue("@posterUrl", (object?)posterUrl ?? DBNull.Value);
                command.Parameters.AddWithValue("@genres", genres);
                command.Parameters.AddWithValue("@studios", studios);
                command.Parameters.AddWithValue("@subject", update.BangumiSubjectId);
                command.Parameters.AddWithValue("@scraped", scrapedAt);
                command.Parameters.AddWithValue("@manual", update.ManualMatch ? 1 : 0);
                if (command.ExecuteNonQuery() == 0)
                {
                    transaction.Rollback();
                    return new LibraryScrapeApplyOutcome(LibraryScrapeApplyStatus.Locked, null);
                }
            }
            transaction.Commit();
            var show = ReadLibraryShow(connection, showId.Trim());
            return new LibraryScrapeApplyOutcome(LibraryScrapeApplyStatus.Applied, show);
        }
    }

    public static LibraryShowRecord? ApplyLibraryScrape(string showId, LibraryScrapeUpdate update)
    {
        var result = ApplyLibraryScrapeChecked(showId, update);
        return result.Status == LibraryScrapeApplyStatus.Applied ? result.Show : null;
    }

    /// <summary>读取番剧的 TMDB 匹配状态；记录不存在返回 null。</summary>
    public static LibraryTmdbScrapeState? GetLibraryTmdbScrapeState(string showId)
    {
        var id = NormalizeLibraryShowId(showId);
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var query = connection.CreateCommand();
            query.CommandText = """
                SELECT tmdb_id, tmdb_match_locked, tmdb_scraped_at, tmdb_auto_match_failed_at
                FROM library_shows
                WHERE id = @id
                LIMIT 1;
                """;
            query.Parameters.AddWithValue("@id", id);
            using var reader = query.ExecuteReader();
            if (!reader.Read()) return null;
            return new LibraryTmdbScrapeState(
                id,
                reader.IsDBNull(0) ? null : reader.GetInt64(0),
                reader.GetInt64(1) != 0,
                reader.GetInt64(2),
                reader.GetInt64(3));
        }
    }

    /// <summary>列出待 TMDB 自动补全的番剧 Id：未锁定、未完成补全且在失败退避窗口之外。</summary>
    public static IReadOnlyList<string> ListLibraryShowsPendingTmdbScrape(long nowMs, long autoMatchRetryMs)
    {
        var cutoff = nowMs - Math.Max(0, autoMatchRetryMs);
        if (cutoff < 0) cutoff = 0;
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var query = connection.CreateCommand();
            query.CommandText = """
                SELECT id
                FROM library_shows s
                WHERE s.tmdb_match_locked = 0
                  AND s.tmdb_scraped_at = 0
                  AND (s.tmdb_auto_match_failed_at = 0 OR s.tmdb_auto_match_failed_at <= @cutoff)
                  AND NOT EXISTS (
                      SELECT 1 FROM library_blocked b
                      WHERE b.library_id = s.library_id AND b.show_path = s.show_path)
                ORDER BY s.title COLLATE NOCASE, s.id;
                """;
            query.Parameters.AddWithValue("@cutoff", cutoff);
            using var reader = query.ExecuteReader();
            var result = new List<string>();
            while (reader.Read()) result.Add(reader.GetString(0));
            return result;
        }
    }

    /// <summary>记录 TMDB 自动匹配未命中时间，后续批量刮削在退避窗口内跳过该番剧。</summary>
    public static void MarkLibraryTmdbAutoMatchFailed(string showId, long failedAtMs)
    {
        var id = NormalizeLibraryShowId(showId);
        var failedAt = failedAtMs > 0 ? failedAtMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var update = connection.CreateCommand();
            update.CommandText = """
                UPDATE library_shows
                SET tmdb_auto_match_failed_at = @failed
                WHERE id = @id AND tmdb_match_locked = 0 AND tmdb_scraped_at = 0;
                """;
            update.Parameters.AddWithValue("@id", id);
            update.Parameters.AddWithValue("@failed", failedAt);
            update.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// 写回 TMDB 手动匹配结果：更新元数据与匹配锁定，写入新下载的海报/头图与季海报；
    /// PosterPath/FanartPath 为空时保留旧本地图片；记录不存在返回 NotFound。
    /// </summary>
    public static LibraryScrapeApplyOutcome ApplyLibraryTmdbScrapeChecked(
        string showId,
        LibraryTmdbScrapeUpdate update,
        IReadOnlyList<LibraryTmdbSeasonPosterUpdate>? seasonPosters = null,
        IReadOnlyList<LibraryTmdbSeasonStillsUpdate>? seasonStills = null)
    {
        ArgumentNullException.ThrowIfNull(update);
        var id = NormalizeLibraryShowId(showId);
        if (update.TmdbId is <= 0 or > 10_000_000_000)
        {
            throw new ArgumentException("TMDB 条目 Id 无效", nameof(update));
        }
        var title = SanitizeLibraryText(update.Title, MaxLibraryTitleChars, allowNewlines: false);
        if (title.Length == 0) throw new ArgumentException("番剧标题不能为空", nameof(update));
        var originalTitle = SanitizeLibraryOptionalText(update.OriginalTitle, MaxLibraryTitleChars, allowNewlines: false);
        var plot = SanitizeLibraryOptionalText(update.Plot, MaxLibraryPlotChars, allowNewlines: true);
        var releaseDate = SanitizeLibraryOptionalText(update.ReleaseDate, MaxLibraryDateChars, allowNewlines: false);
        var posterPath = SanitizeLibraryOptionalPath(update.PosterPath);
        var posterUrl = SanitizeLibraryOptionalText(update.PosterUrl, MaxLibraryPathChars, allowNewlines: false);
        var fanartPath = SanitizeLibraryOptionalPath(update.FanartPath);
        var genres = NormalizeLibraryList(update.Genres);
        var normalizedSeasonPosters = NormalizeTmdbSeasonPosters(seasonPosters);
        var normalizedSeasonStills = NormalizeTmdbSeasonStills(seasonStills);
        var year = update.Year is int yearValue and >= 1800 and <= 2200 ? update.Year : null;
        var rating = update.Rating is double ratingValue && double.IsFinite(ratingValue) && ratingValue > 0
            ? update.Rating
            : null;
        var scrapedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var transaction = connection.BeginTransaction();
            long? existingTmdbId = null;
            using (var find = connection.CreateCommand())
            {
                find.Transaction = transaction;
                find.CommandText = "SELECT tmdb_id FROM library_shows WHERE id = @id LIMIT 1;";
                find.Parameters.AddWithValue("@id", id);
                using var reader = find.ExecuteReader();
                if (reader.Read())
                    existingTmdbId = reader.IsDBNull(0) ? null : reader.GetInt64(0);
                else
                {
                    transaction.Rollback();
                    return new LibraryScrapeApplyOutcome(LibraryScrapeApplyStatus.NotFound, null);
                }
            }
            if (existingTmdbId != update.TmdbId)
                ClearTmdbStills(connection, transaction, id);
            using (var updateCommand = connection.CreateCommand())
            {
                updateCommand.Transaction = transaction;
                updateCommand.CommandText = """
                    UPDATE library_shows SET
                        title = @title, original_title = @original, year = @year, plot = @plot, rating = @rating,
                        release_date = @releaseDate, tmdb_id = @tmdb,
                        poster_path = COALESCE(@poster, poster_path),
                        poster_source = CASE WHEN @poster IS NOT NULL THEN 'tmdb' ELSE poster_source END,
                        poster_url = CASE WHEN @poster IS NOT NULL THEN @posterUrl ELSE poster_url END,
                        fanart_path = COALESCE(@fanart, fanart_path), genres = @genres,
                        scraped_at = @scraped, tmdb_scraped_at = @scraped, tmdb_match_locked = 1,
                        tmdb_auto_match_failed_at = 0, match_locked = 1, updated_at = @scraped
                    WHERE id = @id;
                    """;
                updateCommand.Parameters.AddWithValue("@id", id);
                updateCommand.Parameters.AddWithValue("@title", title);
                updateCommand.Parameters.AddWithValue("@original", (object?)originalTitle ?? DBNull.Value);
                updateCommand.Parameters.AddWithValue("@year", (object?)year ?? DBNull.Value);
                updateCommand.Parameters.AddWithValue("@plot", (object?)plot ?? DBNull.Value);
                updateCommand.Parameters.AddWithValue("@rating", (object?)rating ?? DBNull.Value);
                updateCommand.Parameters.AddWithValue("@releaseDate", (object?)releaseDate ?? DBNull.Value);
                updateCommand.Parameters.AddWithValue("@tmdb", update.TmdbId);
                updateCommand.Parameters.AddWithValue("@poster", (object?)posterPath ?? DBNull.Value);
                updateCommand.Parameters.AddWithValue("@posterUrl", (object?)posterUrl ?? DBNull.Value);
                updateCommand.Parameters.AddWithValue("@fanart", (object?)fanartPath ?? DBNull.Value);
                updateCommand.Parameters.AddWithValue("@genres", genres);
                updateCommand.Parameters.AddWithValue("@scraped", scrapedAt);
                updateCommand.ExecuteNonQuery();
            }
            UpdateTmdbSeasonPosters(connection, transaction, id, normalizedSeasonPosters, overwriteExisting: true);
            UpdateTmdbSeasonStills(connection, transaction, id, normalizedSeasonStills);
            transaction.Commit();
            return new LibraryScrapeApplyOutcome(
                LibraryScrapeApplyStatus.Applied,
                ReadLibraryShow(connection, id));
        }
    }

    /// <summary>
    /// 写回 TMDB 自动补全结果：仅写入 TMDB 身份、缺失的海报/头图与季海报，不覆盖既有标题/简介等元数据；
    /// 已锁定 TMDB 手动匹配的记录返回 Locked 且不做修改。
    /// </summary>
    public static LibraryScrapeApplyOutcome ApplyLibraryTmdbEnrichmentChecked(
        string showId,
        long tmdbId,
        string? posterPath,
        string? posterUrl,
        string? fanartPath,
        IReadOnlyList<LibraryTmdbSeasonPosterUpdate>? seasonPosters = null,
        IReadOnlyList<LibraryTmdbSeasonStillsUpdate>? seasonStills = null)
    {
        var id = NormalizeLibraryShowId(showId);
        if (tmdbId is <= 0 or > 10_000_000_000)
        {
            throw new ArgumentException("TMDB 条目 Id 无效", nameof(tmdbId));
        }
        var sanitizedPoster = SanitizeLibraryOptionalPath(posterPath);
        var sanitizedPosterUrl = SanitizeLibraryOptionalText(posterUrl, MaxLibraryPathChars, allowNewlines: false);
        var sanitizedFanart = SanitizeLibraryOptionalPath(fanartPath);
        var normalizedSeasonPosters = NormalizeTmdbSeasonPosters(seasonPosters);
        var normalizedSeasonStills = NormalizeTmdbSeasonStills(seasonStills);
        var scrapedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var transaction = connection.BeginTransaction();
            bool? locked = null;
            long? existingTmdbId = null;
            using (var find = connection.CreateCommand())
            {
                find.Transaction = transaction;
                find.CommandText = """
                    SELECT tmdb_match_locked, source_kind, show_path, fanart_path, tmdb_id
                    FROM library_shows WHERE id = @id LIMIT 1;
                    """;
                find.Parameters.AddWithValue("@id", id);
                using var reader = find.ExecuteReader();
                if (reader.Read())
                {
                    locked = reader.GetInt64(0) != 0;
                    existingTmdbId = reader.IsDBNull(4) ? null : reader.GetInt64(4);
                    // 下载期间可能重扫并发现本地头图，以事务内的最新记录为准。
                    if (!reader.IsDBNull(3) && LocalLibraryScanner.IsLocalFanartPath(
                            reader.GetString(1), reader.GetString(2), reader.GetString(3)))
                    {
                        sanitizedFanart = null;
                    }
                }
            }
            if (locked is null)
            {
                transaction.Rollback();
                return new LibraryScrapeApplyOutcome(LibraryScrapeApplyStatus.NotFound, null);
            }
            if (locked.Value)
            {
                transaction.Rollback();
                return new LibraryScrapeApplyOutcome(LibraryScrapeApplyStatus.Locked, null);
            }
            if (existingTmdbId != tmdbId)
                ClearTmdbStills(connection, transaction, id);
            using (var updateCommand = connection.CreateCommand())
            {
                updateCommand.Transaction = transaction;
                updateCommand.CommandText = """
                    UPDATE library_shows SET
                        tmdb_id = @tmdb,
                        poster_path = CASE
                            WHEN poster_path IS NULL OR TRIM(poster_path) = ''
                            THEN COALESCE(@poster, poster_path)
                            ELSE poster_path
                        END,
                        poster_source = CASE
                            WHEN (poster_path IS NULL OR TRIM(poster_path) = '') AND @poster IS NOT NULL
                            THEN 'tmdb'
                            ELSE poster_source
                        END,
                        poster_url = CASE
                            WHEN (poster_path IS NULL OR TRIM(poster_path) = '') AND @poster IS NOT NULL
                            THEN @posterUrl
                            ELSE poster_url
                        END,
                        fanart_path = COALESCE(@fanart, fanart_path),
                        tmdb_scraped_at = @scraped,
                        tmdb_auto_match_failed_at = 0,
                        updated_at = @scraped
                    WHERE id = @id AND tmdb_match_locked = 0;
                    """;
                updateCommand.Parameters.AddWithValue("@id", id);
                updateCommand.Parameters.AddWithValue("@tmdb", tmdbId);
                updateCommand.Parameters.AddWithValue("@poster", (object?)sanitizedPoster ?? DBNull.Value);
                updateCommand.Parameters.AddWithValue("@posterUrl", (object?)sanitizedPosterUrl ?? DBNull.Value);
                updateCommand.Parameters.AddWithValue("@fanart", (object?)sanitizedFanart ?? DBNull.Value);
                updateCommand.Parameters.AddWithValue("@scraped", scrapedAt);
                if (updateCommand.ExecuteNonQuery() == 0)
                {
                    transaction.Rollback();
                    return new LibraryScrapeApplyOutcome(LibraryScrapeApplyStatus.Locked, null);
                }
            }
            UpdateTmdbSeasonPosters(connection, transaction, id, normalizedSeasonPosters, overwriteExisting: false);
            UpdateTmdbSeasonStills(connection, transaction, id, normalizedSeasonStills);
            transaction.Commit();
            return new LibraryScrapeApplyOutcome(
                LibraryScrapeApplyStatus.Applied,
                ReadLibraryShow(connection, id));
        }
    }

    private static string NormalizeLibraryShowId(string showId)
    {
        var raw = showId ?? string.Empty;
        if (raw.Any(char.IsControl)) throw new ArgumentException("番剧 Id 包含非法字符", nameof(showId));
        var trimmed = raw.Trim();
        if (trimmed.Length == 0) throw new ArgumentException("番剧 Id 不能为空", nameof(showId));
        if (trimmed.Length > 128) throw new ArgumentException("番剧 Id 过长", nameof(showId));
        return trimmed;
    }

    private static List<LibraryTmdbSeasonPosterUpdate> NormalizeTmdbSeasonPosters(
        IReadOnlyList<LibraryTmdbSeasonPosterUpdate>? items)
    {
        var result = new List<LibraryTmdbSeasonPosterUpdate>();
        if (items is null) return result;
        var seen = new HashSet<int>();
        foreach (var item in items)
        {
            if (item is null || item.SeasonNumber is < 0 or > 99 || !seen.Add(item.SeasonNumber)) continue;
            var path = SanitizeLibraryOptionalPath(item.PosterPath);
            if (path is null) continue;
            result.Add(new LibraryTmdbSeasonPosterUpdate(item.SeasonNumber, path));
        }
        result.Sort((left, right) => left.SeasonNumber.CompareTo(right.SeasonNumber));
        return result;
    }

    private static void UpdateTmdbSeasonPosters(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string showId,
        IReadOnlyList<LibraryTmdbSeasonPosterUpdate> seasonPosters,
        bool overwriteExisting)
    {
        foreach (var poster in seasonPosters)
        {
            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = overwriteExisting
                ? """
                    UPDATE library_seasons SET season_poster_path = @poster
                    WHERE show_id = @show AND season_number = @number;
                    """
                : """
                    UPDATE library_seasons SET season_poster_path = @poster
                    WHERE show_id = @show AND season_number = @number
                      AND (season_poster_path IS NULL OR TRIM(season_poster_path) = '');
                    """;
            update.Parameters.AddWithValue("@show", showId);
            update.Parameters.AddWithValue("@number", poster.SeasonNumber);
            update.Parameters.AddWithValue("@poster", poster.PosterPath);
            update.ExecuteNonQuery();
        }
    }

    private static List<LibraryTmdbSeasonStillsUpdate> NormalizeTmdbSeasonStills(
        IReadOnlyList<LibraryTmdbSeasonStillsUpdate>? items)
    {
        var result = new List<LibraryTmdbSeasonStillsUpdate>();
        if (items is null) return result;
        var seenSeasons = new HashSet<int>();
        foreach (var item in items)
        {
            if (item is null || item.SeasonNumber is < 0 or > 99 || !seenSeasons.Add(item.SeasonNumber)) continue;
            var episodes = new List<LibraryTmdbEpisodeStillUpdate>();
            var seenEpisodes = new HashSet<int>();
            if (item.Episodes is not null)
            {
                foreach (var episode in item.Episodes)
                {
                    if (episode is null || episode.EpisodeNumber is < 0 or > 99_999 ||
                        !seenEpisodes.Add(episode.EpisodeNumber)) continue;
                    episodes.Add(new LibraryTmdbEpisodeStillUpdate(
                        episode.EpisodeNumber,
                        SanitizeLibraryOptionalPath(episode.StillPath)));
                }
            }
            episodes.Sort((left, right) => left.EpisodeNumber.CompareTo(right.EpisodeNumber));
            result.Add(new LibraryTmdbSeasonStillsUpdate(item.SeasonNumber, Math.Max(0, item.CheckedAtMs), episodes));
        }
        result.Sort((left, right) => left.SeasonNumber.CompareTo(right.SeasonNumber));
        return result;
    }

    private static void UpdateTmdbSeasonStills(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string showId,
        IReadOnlyList<LibraryTmdbSeasonStillsUpdate> seasons)
    {
        foreach (var season in seasons)
        {
            using (var mark = connection.CreateCommand())
            {
                mark.Transaction = transaction;
                mark.CommandText = """
                    UPDATE library_seasons SET tmdb_still_checked_at = @checked
                    WHERE show_id = @show AND season_number = @season;
                    """;
                mark.Parameters.AddWithValue("@checked", season.CheckedAtMs);
                mark.Parameters.AddWithValue("@show", showId);
                mark.Parameters.AddWithValue("@season", season.SeasonNumber);
                mark.ExecuteNonQuery();
            }
            foreach (var episode in season.Episodes)
            {
                using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE library_episodes SET tmdb_still_path = @still
                    WHERE episode_number = @episode AND season_id IN (
                        SELECT id FROM library_seasons WHERE show_id = @show AND season_number = @season);
                    """;
                update.Parameters.AddWithValue("@still", (object?)episode.StillPath ?? DBNull.Value);
                update.Parameters.AddWithValue("@episode", episode.EpisodeNumber);
                update.Parameters.AddWithValue("@show", showId);
                update.Parameters.AddWithValue("@season", season.SeasonNumber);
                update.ExecuteNonQuery();
            }
        }
    }

    private static void ClearTmdbStills(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string showId)
    {
        using var clear = connection.CreateCommand();
        clear.Transaction = transaction;
        clear.CommandText = """
            UPDATE library_episodes SET tmdb_still_path = NULL
            WHERE season_id IN (SELECT id FROM library_seasons WHERE show_id = @show);
            UPDATE library_seasons SET tmdb_still_checked_at = 0 WHERE show_id = @show;
            """;
        clear.Parameters.AddWithValue("@show", showId);
        clear.ExecuteNonQuery();
    }

    public static IReadOnlyList<LibraryShowSummary> ListLibraryShows(string? libraryId = null) =>
        ListLibraryShows(libraryId, Services.SettingsStore.Current.Library.PreferSeasonPoster);

    internal static IReadOnlyList<LibraryShowSummary> ListLibraryShows(string? libraryId, bool preferSeason)
    {
        var filter = string.IsNullOrWhiteSpace(libraryId) ? null : libraryId.Trim();
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var command = connection.CreateCommand();
            const string releaseMonth = """
                COALESCE(
                    (SELECT MIN(substr(se.release_date,1,7)) FROM library_seasons se WHERE se.show_id = s.id
                        AND substr(se.release_date,1,7) GLOB '[0-9][0-9][0-9][0-9]-[01][0-9]'
                        AND substr(se.release_date,6,2) BETWEEN '01' AND '12' AND substr(se.release_date,1,4) != '0000'),
                    CASE WHEN substr(s.release_date,1,7) GLOB '[0-9][0-9][0-9][0-9]-[01][0-9]'
                        AND substr(s.release_date,6,2) BETWEEN '01' AND '12' AND substr(s.release_date,1,4) != '0000'
                        THEN substr(s.release_date,1,7) END,
                    (SELECT MIN(substr(e.aired,1,7)) FROM library_episodes e
                        JOIN library_seasons se ON e.season_id = se.id WHERE se.show_id = s.id
                        AND substr(e.aired,1,7) GLOB '[0-9][0-9][0-9][0-9]-[01][0-9]'
                        AND substr(e.aired,6,2) BETWEEN '01' AND '12' AND substr(e.aired,1,4) != '0000'))
                """;
            const string notBlocked = """
                NOT EXISTS (
                    SELECT 1 FROM library_blocked b
                    WHERE b.library_id = s.library_id AND b.show_path = s.show_path)
                """;
            var where = filter is null ? $"WHERE {notBlocked}" : $"WHERE s.library_id = @library AND {notBlocked}";
            command.CommandText = $"""
                  SELECT s.id, s.library_id, s.source_kind, s.title, s.original_title, s.year, s.tmdb_id,
                         s.poster_path, s.genres,
                         (SELECT COUNT(*) FROM library_seasons se WHERE se.show_id = s.id),
                         (SELECT COUNT(*) FROM library_episodes e
                            JOIN library_seasons se ON e.season_id = se.id WHERE se.show_id = s.id),
                         s.scanned_at, s.bangumi_subject_id, s.scraped_at, s.match_locked, s.show_path, s.poster_url,
                         (SELECT address FROM media_sources WHERE id = s.library_id AND kind = 'local'),
                         {releaseMonth}, {AnchorScanProjection},
                         (SELECT CASE WHEN COUNT(*)=1 THEN MAX(se.season_number) END
                          FROM library_seasons se WHERE se.show_id = s.id),
                         coalesce(p.hidden,0), coalesce(p.favorite,0),
                         cover.season_number, cover.season_poster_path, cover.season_path, s.fanart_path,
                         (SELECT n.tmdb_id FROM library_scan_nfo n WHERE n.show_id = s.id AND n.scanned_at = s.scanned_at),
                         CASE WHEN s.plot IS NOT NULL AND
                              TRIM(s.plot, ' ' || char(9) || char(10) || char(13)) <> '' THEN 1 ELSE 0 END,
                         CASE WHEN (s.poster_path IS NOT NULL AND
                                    TRIM(s.poster_path, ' ' || char(9) || char(10) || char(13)) <> '') OR
                                   (s.poster_url IS NOT NULL AND
                                    TRIM(s.poster_url, ' ' || char(9) || char(10) || char(13)) <> '')
                              THEN 1 ELSE 0 END
                  FROM library_shows s
                  LEFT JOIN library_show_preferences p ON p.show_id = s.id
                  LEFT JOIN library_seasons cover ON cover.id = (
                      SELECT latest.id FROM library_seasons latest
                      WHERE @preferSeason AND latest.show_id = s.id AND NULLIF(TRIM(latest.season_poster_path),'') IS NOT NULL
                      ORDER BY latest.season_number DESC LIMIT 1)
                  {where}
                  ORDER BY s.title COLLATE NOCASE ASC, s.id ASC;
                  """;
            if (filter is not null) command.Parameters.AddWithValue("@library", filter);
            command.Parameters.AddWithValue("@preferSeason", preferSeason);
            using var reader = command.ExecuteReader();
            var result = new List<LibraryShowSummary>();
            while (reader.Read())
            {
                var poster = reader.IsDBNull(7) ? null : reader.GetString(7);
                var seasonPoster = reader.IsDBNull(24) ? null : reader.GetString(24);
                var fanart = reader.IsDBNull(26) ? null : reader.GetString(26);
                result.Add(new LibraryShowSummary(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetInt32(5),
                    reader.IsDBNull(6) ? null : reader.GetInt64(6),
                    seasonPoster ?? poster ?? fanart,
                    ParseLibraryList(reader.IsDBNull(8) ? null : reader.GetString(8)),
                    reader.GetInt32(9),
                    reader.GetInt32(10),
                    reader.GetInt64(11),
                    reader.IsDBNull(12) ? null : reader.GetInt64(12),
                    reader.GetInt64(13),
                    reader.GetInt64(14) != 0)
                {
                    ShowPath = reader.GetString(15),
                    PosterUrl = reader.IsDBNull(16) ? null : reader.GetString(16),
                    LocalRoot = reader.IsDBNull(17) ? null : reader.GetString(17),
                    ReleaseMonth = reader.IsDBNull(18) ? 0 : LibraryWallQuery.Month(reader.GetString(18)),
                    IsAnchorScan = reader.GetInt64(19) != 0,
                    SingleSeason = reader.IsDBNull(20) ? null : reader.GetInt32(20),
                    IsHidden = reader.GetBoolean(21),
                    IsFavorite = reader.GetBoolean(22),
                    PosterSeasonNumber = reader.IsDBNull(23) ? null : reader.GetInt32(23),
                    SeasonFolderPath = reader.IsDBNull(25) ? null : reader.GetString(25),
                    DefaultPosterPath = poster,
                    FanartPath = fanart,
                    SourceNfoTmdbId = reader.IsDBNull(27) ? null : reader.GetInt64(27),
                    HasPlot = reader.GetInt64(28) != 0,
                    HasPoster = reader.GetInt64(29) != 0,
                });
            }
            return result;
        }
    }

    public static IReadOnlyList<LibrarySeasonBangumiLink> ListLibrarySeasonBangumiLinks()
    {
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT se.show_id, se.bangumi_id, se.season_number, se.bangumi_offset,
                       l.state, l.source, l.subject_id
                FROM library_seasons se
                LEFT JOIN library_season_bangumi_links l
                  ON l.show_id = se.show_id AND l.season_number = se.season_number
                ORDER BY se.show_id ASC, se.season_number ASC;
                """;
            using var reader = command.ExecuteReader();
            var result = new List<LibrarySeasonBangumiLink>();
            while (reader.Read())
            {
                var scannedId = reader.IsDBNull(1) ? (long?)null : reader.GetInt64(1);
                var (subjectId, _) = LibrarySeasonBangumiLinkPolicy.Resolve(
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetInt64(6),
                    scannedId);
                if (subjectId is not > 0) continue;
                result.Add(new LibrarySeasonBangumiLink(
                    reader.GetString(0),
                    subjectId.Value,
                    reader.GetInt32(2),
                    reader.IsDBNull(3) ? 0 : reader.GetInt64(3)));
            }
            return result;
        }
    }

    /// <summary>返回存在禁用季关联的节目集合：节目级 Bangumi subject 不得再作为回落参与匹配。</summary>
    public static IReadOnlySet<string> ListLibraryDisabledBangumiSeasonShowIds()
    {
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT DISTINCT l.show_id
                FROM library_season_bangumi_links l
                JOIN library_seasons se
                  ON se.show_id = l.show_id AND se.season_number = l.season_number
                WHERE lower(l.state) = 'disabled';
                """;
            using var reader = command.ExecuteReader();
            var result = new HashSet<string>(StringComparer.Ordinal);
            while (reader.Read())
            {
                if (!reader.IsDBNull(0)) result.Add(reader.GetString(0));
            }
            return result;
        }
    }

    private sealed record SeasonBangumiLinkRow(string State, long? SubjectId, string Source, long UpdatedAtMs);

    private static Dictionary<int, SeasonBangumiLinkRow> ReadSeasonBangumiLinksLocked(
        SqliteConnection connection, string showId)
    {
        using var query = connection.CreateCommand();
        query.CommandText = """
            SELECT season_number, state, subject_id, source, updated_at
            FROM library_season_bangumi_links
            WHERE show_id = @show;
            """;
        query.Parameters.AddWithValue("@show", showId);
        using var reader = query.ExecuteReader();
        var result = new Dictionary<int, SeasonBangumiLinkRow>();
        while (reader.Read())
        {
            result[reader.GetInt32(0)] = new SeasonBangumiLinkRow(
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetInt64(2),
                reader.GetString(3),
                reader.GetInt64(4));
        }
        return result;
    }

    private static bool LibrarySeasonExistsLocked(SqliteConnection connection, string showId, int seasonNumber)
    {
        using var check = connection.CreateCommand();
        check.CommandText = """
            SELECT 1 FROM library_seasons
            WHERE show_id = @show AND season_number = @season LIMIT 1;
            """;
        check.Parameters.AddWithValue("@show", showId);
        check.Parameters.AddWithValue("@season", seasonNumber);
        return check.ExecuteScalar() is not null;
    }

    private static bool TryNormalizeSeasonLinkKey(string? showId, int seasonNumber, out string normalized)
    {
        var trimmed = (showId ?? string.Empty).Trim();
        if (trimmed.Length == 0 || trimmed.Any(char.IsControl) || seasonNumber is < 0 or > 99)
        {
            normalized = string.Empty;
            return false;
        }
        normalized = trimmed;
        return true;
    }

    /// <summary>手动关联某季的 Bangumi subject；持久化覆盖跨重扫保留并优先于 bangumi.ini。</summary>
    public static bool SetLibrarySeasonBangumiLink(string showId, int seasonNumber, long subjectId)
    {
        if (subjectId <= 0 || !TryNormalizeSeasonLinkKey(showId, seasonNumber, out var normalized)) return false;
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            if (!LibrarySeasonExistsLocked(connection, normalized, seasonNumber)) return false;
            using var write = connection.CreateCommand();
            write.CommandText = """
                INSERT INTO library_season_bangumi_links(show_id, season_number, subject_id, state, source, updated_at)
                VALUES (@show, @season, @subject, 'confirmed', 'manual', @updated)
                ON CONFLICT(show_id, season_number) DO UPDATE SET
                    subject_id = excluded.subject_id,
                    state = excluded.state,
                    source = excluded.source,
                    updated_at = excluded.updated_at;
                """;
            write.Parameters.AddWithValue("@show", normalized);
            write.Parameters.AddWithValue("@season", seasonNumber);
            write.Parameters.AddWithValue("@subject", subjectId);
            write.Parameters.AddWithValue("@updated", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            return write.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>停止某季的自动 Bangumi 关联（含节目级回落），跨重扫保留直到恢复 bangumi.ini 或手动关联。</summary>
    public static bool DisableLibrarySeasonBangumiLink(string showId, int seasonNumber)
    {
        if (!TryNormalizeSeasonLinkKey(showId, seasonNumber, out var normalized)) return false;
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            if (!LibrarySeasonExistsLocked(connection, normalized, seasonNumber)) return false;
            using var write = connection.CreateCommand();
            write.CommandText = """
                INSERT INTO library_season_bangumi_links(show_id, season_number, subject_id, state, source, updated_at)
                VALUES (@show, @season, NULL, 'disabled', 'manual', @updated)
                ON CONFLICT(show_id, season_number) DO UPDATE SET
                    subject_id = NULL,
                    state = excluded.state,
                    source = excluded.source,
                    updated_at = excluded.updated_at;
                """;
            write.Parameters.AddWithValue("@show", normalized);
            write.Parameters.AddWithValue("@season", seasonNumber);
            write.Parameters.AddWithValue("@updated", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            return write.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>移除手动/禁用覆盖，恢复扫描得到的 bangumi.ini 关联。</summary>
    public static bool ClearLibrarySeasonBangumiLink(string showId, int seasonNumber)
    {
        if (!TryNormalizeSeasonLinkKey(showId, seasonNumber, out var normalized)) return false;
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var delete = connection.CreateCommand();
            delete.CommandText = "DELETE FROM library_season_bangumi_links WHERE show_id = @show AND season_number = @season;";
            delete.Parameters.AddWithValue("@show", normalized);
            delete.Parameters.AddWithValue("@season", seasonNumber);
            return delete.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>手动修正集数漂移（bangumi_offset）；修改后清空 TMDB 单集剧照引用并允许重新核对。</summary>
    public static bool UpdateLibrarySeasonBangumiOffset(string showId, int seasonNumber, int newOffset)
    {
        if (!TryNormalizeSeasonLinkKey(showId, seasonNumber, out var normalized)) return false;
        newOffset = LibrarySeasonBangumiLinkPolicy.NormalizeOffset(newOffset);
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var transaction = connection.BeginTransaction();
            int currentOffset;
            using (var find = connection.CreateCommand())
            {
                find.Transaction = transaction;
                find.CommandText = """
                    SELECT bangumi_offset FROM library_seasons
                    WHERE show_id = @show AND season_number = @season LIMIT 1;
                    """;
                find.Parameters.AddWithValue("@show", normalized);
                find.Parameters.AddWithValue("@season", seasonNumber);
                var value = find.ExecuteScalar();
                if (value is null or DBNull) return false;
                currentOffset = Convert.ToInt32(value, CultureInfo.InvariantCulture);
            }
            if (currentOffset == newOffset) return true;
            using (var update = connection.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE library_seasons
                    SET bangumi_offset = @offset, tmdb_still_checked_at = 0
                    WHERE show_id = @show AND season_number = @season;
                    """;
                update.Parameters.AddWithValue("@offset", newOffset);
                update.Parameters.AddWithValue("@show", normalized);
                update.Parameters.AddWithValue("@season", seasonNumber);
                if (update.ExecuteNonQuery() == 0) return false;
            }
            using (var clearStills = connection.CreateCommand())
            {
                clearStills.Transaction = transaction;
                clearStills.CommandText = """
                    UPDATE library_episodes SET tmdb_still_path = NULL
                    WHERE season_id IN (
                        SELECT id FROM library_seasons WHERE show_id = @show AND season_number = @season);
                    """;
                clearStills.Parameters.AddWithValue("@show", normalized);
                clearStills.Parameters.AddWithValue("@season", seasonNumber);
                clearStills.ExecuteNonQuery();
            }
            transaction.Commit();
            return true;
        }
    }

    /// <summary>读取节目专属设置覆盖；无记录或内容损坏返回 null（跟随全局）。</summary>
    public static ShowOverrideSettings? GetShowOverride(string identityKey)
    {
        if (!TryNormalizeOverrideKey(identityKey, out var key)) return null;
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            return ReadShowOverrideLocked(connection, key);
        }
    }

    /// <summary>写入或覆盖节目专属设置；内容必须是可解码的覆盖 JSON。</summary>
    public static void UpsertShowOverride(string identityKey, string overridesJson, long updatedAtMs)
    {
        if (!TryNormalizeOverrideKey(identityKey, out var key))
        {
            throw new ArgumentException("节目覆盖身份键无效", nameof(identityKey));
        }
        if (ShowOverrideJson.Decode(overridesJson) is null)
        {
            throw new ArgumentException("节目覆盖内容无效", nameof(overridesJson));
        }
        var updatedAt = updatedAtMs > 0 ? updatedAtMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            WriteShowOverrideLocked(connection, key, overridesJson, updatedAt);
        }
    }

    /// <summary>
    /// 按字段补丁读改写节目覆盖：在锁内读取最新记录、只修改补丁字段并写回或清空，
    /// 避免播放器面板与详情对话框或异步初始读取互相整段覆盖。
    /// </summary>
    public static void ApplyShowOverridePatches(
        string identityKey,
        IReadOnlyList<ShowOverridePatch> patches,
        long updatedAtMs)
    {
        if (!TryNormalizeOverrideKey(identityKey, out var key))
        {
            throw new ArgumentException("节目覆盖身份键无效", nameof(identityKey));
        }
        ArgumentNullException.ThrowIfNull(patches);
        if (patches.Count == 0) return;
        var updatedAt = updatedAtMs > 0 ? updatedAtMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            var current = ReadShowOverrideLocked(connection, key) ?? new ShowOverrideSettings();
            var next = ShowOverrideOperations.ApplyPatches(current, patches);
            if (next.IsEmpty())
            {
                DeleteShowOverrideLocked(connection, key);
            }
            else
            {
                WriteShowOverrideLocked(connection, key, ShowOverrideJson.Encode(next), updatedAt);
            }
        }
    }

    /// <summary>清除节目专属设置（恢复跟随全局）。</summary>
    public static void ClearShowOverride(string identityKey)
    {
        if (!TryNormalizeOverrideKey(identityKey, out var key)) return;
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            DeleteShowOverrideLocked(connection, key);
        }
    }

    private static ShowOverrideSettings? ReadShowOverrideLocked(SqliteConnection connection, string key)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT overrides_json FROM show_overrides WHERE identity_key = @key LIMIT 1;";
        command.Parameters.AddWithValue("@key", key);
        var raw = command.ExecuteScalar() as string;
        return ShowOverrideJson.Decode(raw);
    }

    private static void WriteShowOverrideLocked(
        SqliteConnection connection,
        string key,
        string overridesJson,
        long updatedAtMs)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR REPLACE INTO show_overrides (identity_key, overrides_json, updated_at)
            VALUES (@key, @json, @updatedAt);
            """;
        command.Parameters.AddWithValue("@key", key);
        command.Parameters.AddWithValue("@json", overridesJson);
        command.Parameters.AddWithValue("@updatedAt", updatedAtMs);
        command.ExecuteNonQuery();
    }

    private static void DeleteShowOverrideLocked(SqliteConnection connection, string key)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM show_overrides WHERE identity_key = @key;";
        command.Parameters.AddWithValue("@key", key);
        command.ExecuteNonQuery();
    }

    /// <summary>清理已不存在的番剧/来源对应的孤儿节目覆盖（在删除番剧的同一事务内调用）。</summary>
    private static void DeleteOrphanShowOverridesLocked(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM show_overrides
            WHERE identity_key NOT IN (
                SELECT 'tmdb:' || tmdb_id FROM library_shows WHERE tmdb_id IS NOT NULL
                UNION ALL
                SELECT 'show:' || library_id || ':' || show_path FROM library_shows
            );
            """;
        command.ExecuteNonQuery();
    }

    private static bool TryNormalizeOverrideKey(string? identityKey, out string key)
    {
        var trimmed = (identityKey ?? string.Empty).Trim();
        if (trimmed.Length == 0 ||
            trimmed.Length > ShowOverrideIdentity.MaxKeyLength ||
            trimmed.Any(char.IsControl))
        {
            key = string.Empty;
            return false;
        }
        key = trimmed;
        return true;
    }

    // 全量扫描部分失败时，旧库可保留同一路径的另一部节目。只允许本次真正提交的预览转正。
    internal static string? FindPublishedShowId(LibraryShowSummary preview)
    {
        if (!preview.IsScanPreview || string.IsNullOrEmpty(preview.ShowPath) || preview.ScannedAtMs <= 0) return null;
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var query = connection.CreateCommand();
            query.CommandText = """
                SELECT s.id FROM library_shows s
                LEFT JOIN library_scan_nfo n ON n.show_id = s.id AND n.scanned_at = s.scanned_at
                WHERE s.library_id = @library AND s.source_kind = @kind AND s.show_path = @path
                  AND s.scanned_at = @scanned AND n.tmdb_id IS @tmdb
                """;
            query.Parameters.AddWithValue("@library", preview.LibraryId);
            query.Parameters.AddWithValue("@kind", preview.SourceKind);
            query.Parameters.AddWithValue("@path", preview.ShowPath);
            query.Parameters.AddWithValue("@scanned", preview.ScannedAtMs);
            query.Parameters.AddWithValue("@tmdb", (object?)preview.SourceNfoTmdbId ?? DBNull.Value);
            return query.ExecuteScalar() as string;
        }
    }

    public static LibraryShowRecord? GetLibraryShow(string showId)
    {
        if (string.IsNullOrWhiteSpace(showId)) return null;
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            return ReadLibraryShow(connection, showId.Trim());
        }
    }

    /// <summary>全量扫描成功后移除库内本次未再发现的番剧，返回移除数量。</summary>
    public static int RemoveLibraryShowsNotIn(
        string libraryId,
        IReadOnlyCollection<string> keepShowPaths,
        bool requireSourceExists = false)
    {
        ArgumentNullException.ThrowIfNull(keepShowPaths);
        var normalizedLibraryId = NormalizeRequiredLibraryField(libraryId, 128, "库 Id", nameof(libraryId));
        var keep = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in keepShowPaths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            keep.Add(path.Trim());
        }
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            if (requireSourceExists && !SourceExistsLocked(connection, normalizedLibraryId))
            {
                return 0;
            }
            var staleIds = new List<string>();
            using (var query = connection.CreateCommand())
            {
                query.CommandText = "SELECT id, show_path FROM library_shows WHERE library_id = @library;";
                query.Parameters.AddWithValue("@library", normalizedLibraryId);
                using var reader = query.ExecuteReader();
                while (reader.Read())
                {
                    if (!keep.Contains(reader.GetString(1))) staleIds.Add(reader.GetString(0));
                }
            }
            if (staleIds.Count == 0) return 0;
            using var transaction = connection.BeginTransaction();
            var removed = 0;
            foreach (var id in staleIds)
            {
                using var delete = connection.CreateCommand();
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM library_shows WHERE id = @id;";
                delete.Parameters.AddWithValue("@id", id);
                removed += delete.ExecuteNonQuery();
            }
            if (removed > 0) DeleteOrphanShowOverridesLocked(connection, transaction);
            transaction.Commit();
            return removed;
        }
    }

    private static bool SourceExistsLocked(SqliteConnection connection, string libraryId)
    {
        using var find = connection.CreateCommand();
        find.CommandText = "SELECT 1 FROM media_sources WHERE id = @id LIMIT 1;";
        find.Parameters.AddWithValue("@id", libraryId);
        return find.ExecuteScalar() is not null;
    }

    /// <summary>清空指定库的全部番剧（级联清理季与剧集），返回移除数量。</summary>
    public static int ClearLibrary(string libraryId)
    {
        var normalizedLibraryId = NormalizeRequiredLibraryField(libraryId, 128, "库 Id", nameof(libraryId));
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var transaction = connection.BeginTransaction();
            using var delete = connection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM library_shows WHERE library_id = @library;";
            delete.Parameters.AddWithValue("@library", normalizedLibraryId);
            var removed = delete.ExecuteNonQuery();
            DeleteOrphanShowOverridesLocked(connection, transaction);
            transaction.Commit();
            return removed;
        }
    }

    /// <summary>
    /// 清空全部刮削库索引（番剧/季/剧集及扫描锚点与收藏偏好随外键级联清理），保留库配置、连接、
    /// 播放记录、观看计划与节目专属设置覆盖；返回移除的番剧数量。
    /// </summary>
    public static int DeleteAllScrapedData()
    {
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var transaction = connection.BeginTransaction();
            using var delete = connection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM library_shows;";
            var removed = delete.ExecuteNonQuery();
            transaction.Commit();
            return removed;
        }
    }

    /// <summary>屏蔽番剧（保留索引记录，仅从海报墙与待刮削队列隐藏）；扫描会跳过该路径。</summary>
    public static bool BlockLibraryShow(string showId)
    {
        var id = NormalizeLibraryShowId(showId);
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var transaction = connection.BeginTransaction();
            if (!TryReadBlockedShowFieldsLocked(connection, transaction, id, out var libraryId,
                out var showPath, out var title, out var tmdbId)) return false;
            InsertBlockedLocked(connection, transaction, libraryId, showPath, title, tmdbId,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            transaction.Commit();
            return true;
        }
    }

    /// <summary>删除番剧记录并屏蔽其路径，防止后续扫描重新入库；返回是否找到并删除。</summary>
    public static bool DeleteLibraryShowAndBlock(string showId)
    {
        var id = NormalizeLibraryShowId(showId);
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var transaction = connection.BeginTransaction();
            if (!TryReadBlockedShowFieldsLocked(connection, transaction, id, out var libraryId,
                out var showPath, out var title, out var tmdbId)) return false;
            InsertBlockedLocked(connection, transaction, libraryId, showPath, title, tmdbId,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM library_shows WHERE id = @id;";
                delete.Parameters.AddWithValue("@id", id);
                if (delete.ExecuteNonQuery() != 1)
                {
                    transaction.Rollback();
                    return false;
                }
            }
            DeleteOrphanShowOverridesLocked(connection, transaction);
            transaction.Commit();
            return true;
        }
    }

    /// <summary>取消屏蔽；若索引记录仍在则重新出现在海报墙，否则等待下次扫描重新入库。</summary>
    public static bool UnblockLibraryShow(long blockedId)
    {
        if (blockedId <= 0) return false;
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var delete = connection.CreateCommand();
            delete.CommandText = "DELETE FROM library_blocked WHERE id = @id;";
            delete.Parameters.AddWithValue("@id", blockedId);
            return delete.ExecuteNonQuery() == 1;
        }
    }

    /// <summary>列出屏蔽记录；libraryId 为空时返回全部库记录。</summary>
    public static IReadOnlyList<LibraryBlockedRecord> ListBlockedLibraryShows(string? libraryId = null)
    {
        var filter = string.IsNullOrWhiteSpace(libraryId) ? null : libraryId.Trim();
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var query = connection.CreateCommand();
            query.CommandText = $"""
                SELECT b.id, b.library_id, coalesce(m.display_name, ''), b.show_path, b.title, b.tmdb_id, b.blocked_at
                FROM library_blocked b
                LEFT JOIN media_sources m ON m.id = b.library_id
                {(filter is null ? "" : "WHERE b.library_id = @library")}
                ORDER BY b.blocked_at DESC, b.id DESC;
                """;
            if (filter is not null) query.Parameters.AddWithValue("@library", filter);
            using var reader = query.ExecuteReader();
            var result = new List<LibraryBlockedRecord>();
            while (reader.Read())
            {
                result.Add(new LibraryBlockedRecord(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetInt64(5),
                    reader.GetInt64(6)));
            }
            return result;
        }
    }

    private static bool IsShowBlockedLocked(SqliteConnection connection, SqliteTransaction transaction,
        string libraryId, string showPath)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT 1 FROM library_blocked
            WHERE library_id = @library AND show_path = @path
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("@library", libraryId);
        command.Parameters.AddWithValue("@path", showPath);
        return command.ExecuteScalar() is not null;
    }

    private static bool TryReadBlockedShowFieldsLocked(SqliteConnection connection, SqliteTransaction transaction,
        string showId, out string libraryId, out string showPath, out string title, out long? tmdbId)
    {
        libraryId = showPath = title = string.Empty;
        tmdbId = null;
        using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = "SELECT library_id, show_path, title, tmdb_id FROM library_shows WHERE id = @id LIMIT 1;";
        query.Parameters.AddWithValue("@id", showId);
        using var reader = query.ExecuteReader();
        if (!reader.Read()) return false;
        libraryId = reader.GetString(0);
        showPath = reader.GetString(1);
        title = reader.GetString(2);
        tmdbId = reader.IsDBNull(3) ? null : reader.GetInt64(3);
        return true;
    }

    private static void InsertBlockedLocked(SqliteConnection connection, SqliteTransaction transaction,
        string libraryId, string showPath, string title, long? tmdbId, long blockedAtMs)
    {
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO library_blocked(library_id, show_path, title, tmdb_id, blocked_at)
            VALUES (@library, @path, @title, @tmdb, @at)
            ON CONFLICT(library_id, show_path) DO UPDATE SET
                title = excluded.title, tmdb_id = excluded.tmdb_id, blocked_at = excluded.blocked_at;
            """;
        insert.Parameters.AddWithValue("@library", libraryId);
        insert.Parameters.AddWithValue("@path", showPath);
        insert.Parameters.AddWithValue("@title", SanitizeLibraryText(title, MaxLibraryTitleChars, allowNewlines: false));
        insert.Parameters.AddWithValue("@tmdb", (object?)tmdbId ?? DBNull.Value);
        insert.Parameters.AddWithValue("@at", blockedAtMs);
        insert.ExecuteNonQuery();
    }

    private static void DeleteBlockedInTargetLocked(SqliteConnection connection, SqliteTransaction transaction,
        LibraryScanTarget target)
    {
        var ids = new List<long>();
        using (var query = connection.CreateCommand())
        {
            query.Transaction = transaction;
            query.CommandText = "SELECT id, show_path FROM library_blocked WHERE library_id = @library;";
            query.Parameters.AddWithValue("@library", target.SourceId);
            using var reader = query.ExecuteReader();
            while (reader.Read())
            {
                if (target.Contains(target.SourceId, reader.GetString(1))) ids.Add(reader.GetInt64(0));
            }
        }
        foreach (var id in ids)
        {
            using var delete = connection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM library_blocked WHERE id = @id;";
            delete.Parameters.AddWithValue("@id", id);
            delete.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// WAL 截断（优化数据库）；返回 false 表示数据库仍被其他连接占用导致未能完全截断。
    /// </summary>
    public static bool CheckpointTruncate()
    {
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            using var reader = command.ExecuteReader();
            if (!reader.Read()) return false;
            return Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture) == 0;
        }
    }

    private static LibraryShowRecord? ReadLibraryShow(SqliteConnection connection, string showId)
    {
        LibraryShowRecord? show = null;
        using (var query = connection.CreateCommand())
        {
            query.CommandText = $"""
                SELECT id, library_id, source_kind, folder_name, show_path, title, original_title, year, plot,
                       rating, release_date, tmdb_id, poster_path, fanart_path, clearlogo_path, genres, studios,
                       scanned_at, bangumi_subject_id, poster_source, poster_url, scraped_at, match_locked,
                       {AnchorScanProjection},
                       (SELECT n.tmdb_id FROM library_scan_nfo n WHERE n.show_id = s.id AND n.scanned_at = s.scanned_at)
                FROM library_shows s
                WHERE id = @id
                LIMIT 1;
                """;
            query.Parameters.AddWithValue("@id", showId);
            using var reader = query.ExecuteReader();
            if (reader.Read())
            {
                show = new LibraryShowRecord(
                    Id: reader.GetString(0),
                    LibraryId: reader.GetString(1),
                    SourceKind: reader.GetString(2),
                    FolderName: reader.GetString(3),
                    ShowPath: reader.GetString(4),
                    Title: reader.GetString(5),
                    OriginalTitle: reader.IsDBNull(6) ? null : reader.GetString(6),
                    Year: reader.IsDBNull(7) ? null : reader.GetInt32(7),
                    Plot: reader.IsDBNull(8) ? null : reader.GetString(8),
                    Rating: reader.IsDBNull(9) ? null : reader.GetDouble(9),
                    ReleaseDate: reader.IsDBNull(10) ? null : reader.GetString(10),
                    TmdbId: reader.IsDBNull(11) ? null : reader.GetInt64(11),
                    PosterPath: reader.IsDBNull(12) ? null : reader.GetString(12),
                    FanartPath: reader.IsDBNull(13) ? null : reader.GetString(13),
                    ClearlogoPath: reader.IsDBNull(14) ? null : reader.GetString(14),
                    Genres: ParseLibraryList(reader.IsDBNull(15) ? null : reader.GetString(15)),
                    Studios: ParseLibraryList(reader.IsDBNull(16) ? null : reader.GetString(16)),
                    Seasons: [],
                    ScannedAtMs: reader.GetInt64(17),
                    BangumiSubjectId: reader.IsDBNull(18) ? null : reader.GetInt64(18),
                    PosterSource: reader.IsDBNull(19) || reader.GetString(19).Length == 0
                        ? null
                        : reader.GetString(19),
                    PosterUrl: reader.IsDBNull(20) ? null : reader.GetString(20),
                    ScrapedAtMs: reader.GetInt64(21),
                    MatchLocked: reader.GetInt64(22) != 0)
                {
                    IsAnchorScan = reader.GetInt64(23) != 0,
                    SourceNfoTmdbId = reader.IsDBNull(24) ? null : reader.GetInt64(24),
                };
            }
        }
        if (show is null) return null;
        var seasonLinks = ReadSeasonBangumiLinksLocked(connection, showId);
        var seasons = new List<LibrarySeasonRecord>();
        using (var querySeasons = connection.CreateCommand())
        {
            querySeasons.CommandText = """
                SELECT id, show_id, season_number, title, year, release_date, season_path, season_poster_path,
                       bangumi_id, bangumi_offset, tmdb_still_checked_at
                FROM library_seasons
                WHERE show_id = @show
                ORDER BY season_number ASC;
                """;
            querySeasons.Parameters.AddWithValue("@show", showId);
            using var seasonReader = querySeasons.ExecuteReader();
            while (seasonReader.Read())
            {
                var seasonId = seasonReader.GetString(0);
                var seasonNumber = seasonReader.GetInt32(2);
                var scannedSubjectId = seasonReader.IsDBNull(8) ? (long?)null : seasonReader.GetInt64(8);
                var offset = seasonReader.IsDBNull(9) ? 0 : seasonReader.GetInt32(9);
                seasonLinks.TryGetValue(seasonNumber, out var link);
                var (effectiveSubjectId, linkSource) = LibrarySeasonBangumiLinkPolicy.Resolve(
                    link?.State,
                    link?.Source,
                    link?.SubjectId,
                    scannedSubjectId);
                var bangumi = effectiveSubjectId is > 0
                    ? new BangumiIni(effectiveSubjectId.Value, offset)
                    : null;
                seasons.Add(new LibrarySeasonRecord(
                    seasonId,
                    seasonReader.GetString(1),
                    seasonNumber,
                    seasonReader.IsDBNull(3) ? null : seasonReader.GetString(3),
                    seasonReader.IsDBNull(4) ? null : seasonReader.GetInt32(4),
                    seasonReader.IsDBNull(5) ? null : seasonReader.GetString(5),
                    seasonReader.GetString(6),
                    seasonReader.IsDBNull(7) ? null : seasonReader.GetString(7),
                    bangumi,
                    ReadLibraryEpisodes(connection, seasonId, seasonNumber))
                {
                    TmdbStillCheckedAtMs = seasonReader.IsDBNull(10) ? 0 : seasonReader.GetInt64(10),
                    BangumiLinkSource = linkSource,
                    BangumiLinkOffset = offset,
                    ScannedBangumiSubjectId = scannedSubjectId is > 0 ? scannedSubjectId : null,
                    OverrideBangumiSubjectId = link is { SubjectId: > 0 } ? link.SubjectId : null,
                    BangumiLinkUpdatedAtMs = link?.UpdatedAtMs ?? 0,
                    HasBangumiLinkOverride = link is not null,
                });
            }
        }
        return show with { Seasons = seasons };
    }

    private static IReadOnlyList<LibraryEpisodeRecord> ReadLibraryEpisodes(
        SqliteConnection connection,
        string seasonId,
        int seasonNumber)
    {
        using var query = connection.CreateCommand();
        query.CommandText = """
            SELECT id, season_id, episode_number, video_path, video_name, media_key, thumb_path, file_size,
                   title, plot, rating, year, aired, runtime, tmdb_still_path
            FROM library_episodes
            WHERE season_id = @season
            ORDER BY episode_number ASC;
            """;
        query.Parameters.AddWithValue("@season", seasonId);
        using var reader = query.ExecuteReader();
        var result = new List<LibraryEpisodeRecord>();
        while (reader.Read())
        {
            result.Add(new LibraryEpisodeRecord(
                Id: reader.GetString(0),
                SeasonId: reader.GetString(1),
                SeasonNumber: seasonNumber,
                EpisodeNumber: reader.GetInt32(2),
                VideoPath: reader.GetString(3),
                VideoName: reader.GetString(4),
                MediaKey: reader.IsDBNull(5) ? null : reader.GetString(5),
                ThumbPath: reader.IsDBNull(6) ? null : reader.GetString(6),
                FileSize: reader.GetInt64(7),
                Title: reader.IsDBNull(8) ? null : reader.GetString(8),
                Plot: reader.IsDBNull(9) ? null : reader.GetString(9),
                Rating: reader.IsDBNull(10) ? null : reader.GetDouble(10),
                Year: reader.IsDBNull(11) ? null : reader.GetInt32(11),
                Aired: reader.IsDBNull(12) ? null : reader.GetString(12),
                Runtime: reader.IsDBNull(13) ? null : reader.GetInt32(13))
            {
                TmdbStillPath = reader.IsDBNull(14) ? null : reader.GetString(14),
            });
        }
        return result;
    }

    private static void AddShowParameters(
        SqliteCommand command,
        string id,
        string libraryId,
        string sourceKind,
        string folderName,
        string showPath,
        string title,
        string? originalTitle,
        int? year,
        string? plot,
        double? rating,
        string? releaseDate,
        long? tmdbId,
        string? posterPath,
        string posterSource,
        string? fanartPath,
        string? clearlogoPath,
        string genres,
        string studios,
        long scannedAt,
        long now)
    {
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@library", libraryId);
        command.Parameters.AddWithValue("@kind", sourceKind);
        command.Parameters.AddWithValue("@folder", folderName);
        command.Parameters.AddWithValue("@path", showPath);
        command.Parameters.AddWithValue("@title", title);
        command.Parameters.AddWithValue("@original", (object?)originalTitle ?? DBNull.Value);
        command.Parameters.AddWithValue("@year", (object?)year ?? DBNull.Value);
        command.Parameters.AddWithValue("@plot", (object?)plot ?? DBNull.Value);
        command.Parameters.AddWithValue("@rating", (object?)rating ?? DBNull.Value);
        command.Parameters.AddWithValue("@releaseDate", (object?)releaseDate ?? DBNull.Value);
        command.Parameters.AddWithValue("@tmdb", (object?)tmdbId ?? DBNull.Value);
        command.Parameters.AddWithValue("@poster", (object?)posterPath ?? DBNull.Value);
        command.Parameters.AddWithValue("@posterSource", posterSource);
        command.Parameters.AddWithValue("@fanart", (object?)fanartPath ?? DBNull.Value);
        command.Parameters.AddWithValue("@clearlogo", (object?)clearlogoPath ?? DBNull.Value);
        command.Parameters.AddWithValue("@genres", genres);
        command.Parameters.AddWithValue("@studios", studios);
        command.Parameters.AddWithValue("@scanned", scannedAt);
        command.Parameters.AddWithValue("@now", now);
    }

    private static List<ScannedSeason> NormalizeScannedSeasons(IReadOnlyList<ScannedSeason>? seasons)
    {
        var result = new List<ScannedSeason>();
        if (seasons is null) return result;
        var seen = new HashSet<int>();
        foreach (var season in seasons)
        {
            if (season is null || !seen.Add(season.SeasonNumber)) continue;
            result.Add(season);
        }
        return result;
    }

    private static string NormalizeRequiredLibraryField(string? value, int maxLength, string label, string paramName)
    {
        var raw = value ?? string.Empty;
        if (raw.Any(char.IsControl)) throw new ArgumentException($"{label}包含非法字符", paramName);
        var trimmed = raw.Trim();
        if (trimmed.Length == 0) throw new ArgumentException($"{label}不能为空", paramName);
        if (trimmed.Length > maxLength) throw new ArgumentException($"{label}过长", paramName);
        return trimmed;
    }

    private static string NormalizeRequiredLibraryPath(string? value, string paramName)
    {
        var raw = value ?? string.Empty;
        if (raw.Any(char.IsControl)) throw new ArgumentException("路径包含非法字符", paramName);
        var trimmed = raw.Trim();
        if (trimmed.Length == 0) throw new ArgumentException("路径不能为空", paramName);
        if (trimmed.Length > MaxLibraryPathChars) throw new ArgumentException("路径过长", paramName);
        return trimmed;
    }

    private static string? SanitizeLibraryOptionalPath(string? value)
    {
        var raw = value ?? string.Empty;
        if (raw.Any(char.IsControl)) return null;
        var trimmed = raw.Trim();
        if (trimmed.Length == 0) return null;
        return trimmed.Length > MaxLibraryPathChars ? trimmed[..MaxLibraryPathChars] : trimmed;
    }

    private static string NormalizeLibraryList(IReadOnlyList<string>? values)
    {
        var items = new List<string>();
        if (values is null) return string.Empty;
        foreach (var value in values)
        {
            foreach (var item in SplitLibraryList(value))
            {
                if (items.Contains(item, StringComparer.Ordinal)) continue;
                items.Add(item);
                if (items.Count >= MaxLibraryListItems) return string.Join('\n', items);
            }
        }
        return string.Join('\n', items);
    }

    private static IEnumerable<string> SplitLibraryList(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) yield break;
        foreach (var part in value.Split(['\n', '\r']))
        {
            var sanitized = SanitizeLibraryText(part, MaxLibraryListItemChars, allowNewlines: false);
            if (sanitized.Length > 0) yield return sanitized;
        }
    }

    private static IReadOnlyList<string> ParseLibraryList(string? value)
    {
        if (string.IsNullOrEmpty(value)) return [];
        var result = new List<string>();
        foreach (var part in value.Split('\n'))
        {
            if (part.Length == 0) continue;
            result.Add(part);
            if (result.Count >= MaxLibraryListItems) break;
        }
        return result;
    }

    private sealed record ExistingLibraryShow(string Id, long ScrapedAtMs, long TmdbScrapedAtMs, string? FanartPath,
        bool Locked, long? SourceTmdbId);

    private static Dictionary<int, string> ReadSeasonPosterPathsLocked(
        SqliteConnection connection, SqliteTransaction transaction, string showId)
    {
        var result = new Dictionary<int, string>();
        using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = """
            SELECT season_number, season_poster_path
            FROM library_seasons
            WHERE show_id = @show AND season_poster_path IS NOT NULL AND TRIM(season_poster_path) != '';
            """;
        query.Parameters.AddWithValue("@show", showId);
        using var reader = query.ExecuteReader();
        while (reader.Read())
        {
            var seasonNumber = reader.GetInt32(0);
            var path = SanitizeLibraryOptionalPath(reader.GetString(1));
            if (path is not null && seasonNumber is >= 0 and <= 99)
            {
                result[seasonNumber] = path;
            }
        }
        return result;
    }

    private static Dictionary<int, long> ReadSeasonStillCheckedLocked(
        SqliteConnection connection, SqliteTransaction transaction, string showId)
    {
        var result = new Dictionary<int, long>();
        using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = """
            SELECT season_number, tmdb_still_checked_at
            FROM library_seasons
            WHERE show_id = @show AND tmdb_still_checked_at > 0;
            """;
        query.Parameters.AddWithValue("@show", showId);
        using var reader = query.ExecuteReader();
        while (reader.Read())
        {
            var seasonNumber = reader.GetInt32(0);
            if (seasonNumber is >= 0 and <= 99)
                result[seasonNumber] = Math.Max(0, reader.GetInt64(1));
        }
        return result;
    }

    private static Dictionary<(int Season, int Episode), string> ReadEpisodeStillPathsLocked(
        SqliteConnection connection, SqliteTransaction transaction, string showId)
    {
        var result = new Dictionary<(int Season, int Episode), string>();
        using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = """
            SELECT se.season_number, e.episode_number, e.tmdb_still_path
            FROM library_episodes e
            INNER JOIN library_seasons se ON se.id = e.season_id
            WHERE se.show_id = @show AND e.tmdb_still_path IS NOT NULL AND TRIM(e.tmdb_still_path) != '';
            """;
        query.Parameters.AddWithValue("@show", showId);
        using var reader = query.ExecuteReader();
        while (reader.Read())
        {
            var seasonNumber = reader.GetInt32(0);
            var episodeNumber = reader.GetInt32(1);
            var path = SanitizeLibraryOptionalPath(reader.GetString(2));
            if (path is not null && seasonNumber is >= 0 and <= 99 && episodeNumber is >= 0 and <= 99_999)
                result[(seasonNumber, episodeNumber)] = path;
        }
        return result;
    }

    private static string? SanitizeLibraryOptionalText(string? value, int maxLength, bool allowNewlines)
    {
        var sanitized = SanitizeLibraryText(value, maxLength, allowNewlines);
        return sanitized.Length == 0 ? null : sanitized;
    }

    private static string SanitizeLibraryText(string? value, int maxLength, bool allowNewlines)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var builder = new StringBuilder(Math.Min(value.Length, maxLength + 1));
        foreach (var ch in value)
        {
            if (ch == '\r')
            {
                if (allowNewlines && (builder.Length == 0 || builder[^1] != '\n')) builder.Append('\n');
                continue;
            }
            if (ch == '\n')
            {
                if (allowNewlines && (builder.Length == 0 || builder[^1] != '\n')) builder.Append('\n');
                continue;
            }
            if (ch == '\t' && allowNewlines)
            {
                builder.Append(' ');
                continue;
            }
            if (!char.IsControl(ch)) builder.Append(ch);
            if (builder.Length > maxLength) break;
        }
        var trimmed = builder.ToString().Trim();
        if (trimmed.Length <= maxLength) return trimmed;
        var cut = maxLength;
        if (cut > 0 && char.IsHighSurrogate(trimmed[cut - 1])) cut--;
        return trimmed[..cut];
    }
}
