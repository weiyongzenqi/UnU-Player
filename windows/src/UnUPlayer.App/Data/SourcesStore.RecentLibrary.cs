using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Data;

internal sealed record RecentLibraryMatch(LibraryShowSummary Show, int Season, int Episode);

public static partial class SourcesStore
{
    // 平时查询单页，按节目名搜索时对有界的最近列表批量查询。文件、来源和节目必须同时相符，禁止按同名番剧猜测。
    internal static Dictionary<PlaybackHistoryEntry, RecentLibraryMatch> MatchRecentLibrary(
        IReadOnlyList<PlaybackHistoryEntry> entries, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = new Dictionary<PlaybackHistoryEntry, RecentLibraryMatch>();
        if (entries.Count > PlaybackHistoryStore.MaxEntries) throw new ArgumentOutOfRangeException(nameof(entries));
        var candidates = new List<(PlaybackHistoryEntry Entry, string MediaKey, string Source, string Connection, string Key)>();
        foreach (var entry in entries)
        {
            if (RecentShowIdentity.GroupKey(entry, entry.ShowOverrideKey) is not { } group) continue;
            var mediaKey = group.Source == "local"
                ? LibraryScanRules.ComputeMediaKey(MediaSourceKind.Local, null, entry.Path) : entry.Path;
            if (mediaKey is not null) candidates.Add((entry, mediaKey, group.Source, group.Connection, group.Key));
        }
        if (candidates.Count == 0) return result;

        var byMedia = candidates.ToLookup(candidate => candidate.MediaKey, StringComparer.OrdinalIgnoreCase);
        // SQLite 内置 NOCASE 只折叠 ASCII。参数按原文去重，避免漏查仅非 ASCII 大小写不同的 SMB 路径。
        var mediaKeys = candidates.Select(candidate => candidate.MediaKey).Distinct(StringComparer.Ordinal).ToArray();
        lock (Gate)
        {
            ct.ThrowIfCancellationRequested();
            using var connection = OpenReadyConnectionLocked();
            using var command = connection.CreateCommand();
            var parameters = new List<string>(mediaKeys.Length);
            foreach (var mediaKey in mediaKeys)
            {
                var name = $"@key{parameters.Count}";
                parameters.Add(name);
                command.Parameters.AddWithValue(name, mediaKey);
            }
            command.CommandText = $"""
                SELECT e.media_key, e.video_path, se.season_number, e.episode_number, s.id, s.library_id,
                       s.source_kind, s.show_path, s.tmdb_id, s.title, s.poster_path, s.bangumi_subject_id,
                       CASE WHEN m.kind = 'local' THEN m.address END
                FROM library_episodes e
                JOIN library_seasons se ON se.id = e.season_id
                JOIN library_shows s ON s.id = se.show_id
                JOIN media_sources m ON m.id = s.library_id AND m.kind = s.source_kind
                WHERE e.media_key COLLATE NOCASE IN ({string.Join(",", parameters)});
                """;
            using var reader = command.ExecuteReader();
            var ambiguous = new HashSet<PlaybackHistoryEntry>();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                var storedMediaKey = reader.GetString(0);
                var source = reader.GetString(6);
                var libraryId = reader.GetString(5);
                var folder = reader.GetString(7);
                long? tmdb = reader.IsDBNull(8) ? null : reader.GetInt64(8);
                var comparison = source == "local" ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                foreach (var (entry, media, kind, connectionId, key) in byMedia[storedMediaKey])
                {
                    if (kind != source || !media.Equals(storedMediaKey, comparison) ||
                        (kind != "local" && connectionId != libraryId) ||
                        !reader.GetString(1).Equals(kind == "local" ? entry.Path : entry.EntryPath, comparison)) continue;
                    if (key != ShowOverrideIdentity.Anchor(libraryId, folder) &&
                        !(tmdb is > 0 && key == ShowOverrideIdentity.Tmdb(tmdb.Value))) continue;
                    if (result.ContainsKey(entry))
                    {
                        ambiguous.Add(entry);
                        continue;
                    }
                    var show = new LibraryShowSummary(reader.GetString(4), libraryId, source, reader.GetString(9),
                        null, null, tmdb, reader.IsDBNull(10) ? null : reader.GetString(10), [], 0, 0, 0,
                        reader.IsDBNull(11) ? null : reader.GetInt64(11), 0, false)
                    {
                        LocalRoot = reader.IsDBNull(12) ? null : reader.GetString(12),
                        ShowPath = folder,
                    };
                    result.Add(entry, new(show, reader.GetInt32(2), reader.GetInt32(3)));
                }
            }
            foreach (var entry in ambiguous) result.Remove(entry);
            return result;
        }
    }
}
