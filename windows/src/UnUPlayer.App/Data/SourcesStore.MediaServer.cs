using Microsoft.Data.Sqlite;
using UnUPlayer.App.Media;
using UnUPlayer.App.MediaServer;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Data;

public static partial class SourcesStore
{
    public static IReadOnlyList<MediaServerConnection> ListMediaServerConnections() => ReadMediaServerConnections(null);

    private static IReadOnlyList<MediaServerConnection> ReadMediaServerConnections(string? sourceId)
    {
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT s.id, s.kind, s.display_name, s.address, m.server_id, m.server_version,
                       m.user_id, s.username, s.secret_protected, m.device_id
                FROM media_sources s
                JOIN media_server_connections m ON m.source_id = s.id
                WHERE s.kind IN ('jellyfin', 'emby') AND (@source IS NULL OR s.id = @source)
                ORDER BY s.created_at ASC, s.display_name COLLATE NOCASE ASC;
                """;
            command.Parameters.AddWithValue("@source", (object?)sourceId ?? DBNull.Value);
            using var reader = command.ExecuteReader();
            var result = new List<MediaServerConnection>();
            while (reader.Read())
            {
                var id = reader.GetString(0);
                if (!TryParseKind(reader.GetString(1), out var kind) ||
                    (kind != MediaSourceKind.Jellyfin && kind != MediaSourceKind.Emby))
                {
                    AppLog.Warn("忽略媒体服务器表中类型无效的连接记录");
                    continue;
                }
                var vendor = kind == MediaSourceKind.Jellyfin ? MediaServerVendor.Jellyfin : MediaServerVendor.Emby;
                var secret = reader.GetString(8);
                var credentialUnavailable = false;
                var accessToken = string.Empty;
                if (string.IsNullOrEmpty(secret) || !SecretVault.IsProtected(secret))
                {
                    credentialUnavailable = true;
                }
                else
                {
                    try
                    {
                        accessToken = SecretVault.Unprotect(MediaServerTokenPurpose(id), secret);
                        if (string.IsNullOrEmpty(accessToken)) credentialUnavailable = true;
                    }
                    catch (SecretProtectionException)
                    {
                        credentialUnavailable = true;
                    }
                }
                result.Add(new MediaServerConnection(
                    id,
                    vendor,
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.GetString(6),
                    reader.GetString(7),
                    accessToken,
                    reader.GetString(9),
                    credentialUnavailable));
            }
            return result;
        }
    }

    public static MediaServerConnection? GetMediaServerConnection(string id) =>
        string.IsNullOrWhiteSpace(id)
            ? null
            : ReadMediaServerConnections(id).SingleOrDefault();

    public static void AddMediaServerConnection(MediaServerConnection connection, bool allowCleartext)
    {
        var normalized = ValidateMediaServerConnection(connection, allowCleartext);
        var secretProtected = SecretVault.Protect(
            MediaServerTokenPurpose(normalized.Id),
            normalized.AccessToken);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (Gate)
        {
            using var db = OpenReadyConnectionLocked();
            using var transaction = db.BeginTransaction();
            using (var exists = db.CreateCommand())
            {
                exists.Transaction = transaction;
                exists.CommandText = "SELECT 1 FROM media_sources WHERE id = @id LIMIT 1;";
                exists.Parameters.AddWithValue("@id", normalized.Id);
                if (exists.ExecuteScalar() is not null)
                {
                    throw new ArgumentException("媒体服务器连接 ID 已存在", nameof(connection));
                }
            }
            using (var insertSource = db.CreateCommand())
            {
                insertSource.Transaction = transaction;
                insertSource.CommandText = """
                    INSERT INTO media_sources
                        (id, kind, display_name, address, address_key, username, secret_protected, created_at, last_used_at)
                    VALUES
                        (@id, @kind, @name, @address, @key, @username, @secret, @created, @used);
                    """;
                insertSource.Parameters.AddWithValue("@id", normalized.Id);
                insertSource.Parameters.AddWithValue("@kind", KindToDb(normalized.Vendor.SourceKind()));
                insertSource.Parameters.AddWithValue("@name", normalized.Name);
                insertSource.Parameters.AddWithValue("@address", normalized.BaseUrl);
                insertSource.Parameters.AddWithValue("@key", normalized.Id);
                insertSource.Parameters.AddWithValue("@username", normalized.Username);
                insertSource.Parameters.AddWithValue("@secret", secretProtected);
                insertSource.Parameters.AddWithValue("@created", now);
                insertSource.Parameters.AddWithValue("@used", now);
                insertSource.ExecuteNonQuery();
            }
            using (var insertMeta = db.CreateCommand())
            {
                insertMeta.Transaction = transaction;
                insertMeta.CommandText = """
                    INSERT INTO media_server_connections
                        (source_id, server_id, server_version, user_id, device_id)
                    VALUES
                        (@source, @server, @version, @user, @device);
                    """;
                insertMeta.Parameters.AddWithValue("@source", normalized.Id);
                insertMeta.Parameters.AddWithValue("@server", normalized.ServerId);
                insertMeta.Parameters.AddWithValue("@version", (object?)normalized.ServerVersion ?? DBNull.Value);
                insertMeta.Parameters.AddWithValue("@user", normalized.UserId);
                insertMeta.Parameters.AddWithValue("@device", normalized.DeviceId);
                insertMeta.ExecuteNonQuery();
            }
            transaction.Commit();
        }
    }

    public static void UpdateMediaServerConnection(MediaServerConnection connection, bool allowCleartext)
    {
        var normalized = ValidateMediaServerConnection(connection, allowCleartext);
        var secretProtected = SecretVault.Protect(
            MediaServerTokenPurpose(normalized.Id),
            normalized.AccessToken);
        lock (Gate)
        {
            using var db = OpenReadyConnectionLocked();
            using var transaction = db.BeginTransaction();
            using (var updateSource = db.CreateCommand())
            {
                updateSource.Transaction = transaction;
                updateSource.CommandText = """
                    UPDATE media_sources
                    SET display_name = @name, address = @address, username = @username, secret_protected = @secret
                    WHERE id = @id AND kind IN ('jellyfin', 'emby');
                    """;
                updateSource.Parameters.AddWithValue("@id", normalized.Id);
                updateSource.Parameters.AddWithValue("@name", normalized.Name);
                updateSource.Parameters.AddWithValue("@address", normalized.BaseUrl);
                updateSource.Parameters.AddWithValue("@username", normalized.Username);
                updateSource.Parameters.AddWithValue("@secret", secretProtected);
                if (updateSource.ExecuteNonQuery() == 0)
                {
                    throw new ArgumentException("找不到要更新的媒体服务器连接", nameof(connection));
                }
            }
            using (var updateMeta = db.CreateCommand())
            {
                updateMeta.Transaction = transaction;
                updateMeta.CommandText = """
                    UPDATE media_server_connections
                    SET server_id = @server, server_version = @version, user_id = @user, device_id = @device
                    WHERE source_id = @source;
                    """;
                updateMeta.Parameters.AddWithValue("@source", normalized.Id);
                updateMeta.Parameters.AddWithValue("@server", normalized.ServerId);
                updateMeta.Parameters.AddWithValue("@version", (object?)normalized.ServerVersion ?? DBNull.Value);
                updateMeta.Parameters.AddWithValue("@user", normalized.UserId);
                updateMeta.Parameters.AddWithValue("@device", normalized.DeviceId);
                if (updateMeta.ExecuteNonQuery() == 0)
                {
                    throw new ArgumentException("找不到要更新的媒体服务器连接", nameof(connection));
                }
            }
            transaction.Commit();
        }
    }

    public static void RemoveMediaServerConnection(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("连接 ID 不能为空", nameof(id));
        lock (Gate)
        {
            using var db = OpenReadyConnectionLocked();
            using var command = db.CreateCommand();
            command.CommandText = "DELETE FROM media_sources WHERE id = @id AND kind IN ('jellyfin', 'emby');";
            command.Parameters.AddWithValue("@id", id);
            command.ExecuteNonQuery();
        }
    }

    private static MediaServerConnection ValidateMediaServerConnection(
        MediaServerConnection connection,
        bool allowCleartext)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var id = (connection.Id ?? string.Empty).Trim();
        var name = (connection.Name ?? string.Empty).Trim();
        var serverId = (connection.ServerId ?? string.Empty).Trim();
        var userId = (connection.UserId ?? string.Empty).Trim();
        var username = (connection.Username ?? string.Empty).Trim();
        var deviceId = (connection.DeviceId ?? string.Empty).Trim();
        var serverVersion = string.IsNullOrWhiteSpace(connection.ServerVersion)
            ? null
            : connection.ServerVersion.Trim();
        if (id.Length == 0 || id.Length > 128 || ContainsControlChar(id))
            throw new ArgumentException("连接 ID 无效", nameof(connection));
        if ((connection.BaseUrl ?? string.Empty).Length > 4096)
            throw new ArgumentException("媒体服务器地址过长", nameof(connection));
        if (name.Length == 0 || name.Length > MaxWebDavDisplayNameChars || ContainsControlChar(name))
            throw new ArgumentException("连接名称无效", nameof(connection));
        if (serverId.Length == 0 || serverId.Length > 256 || ContainsControlChar(serverId))
            throw new ArgumentException("服务器 ID 无效", nameof(connection));
        if (userId.Length == 0 || userId.Length > 256 || ContainsControlChar(userId))
            throw new ArgumentException("用户 ID 无效", nameof(connection));
        if (username.Length == 0 || username.Length > MaxWebDavUsernameChars || ContainsControlChar(username))
            throw new ArgumentException("用户名无效", nameof(connection));
        if (deviceId.Length == 0 || deviceId.Length > 256 || ContainsControlChar(deviceId))
            throw new ArgumentException("设备 ID 无效", nameof(connection));
        if (serverVersion is { Length: > 128 } || (serverVersion is not null && ContainsControlChar(serverVersion)))
            throw new ArgumentException("服务器版本无效", nameof(connection));
        if (string.IsNullOrEmpty(connection.AccessToken) ||
            connection.AccessToken.Length > MaxMediaServerTokenChars ||
            ContainsControlChar(connection.AccessToken) ||
            connection.AccessToken.Contains(','))
        {
            throw new ArgumentException("媒体服务器 token 无效", nameof(connection));
        }
        var validation = MediaServerUrlPolicy.ValidateBaseUrl(connection.BaseUrl, connection.Vendor);
        if (!validation.IsValid)
            throw new ArgumentException(validation.ErrorMessage ?? "媒体服务器地址无效", nameof(connection));
        if (validation.RequiresCleartextConfirmation && !allowCleartext)
            throw new ArgumentException("HTTP 媒体服务器必须经过用户明确授权", nameof(allowCleartext));
        return connection with
        {
            Id = id,
            Name = name,
            BaseUrl = validation.NormalizedApiBaseUrl!,
            ServerId = serverId,
            ServerVersion = serverVersion,
            UserId = userId,
            Username = username,
            DeviceId = deviceId,
            CredentialUnavailable = false,
        };
    }

    private static string MediaServerTokenPurpose(string id) => $"media-server:{id}:access-token";
}
