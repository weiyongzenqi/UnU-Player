using Microsoft.Data.Sqlite;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;

namespace UnUPlayer.App.Data;

public sealed record RemoteLibraryRoot(string SourceId, MediaSourceKind Kind, string DisplayName, string RootPath)
{
    internal string? RootId { get; init; }
    internal LibraryScanMode Mode { get; init; } = LibraryScanMode.Automatic;
    internal string Anchors { get; init; } = LibraryScanTarget.DefaultAnchors;
}

public static partial class SourcesStore
{
    public static IReadOnlyList<RemoteLibraryRoot> ListRemoteLibraryRoots() =>
        ListLibraryTargets().Select(target => target.Remote).OfType<RemoteLibraryRoot>().ToArray();

    public static bool AddRemoteLibraryRoot(MediaSourceRecord expected, string rootPath)
    {
        lock (Gate)
        {
            if (GetSource(expected.Id) is not { } source || source.Kind != expected.Kind ||
                source.Address != expected.Address || source.Username != expected.Username)
                throw new InvalidOperationException("来源已移除或配置已变更，请重新打开");
            var path = RemoteLibraryPath.NormalizeRoot(source.Kind, rootPath);
            if (FindRemoteTarget(source.Id, path) is not null) return false;
            SaveLibraryTarget(source, path, source.DisplayName, LibraryScanMode.Automatic,
                LibraryScanTarget.DefaultAnchors, null);
            return true;
        }
    }

    public static bool AddRemoteLibraryRoot(string sourceId, string rootPath) =>
        AddRemoteLibraryRoot(GetSource(sourceId) ?? throw new InvalidOperationException("该来源已移除"), rootPath);

    private static LibraryScanTarget? FindRemoteTarget(string sourceId, string rootPath) =>
        ListLibraryTargets().FirstOrDefault(item => item.Remote is not null && item.SourceId == sourceId &&
            RemoteLibraryPath.Contains(item.Kind, item.RootPath, rootPath) &&
            RemoteLibraryPath.Contains(item.Kind, rootPath, item.RootPath));

    public static bool RemoveRemoteLibraryRoot(RemoteLibraryRoot expected) =>
        expected.RootId is not null && ListLibraryTargets().FirstOrDefault(item => item.Remote == expected)?.Remove() == true;

    public static bool RemoveRemoteLibraryRoot(string sourceId, string rootPath) =>
        FindRemoteTarget(sourceId, rootPath)?.Remove() == true;

    public static bool IsRemoteLibraryEpisodeCurrent(MediaSourceRecord source,
        string showId, string episodeId, string videoPath, string mediaKey)
    {
        if (source.Kind is not (MediaSourceKind.WebDav or MediaSourceKind.Smb) ||
            LibraryScanRules.ComputeMediaKey(source.Kind, source.Id, videoPath) != mediaKey) return false;
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var find = connection.CreateCommand();
            find.CommandText = """
                SELECT r.root_path, s.show_path
                FROM library_episodes e JOIN library_seasons se ON e.season_id = se.id
                JOIN library_shows s ON s.id = se.show_id
                JOIN media_sources m ON m.id = s.library_id AND m.kind = s.source_kind
                JOIN library_roots r ON r.source_id = m.id
                WHERE s.id = @show AND e.id = @episode AND e.video_path = @path AND e.media_key = @key
                    AND m.id = @source AND m.kind = @kind AND m.address = @address AND m.username = @username;
                """;
            find.Parameters.AddWithValue("@source", source.Id);
            find.Parameters.AddWithValue("@kind", source.Kind == MediaSourceKind.WebDav ? "webdav" : "smb");
            find.Parameters.AddWithValue("@address", source.Address);
            find.Parameters.AddWithValue("@username", source.Username);
            find.Parameters.AddWithValue("@show", showId);
            find.Parameters.AddWithValue("@episode", episodeId);
            find.Parameters.AddWithValue("@path", videoPath);
            find.Parameters.AddWithValue("@key", mediaKey);
            using var reader = find.ExecuteReader();
            while (reader.Read())
                if (RemoteLibraryPath.Contains(source.Kind, reader.GetString(0), reader.GetString(1)) &&
                    RemoteLibraryPath.Contains(source.Kind, reader.GetString(1), videoPath)) return true;
            return false;
        }
    }

    // 仅完整、非空的远程快照可替换旧库。根被移除再添加时产生新 id，旧扫描无法越过校验。
    internal static int PublishRemoteLibrary(RemoteLibraryRoot root, IReadOnlyList<ScannedShow> shows, CancellationToken ct,
        bool incremental = false, List<string>? anchorIds = null)
    {
        if (shows.Count == 0 || shows.Any(show => !show.Complete)) throw new InvalidOperationException("扫描未完成");
        lock (Gate)
        {
            ct.ThrowIfCancellationRequested();
            using var connection = OpenReadyConnectionLocked();
            using var transaction = connection.BeginTransaction();
            using var check = connection.CreateCommand();
            check.Transaction = transaction;
            check.CommandText = """
                SELECT 1 FROM library_roots r JOIN media_sources m ON r.source_id = m.id
                WHERE r.id = @id AND r.source_id = @source AND m.kind = @kind AND r.root_path = @path;
                """;
            var kind = root.Kind == MediaSourceKind.WebDav ? "webdav" : "smb";
            check.Parameters.AddWithValue("@id", (object?)root.RootId ?? DBNull.Value);
            check.Parameters.AddWithValue("@source", root.SourceId);
            check.Parameters.AddWithValue("@kind", kind);
            check.Parameters.AddWithValue("@path", root.RootPath);
            if (check.ExecuteScalar() is null) throw new InvalidOperationException("远程库已移除或来源已变更");
            var keep = new HashSet<string>(StringComparer.Ordinal);
            foreach (var show in shows)
            {
                ct.ThrowIfCancellationRequested();
                if (!RemoteLibraryPath.Contains(root.Kind, root.RootPath, show.ShowPath) || !keep.Add(show.ShowPath))
                    throw new InvalidDataException("番剧目录无效或重复");
                foreach (var season in show.Seasons)
                {
                    if (!RemoteLibraryPath.Contains(root.Kind, show.ShowPath, season.SeasonPath))
                        throw new InvalidDataException("季目录不在番剧目录内");
                    foreach (var episode in season.Episodes)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (episode.MediaKey is null ||
                            !RemoteLibraryPath.Contains(root.Kind, season.SeasonPath, episode.VideoPath) ||
                            LibraryScanRules.ComputeMediaKey(root.Kind, root.SourceId, episode.VideoPath) != episode.MediaKey)
                            throw new InvalidDataException("剧集路径或播放标识无效");
                    }
                }
                WriteScannedShow(connection, transaction, root.SourceId, kind, show, ct, incremental,
                    root.Mode == LibraryScanMode.Nfo ? null : root.RootId, anchorIds);
            }
            var count = incremental ? 0 : DeleteStaleShows(connection, transaction, root.SourceId, root, keep, ct);
            ct.ThrowIfCancellationRequested();
            transaction.Commit();
            return count;
        }
    }

    private static Dictionary<(int Season, int Episode, string Key), string> ReadRemoteEpisodeIds(
        SqliteConnection connection, SqliteTransaction transaction, string showId, CancellationToken ct)
    {
        var episodes = new Dictionary<(int, int, string), string>();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT s.season_number, e.episode_number, e.media_key, e.id
            FROM library_seasons s JOIN library_episodes e ON e.season_id = s.id
            WHERE s.show_id = @show AND e.media_key IS NOT NULL;
            """;
        command.Parameters.AddWithValue("@show", showId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            episodes[(reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2))] = reader.GetString(3);
        }
        return episodes;
    }

    private static int DeleteStaleShows(SqliteConnection connection, SqliteTransaction transaction,
        string sourceId, RemoteLibraryRoot? root, HashSet<string> keep, CancellationToken ct)
    {
        var ids = new List<string>();
        using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = "SELECT id, show_path FROM library_shows WHERE library_id = @source;";
        query.Parameters.AddWithValue("@source", sourceId);
        using (var reader = query.ExecuteReader())
        {
            while (reader.Read())
            {
                var path = reader.GetString(1);
                if (!keep.Contains(path) && (root is null || RemoteLibraryPath.Contains(root.Kind, root.RootPath, path)))
                    ids.Add(reader.GetString(0));
            }
        }
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            using var remove = connection.CreateCommand();
            remove.Transaction = transaction;
            remove.CommandText = "DELETE FROM library_shows WHERE id = @id;";
            remove.Parameters.AddWithValue("@id", id);
            remove.ExecuteNonQuery();
        }
        if (ids.Count != 0) DeleteOrphanShowOverridesLocked(connection, transaction);
        return ids.Count;
    }
}
