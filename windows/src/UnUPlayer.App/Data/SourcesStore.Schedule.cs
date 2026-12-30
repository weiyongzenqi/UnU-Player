using Microsoft.Data.Sqlite;
using UnUPlayer.App.Schedule;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Data;

/// <summary>时间表观看计划持久化（library.db v6）；所有数据库访问由调用方放到后台线程。</summary>
public static partial class SourcesStore
{
    internal const long MaxScheduleWatchSyncVersion = 1_000_000_000_000L;
    internal const long RepairedScheduleWatchSyncVersion = MaxScheduleWatchSyncVersion / 2L;
    private const int MaxScheduleWatchTitleChars = 500;

    /// <summary>合法版本范围与 Android 同步协议一致：[0, MaxScheduleWatchSyncVersion)。</summary>
    internal static bool IsScheduleWatchSyncVersionSafe(long value) =>
        value >= 0 && value < MaxScheduleWatchSyncVersion;

    public static IReadOnlyList<ScheduleWatch> ListScheduleWatches()
    {
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT subject_id, title, air_weekday, anime_id, tmdb_id, watched_at, status, sync_version
                FROM schedule_watches
                ORDER BY air_weekday ASC, title COLLATE NOCASE ASC, subject_id ASC;
                """;
            using var reader = command.ExecuteReader();
            var result = new List<ScheduleWatch>();
            while (reader.Read())
            {
                var subjectId = reader.GetInt64(0);
                var airWeekday = reader.GetInt32(2);
                long? animeId = reader.IsDBNull(3) ? null : reader.GetInt64(3);
                long? tmdbId = reader.IsDBNull(4) ? null : reader.GetInt64(4);
                if (subjectId <= 0 ||
                    (!ScheduleTime.IsValidWeekday(airWeekday) && airWeekday != 0) ||
                    animeId is <= 0 || tmdbId is <= 0 ||
                    !ScheduleStatuses.TryParseStorage(reader.GetString(6), out var status) ||
                    status == ScheduleStatus.None)
                {
                    AppLog.Warn("忽略时间表标记中无效的记录");
                    continue;
                }
                var title = SanitizeLibraryText(reader.GetString(1), MaxScheduleWatchTitleChars, allowNewlines: false);
                if (title.Length == 0) continue;
                var watchedAt = Math.Max(0, reader.GetInt64(5));
                var syncVersion = SafeScheduleWatchSyncVersion(reader.GetInt64(7));
                result.Add(new ScheduleWatch(
                    subjectId, title, airWeekday, animeId, tmdbId, watchedAt, status, syncVersion));
            }
            return result;
        }
    }

    public static IReadOnlyList<ScheduleWatchDeletion> ListScheduleWatchDeletions()
    {
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT subject_id, deleted_at, sync_version
                FROM schedule_watch_deletions
                ORDER BY subject_id ASC;
                """;
            using var reader = command.ExecuteReader();
            var result = new List<ScheduleWatchDeletion>();
            while (reader.Read())
            {
                var subjectId = reader.GetInt64(0);
                var deletedAt = reader.GetInt64(1);
                var syncVersion = reader.GetInt64(2);
                if (subjectId <= 0 || deletedAt < 0)
                {
                    AppLog.Warn("忽略时间表标记墓碑中无效的记录");
                    continue;
                }
                result.Add(new ScheduleWatchDeletion(
                    subjectId,
                    deletedAt,
                    SafeScheduleWatchSyncVersion(syncVersion)));
            }
            return result;
        }
    }

    /// <summary>
    /// 写入或更新观看计划：在同一事务内递增逻辑版本并清除同 subject 的删除墓碑。
    /// 与 Android 侧校验边界一致（标题非空且最多 500 字符、星期 0..7、状态不可为 None）。
    /// </summary>
    public static ScheduleWatch UpsertScheduleWatch(
        long subjectId,
        string title,
        int airWeekday,
        long? animeId,
        long? tmdbId,
        ScheduleStatus status,
        long watchedAtMs)
    {
        if (subjectId <= 0) throw new ArgumentException("Bangumi subject id 必须为正数", nameof(subjectId));
        if (airWeekday is < 0 or > 7) throw new ArgumentException("放送星期必须为 0..7", nameof(airWeekday));
        if (status == ScheduleStatus.None || !Enum.IsDefined(status))
        {
            throw new ArgumentException("未标记状态应通过删除接口保存", nameof(status));
        }
        if (animeId is <= 0) throw new ArgumentException("弹弹 anime id 必须为正数", nameof(animeId));
        if (tmdbId is <= 0) throw new ArgumentException("TMDB id 必须为正数", nameof(tmdbId));
        var normalizedTitle = SanitizeLibraryText(title, MaxScheduleWatchTitleChars, allowNewlines: false);
        if (normalizedTitle.Length == 0) throw new ArgumentException("标记番剧标题不能为空", nameof(title));
        var watchedAt = Math.Max(0, watchedAtMs);

        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var transaction = connection.BeginTransaction();
            var currentVersion = ReadScheduleWatchSyncVersion(connection, transaction, subjectId);
            var deletedVersion = ReadScheduleWatchDeletionSyncVersion(connection, transaction, subjectId);
            var nextVersion = NextScheduleWatchSyncVersion(Math.Max(currentVersion, deletedVersion));
            var watch = new ScheduleWatch(
                subjectId,
                normalizedTitle,
                airWeekday,
                animeId,
                tmdbId,
                watchedAt,
                status,
                nextVersion);
            using (var upsert = connection.CreateCommand())
            {
                upsert.Transaction = transaction;
                upsert.CommandText = """
                    INSERT INTO schedule_watches
                        (subject_id, title, air_weekday, anime_id, tmdb_id, watched_at, status, sync_version)
                    VALUES
                        (@subject, @title, @weekday, @anime, @tmdb, @watchedAt, @status, @version)
                    ON CONFLICT(subject_id) DO UPDATE SET
                        title = excluded.title,
                        air_weekday = excluded.air_weekday,
                        anime_id = excluded.anime_id,
                        tmdb_id = excluded.tmdb_id,
                        watched_at = excluded.watched_at,
                        status = excluded.status,
                        sync_version = excluded.sync_version;
                    """;
                upsert.Parameters.AddWithValue("@subject", subjectId);
                upsert.Parameters.AddWithValue("@title", normalizedTitle);
                upsert.Parameters.AddWithValue("@weekday", airWeekday);
                upsert.Parameters.AddWithValue("@anime", (object?)animeId ?? DBNull.Value);
                upsert.Parameters.AddWithValue("@tmdb", (object?)tmdbId ?? DBNull.Value);
                upsert.Parameters.AddWithValue("@watchedAt", watchedAt);
                upsert.Parameters.AddWithValue("@status", ScheduleStatuses.ToStorage(status));
                upsert.Parameters.AddWithValue("@version", nextVersion);
                upsert.ExecuteNonQuery();
            }
            using (var deleteTombstone = connection.CreateCommand())
            {
                deleteTombstone.Transaction = transaction;
                deleteTombstone.CommandText = "DELETE FROM schedule_watch_deletions WHERE subject_id = @subject;";
                deleteTombstone.Parameters.AddWithValue("@subject", subjectId);
                deleteTombstone.ExecuteNonQuery();
            }
            transaction.Commit();
            return watch;
        }
    }

    /// <summary>删除观看计划并写入墓碑；不存在活动标记时返回 false 且不改动墓碑。</summary>
    public static bool DeleteScheduleWatch(long subjectId, long deletedAtMs)
    {
        if (subjectId <= 0) throw new ArgumentException("Bangumi subject id 必须为正数", nameof(subjectId));
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var transaction = connection.BeginTransaction();
            long currentVersion = 0;
            long currentWatchedAt = 0;
            var exists = false;
            using (var find = connection.CreateCommand())
            {
                find.Transaction = transaction;
                find.CommandText = "SELECT watched_at, sync_version FROM schedule_watches WHERE subject_id = @subject LIMIT 1;";
                find.Parameters.AddWithValue("@subject", subjectId);
                using var reader = find.ExecuteReader();
                if (reader.Read())
                {
                    exists = true;
                    currentWatchedAt = reader.GetInt64(0);
                    currentVersion = reader.GetInt64(1);
                }
            }
            if (!exists)
            {
                transaction.Rollback();
                return false;
            }
            var deletedVersion = ReadScheduleWatchDeletionSyncVersion(connection, transaction, subjectId);
            var nextVersion = NextScheduleWatchSyncVersion(Math.Max(currentVersion, deletedVersion));
            using (var deleteWatch = connection.CreateCommand())
            {
                deleteWatch.Transaction = transaction;
                deleteWatch.CommandText = "DELETE FROM schedule_watches WHERE subject_id = @subject;";
                deleteWatch.Parameters.AddWithValue("@subject", subjectId);
                deleteWatch.ExecuteNonQuery();
            }
            using (var upsertTombstone = connection.CreateCommand())
            {
                upsertTombstone.Transaction = transaction;
                upsertTombstone.CommandText = """
                    INSERT INTO schedule_watch_deletions (subject_id, deleted_at, sync_version)
                    VALUES (@subject, @deletedAt, @version)
                    ON CONFLICT(subject_id) DO UPDATE SET
                        deleted_at = excluded.deleted_at,
                        sync_version = excluded.sync_version;
                    """;
                upsertTombstone.Parameters.AddWithValue("@subject", subjectId);
                upsertTombstone.Parameters.AddWithValue("@deletedAt", Math.Max(deletedAtMs, Math.Max(0, currentWatchedAt)));
                upsertTombstone.Parameters.AddWithValue("@version", nextVersion);
                upsertTombstone.ExecuteNonQuery();
            }
            transaction.Commit();
            return true;
        }
    }

    private static long ReadScheduleWatchSyncVersion(SqliteConnection connection, SqliteTransaction transaction, long subjectId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT sync_version FROM schedule_watches WHERE subject_id = @subject LIMIT 1;";
        command.Parameters.AddWithValue("@subject", subjectId);
        var value = command.ExecuteScalar();
        return value is null or DBNull ? 0 : Convert.ToInt64(value);
    }

    private static long ReadScheduleWatchDeletionSyncVersion(SqliteConnection connection, SqliteTransaction transaction, long subjectId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT sync_version FROM schedule_watch_deletions WHERE subject_id = @subject LIMIT 1;";
        command.Parameters.AddWithValue("@subject", subjectId);
        var value = command.ExecuteScalar();
        return value is null or DBNull ? 0 : Convert.ToInt64(value);
    }

    // 递增结果始终落在合法范围内；已在上限 Max-1 或版本损坏时按修复基线回退，与 Android 同步协议一致。
    internal static long NextScheduleWatchSyncVersion(long current) =>
        IsScheduleWatchSyncVersionSafe(current) && current < MaxScheduleWatchSyncVersion - 1L
            ? current + 1L
            : RepairedScheduleWatchSyncVersion + 1L;

    internal static long SafeScheduleWatchSyncVersion(long value) =>
        IsScheduleWatchSyncVersionSafe(value) ? value : RepairedScheduleWatchSyncVersion;
}
