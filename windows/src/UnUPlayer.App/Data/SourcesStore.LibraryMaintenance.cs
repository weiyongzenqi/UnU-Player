using UnUPlayer.App.Library;
using UnUPlayer.App.Media;

namespace UnUPlayer.App.Data;

public static partial class SourcesStore
{
    /// <summary>写入单番剧本地重扫结果；不清理库内其他番剧。返回番剧 Id，命中屏蔽或未写入时返回 null。</summary>
    internal static string? PublishLocalLibraryShow(
        LibraryScanTarget target,
        LibraryScanResult scan,
        string expectedShowPath,
        CancellationToken token,
        bool preserveScrapedOnline,
        bool forceRestoreNfo,
        List<string>? anchorIds = null)
    {
        if (scan.Stopped || scan.Errors.Count != 0 || scan.Shows.Count != 1 || !scan.Shows[0].Complete)
            throw new InvalidDataException("单番剧扫描不完整");
        var show = scan.Shows[0];
        if (!LocalPathUtil.IsWithinRoot(target.RootPath, show.ShowPath) ||
            !string.Equals(LocalPathUtil.Normalize(show.ShowPath), LocalPathUtil.Normalize(expectedShowPath),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("番剧目录不匹配");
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
            var storedId = WriteScannedShow(db, transaction, target.SourceId, "local", show, token,
                insertOnly: false,
                rootId: target.Mode == LibraryScanMode.Nfo ? null : target.RootId,
                anchorIds: anchorIds,
                preserveScrapedOnline: preserveScrapedOnline,
                forceRestoreNfo: forceRestoreNfo);
            token.ThrowIfCancellationRequested();
            transaction.Commit();
            return storedId;
        }
    }

    /// <summary>写入单番剧远程重扫结果；不清理库内其他番剧。返回番剧 Id，命中屏蔽或未写入时返回 null。</summary>
    internal static string? PublishRemoteLibraryShow(
        RemoteLibraryRoot root,
        ScannedShow show,
        CancellationToken ct,
        bool preserveScrapedOnline,
        bool forceRestoreNfo,
        List<string>? anchorIds = null)
    {
        if (!show.Complete) throw new InvalidOperationException("扫描未完成");
        if (!RemoteLibraryPath.Contains(root.Kind, root.RootPath, show.ShowPath))
            throw new InvalidDataException("番剧目录无效");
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
            var storedId = WriteScannedShow(connection, transaction, root.SourceId, kind, show, ct,
                insertOnly: false,
                rootId: root.Mode == LibraryScanMode.Nfo ? null : root.RootId,
                anchorIds: anchorIds,
                preserveScrapedOnline: preserveScrapedOnline,
                forceRestoreNfo: forceRestoreNfo);
            ct.ThrowIfCancellationRequested();
            transaction.Commit();
            return storedId;
        }
    }

    /// <summary>
    /// 清空单番剧图片引用（保留在线身份、文本与手动锁定）：清空剧集集照与季 TMDB 剧照状态，
    /// 仅清空指向海报缓存目录的海报/头图/季海报路径，保留来源目录内的本地图片路径。
    /// 返回清空前的番剧快照（供调用方清理缓存文件），不存在时返回 null。
    /// </summary>
    internal static LibraryShowRecord? ClearShowCache(string showId, string cacheDir)
    {
        var id = NormalizeLibraryShowId(showId);
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            var show = ReadLibraryShow(connection, id);
            if (show is null) return null;
            using var transaction = connection.BeginTransaction();
            using (var updateShow = connection.CreateCommand())
            {
                updateShow.Transaction = transaction;
                updateShow.CommandText = """
                    UPDATE library_shows SET
                        poster_path = @poster, fanart_path = @fanart, clearlogo_path = @clearlogo, updated_at = @now
                    WHERE id = @id;
                    """;
                updateShow.Parameters.AddWithValue("@poster",
                    (object?)KeepLocalPath(show.PosterPath, cacheDir) ?? DBNull.Value);
                updateShow.Parameters.AddWithValue("@fanart",
                    (object?)KeepLocalPath(show.FanartPath, cacheDir) ?? DBNull.Value);
                updateShow.Parameters.AddWithValue("@clearlogo",
                    (object?)KeepLocalPath(show.ClearlogoPath, cacheDir) ?? DBNull.Value);
                updateShow.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                updateShow.Parameters.AddWithValue("@id", id);
                updateShow.ExecuteNonQuery();
            }
            foreach (var season in show.Seasons)
            {
                using (var updateSeason = connection.CreateCommand())
                {
                    updateSeason.Transaction = transaction;
                    updateSeason.CommandText = """
                        UPDATE library_seasons SET season_poster_path = @poster, tmdb_still_checked_at = 0
                        WHERE id = @id;
                        """;
                    updateSeason.Parameters.AddWithValue("@poster",
                        (object?)KeepLocalPath(season.SeasonPosterPath, cacheDir) ?? DBNull.Value);
                    updateSeason.Parameters.AddWithValue("@id", season.Id);
                    updateSeason.ExecuteNonQuery();
                }
                using var clearEpisodes = connection.CreateCommand();
                clearEpisodes.Transaction = transaction;
                clearEpisodes.CommandText = """
                    UPDATE library_episodes SET thumb_path = NULL, tmdb_still_path = NULL
                    WHERE season_id = @season;
                    """;
                clearEpisodes.Parameters.AddWithValue("@season", season.Id);
                clearEpisodes.ExecuteNonQuery();
            }
            transaction.Commit();
            return show;
        }
    }

    private static string? KeepLocalPath(string? path, string cacheDir)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            if (LocalPathUtil.IsWithinRoot(cacheDir, path)) return null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return path;
        }
        return path;
    }
}
