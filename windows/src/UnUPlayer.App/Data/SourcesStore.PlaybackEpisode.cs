using UnUPlayer.App.Library;

namespace UnUPlayer.App.Data;

public static partial class SourcesStore
{
    // 只读当前媒体的投影，避免打开播放侧栏时物化整部番剧和所有季集。
    internal static PlaybackEpisodeInfo? FindPlaybackEpisode(string? mediaKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(mediaKey)) return null;
        lock (Gate)
        {
            ct.ThrowIfCancellationRequested();
            using var connection = OpenReadyConnectionLocked();
            using var query = connection.CreateCommand();
            query.CommandText = """
                SELECT s.season_number, e.episode_number, e.title, e.plot, e.aired,
                       s.bangumi_id, s.bangumi_offset, h.bangumi_subject_id,
                       l.state, l.source, l.subject_id
                FROM library_episodes e
                INNER JOIN library_seasons s ON s.id = e.season_id
                INNER JOIN library_shows h ON h.id = s.show_id
                LEFT JOIN library_season_bangumi_links l
                  ON l.show_id = s.show_id AND l.season_number = s.season_number
                INNER JOIN media_sources m ON m.id = h.library_id AND m.kind = h.source_kind
                WHERE e.media_key COLLATE NOCASE = @key AND (
                    (m.kind = 'local' AND @key = 'local:' || e.video_path COLLATE NOCASE)
                    OR (m.kind IN ('webdav', 'smb') AND e.media_key = @key
                        AND @key = m.kind || ':' || m.id || ':' || e.video_path)
                )
                LIMIT 2;
                """;
            query.Parameters.AddWithValue("@key", mediaKey);
            using var reader = query.ExecuteReader();
            if (!reader.Read()) return null;
            var scannedId = reader.IsDBNull(5) ? (long?)null : reader.GetInt64(5);
            var offset = reader.IsDBNull(6) ? 0 : reader.GetInt32(6);
            var showSubjectId = reader.IsDBNull(7) ? (long?)null : reader.GetInt64(7);
            var (effectiveId, linkSource) = LibrarySeasonBangumiLinkPolicy.Resolve(
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetInt64(10),
                scannedId);
            var result = new PlaybackEpisodeInfo(
                reader.GetInt32(0), reader.GetInt32(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                effectiveId is > 0 ? new BangumiIni(effectiveId.Value, offset) : null,
                string.Equals(linkSource, LibrarySeasonBangumiLinkPolicy.SourceDisabled, StringComparison.Ordinal)
                    ? null
                    : showSubjectId);
            // 同一路径可能同时属于多个库。没有唯一归属就不发起网络匹配。
            return reader.Read() ? null : result;
        }
    }
}
