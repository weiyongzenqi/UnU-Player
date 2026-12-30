using System.Globalization;
using Microsoft.Data.Sqlite;
using UnUPlayer.App.Media;
using UnUPlayer.App.MediaServer;
using UnUPlayer.App.Services;
using UnUPlayer.App.WebDav;

namespace UnUPlayer.App.Data;

/// <summary>
/// 媒体来源仓库（SQLite library.db）。所有数据库访问都在调用线程同步执行并由调用方放到后台线程，
/// 进程内用单一锁串行化写操作；不使用连接池以便进程内关闭文件句柄。
/// </summary>
public static partial class SourcesStore
{
    private const int SchemaVersion = 12;
    private const int MaxWebDavDisplayNameChars = 200;
    private const int MaxWebDavUsernameChars = 256;
    private const int MaxWebDavBaseUrlChars = 4096;
    private const int MaxWebDavPasswordChars = 4096;
    private const int MaxMediaServerTokenChars = 8192;
    private static readonly object Gate = new();
    private static string? _dbPath;
    private static bool _schemaReady;

    public static void Configure(string dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot)) throw new ArgumentException("数据目录不能为空", nameof(dataRoot));
        var dbPath = Path.Combine(LocalPathUtil.Normalize(dataRoot), "library.db");
        lock (Gate)
        {
            if (!string.Equals(_dbPath, dbPath, StringComparison.OrdinalIgnoreCase))
            {
                _dbPath = dbPath;
                _schemaReady = false;
            }
        }
    }

    public static IReadOnlyList<MediaSourceRecord> ListSources()
    {
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT id, kind, display_name, address, username, secret_protected, created_at, last_used_at
                FROM media_sources
                ORDER BY created_at ASC, display_name COLLATE NOCASE ASC;
                """;
            using var reader = command.ExecuteReader();
            var result = new List<MediaSourceRecord>();
            while (reader.Read())
            {
                if (!TryParseKind(reader.GetString(1), out var kind))
                {
                    AppLog.Warn("忽略媒体来源中未知的类型记录");
                    continue;
                }
                result.Add(ReadRecord(reader, kind));
            }
            return result;
        }
    }

    /// <summary>按 Id 读取仍存在的媒体来源；不存在或类型无效返回 null。</summary>
    public static MediaSourceRecord? GetSource(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT id, kind, display_name, address, username, secret_protected, created_at, last_used_at
                FROM media_sources
                WHERE id = @id
                LIMIT 1;
                """;
            command.Parameters.AddWithValue("@id", id);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) return null;
            if (!TryParseKind(reader.GetString(1), out var kind))
            {
                AppLog.Warn("忽略媒体来源中未知的类型记录");
                return null;
            }
            return ReadRecord(reader, kind);
        }
    }

    public static (MediaSourceRecord Record, bool Added) AddLocalFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("本地目录路径不能为空", nameof(path));
        var normalized = LocalPathUtil.Normalize(path);
        if (!Directory.Exists(normalized))
        {
            throw new ArgumentException("本地目录不存在或不可访问", nameof(path));
        }
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            return AddLocalFolderLocked(connection, null, normalized);
        }
    }

    private static (MediaSourceRecord Record, bool Added) AddLocalFolderLocked(
        SqliteConnection connection, SqliteTransaction? transaction, string normalized)
    {
        var addressKey = normalized.ToLowerInvariant();
        using (var find = connection.CreateCommand())
        {
            find.Transaction = transaction;
            find.CommandText = """
                SELECT id, kind, display_name, address, username, secret_protected, created_at, last_used_at
                FROM media_sources
                WHERE kind = 'local' AND address_key = @key
                LIMIT 1;
                """;
            find.Parameters.AddWithValue("@key", addressKey);
            using var reader = find.ExecuteReader();
            if (reader.Read())
            {
                return (ReadRecord(reader, MediaSourceKind.Local), false);
            }
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var record = new MediaSourceRecord(
            Id: Guid.NewGuid().ToString("N"),
            Kind: MediaSourceKind.Local,
            DisplayName: GetDisplayName(normalized),
            Address: normalized,
            CreatedAt: now);
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO media_sources
                (id, kind, display_name, address, address_key, username, secret_protected, created_at, last_used_at)
            VALUES
                (@id, @kind, @name, @address, @key, @username, @secret, @created, @used);
            """;
        insert.Parameters.AddWithValue("@id", record.Id);
        insert.Parameters.AddWithValue("@kind", KindToDb(record.Kind));
        insert.Parameters.AddWithValue("@name", record.DisplayName);
        insert.Parameters.AddWithValue("@address", record.Address);
        insert.Parameters.AddWithValue("@key", addressKey);
        insert.Parameters.AddWithValue("@username", record.Username);
        insert.Parameters.AddWithValue("@secret", record.SecretProtected);
        insert.Parameters.AddWithValue("@created", record.CreatedAt);
        insert.Parameters.AddWithValue("@used", record.LastUsedAt);
        insert.ExecuteNonQuery();
        return (record, true);
    }

    /// <summary>
    /// 新增 WebDAV 连接。同一规范化地址与用户名的连接已存在时返回既有记录且不修改其配置/密码；
    /// 若既有记录密文已失效则抛出 SecretProtectionException 提示改用编辑重新输入密码。
    /// </summary>
    public static (MediaSourceRecord Record, bool Added) AddWebDavSource(
        string displayName,
        string baseUrl,
        string username,
        string password,
        bool allowCleartext = false)
    {
        ArgumentNullException.ThrowIfNull(password);
        var input = ValidateWebDavInput(displayName, baseUrl, username, password, allowCleartext);
        var addressKey = BuildWebDavAddressKey(input.BaseUrl, input.Username);
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var transaction = connection.BeginTransaction();
            try
            {
                var existing = FindWebDavByAddressKeyLocked(connection, transaction, addressKey);
                if (existing is not null)
                {
                    EnsureExistingWebDavSecretReadable(existing);
                    return (existing, false);
                }

                var id = Guid.NewGuid().ToString("N");
                var secretProtected = password.Length == 0
                    ? string.Empty
                    : SecretVault.Protect(WebDavPasswordPurpose(id), password);
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var record = new MediaSourceRecord(
                    Id: id,
                    Kind: MediaSourceKind.WebDav,
                    DisplayName: input.DisplayName,
                    Address: input.BaseUrl,
                    Username: input.Username,
                    SecretProtected: secretProtected,
                    CreatedAt: now);
                using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO media_sources
                        (id, kind, display_name, address, address_key, username, secret_protected, created_at, last_used_at)
                    VALUES
                        (@id, @kind, @name, @address, @key, @username, @secret, @created, @used);
                    """;
                insert.Parameters.AddWithValue("@id", record.Id);
                insert.Parameters.AddWithValue("@kind", KindToDb(record.Kind));
                insert.Parameters.AddWithValue("@name", record.DisplayName);
                insert.Parameters.AddWithValue("@address", record.Address);
                insert.Parameters.AddWithValue("@key", addressKey);
                insert.Parameters.AddWithValue("@username", record.Username);
                insert.Parameters.AddWithValue("@secret", record.SecretProtected);
                insert.Parameters.AddWithValue("@created", record.CreatedAt);
                insert.Parameters.AddWithValue("@used", record.LastUsedAt);
                insert.ExecuteNonQuery();
                transaction.Commit();
                return (record, true);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                transaction.Rollback();
                var existing = FindWebDavByAddressKeyLocked(connection, null, addressKey);
                if (existing is not null)
                {
                    EnsureExistingWebDavSecretReadable(existing);
                    return (existing, false);
                }
                throw;
            }
        }
    }

    /// <summary>读取 WebDAV 连接及明文密码；记录读取与解密在同一临界区内完成。</summary>
    public static WebDavSourceCredentials? GetWebDavSourceCredentials(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            MediaSourceRecord record;
            using (var find = connection.CreateCommand())
            {
                find.CommandText = """
                    SELECT id, kind, display_name, address, username, secret_protected, created_at, last_used_at
                    FROM media_sources
                    WHERE id = @id
                    LIMIT 1;
                    """;
                find.Parameters.AddWithValue("@id", id);
                using var reader = find.ExecuteReader();
                if (!reader.Read() ||
                    !TryParseKind(reader.GetString(1), out var kind) ||
                    kind != MediaSourceKind.WebDav)
                {
                    return null;
                }
                record = ReadRecord(reader, kind);
            }
            if (record.SecretProtected.Length == 0)
            {
                return new WebDavSourceCredentials(record, string.Empty, CredentialUnavailable: false);
            }
            try
            {
                var password = SecretVault.Unprotect(WebDavPasswordPurpose(record.Id), record.SecretProtected);
                return new WebDavSourceCredentials(record, password, CredentialUnavailable: false);
            }
            catch (SecretProtectionException)
            {
                AppLog.Warn($"WebDAV 来源凭据无法解密，需要重新输入密码（id={record.Id}）");
                return new WebDavSourceCredentials(record, string.Empty, CredentialUnavailable: true);
            }
        }
    }

    /// <summary>
    /// 更新 WebDAV 连接。参数校验优先于存在性检查；有效参数下连接不存在或类型不是 WebDAV 时返回 null。
    /// 密码通过 <paramref name="secretChange"/> 显式选择保留、替换或清空；
    /// KeepExisting 遇到不可解密密文时抛出 SecretProtectionException，Replace 要求非空密码。
    /// </summary>
    public static MediaSourceRecord? UpdateWebDavSource(
        string id,
        string displayName,
        string baseUrl,
        string username,
        WebDavSecretChange secretChange,
        string password = "",
        bool allowCleartext = false)
    {
        ArgumentNullException.ThrowIfNull(password);
        if (secretChange == WebDavSecretChange.Replace && password.Length == 0)
        {
            throw new ArgumentException("新密码不能为空；如需清空密码请使用 Clear", nameof(password));
        }
        if (secretChange != WebDavSecretChange.Replace && password.Length > 0)
        {
            throw new ArgumentException("仅 Replace 操作可以传入新密码", nameof(password));
        }
        var input = ValidateWebDavInput(displayName, baseUrl, username, password, allowCleartext);
        if (string.IsNullOrWhiteSpace(id)) return null;
        var addressKey = BuildWebDavAddressKey(input.BaseUrl, input.Username);
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var transaction = connection.BeginTransaction();
            try
            {
                MediaSourceRecord? existing = null;
                using (var find = connection.CreateCommand())
                {
                    find.Transaction = transaction;
                    find.CommandText = """
                        SELECT id, kind, display_name, address, username, secret_protected, created_at, last_used_at
                        FROM media_sources
                        WHERE id = @id
                        LIMIT 1;
                        """;
                    find.Parameters.AddWithValue("@id", id);
                    using var reader = find.ExecuteReader();
                    if (reader.Read() &&
                        TryParseKind(reader.GetString(1), out var kind) &&
                        kind == MediaSourceKind.WebDav)
                    {
                        existing = ReadRecord(reader, kind);
                    }
                }
                if (existing is null) return null;

                var conflict = FindWebDavByAddressKeyLocked(connection, transaction, addressKey);
                if (conflict is not null && !string.Equals(conflict.Id, id, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("已存在相同服务器地址与用户名的 WebDAV 连接");
                }

                var purpose = WebDavPasswordPurpose(id);
                var secretProtected = ResolveUpdatedWebDavSecret(purpose, existing.SecretProtected, secretChange, password);
                using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE media_sources
                    SET display_name = @name, address = @address, address_key = @key,
                        username = @username, secret_protected = @secret
                    WHERE id = @id AND kind = 'webdav';
                    """;
                update.Parameters.AddWithValue("@name", input.DisplayName);
                update.Parameters.AddWithValue("@address", input.BaseUrl);
                update.Parameters.AddWithValue("@key", addressKey);
                update.Parameters.AddWithValue("@username", input.Username);
                update.Parameters.AddWithValue("@secret", secretProtected);
                update.Parameters.AddWithValue("@id", id);
                if (update.ExecuteNonQuery() == 0) return null;
                transaction.Commit();
                return existing with
                {
                    DisplayName = input.DisplayName,
                    Address = input.BaseUrl,
                    Username = input.Username,
                    SecretProtected = secretProtected,
                };
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                throw new InvalidOperationException("已存在相同服务器地址与用户名的 WebDAV 连接", ex);
            }
        }
    }

    public static bool RemoveSource(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM media_sources WHERE id = @id;";
            command.Parameters.AddWithValue("@id", id);
            var removed = command.ExecuteNonQuery() > 0;
            if (removed)
            {
                using var cleanup = connection.CreateCommand();
                cleanup.CommandText = """
                    DELETE FROM show_overrides
                    WHERE identity_key NOT IN (
                        SELECT 'tmdb:' || tmdb_id FROM library_shows WHERE tmdb_id IS NOT NULL
                        UNION ALL
                        SELECT 'show:' || library_id || ':' || show_path FROM library_shows
                    );
                    """;
                cleanup.ExecuteNonQuery();
                using var cleanupBlocked = connection.CreateCommand();
                cleanupBlocked.CommandText = "DELETE FROM library_blocked WHERE library_id = @id;";
                cleanupBlocked.Parameters.AddWithValue("@id", id.Trim());
                cleanupBlocked.ExecuteNonQuery();
            }
            return removed;
        }
    }

    public static bool TouchSource(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_sources SET last_used_at = @now WHERE id = @id;";
            command.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("@id", id);
            return command.ExecuteNonQuery() > 0;
        }
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            _dbPath = null;
            _schemaReady = false;
        }
    }

    internal static long ReadSynchronousSettingForTests()
    {
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA synchronous;";
            return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }

    private static string GetDbPathLocked()
    {
        if (string.IsNullOrEmpty(_dbPath))
        {
            if (string.IsNullOrWhiteSpace(AppPaths.DataRoot))
            {
                throw new InvalidOperationException("数据目录尚未初始化");
            }
            _dbPath = Path.Combine(LocalPathUtil.Normalize(AppPaths.DataRoot), "library.db");
            _schemaReady = false;
        }
        return _dbPath;
    }

    private static SqliteConnection OpenReadyConnectionLocked()
    {
        var dbPath = GetDbPathLocked();
        var needsSchema = !_schemaReady || !File.Exists(dbPath);
        var connection = OpenConnection(dbPath);
        try
        {
            if (needsSchema)
            {
                EnsureSchemaLocked(connection);
                _schemaReady = true;
            }
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static SqliteConnection OpenConnection(string dbPath)
    {
        var directory = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        };
        var connection = new SqliteConnection(builder.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        // Pooling=false 时每个操作都会新建连接，会话级 PRAGMA 必须随每次连接设置。
        command.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA foreign_keys = ON; PRAGMA synchronous = NORMAL;";
        command.ExecuteNonQuery();
        return connection;
    }

    private static void EnsureSchemaLocked(SqliteConnection connection)
    {
        int version;
        using (var versionCommand = connection.CreateCommand())
        {
            versionCommand.CommandText = "PRAGMA user_version;";
            version = Convert.ToInt32(versionCommand.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        if (version > SchemaVersion)
        {
            throw new InvalidOperationException($"数据库版本 {version} 高于当前应用支持的 {SchemaVersion}");
        }
        // 版本校验通过后再切换日志模式，避免触碰更高版本数据库的持久设置。
        using (var journal = connection.CreateCommand())
        {
            journal.CommandText = "PRAGMA journal_mode = WAL;";
            journal.ExecuteScalar();
        }
        if (version == 0)
        {
            using var transaction = connection.BeginTransaction();
            using (var create = connection.CreateCommand())
            {
                create.Transaction = transaction;
                create.CommandText = """
                    CREATE TABLE IF NOT EXISTS media_sources (
                        id TEXT PRIMARY KEY NOT NULL,
                        kind TEXT NOT NULL,
                        display_name TEXT NOT NULL,
                        address TEXT NOT NULL,
                        address_key TEXT NOT NULL,
                        username TEXT NOT NULL DEFAULT '',
                        secret_protected TEXT NOT NULL DEFAULT '',
                        created_at INTEGER NOT NULL,
                        last_used_at INTEGER NOT NULL DEFAULT 0
                    );
                    CREATE UNIQUE INDEX IF NOT EXISTS ux_media_sources_kind_address_key
                        ON media_sources(kind, address_key);
                    """;
                create.ExecuteNonQuery();
            }
            using (var setVersion = connection.CreateCommand())
            {
                setVersion.Transaction = transaction;
                setVersion.CommandText = "PRAGMA user_version = 1;";
                setVersion.ExecuteNonQuery();
            }
            transaction.Commit();
            version = 1;
        }
        if (version < 2)
        {
            using var transaction = connection.BeginTransaction();
            using (var create = connection.CreateCommand())
            {
                create.Transaction = transaction;
                create.CommandText = """
                    CREATE TABLE IF NOT EXISTS media_server_connections (
                        source_id TEXT PRIMARY KEY NOT NULL
                            REFERENCES media_sources(id) ON DELETE CASCADE,
                        server_id TEXT NOT NULL,
                        server_version TEXT,
                        user_id TEXT NOT NULL,
                        device_id TEXT NOT NULL
                    );
                    """;
                create.ExecuteNonQuery();
            }
            using (var setVersion = connection.CreateCommand())
            {
                setVersion.Transaction = transaction;
                setVersion.CommandText = "PRAGMA user_version = 2;";
                setVersion.ExecuteNonQuery();
            }
            transaction.Commit();
            version = 2;
        }
        if (version < 3)
        {
            using var transaction = connection.BeginTransaction();
            using (var create = connection.CreateCommand())
            {
                create.Transaction = transaction;
                create.CommandText = """
                    CREATE TABLE IF NOT EXISTS library_shows (
                        id TEXT PRIMARY KEY NOT NULL,
                        library_id TEXT NOT NULL,
                        source_kind TEXT NOT NULL,
                        folder_name TEXT NOT NULL,
                        show_path TEXT NOT NULL,
                        title TEXT NOT NULL,
                        original_title TEXT,
                        year INTEGER,
                        plot TEXT,
                        rating REAL,
                        release_date TEXT,
                        tmdb_id INTEGER,
                        poster_path TEXT,
                        fanart_path TEXT,
                        clearlogo_path TEXT,
                        genres TEXT NOT NULL DEFAULT '',
                        studios TEXT NOT NULL DEFAULT '',
                        scanned_at INTEGER NOT NULL,
                        created_at INTEGER NOT NULL,
                        updated_at INTEGER NOT NULL
                    );
                    CREATE UNIQUE INDEX IF NOT EXISTS ux_library_shows_library_path
                        ON library_shows(library_id, show_path);
                    CREATE INDEX IF NOT EXISTS ix_library_shows_library_title
                        ON library_shows(library_id, title COLLATE NOCASE);
                    CREATE TABLE IF NOT EXISTS library_seasons (
                        id TEXT PRIMARY KEY NOT NULL,
                        show_id TEXT NOT NULL REFERENCES library_shows(id) ON DELETE CASCADE,
                        season_number INTEGER NOT NULL,
                        title TEXT,
                        year INTEGER,
                        release_date TEXT,
                        season_path TEXT NOT NULL,
                        season_poster_path TEXT,
                        bangumi_id INTEGER,
                        bangumi_offset INTEGER NOT NULL DEFAULT 0,
                        UNIQUE(show_id, season_number)
                    );
                    CREATE TABLE IF NOT EXISTS library_episodes (
                        id TEXT PRIMARY KEY NOT NULL,
                        season_id TEXT NOT NULL REFERENCES library_seasons(id) ON DELETE CASCADE,
                        episode_number INTEGER NOT NULL,
                        video_path TEXT NOT NULL,
                        video_name TEXT NOT NULL,
                        media_key TEXT,
                        thumb_path TEXT,
                        file_size INTEGER NOT NULL DEFAULT 0,
                        title TEXT,
                        plot TEXT,
                        rating REAL,
                        year INTEGER,
                        aired TEXT,
                        runtime INTEGER,
                        UNIQUE(season_id, episode_number)
                    );
                    CREATE INDEX IF NOT EXISTS ix_library_episodes_season
                        ON library_episodes(season_id, episode_number);
                    """;
                create.ExecuteNonQuery();
            }
            using (var setVersion = connection.CreateCommand())
            {
                setVersion.Transaction = transaction;
                setVersion.CommandText = "PRAGMA user_version = 3;";
                setVersion.ExecuteNonQuery();
            }
            transaction.Commit();
            version = 3;
        }
        if (version < 4)
        {
            // v4：在线刮削元数据（Bangumi 条目 ID、海报来源/远端地址、刮削时间与手动匹配锁定）。
            using var transaction = connection.BeginTransaction();
            using (var alter = connection.CreateCommand())
            {
                alter.Transaction = transaction;
                alter.CommandText = """
                    ALTER TABLE library_shows ADD COLUMN bangumi_subject_id INTEGER;
                    ALTER TABLE library_shows ADD COLUMN poster_source TEXT NOT NULL DEFAULT '';
                    ALTER TABLE library_shows ADD COLUMN poster_url TEXT;
                    ALTER TABLE library_shows ADD COLUMN scraped_at INTEGER NOT NULL DEFAULT 0;
                    ALTER TABLE library_shows ADD COLUMN match_locked INTEGER NOT NULL DEFAULT 0;
                    """;
                alter.ExecuteNonQuery();
            }
            using (var setVersion = connection.CreateCommand())
            {
                setVersion.Transaction = transaction;
                setVersion.CommandText = "PRAGMA user_version = 4;";
                setVersion.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        if (version < 5)
        {
            // v5：节目专属设置覆盖（稀疏 JSON，按 identity_key 存取）。
            using var transaction = connection.BeginTransaction();
            using (var create = connection.CreateCommand())
            {
                create.Transaction = transaction;
                create.CommandText = """
                    CREATE TABLE IF NOT EXISTS show_overrides (
                        identity_key TEXT PRIMARY KEY NOT NULL,
                        overrides_json TEXT NOT NULL,
                        updated_at INTEGER NOT NULL
                    );
                    """;
                create.ExecuteNonQuery();
            }
            using (var setVersion = connection.CreateCommand())
            {
                setVersion.Transaction = transaction;
                setVersion.CommandText = "PRAGMA user_version = 5;";
                setVersion.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        if (version < 6)
        {
            // v6：时间表观看计划与取消标记墓碑（用于后续跨设备同步）。
            using var transaction = connection.BeginTransaction();
            using (var create = connection.CreateCommand())
            {
                create.Transaction = transaction;
                create.CommandText = """
                    CREATE TABLE IF NOT EXISTS schedule_watches (
                        subject_id INTEGER PRIMARY KEY NOT NULL,
                        title TEXT NOT NULL,
                        air_weekday INTEGER NOT NULL DEFAULT 0,
                        anime_id INTEGER,
                        tmdb_id INTEGER,
                        watched_at INTEGER NOT NULL,
                        status TEXT NOT NULL,
                        sync_version INTEGER NOT NULL DEFAULT 0
                    );
                    CREATE INDEX IF NOT EXISTS ix_schedule_watches_weekday
                        ON schedule_watches(air_weekday, title COLLATE NOCASE);
                    CREATE TABLE IF NOT EXISTS schedule_watch_deletions (
                        subject_id INTEGER PRIMARY KEY NOT NULL,
                        deleted_at INTEGER NOT NULL,
                        sync_version INTEGER NOT NULL DEFAULT 0
                    );
                    """;
                create.ExecuteNonQuery();
            }
            using (var setVersion = connection.CreateCommand())
            {
                setVersion.Transaction = transaction;
                setVersion.CommandText = "PRAGMA user_version = 6;";
                setVersion.ExecuteNonQuery();
            }
            transaction.Commit();
            version = 6;
        }
        if (version < 7)
        {
            // v7：TMDB 在线刮削状态（独立手动锁定、补全时间与自动匹配失败退避时间）。
            using var transaction = connection.BeginTransaction();
            var hasLibraryShows = false;
            using (var check = connection.CreateCommand())
            {
                check.Transaction = transaction;
                check.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'library_shows' LIMIT 1;";
                hasLibraryShows = check.ExecuteScalar() is not null;
            }
            if (hasLibraryShows)
            {
                using var alter = connection.CreateCommand();
                alter.Transaction = transaction;
                alter.CommandText = """
                    ALTER TABLE library_shows ADD COLUMN tmdb_match_locked INTEGER NOT NULL DEFAULT 0;
                    ALTER TABLE library_shows ADD COLUMN tmdb_scraped_at INTEGER NOT NULL DEFAULT 0;
                    ALTER TABLE library_shows ADD COLUMN tmdb_auto_match_failed_at INTEGER NOT NULL DEFAULT 0;
                    """;
                alter.ExecuteNonQuery();
            }
            using (var setVersion = connection.CreateCommand())
            {
                setVersion.Transaction = transaction;
                setVersion.CommandText = "PRAGMA user_version = 7;";
                setVersion.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        if (version < 8)
        {
            using var transaction = connection.BeginTransaction();
            using var create = connection.CreateCommand();
            create.Transaction = transaction;
            create.CommandText = """
                CREATE TABLE library_roots (
                    id TEXT PRIMARY KEY NOT NULL,
                    source_id TEXT NOT NULL REFERENCES media_sources(id) ON DELETE CASCADE,
                    root_path TEXT NOT NULL,
                    UNIQUE (source_id, root_path)
                );
                CREATE TRIGGER remote_library_source_removed AFTER DELETE ON media_sources
                WHEN OLD.kind IN ('webdav', 'smb')
                BEGIN
                    DELETE FROM library_shows WHERE library_id = OLD.id AND source_kind = OLD.kind;
                END;
                CREATE TRIGGER remote_library_source_retargeted AFTER UPDATE OF address, username ON media_sources
                WHEN OLD.kind IN ('webdav', 'smb') AND (OLD.address <> NEW.address OR OLD.username <> NEW.username)
                BEGIN
                    DELETE FROM library_roots WHERE source_id = OLD.id;
                    DELETE FROM library_shows WHERE library_id = OLD.id AND source_kind = OLD.kind;
                    DELETE FROM show_overrides WHERE identity_key NOT IN (
                        SELECT 'tmdb:' || tmdb_id FROM library_shows WHERE tmdb_id IS NOT NULL
                        UNION ALL
                        SELECT 'show:' || library_id || ':' || show_path FROM library_shows
                    );
                END;
                """;
            create.ExecuteNonQuery();
            UpgradeLibraryRoots(connection, transaction, renameRemoteTable: false);
            transaction.Commit();
        }
        else if (version == 8)
        {
            using var transaction = connection.BeginTransaction();
            UpgradeLibraryRoots(connection, transaction, renameRemoteTable: true);
            transaction.Commit();
        }
        if (version < 10)
        {
            // v10：TMDB 单集在线剧照（独立于本地/源端集照列，按季记录最近成功查询时间）。
            using var transaction = connection.BeginTransaction();
            var hasSeasons = false;
            var hasEpisodes = false;
            using (var check = connection.CreateCommand())
            {
                check.Transaction = transaction;
                check.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'library_seasons' LIMIT 1;";
                hasSeasons = check.ExecuteScalar() is not null;
                check.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'library_episodes' LIMIT 1;";
                hasEpisodes = check.ExecuteScalar() is not null;
            }
            if (hasSeasons && !HasColumn(connection, transaction, "library_seasons", "tmdb_still_checked_at"))
            {
                using var alter = connection.CreateCommand();
                alter.Transaction = transaction;
                alter.CommandText = "ALTER TABLE library_seasons ADD COLUMN tmdb_still_checked_at INTEGER NOT NULL DEFAULT 0;";
                alter.ExecuteNonQuery();
            }
            if (hasEpisodes && !HasColumn(connection, transaction, "library_episodes", "tmdb_still_path"))
            {
                using var alter = connection.CreateCommand();
                alter.Transaction = transaction;
                alter.CommandText = "ALTER TABLE library_episodes ADD COLUMN tmdb_still_path TEXT;";
                alter.ExecuteNonQuery();
            }
            using (var setVersion = connection.CreateCommand())
            {
                setVersion.Transaction = transaction;
                setVersion.CommandText = "PRAGMA user_version = 10;";
                setVersion.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        if (version < 11)
        {
            // v11：屏蔽/删除的番剧路径，扫描与海报墙跳过，保留在屏蔽管理中可恢复。
            using var transaction = connection.BeginTransaction();
            using var create = connection.CreateCommand();
            create.Transaction = transaction;
            create.CommandText = """
                CREATE TABLE IF NOT EXISTS library_blocked (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    library_id TEXT NOT NULL,
                    show_path TEXT NOT NULL,
                    title TEXT NOT NULL,
                    tmdb_id INTEGER,
                    blocked_at INTEGER NOT NULL,
                    UNIQUE(library_id, show_path)
                );
                CREATE INDEX IF NOT EXISTS ix_library_blocked_library
                    ON library_blocked(library_id, blocked_at DESC);
                PRAGMA user_version = 11;
                """;
            create.ExecuteNonQuery();
            transaction.Commit();
        }
        if (version < 12)
        {
            // v12：Bangumi 季度关联覆盖（独立于扫描生命周期），用于手动关联/停止自动匹配并跨重扫保留。
            using var transaction = connection.BeginTransaction();
            using var create = connection.CreateCommand();
            create.Transaction = transaction;
            create.CommandText = """
                CREATE TABLE IF NOT EXISTS library_season_bangumi_links (
                    show_id TEXT NOT NULL REFERENCES library_shows(id) ON DELETE CASCADE,
                    season_number INTEGER NOT NULL,
                    subject_id INTEGER,
                    state TEXT NOT NULL,
                    source TEXT NOT NULL,
                    updated_at INTEGER NOT NULL,
                    PRIMARY KEY(show_id, season_number)
                );
                PRAGMA user_version = 12;
                """;
            create.ExecuteNonQuery();
            transaction.Commit();
        }
        static bool HasColumn(SqliteConnection connection, SqliteTransaction transaction, string table, string column)
        {
            using var check = connection.CreateCommand();
            check.Transaction = transaction;
            check.CommandText = $"SELECT 1 FROM pragma_table_info('{table}') WHERE name = @column LIMIT 1;";
            check.Parameters.AddWithValue("@column", column);
            return check.ExecuteScalar() is not null;
        }
        // 保留扫描时的来源凭据。旧库缺失的 NFO 身份不能从在线或手动匹配结果反推。
        using (var anchors = connection.CreateCommand())
        {
            anchors.CommandText = """
                CREATE TABLE IF NOT EXISTS library_scan_anchors (
                    show_id TEXT PRIMARY KEY NOT NULL REFERENCES library_shows(id) ON DELETE CASCADE,
                    root_id TEXT NOT NULL,
                    scanned_at INTEGER NOT NULL
                );
                CREATE TABLE IF NOT EXISTS library_scan_nfo (
                    show_id TEXT PRIMARY KEY NOT NULL REFERENCES library_shows(id) ON DELETE CASCADE,
                    scanned_at INTEGER NOT NULL,
                    tmdb_id INTEGER,
                    title TEXT NOT NULL,
                    year INTEGER
                );
                CREATE TABLE IF NOT EXISTS library_show_preferences (
                    show_id TEXT PRIMARY KEY NOT NULL REFERENCES library_shows(id) ON DELETE CASCADE,
                    hidden INTEGER NOT NULL DEFAULT 0,
                    favorite INTEGER NOT NULL DEFAULT 0
                );
                """;
            anchors.ExecuteNonQuery();
        }
        // 兼容现有库的附加索引。按媒体键定位最近番剧时避免锁内全表扫描，远程路径另做大小写精确校验。
        using var recentIndex = connection.CreateCommand();
        // 旧的时间表专用数据库可能没有剧集表，不能让选集索引阻断观看标记迁移。
        recentIndex.CommandText = "SELECT 1 FROM pragma_table_info('library_episodes') WHERE name = 'media_key' LIMIT 1;";
        if (recentIndex.ExecuteScalar() is null) return;
        recentIndex.CommandText = """
            CREATE INDEX IF NOT EXISTS ix_library_episodes_recent
            ON library_episodes(media_key COLLATE NOCASE);
            """;
        recentIndex.ExecuteNonQuery();
    }

    private static MediaSourceRecord ReadRecord(SqliteDataReader reader, MediaSourceKind kind) =>
        new(
            Id: reader.GetString(0),
            Kind: kind,
            DisplayName: reader.GetString(2),
            Address: reader.GetString(3),
            Username: reader.GetString(4),
            SecretProtected: reader.GetString(5),
            CreatedAt: reader.GetInt64(6),
            LastUsedAt: reader.GetInt64(7));

    private static WebDavInput ValidateWebDavInput(
        string displayName,
        string baseUrl,
        string username,
        string password,
        bool allowCleartext)
    {
        var rawName = displayName ?? string.Empty;
        if (ContainsControlChar(rawName))
        {
            throw new ArgumentException("连接名称包含非法字符", nameof(displayName));
        }
        var trimmedName = rawName.Trim();
        if (trimmedName.Length == 0)
        {
            throw new ArgumentException("连接名称不能为空", nameof(displayName));
        }
        if (trimmedName.Length > MaxWebDavDisplayNameChars)
        {
            throw new ArgumentException("连接名称过长", nameof(displayName));
        }
        var rawBaseUrl = (baseUrl ?? string.Empty).Trim();
        if (ContainsControlChar(baseUrl ?? string.Empty))
        {
            throw new ArgumentException("服务器地址包含非法字符", nameof(baseUrl));
        }
        if (rawBaseUrl.Length > MaxWebDavBaseUrlChars)
        {
            throw new ArgumentException("服务器地址过长", nameof(baseUrl));
        }
        var validation = WebDavUrlPolicy.ValidateWebDavBaseUrl(rawBaseUrl);
        if (!validation.IsValid)
        {
            throw new ArgumentException(validation.ErrorMessage ?? "WebDAV 服务器地址无效", nameof(baseUrl));
        }
        if (validation.RequiresCleartextConfirmation && !allowCleartext)
        {
            throw new ArgumentException("HTTP WebDAV 连接必须由用户明确确认明文传输风险", nameof(allowCleartext));
        }
        var rawUsername = username ?? string.Empty;
        if (ContainsControlChar(rawUsername))
        {
            throw new ArgumentException("用户名包含非法字符", nameof(username));
        }
        var trimmedUsername = rawUsername.Trim();
        if (trimmedUsername.Length > MaxWebDavUsernameChars)
        {
            throw new ArgumentException("用户名过长", nameof(username));
        }
        if (password.Length > MaxWebDavPasswordChars)
        {
            throw new ArgumentException("密码过长", nameof(password));
        }
        return new WebDavInput(
            DisplayName: trimmedName,
            BaseUrl: validation.NormalizedUrl!,
            Username: trimmedUsername);
    }

    private static bool ContainsControlChar(string value) => value.Any(char.IsControl);

    private static MediaSourceRecord? FindWebDavByAddressKeyLocked(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string addressKey)
    {
        using var find = connection.CreateCommand();
        find.Transaction = transaction;
        find.CommandText = """
            SELECT id, kind, display_name, address, username, secret_protected, created_at, last_used_at
            FROM media_sources
            WHERE kind = 'webdav' AND address_key = @key
            LIMIT 1;
            """;
        find.Parameters.AddWithValue("@key", addressKey);
        using var reader = find.ExecuteReader();
        return reader.Read() ? ReadRecord(reader, MediaSourceKind.WebDav) : null;
    }

    private static void EnsureExistingWebDavSecretReadable(MediaSourceRecord existing)
    {
        if (existing.SecretProtected.Length == 0) return;
        try
        {
            SecretVault.Unprotect(WebDavPasswordPurpose(existing.Id), existing.SecretProtected);
        }
        catch (SecretProtectionException)
        {
            throw new SecretProtectionException("已存在相同地址与用户名的 WebDAV 连接，但凭据已失效，请编辑并重新输入密码");
        }
    }

    private static string BuildWebDavAddressKey(string normalizedBaseUrl, string username) =>
        $"{normalizedBaseUrl.Length}:{normalizedBaseUrl}{username.Length}:{username}";

    private static string WebDavPasswordPurpose(string id) => $"webdav:{id}:password";

    private static string ResolveUpdatedWebDavSecret(
        string purpose,
        string existingSecret,
        WebDavSecretChange secretChange,
        string password)
    {
        switch (secretChange)
        {
            case WebDavSecretChange.Clear:
                return string.Empty;
            case WebDavSecretChange.KeepExisting:
                if (existingSecret.Length == 0) return string.Empty;
                try
                {
                    SecretVault.Unprotect(purpose, existingSecret);
                    return existingSecret;
                }
                catch (SecretProtectionException)
                {
                    throw new SecretProtectionException("WebDAV 凭据已失效，请重新输入密码");
                }
            case WebDavSecretChange.Replace:
                if (existingSecret.Length > 0)
                {
                    try
                    {
                        if (string.Equals(SecretVault.Unprotect(purpose, existingSecret), password, StringComparison.Ordinal))
                        {
                            return existingSecret;
                        }
                    }
                    catch (SecretProtectionException)
                    {
                        // 旧密文失效时直接按新密码重写。
                    }
                }
                return SecretVault.Protect(purpose, password);
            default:
                throw new ArgumentOutOfRangeException(nameof(secretChange));
        }
    }

    private sealed record WebDavInput(string DisplayName, string BaseUrl, string Username);

    private static string GetDisplayName(string normalizedPath)
    {
        var trimmed = normalizedPath.Length > 3
            ? normalizedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : normalizedPath;
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? normalizedPath : name;
    }

    private static string KindToDb(MediaSourceKind kind) => kind switch
    {
        MediaSourceKind.WebDav => "webdav",
        MediaSourceKind.Smb => "smb",
        MediaSourceKind.Ftp => "ftp",
        MediaSourceKind.Emby => "emby",
        MediaSourceKind.Jellyfin => "jellyfin",
        MediaSourceKind.Local => "local",
        MediaSourceKind.External => "external",
        _ => "unknown",
    };

    private static bool TryParseKind(string value, out MediaSourceKind kind)
    {
        switch (value)
        {
            case "webdav": kind = MediaSourceKind.WebDav; return true;
            case "smb": kind = MediaSourceKind.Smb; return true;
            case "ftp": kind = MediaSourceKind.Ftp; return true;
            case "emby": kind = MediaSourceKind.Emby; return true;
            case "jellyfin": kind = MediaSourceKind.Jellyfin; return true;
            case "local": kind = MediaSourceKind.Local; return true;
            case "external": kind = MediaSourceKind.External; return true;
            default: kind = default; return false;
        }
    }
}
