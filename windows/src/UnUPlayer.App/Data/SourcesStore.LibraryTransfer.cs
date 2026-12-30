using Microsoft.Data.Sqlite;
using UnUPlayer.App.Library;

namespace UnUPlayer.App.Data;

internal sealed record LibraryImportEpisodeWrite(
    int EpisodeNumber,
    string? Title,
    string? Plot,
    string? Aired,
    int? Year,
    long? Runtime,
    double? Rating,
    string VideoPath,
    string VideoName,
    string? MediaKey,
    long FileSize);

internal sealed record LibraryImportSeasonWrite(
    int SeasonNumber,
    string SeasonPath,
    string? Title,
    int? Year,
    string? ReleaseDate,
    long? BangumiId,
    int BangumiOffset,
    IReadOnlyList<LibraryImportEpisodeWrite> Episodes);

internal sealed record LibraryImportBangumiLinkWrite(
    int SeasonNumber,
    long? SubjectId,
    string State,
    string Source,
    long UpdatedAtMs);

internal sealed record LibraryImportShowWrite(
    string SourceKind,
    long? TmdbId,
    string FolderName,
    string ShowPath,
    string Title,
    string? OriginalTitle,
    int? Year,
    string? Plot,
    double? Rating,
    string? ReleaseDate,
    string? Genres,
    string? Studios,
    bool Favorite,
    bool Hidden,
    long ScannedAtMs,
    long? BangumiSubjectId,
    string? PosterSource,
    string? PosterUrl,
    long ScrapedAtMs,
    bool MatchLocked,
    bool TmdbLocked,
    long TmdbScrapedAtMs,
    IReadOnlyList<LibraryImportSeasonWrite> Seasons,
    string? OverrideJson,
    long OverrideUpdatedAtMs,
    IReadOnlyList<LibraryImportBangumiLinkWrite>? BangumiLinks = null);

internal sealed record LibraryImportSeasonResult(string SeasonId, int SeasonNumber,
    IReadOnlyDictionary<int, string> EpisodeIds);

internal sealed record LibraryImportShowResult(string ShowId, string ShowPath,
    IReadOnlyDictionary<int, LibraryImportSeasonResult> Seasons);

internal sealed record LibraryImportBlockedWrite(string ShowPath, string Title, long? TmdbId, long BlockedAtMs);

public static partial class SourcesStore
{
    /// <summary>读取原始覆盖行（含更新时间），供导出保留时间戳；内容不校验可解码性。</summary>
    internal static (string Json, long UpdatedAtMs)? GetShowOverrideRow(string identityKey)
    {
        if (!TryNormalizeOverrideKey(identityKey, out var key)) return null;
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT overrides_json, updated_at FROM show_overrides WHERE identity_key = @key LIMIT 1;";
            command.Parameters.AddWithValue("@key", key);
            using var reader = command.ExecuteReader();
            return reader.Read() ? (reader.GetString(0), reader.GetInt64(1)) : null;
        }
    }

    /// <summary>
    /// 导入一个远程媒体库的全部番剧/季/集/偏好/覆盖。单事务提交，失败全部回滚；
    /// 调用方负责新建库根与连接并校验导入前置条件。
    /// </summary>
    internal static IReadOnlyDictionary<string, LibraryImportShowResult> ImportLibraryShows(
        string sourceId,
        string sourceKind,
        IReadOnlyList<LibraryImportShowWrite> shows,
        IReadOnlyList<LibraryImportBlockedWrite>? blocked = null)
    {
        ArgumentNullException.ThrowIfNull(shows);
        var normalizedSourceId = NormalizeRequiredLibraryField(sourceId, 128, "库 Id", nameof(sourceId));
        var normalizedKind = NormalizeRequiredLibraryField(sourceKind, 64, "来源类型", nameof(sourceKind));
        var results = new Dictionary<string, LibraryImportShowResult>(StringComparer.Ordinal);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            if (!SourceExistsLocked(connection, normalizedSourceId))
                throw new InvalidOperationException("导入目标连接不存在");
            using var transaction = connection.BeginTransaction();
            foreach (var show in shows)
            {
                var showPath = NormalizeRequiredLibraryPath(show.ShowPath, nameof(show));
                var folderName = SanitizeLibraryText(show.FolderName, MaxLibraryTitleChars, allowNewlines: false);
                if (folderName.Length == 0) folderName = Path.GetFileName(showPath);
                if (folderName.Length == 0) folderName = showPath;
                var title = SanitizeLibraryText(show.Title, MaxLibraryTitleChars, allowNewlines: false);
                if (title.Length == 0) title = folderName;
                var showId = Guid.NewGuid().ToString("N");
                var tmdbId = show.TmdbId is > 0 and <= 10_000_000_000 ? show.TmdbId : null;
                var scannedAt = show.ScannedAtMs > 0 ? show.ScannedAtMs : now;
                var scrapedAt = Math.Max(0, show.ScrapedAtMs);
                var tmdbScrapedAt = Math.Max(0, show.TmdbScrapedAtMs);
                using (var exists = connection.CreateCommand())
                {
                    exists.Transaction = transaction;
                    exists.CommandText = """
                        SELECT 1 FROM library_shows WHERE library_id = @library AND show_path = @path LIMIT 1;
                        """;
                    exists.Parameters.AddWithValue("@library", normalizedSourceId);
                    exists.Parameters.AddWithValue("@path", showPath);
                    if (exists.ExecuteScalar() is not null)
                        throw new InvalidDataException($"番剧路径已存在于目标连接: {showPath}");
                }
                using (var insertShow = connection.CreateCommand())
                {
                    insertShow.Transaction = transaction;
                    insertShow.CommandText = """
                        INSERT INTO library_shows
                            (id, library_id, source_kind, folder_name, show_path, title, original_title, year, plot,
                             rating, release_date, tmdb_id, poster_path, poster_source, fanart_path, clearlogo_path,
                             genres, studios, scanned_at, created_at, updated_at,
                             bangumi_subject_id, poster_url, scraped_at, match_locked,
                             tmdb_match_locked, tmdb_scraped_at, tmdb_auto_match_failed_at)
                        VALUES
                            (@id, @library, @kind, @folder, @path, @title, @original, @year, @plot,
                             @rating, @releaseDate, @tmdb, NULL, @posterSource, NULL, NULL,
                             @genres, @studios, @scanned, @now, @now,
                             @subject, @posterUrl, @scraped, @matchLocked,
                             @tmdbLocked, @tmdbScraped, 0);
                        """;
                    insertShow.Parameters.AddWithValue("@id", showId);
                    insertShow.Parameters.AddWithValue("@library", normalizedSourceId);
                    insertShow.Parameters.AddWithValue("@kind", normalizedKind);
                    insertShow.Parameters.AddWithValue("@folder", folderName);
                    insertShow.Parameters.AddWithValue("@path", showPath);
                    insertShow.Parameters.AddWithValue("@title", title);
                    insertShow.Parameters.AddWithValue("@original",
                        (object?)SanitizeLibraryOptionalText(show.OriginalTitle, MaxLibraryTitleChars, allowNewlines: false) ?? DBNull.Value);
                    insertShow.Parameters.AddWithValue("@year", show.Year is int year and >= 1800 and <= 2200 ? year : DBNull.Value);
                    insertShow.Parameters.AddWithValue("@plot",
                        (object?)SanitizeLibraryOptionalText(show.Plot, MaxLibraryPlotChars, allowNewlines: true) ?? DBNull.Value);
                    insertShow.Parameters.AddWithValue("@rating",
                        show.Rating is double rating && double.IsFinite(rating) ? rating : DBNull.Value);
                    insertShow.Parameters.AddWithValue("@releaseDate",
                        (object?)SanitizeLibraryOptionalText(show.ReleaseDate, MaxLibraryDateChars, allowNewlines: false) ?? DBNull.Value);
                    insertShow.Parameters.AddWithValue("@tmdb", (object?)tmdbId ?? DBNull.Value);
                    insertShow.Parameters.AddWithValue("@posterSource",
                        SanitizeLibraryText(show.PosterSource, 64, allowNewlines: false));
                    insertShow.Parameters.AddWithValue("@genres", NormalizeLibraryList(ParseLibraryList(show.Genres)));
                    insertShow.Parameters.AddWithValue("@studios", NormalizeLibraryList(ParseLibraryList(show.Studios)));
                    insertShow.Parameters.AddWithValue("@scanned", scannedAt);
                    insertShow.Parameters.AddWithValue("@now", now);
                    insertShow.Parameters.AddWithValue("@subject",
                        show.BangumiSubjectId is > 0 ? show.BangumiSubjectId.Value : DBNull.Value);
                    insertShow.Parameters.AddWithValue("@posterUrl",
                        (object?)SanitizeLibraryOptionalText(show.PosterUrl, MaxLibraryPathChars, allowNewlines: false) ?? DBNull.Value);
                    insertShow.Parameters.AddWithValue("@scraped", scrapedAt);
                    insertShow.Parameters.AddWithValue("@matchLocked", show.MatchLocked ? 1 : 0);
                    insertShow.Parameters.AddWithValue("@tmdbLocked", show.TmdbLocked ? 1 : 0);
                    insertShow.Parameters.AddWithValue("@tmdbScraped", tmdbScrapedAt);
                    insertShow.ExecuteNonQuery();
                }
                if (show.Favorite || show.Hidden)
                {
                    using var preference = connection.CreateCommand();
                    preference.Transaction = transaction;
                    preference.CommandText = """
                        INSERT INTO library_show_preferences(show_id, hidden, favorite) VALUES (@show, @hidden, @favorite);
                        """;
                    preference.Parameters.AddWithValue("@show", showId);
                    preference.Parameters.AddWithValue("@hidden", show.Hidden ? 1 : 0);
                    preference.Parameters.AddWithValue("@favorite", show.Favorite ? 1 : 0);
                    preference.ExecuteNonQuery();
                }
                if (!string.IsNullOrWhiteSpace(show.OverrideJson) &&
                    ShowOverrideJson.Decode(show.OverrideJson) is not null)
                {
                    var identityKey = ShowOverrideIdentity.KeyFor(tmdbId, normalizedSourceId, showPath);
                    long? existingUpdatedAt = null;
                    using (var findOverride = connection.CreateCommand())
                    {
                        findOverride.Transaction = transaction;
                        findOverride.CommandText = "SELECT updated_at FROM show_overrides WHERE identity_key = @key LIMIT 1;";
                        findOverride.Parameters.AddWithValue("@key", identityKey);
                        if (findOverride.ExecuteScalar() is long existing) existingUpdatedAt = existing;
                    }
                    if (existingUpdatedAt is null || existingUpdatedAt.Value <= show.OverrideUpdatedAtMs)
                    {
                        using var writeOverride = connection.CreateCommand();
                        writeOverride.Transaction = transaction;
                        writeOverride.CommandText = """
                            INSERT OR REPLACE INTO show_overrides(identity_key, overrides_json, updated_at)
                            VALUES (@key, @json, @updatedAt);
                            """;
                        writeOverride.Parameters.AddWithValue("@key", identityKey);
                        writeOverride.Parameters.AddWithValue("@json", show.OverrideJson);
                        writeOverride.Parameters.AddWithValue("@updatedAt", Math.Max(0, show.OverrideUpdatedAtMs));
                        writeOverride.ExecuteNonQuery();
                    }
                }
                var seasonResults = new Dictionary<int, LibraryImportSeasonResult>();
                foreach (var season in show.Seasons)
                {
                    if (season.SeasonNumber is < 0 or > 99 || seasonResults.ContainsKey(season.SeasonNumber))
                        throw new InvalidDataException($"导入季度号无效或重复: {season.SeasonNumber}");
                    var seasonId = Guid.NewGuid().ToString("N");
                    using (var insertSeason = connection.CreateCommand())
                    {
                        insertSeason.Transaction = transaction;
                        insertSeason.CommandText = """
                            INSERT INTO library_seasons
                                (id, show_id, season_number, title, year, release_date, season_path, season_poster_path,
                                 bangumi_id, bangumi_offset)
                            VALUES
                                (@id, @show, @number, @title, @year, @releaseDate, @path, NULL,
                                 @bangumiId, @bangumiOffset);
                            """;
                        insertSeason.Parameters.AddWithValue("@id", seasonId);
                        insertSeason.Parameters.AddWithValue("@show", showId);
                        insertSeason.Parameters.AddWithValue("@number", season.SeasonNumber);
                        insertSeason.Parameters.AddWithValue("@title",
                            (object?)SanitizeLibraryOptionalText(season.Title, MaxLibraryTitleChars, allowNewlines: false) ?? DBNull.Value);
                        insertSeason.Parameters.AddWithValue("@year",
                            season.Year is int seasonYear and >= 1800 and <= 2200 ? seasonYear : DBNull.Value);
                        insertSeason.Parameters.AddWithValue("@releaseDate",
                            (object?)SanitizeLibraryOptionalText(season.ReleaseDate, MaxLibraryDateChars, allowNewlines: false) ?? DBNull.Value);
                        insertSeason.Parameters.AddWithValue("@path",
                            NormalizeRequiredLibraryPath(season.SeasonPath, nameof(season)));
                        insertSeason.Parameters.AddWithValue("@bangumiId",
                            season.BangumiId is > 0 ? season.BangumiId.Value : DBNull.Value);
                        insertSeason.Parameters.AddWithValue("@bangumiOffset", season.BangumiOffset);
                        insertSeason.ExecuteNonQuery();
                    }
                    var episodeIds = new Dictionary<int, string>();
                    foreach (var episode in season.Episodes)
                    {
                        if (episode.EpisodeNumber is < 0 or > 9999 || episodeIds.ContainsKey(episode.EpisodeNumber))
                            throw new InvalidDataException($"导入集号无效或重复: {episode.EpisodeNumber}");
                        var episodeId = Guid.NewGuid().ToString("N");
                        using var insertEpisode = connection.CreateCommand();
                        insertEpisode.Transaction = transaction;
                        insertEpisode.CommandText = """
                            INSERT INTO library_episodes
                                (id, season_id, episode_number, video_path, video_name, media_key, thumb_path, file_size,
                                 title, plot, rating, year, aired, runtime)
                            VALUES
                                (@id, @season, @number, @videoPath, @videoName, @mediaKey, NULL, @fileSize,
                                 @title, @plot, @rating, @year, @aired, @runtime);
                            """;
                        insertEpisode.Parameters.AddWithValue("@id", episodeId);
                        insertEpisode.Parameters.AddWithValue("@season", seasonId);
                        insertEpisode.Parameters.AddWithValue("@number", episode.EpisodeNumber);
                        insertEpisode.Parameters.AddWithValue("@videoPath",
                            NormalizeRequiredLibraryPath(episode.VideoPath, nameof(episode.VideoPath)));
                        var videoName = SanitizeLibraryText(episode.VideoName, MaxLibraryTitleChars, allowNewlines: false);
                        if (videoName.Length == 0) videoName = Path.GetFileName(episode.VideoPath);
                        insertEpisode.Parameters.AddWithValue("@videoName", videoName);
                        insertEpisode.Parameters.AddWithValue("@mediaKey",
                            (object?)SanitizeLibraryOptionalText(episode.MediaKey, MaxLibraryPathChars + 136, allowNewlines: false) ?? DBNull.Value);
                        insertEpisode.Parameters.AddWithValue("@fileSize", Math.Max(0, episode.FileSize));
                        insertEpisode.Parameters.AddWithValue("@title",
                            (object?)SanitizeLibraryOptionalText(episode.Title, MaxLibraryTitleChars, allowNewlines: false) ?? DBNull.Value);
                        insertEpisode.Parameters.AddWithValue("@plot",
                            (object?)SanitizeLibraryOptionalText(episode.Plot, MaxLibraryPlotChars, allowNewlines: true) ?? DBNull.Value);
                        insertEpisode.Parameters.AddWithValue("@rating",
                            episode.Rating is double epRating && double.IsFinite(epRating) ? epRating : DBNull.Value);
                        insertEpisode.Parameters.AddWithValue("@year",
                            episode.Year is int episodeYear and >= 1800 and <= 2200 ? episodeYear : DBNull.Value);
                        insertEpisode.Parameters.AddWithValue("@aired",
                            (object?)SanitizeLibraryOptionalText(episode.Aired, MaxLibraryDateChars, allowNewlines: false) ?? DBNull.Value);
                        insertEpisode.Parameters.AddWithValue("@runtime", episode.Runtime is > 0 ? episode.Runtime.Value : DBNull.Value);
                        insertEpisode.ExecuteNonQuery();
                        episodeIds[episode.EpisodeNumber] = episodeId;
                    }
                    seasonResults[season.SeasonNumber] = new LibraryImportSeasonResult(seasonId, season.SeasonNumber, episodeIds);
                }
                foreach (var link in show.BangumiLinks ?? [])
                {
                    if (!seasonResults.ContainsKey(link.SeasonNumber)) continue;
                    var state = (link.State ?? string.Empty).Trim().ToLowerInvariant();
                    if (state is not ("confirmed" or "disabled")) continue;
                    var source = (link.Source ?? string.Empty).Trim().ToLowerInvariant();
                    if (source is not ("manual" or "auto" or "ext_linker")) continue;
                    if (state == "confirmed" && link.SubjectId is not > 0) continue;
                    using var insertLink = connection.CreateCommand();
                    insertLink.Transaction = transaction;
                    insertLink.CommandText = """
                        INSERT OR REPLACE INTO library_season_bangumi_links
                            (show_id, season_number, subject_id, state, source, updated_at)
                        VALUES (@show, @season, @subject, @state, @source, @updatedAt);
                        """;
                    insertLink.Parameters.AddWithValue("@show", showId);
                    insertLink.Parameters.AddWithValue("@season", link.SeasonNumber);
                    insertLink.Parameters.AddWithValue("@subject",
                        state == "confirmed" && link.SubjectId is > 0 ? (object)link.SubjectId.Value : DBNull.Value);
                    insertLink.Parameters.AddWithValue("@state", state);
                    insertLink.Parameters.AddWithValue("@source", source == "manual" ? "manual" : "auto");
                    insertLink.Parameters.AddWithValue("@updatedAt", Math.Max(0, link.UpdatedAtMs));
                    insertLink.ExecuteNonQuery();
                }
                results[showPath] = new LibraryImportShowResult(showId, showPath, seasonResults);
            }
            foreach (var item in blocked ?? [])
            {
                var blockedPath = NormalizeRequiredLibraryPath(item.ShowPath, nameof(blocked));
                using var insertBlocked = connection.CreateCommand();
                insertBlocked.Transaction = transaction;
                insertBlocked.CommandText = """
                    INSERT INTO library_blocked(library_id, show_path, title, tmdb_id, blocked_at)
                    VALUES (@library, @path, @title, @tmdb, @at)
                    ON CONFLICT(library_id, show_path) DO UPDATE SET
                        title = excluded.title, tmdb_id = excluded.tmdb_id, blocked_at = excluded.blocked_at;
                    """;
                insertBlocked.Parameters.AddWithValue("@library", normalizedSourceId);
                insertBlocked.Parameters.AddWithValue("@path", blockedPath);
                var blockedTitle = SanitizeLibraryText(item.Title, MaxLibraryTitleChars, allowNewlines: false);
                if (blockedTitle.Length == 0) blockedTitle = Path.GetFileName(blockedPath.TrimEnd('/'));
                if (blockedTitle.Length == 0) blockedTitle = blockedPath;
                insertBlocked.Parameters.AddWithValue("@title", blockedTitle);
                insertBlocked.Parameters.AddWithValue("@tmdb",
                    item.TmdbId is > 0 and <= 10_000_000_000 ? item.TmdbId.Value : DBNull.Value);
                insertBlocked.Parameters.AddWithValue("@at", Math.Max(0, item.BlockedAtMs));
                insertBlocked.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        return results;
    }

    /// <summary>图片还原后回写番剧海报/头图路径；null 表示不改写该字段。</summary>
    internal static void UpdateImportedShowArtwork(string showId, string? posterPath, string? fanartPath)
    {
        if (posterPath is null && fanartPath is null) return;
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var update = connection.CreateCommand();
            update.CommandText = """
                UPDATE library_shows SET
                    poster_path = COALESCE(@poster, poster_path),
                    fanart_path = COALESCE(@fanart, fanart_path),
                    updated_at = @now
                WHERE id = @id;
                """;
            update.Parameters.AddWithValue("@poster",
                (object?)SanitizeLibraryOptionalPath(posterPath) ?? DBNull.Value);
            update.Parameters.AddWithValue("@fanart",
                (object?)SanitizeLibraryOptionalPath(fanartPath) ?? DBNull.Value);
            update.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            update.Parameters.AddWithValue("@id", showId);
            update.ExecuteNonQuery();
        }
    }

    /// <summary>图片还原后回写指定季的海报路径；该季不存在时不写入。</summary>
    internal static void UpdateImportedSeasonPoster(string showId, int seasonNumber, string posterPath)
    {
        var sanitized = SanitizeLibraryOptionalPath(posterPath);
        if (sanitized is null) return;
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var update = connection.CreateCommand();
            update.CommandText = """
                UPDATE library_seasons SET season_poster_path = @poster
                WHERE show_id = @show AND season_number = @number;
                """;
            update.Parameters.AddWithValue("@poster", sanitized);
            update.Parameters.AddWithValue("@show", showId);
            update.Parameters.AddWithValue("@number", seasonNumber);
            update.ExecuteNonQuery();
        }
    }

    /// <summary>图片还原后回写单集集照路径；该集不属于目标库时不写入。</summary>
    internal static void UpdateImportedEpisodeThumb(string episodeId, string thumbPath)
    {
        var sanitized = SanitizeLibraryOptionalPath(thumbPath);
        if (sanitized is null) return;
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var update = connection.CreateCommand();
            update.CommandText = "UPDATE library_episodes SET thumb_path = @thumb WHERE id = @id;";
            update.Parameters.AddWithValue("@thumb", sanitized);
            update.Parameters.AddWithValue("@id", episodeId);
            update.ExecuteNonQuery();
        }
    }

    /// <summary>图片还原后回写单集 TMDB 在线剧照路径；该集不属于目标库时不写入。</summary>
    internal static void UpdateImportedEpisodeTmdbStill(string episodeId, string stillPath)
    {
        var sanitized = SanitizeLibraryOptionalPath(stillPath);
        if (sanitized is null) return;
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var update = connection.CreateCommand();
            update.CommandText = "UPDATE library_episodes SET tmdb_still_path = @still WHERE id = @id;";
            update.Parameters.AddWithValue("@still", sanitized);
            update.Parameters.AddWithValue("@id", episodeId);
            update.ExecuteNonQuery();
        }
    }
}
