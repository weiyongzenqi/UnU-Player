using Microsoft.Data.Sqlite;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;

namespace UnUPlayer.App.Data;

public static partial class SourcesStore
{
    private static void UpgradeLibraryRoots(SqliteConnection connection, SqliteTransaction transaction, bool renameRemoteTable)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        if (renameRemoteTable)
        {
            // SQLite 同时更新改绑连接时清理库根的触发器。
            command.CommandText = "ALTER TABLE remote_library_roots RENAME TO library_roots;";
            command.ExecuteNonQuery();
        }
        command.CommandText = """
            ALTER TABLE library_roots ADD COLUMN name TEXT NOT NULL DEFAULT '';
            ALTER TABLE library_roots ADD COLUMN scan_mode TEXT NOT NULL DEFAULT 'Automatic';
            ALTER TABLE library_roots ADD COLUMN anchors TEXT NOT NULL DEFAULT '';
            UPDATE library_roots SET anchors = @anchors,
                name = (SELECT display_name FROM media_sources WHERE id = library_roots.source_id);
            INSERT INTO library_roots(id, source_id, root_path, name, anchors)
                SELECT lower(hex(randomblob(16))), id, address, display_name, @anchors
                FROM media_sources WHERE kind = 'local';
            PRAGMA user_version = 9;
            """;
        command.Parameters.AddWithValue("@anchors", LibraryScanTarget.DefaultAnchors);
        command.ExecuteNonQuery();
    }

    internal static IReadOnlyList<LibraryScanTarget> ListLibraryTargets()
    {
        lock (Gate)
        {
            using var db = OpenReadyConnectionLocked();
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT r.id, r.source_id, m.kind, m.display_name, r.root_path, r.name, r.scan_mode, r.anchors
                FROM library_roots r JOIN media_sources m ON m.id = r.source_id
                WHERE m.kind IN ('webdav','smb') OR (m.kind = 'local' AND r.root_path = m.address)
                ORDER BY m.created_at, r.root_path;
                """;
            using var reader = command.ExecuteReader();
            var targets = new List<LibraryScanTarget>();
            while (reader.Read())
            {
                if (!TryParseKind(reader.GetString(2), out var kind) ||
                    !Enum.TryParse<LibraryScanMode>(reader.GetString(6), out var mode) || !Enum.IsDefined(mode)) continue;
                targets.Add(new(reader.GetString(0), reader.GetString(1), kind, reader.GetString(3),
                    reader.GetString(4), reader.GetString(5), mode, reader.GetString(7)));
            }
            return targets;
        }
    }

    internal static bool IsLibraryTargetCurrent(LibraryScanTarget target) =>
        ListLibraryTargets().Any(item => item.RootId == target.RootId);

    internal static LibraryScanTarget SaveLibraryTarget(MediaSourceRecord expected, string path,
        string name, LibraryScanMode mode, string anchors, LibraryScanTarget? previous)
    {
        lock (Gate)
        {
            if (GetSource(expected.Id) is not { } source || source.Kind != expected.Kind ||
                source.Address != expected.Address || source.Username != expected.Username)
                throw new InvalidOperationException("来源已移除或配置已变更，请重新打开");
            if (previous is null) CheckLibraryOverlap(source.Kind, source.Id, path);
            using var db = OpenReadyConnectionLocked();
            return SaveLibraryTargetLocked(db, null, source, path, name, mode, anchors, previous);
        }
    }

    internal static LibraryScanTarget AddLocalLibraryTarget(string path, string name, LibraryScanMode mode, string anchors)
    {
        if (!Directory.Exists(path)) throw new ArgumentException("本地目录不存在或不可访问");
        lock (Gate)
        {
            CheckLibraryOverlap(MediaSourceKind.Local, null, path);
            using var db = OpenReadyConnectionLocked();
            using var transaction = db.BeginTransaction();
            var (source, _) = AddLocalFolderLocked(db, transaction, path);
            var target = SaveLibraryTargetLocked(db, transaction, source, source.Address, name, mode, anchors, null);
            transaction.Commit();
            return target;
        }
    }

    private static void CheckLibraryOverlap(MediaSourceKind kind, string? sourceId, string path)
    {
        foreach (var item in ListLibraryTargets().Where(item => item.Kind == kind))
        {
            var overlaps = kind == MediaSourceKind.Local
                ? LocalPathUtil.IsWithinRoot(item.RootPath, path) || LocalPathUtil.IsWithinRoot(path, item.RootPath)
                : item.SourceId == sourceId && (RemoteLibraryPath.Contains(kind, item.RootPath, path) ||
                    RemoteLibraryPath.Contains(kind, path, item.RootPath));
            if (overlaps) throw new InvalidOperationException("该目录已添加或与现有番剧库范围重叠");
        }
    }

    private static LibraryScanTarget SaveLibraryTargetLocked(SqliteConnection db, SqliteTransaction? transaction,
        MediaSourceRecord source, string path, string name, LibraryScanMode mode, string anchors, LibraryScanTarget? previous)
    {
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = previous is null
            ? "INSERT INTO library_roots(id, source_id, root_path, name, scan_mode, anchors) VALUES (@id,@source,@path,@name,@mode,@anchors);"
            : """
              UPDATE library_roots SET id = @id, name = @name, scan_mode = @mode, anchors = @anchors
              WHERE id = @previous AND source_id = @source AND root_path = @path;
              """;
        var id = Guid.NewGuid().ToString("N");
        if (previous is not null) command.Parameters.AddWithValue("@previous", previous.RootId);
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@source", source.Id);
        command.Parameters.AddWithValue("@path", path);
        command.Parameters.AddWithValue("@name", name);
        command.Parameters.AddWithValue("@mode", mode.ToString());
        command.Parameters.AddWithValue("@anchors", anchors);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("库配置已变更，请重新选择");
        return new(id, source.Id, source.Kind, source.DisplayName, path, name, mode, anchors);
    }

    internal static bool RemoveLibraryTarget(LibraryScanTarget target)
    {
        lock (Gate)
        {
            using var db = OpenReadyConnectionLocked();
            using var transaction = db.BeginTransaction();
            using var delete = db.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM library_roots WHERE id = @id AND source_id = @source AND root_path = @path;";
            delete.Parameters.AddWithValue("@id", target.RootId);
            delete.Parameters.AddWithValue("@source", target.SourceId);
            delete.Parameters.AddWithValue("@path", target.RootPath);
            if (delete.ExecuteNonQuery() != 1) return false;
            DeleteStaleShows(db, transaction, target.SourceId, target.Remote, [], default);
            DeleteBlockedInTargetLocked(db, transaction, target);
            transaction.Commit();
            return true;
        }
    }

    internal static IReadOnlySet<string> GetKnownShowPaths(string? rootId, CancellationToken token)
    {
        lock (Gate)
        {
            token.ThrowIfCancellationRequested();
            var target = ListLibraryTargets().SingleOrDefault(item => item.RootId == rootId)
                ?? throw new InvalidOperationException("番剧库已移除或配置已变更");
            var paths = new HashSet<string>(target.Kind == MediaSourceKind.WebDav
                ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
            using var db = OpenReadyConnectionLocked();
            using var query = db.CreateCommand();
            query.CommandText = "SELECT show_path FROM library_shows WHERE library_id = @source AND source_kind = @kind;";
            query.Parameters.AddWithValue("@source", target.SourceId);
            query.Parameters.AddWithValue("@kind", KindToDb(target.Kind));
            using var reader = query.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                var path = reader.GetString(0);
                if (target.Contains(target.SourceId, path))
                    paths.Add(target.Remote is null ? path : path.TrimEnd('/'));
            }
            return paths;
        }
    }

    internal static (int Stored, int Removed) PublishLocalLibrary(
        LibraryScanTarget target, LibraryScanResult scan, CancellationToken token, bool incremental = false,
        List<string>? anchorIds = null)
    {
        lock (Gate)
        {
            using var db = OpenReadyConnectionLocked();
            using var transaction = db.BeginTransaction();
            using var check = db.CreateCommand();
            check.Transaction = transaction;
            check.CommandText = """
                SELECT 1 FROM library_roots r JOIN media_sources m ON r.source_id = m.id
                WHERE r.id = @id AND m.kind = 'local' AND m.id = @source AND r.root_path = @path AND r.root_path = m.address;
                """;
            check.Parameters.AddWithValue("@id", target.RootId);
            check.Parameters.AddWithValue("@source", target.SourceId);
            check.Parameters.AddWithValue("@path", target.RootPath);
            if (check.ExecuteScalar() is null) throw new InvalidOperationException("本地库已移除或配置已变更");
            var stored = 0;
            var keep = new HashSet<string>(StringComparer.Ordinal);
            foreach (var show in scan.Shows)
            {
                token.ThrowIfCancellationRequested();
                if (!LocalPathUtil.IsWithinRoot(target.RootPath, show.ShowPath) || !keep.Add(show.ShowPath))
                    throw new InvalidDataException("番剧目录无效或重复");
                // 单季目录失权或元数据损坏时，其他路径推断出的同号季可能属于另一目录。
                // 以节目为更新单位，保留整部旧索引，完整读到的其他节目仍可更新。
                if (!show.Complete) continue;
                if (WriteScannedShow(db, transaction, target.SourceId, "local", show, token, incremental,
                    target.Mode == LibraryScanMode.Nfo ? null : target.RootId, anchorIds) is not null) stored++;
            }
            var removed = 0;
            if (!incremental && !scan.Stopped && scan.Errors.Count == 0 && scan.Shows.All(show => show.Complete))
                removed = DeleteStaleShows(db, transaction, target.SourceId, null, keep, token);
            token.ThrowIfCancellationRequested();
            transaction.Commit();
            return (stored, removed);
        }
    }
}
