using Microsoft.Data.Sqlite;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;

namespace UnUPlayer.App.Data;

public static partial class SourcesStore
{
    // 只取目标季，不为每个可见项加载整部番剧。库根移除、改址或重新添加后原 ID 不再有效。
    internal static IReadOnlyList<LibraryEpisodeRecord>? ReadThumbnailSeason(RemoteLibraryRoot root,
        LibraryShowRecord show, LibrarySeasonRecord season, CancellationToken ct)
    {
        lock (Gate)
        {
            ct.ThrowIfCancellationRequested();
            using var db = OpenReadyConnectionLocked();
            return IsCurrentThumbnailSeason(db, null, root, show, season)
                ? ReadLibraryEpisodes(db, season.Id, season.SeasonNumber) : null;
        }
    }

    private static bool IsCurrentThumbnailSeason(SqliteConnection db, SqliteTransaction? transaction,
        RemoteLibraryRoot root, LibraryShowRecord show, LibrarySeasonRecord season)
    {
        if (root.Kind != MediaSourceKind.WebDav || root.RootId is null || show.SourceKind != "webdav" ||
            show.IsScanPreview || show.LibraryId != root.SourceId || season.ShowId != show.Id ||
            !RemoteLibraryPath.Contains(root.Kind, root.RootPath, show.ShowPath) ||
            !RemoteLibraryPath.Contains(root.Kind, show.ShowPath, season.SeasonPath)) return false;
        using var check = db.CreateCommand();
        check.Transaction = transaction;
        check.CommandText = """
            SELECT 1 FROM library_seasons se
            JOIN library_shows s ON s.id = se.show_id
            JOIN media_sources m ON m.id = s.library_id AND m.kind = s.source_kind
            JOIN library_roots r ON r.source_id = m.id
            WHERE r.id = @root AND r.root_path = @mount AND m.id = @source AND m.kind = 'webdav'
              AND s.id = @show AND s.show_path = @folder AND s.scanned_at = @stamp
              AND se.id = @season AND se.season_number = @number AND se.season_path = @path
              AND (SELECT n.tmdb_id FROM library_scan_nfo n
                   WHERE n.show_id = s.id AND n.scanned_at = s.scanned_at) IS @tmdb;
            """;
        check.Parameters.AddWithValue("@root", root.RootId);
        check.Parameters.AddWithValue("@mount", root.RootPath);
        check.Parameters.AddWithValue("@source", show.LibraryId);
        check.Parameters.AddWithValue("@show", show.Id);
        check.Parameters.AddWithValue("@folder", show.ShowPath);
        check.Parameters.AddWithValue("@stamp", show.ScannedAtMs);
        check.Parameters.AddWithValue("@season", season.Id);
        check.Parameters.AddWithValue("@number", season.SeasonNumber);
        check.Parameters.AddWithValue("@path", season.SeasonPath);
        check.Parameters.AddWithValue("@tmdb", (object?)show.SourceNfoTmdbId ?? DBNull.Value);
        return check.ExecuteScalar() is not null;
    }

    // 一批最多为当前季的并发上限。只更新引用，不触碰扫描时间或播放记录。
    internal static HashSet<string> RememberEpisodeThumbnails(RemoteLibraryRoot root, LibraryShowRecord show,
        LibrarySeasonRecord season, string directory, IReadOnlyList<(LibraryEpisodeRecord Episode, string Path)> batch,
        CancellationToken ct)
    {
        var saved = new HashSet<string>(StringComparer.Ordinal);
        lock (Gate)
        {
            ct.ThrowIfCancellationRequested();
            using var db = OpenReadyConnectionLocked();
            using var transaction = db.BeginTransaction(deferred: batch.All(item => item.Episode.ThumbPath == item.Path));
            if (!IsCurrentThumbnailSeason(db, transaction, root, show, season)) return saved;
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            const string filter = """
                 WHERE id = @id AND season_id = @season AND episode_number = @number
                  AND media_key = @key AND video_path = @video AND video_name = @name AND file_size = @size
                  AND (thumb_path IS @previous OR thumb_path = @path);
                """;
            foreach (var (episode, path) in batch)
            {
                ct.ThrowIfCancellationRequested();
                if (episode.SeasonId != season.Id || episode.SeasonNumber != season.SeasonNumber ||
                    episode.MediaKey is null || episode.MediaKey != LibraryScanRules.ComputeMediaKey(
                        root.Kind, root.SourceId, episode.VideoPath) ||
                    !RemoteLibraryPath.Contains(root.Kind, season.SeasonPath, episode.VideoPath) ||
                    !RemoteLibraryArtwork.Owns(directory, path, show.LibraryId, show.ShowPath,
                        $"s{episode.SeasonNumber}e{episode.EpisodeNumber}")) continue;
                var unchanged = episode.ThumbPath == path;
                command.CommandText = (unchanged ? "SELECT 1 FROM library_episodes " :
                    "UPDATE library_episodes SET thumb_path = @path ") + filter;
                command.Parameters.Clear();
                command.Parameters.AddWithValue("@id", episode.Id);
                command.Parameters.AddWithValue("@season", season.Id);
                command.Parameters.AddWithValue("@number", episode.EpisodeNumber);
                command.Parameters.AddWithValue("@key", episode.MediaKey);
                command.Parameters.AddWithValue("@video", episode.VideoPath);
                command.Parameters.AddWithValue("@name", episode.VideoName);
                command.Parameters.AddWithValue("@size", episode.FileSize);
                command.Parameters.AddWithValue("@previous", (object?)episode.ThumbPath ?? DBNull.Value);
                command.Parameters.AddWithValue("@path", path);
                if (unchanged ? command.ExecuteScalar() is not null : command.ExecuteNonQuery() == 1)
                    saved.Add(episode.Id);
            }
            ct.ThrowIfCancellationRequested();
            transaction.Commit();
        }
        return saved;
    }
}
