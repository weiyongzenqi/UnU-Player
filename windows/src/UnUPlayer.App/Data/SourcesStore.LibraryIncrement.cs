using Microsoft.Data.Sqlite;
using UnUPlayer.App.Library;

namespace UnUPlayer.App.Data;

public static partial class SourcesStore
{
    internal static LibraryIncrement ReadLibraryIncrement(string? rootId, CancellationToken token)
    {
        lock (Gate)
        {
            token.ThrowIfCancellationRequested();
            var target = ListLibraryTargets().SingleOrDefault(item => item.RootId == rootId)
                ?? throw new InvalidOperationException("番剧库已移除或配置已变更");
            var index = new LibraryIncrement(target.Kind);
            using var db = OpenReadyConnectionLocked();
            using var query = db.CreateCommand();
            query.CommandText = """
                SELECT s.id, s.show_path, se.id, se.season_number, se.season_path, e.video_path, e.episode_number,
                       a.show_id, n.tmdb_id, n.title, n.year
                FROM library_shows s LEFT JOIN library_seasons se ON se.show_id = s.id
                    LEFT JOIN library_episodes e ON e.season_id = se.id
                    LEFT JOIN library_scan_anchors a ON a.show_id = s.id AND a.scanned_at = s.scanned_at AND a.root_id = @root
                    LEFT JOIN library_scan_nfo n ON n.show_id = s.id AND n.scanned_at = s.scanned_at
                WHERE s.library_id = @source AND s.source_kind = @kind;
                """;
            query.Parameters.AddWithValue("@root", target.RootId);
            query.Parameters.AddWithValue("@source", target.SourceId);
            query.Parameters.AddWithValue("@kind", KindToDb(target.Kind));
            using var reader = query.ExecuteReader();
            string? current = null;
            LibraryIncrement.KnownShow? show = null;
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                var id = reader.GetString(0);
                if (current != id)
                {
                    current = id;
                    var path = reader.GetString(1);
                    show = target.Contains(target.SourceId, path) ? index.Find(path) ?? index.Add(id, path,
                        !reader.IsDBNull(7), reader.IsDBNull(9) ? null : new SourceNfoIdentity(
                            reader.IsDBNull(8) ? null : reader.GetInt64(8), reader.GetString(9),
                            reader.IsDBNull(10) ? null : reader.GetInt32(10))) : null;
                    if (show is not null && show.Id != id) throw new InvalidDataException("番剧路径冲突，请全量扫描");
                }
                if (show is null || reader.IsDBNull(2)) continue;
                var number = reader.GetInt32(3);
                var season = show.Seasons.GetValueOrDefault(number) ??
                    index.AddSeason(show, reader.GetString(2), number, reader.GetString(4));
                if (!reader.IsDBNull(5)) season.Episodes.Add(reader.GetString(5), reader.GetInt32(6));
            }
            return index;
        }
    }

    private static void SaveSourceNfoIdentity(SqliteConnection db, SqliteTransaction transaction,
        string showId, long scannedAt, SourceNfoIdentity? identity)
    {
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = identity is null ? "DELETE FROM library_scan_nfo WHERE show_id = @show;" : """
            INSERT OR REPLACE INTO library_scan_nfo(show_id, scanned_at, tmdb_id, title, year)
            VALUES (@show, @at, @tmdb, @title, @year);
            """;
        command.Parameters.AddWithValue("@show", showId);
        if (identity is not null)
        {
            command.Parameters.AddWithValue("@at", scannedAt);
            command.Parameters.AddWithValue("@tmdb", (object?)identity.TmdbId ?? DBNull.Value);
            command.Parameters.AddWithValue("@title", identity.Title);
            command.Parameters.AddWithValue("@year", (object?)identity.Year ?? DBNull.Value);
        }
        command.ExecuteNonQuery();
    }

    // 完整重扫会重建季 ID，追加只增加集数。提交前在同一事务中复核两者，拒绝过期快照。
    private static void CheckLibraryIncrement(SqliteConnection db, SqliteTransaction transaction,
        LibraryIncrement.KnownShow show, CancellationToken token)
    {
        using var query = db.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = """
            SELECT se.id, se.season_number, COUNT(e.id) FROM library_seasons se
            LEFT JOIN library_episodes e ON e.season_id = se.id
            WHERE se.show_id = @show GROUP BY se.id, se.season_number;
            """;
        query.Parameters.AddWithValue("@show", show.Id);
        using var reader = query.ExecuteReader();
        var seasons = 0;
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            if (!show.Seasons.TryGetValue(reader.GetInt32(1), out var season) ||
                season.Id != reader.GetString(0) || season.Episodes.Count != reader.GetInt32(2))
                throw new InvalidOperationException("剧集已更新，请重新扫描");
            seasons++;
        }
        if (seasons != show.Seasons.Count) throw new InvalidOperationException("季度已更新，请重新扫描");
    }
}
