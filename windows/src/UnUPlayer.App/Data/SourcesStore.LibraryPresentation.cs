using UnUPlayer.App.Library;

namespace UnUPlayer.App.Data;

internal enum LibraryPreference { Favorite, Hidden }
internal readonly record struct LibraryEntryKey(string Id, string SourceId, string Path);
internal sealed record LibraryPart(string ShowId, int Number, string Folder, string? Title,
    int EpisodeCount, string? Date);
internal sealed record LibraryPresentation(bool Favorite, bool Hidden, IReadOnlyList<LibraryPart> Parts);

public static partial class SourcesStore
{
    // 标记跟随物理节目。分段卡片操作在一个事务里生效，已被移除或重建的记录不可误写。
    internal static bool SetLibraryPreference(IReadOnlyList<LibraryEntryKey> entries, LibraryPreference field, bool value)
    {
        if (entries.Count == 0) return false;
        lock (Gate)
        {
            using var db = OpenReadyConnectionLocked();
            using var transaction = db.BeginTransaction();
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            var column = field == LibraryPreference.Hidden ? "hidden" : "favorite";
            command.CommandText = $"""
                INSERT INTO library_show_preferences(show_id, {column})
                SELECT id, @value FROM library_shows WHERE id = @id AND library_id = @source AND show_path = @path
                ON CONFLICT(show_id) DO UPDATE SET {column} = excluded.{column};
                """;
            command.Parameters.AddWithValue("@value", value ? 1 : 0);
            var id = command.Parameters.AddWithValue("@id", "");
            var source = command.Parameters.AddWithValue("@source", "");
            var path = command.Parameters.AddWithValue("@path", "");
            foreach (var entry in entries)
            {
                id.Value = entry.Id;
                source.Value = entry.SourceId;
                path.Value = entry.Path;
                if (command.ExecuteNonQuery() != 1) return false;
            }
            transaction.Commit();
            return true;
        }
    }

    // 扫描提交不能夹在剧集与分段读取之间。磁盘缩略图校验由调用者在锁外执行。
    internal static (LibraryShowRecord? Show, string? Root, LibraryPresentation? Presentation)
        ReadLibraryDetail(string showId, long? fromSeries)
    {
        lock (Gate)
        {
            var show = GetLibraryShow(showId);
            if (show is null) return (null, null, null);
            var root = show.SourceKind == "local" ? GetSource(show.LibraryId)?.Address : null;
            return (show, root, LibraryPresentationFor(show, fromSeries));
        }
    }

    // 从单季卡进入后可跨目录切换，直接打开自带多季的目录时只显示自身季度。
    internal static LibraryPresentation LibraryPresentationFor(LibraryShowRecord show, long? fromSeries = null)
    {
        if (show.IsScanPreview) return new(false, false, []);
        lock (Gate)
        {
            var root = show.TmdbId is > 0 && (show.Seasons.Count == 1 || fromSeries == show.TmdbId)
                ? LibraryWallGrouping.Owner(ListLibraryTargets(), show.LibraryId, show.ShowPath) : null;
            using var db = OpenReadyConnectionLocked();
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT s.id, s.show_path, s.folder_name, p.favorite, p.hidden, se.season_number, se.title, se.release_date,
                       (SELECT COUNT(*) FROM library_episodes e WHERE e.season_id = se.id)
                FROM library_shows s
                LEFT JOIN library_show_preferences p ON p.show_id = s.id
                LEFT JOIN library_seasons se ON se.show_id = s.id
                WHERE s.library_id = @source AND (s.id = @current OR (s.tmdb_id = @tmdb AND coalesce(p.hidden,0) = 0
                    AND NOT EXISTS (
                        SELECT 1 FROM library_blocked b
                        WHERE b.library_id = s.library_id AND b.show_path = s.show_path)))
                """;
            command.Parameters.AddWithValue("@source", show.LibraryId);
            command.Parameters.AddWithValue("@current", show.Id);
            command.Parameters.AddWithValue("@tmdb", root is null ? DBNull.Value : show.TmdbId!.Value);
            using var reader = command.ExecuteReader();
            var parts = new List<LibraryPart>();
            bool favorite = false, hidden = false;
            while (reader.Read())
            {
                var id = reader.GetString(0);
                if (id == show.Id)
                {
                    favorite = !reader.IsDBNull(3) && reader.GetBoolean(3);
                    hidden = !reader.IsDBNull(4) && reader.GetBoolean(4);
                }
                else if (root is null || !root.Contains(show.LibraryId, reader.GetString(1))) continue;
                if (!reader.IsDBNull(5))
                    parts.Add(new(id, reader.GetInt32(5), reader.GetString(2),
                        reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetInt32(8),
                        reader.IsDBNull(7) ? null : reader.GetString(7)));
            }
            return new(favorite, hidden, parts.OrderBy(p => p.Number).ThenBy(p => p.Date is null)
                .ThenBy(p => p.Date, StringComparer.Ordinal).ThenBy(p => p.Folder, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.ShowId, StringComparer.Ordinal).ToArray());
        }
    }
}
