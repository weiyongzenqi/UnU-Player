using Microsoft.Data.Sqlite;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using UnUPlayer.App.Smb;

namespace UnUPlayer.App.Data;

public static partial class SourcesStore
{
    /// <summary>
    /// 新增 SMB 共享连接。同一规范化共享根与用户名的连接已存在时返回既有记录且不修改其配置/密码；
    /// 若既有记录密文已失效则抛出 SecretProtectionException 提示改用编辑重新输入密码。
    /// </summary>
    public static (MediaSourceRecord Record, bool Added) AddSmbSource(
        string displayName,
        string shareRoot,
        string username,
        string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        var input = ValidateSmbInput(displayName, shareRoot, username, password);
        var addressKey = BuildSmbAddressKey(input.ShareRoot, input.Username);
        lock (Gate)
        {
            using var connection = OpenReadyConnectionLocked();
            using var transaction = connection.BeginTransaction();
            try
            {
                var existing = FindSmbByAddressKeyLocked(connection, transaction, addressKey);
                if (existing is not null)
                {
                    EnsureExistingSmbSecretReadable(existing);
                    return (existing, false);
                }

                var id = Guid.NewGuid().ToString("N");
                var secretProtected = input.Password.Length == 0
                    ? string.Empty
                    : SecretVault.Protect(SmbPasswordPurpose(id), input.Password);
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var record = new MediaSourceRecord(
                    Id: id,
                    Kind: MediaSourceKind.Smb,
                    DisplayName: input.DisplayName,
                    Address: input.ShareRoot,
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
                var existing = FindSmbByAddressKeyLocked(connection, null, addressKey);
                if (existing is not null)
                {
                    EnsureExistingSmbSecretReadable(existing);
                    return (existing, false);
                }
                throw;
            }
        }
    }

    /// <summary>读取 SMB 连接及明文密码；记录读取与解密在同一临界区内完成。</summary>
    public static SmbSourceCredentials? GetSmbSourceCredentials(string id)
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
                    kind != MediaSourceKind.Smb)
                {
                    return null;
                }
                record = ReadRecord(reader, kind);
            }
            if (record.SecretProtected.Length == 0)
            {
                return new SmbSourceCredentials(record, string.Empty, CredentialUnavailable: false);
            }
            try
            {
                var password = SecretVault.Unprotect(SmbPasswordPurpose(record.Id), record.SecretProtected);
                return new SmbSourceCredentials(record, password, CredentialUnavailable: false);
            }
            catch (SecretProtectionException)
            {
                AppLog.Warn($"SMB 来源凭据无法解密，需要重新输入密码（id={record.Id}）");
                return new SmbSourceCredentials(record, string.Empty, CredentialUnavailable: true);
            }
        }
    }

    /// <summary>
    /// 更新 SMB 连接。参数校验优先于存在性检查；有效参数下连接不存在或类型不是 SMB 时返回 null。
    /// </summary>
    public static MediaSourceRecord? UpdateSmbSource(
        string id,
        string displayName,
        string shareRoot,
        string username,
        SmbSecretChange secretChange,
        string password = "")
    {
        ArgumentNullException.ThrowIfNull(password);
        if (secretChange == SmbSecretChange.Replace && password.Length == 0)
        {
            throw new ArgumentException("新密码不能为空；如需清空密码请使用 Clear", nameof(password));
        }
        if (secretChange != SmbSecretChange.Replace && password.Length > 0)
        {
            throw new ArgumentException("仅 Replace 操作可以传入新密码", nameof(password));
        }
        var input = ValidateSmbInput(displayName, shareRoot, username, password);
        if (string.IsNullOrWhiteSpace(id)) return null;
        var addressKey = BuildSmbAddressKey(input.ShareRoot, input.Username);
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
                        kind == MediaSourceKind.Smb)
                    {
                        existing = ReadRecord(reader, kind);
                    }
                }
                if (existing is null) return null;

                var conflict = FindSmbByAddressKeyLocked(connection, transaction, addressKey);
                if (conflict is not null && !string.Equals(conflict.Id, id, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("已存在相同共享地址与用户名的 SMB 连接");
                }

                var purpose = SmbPasswordPurpose(id);
                var secretProtected = ResolveUpdatedSmbSecret(purpose, existing.SecretProtected, secretChange, password);
                using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE media_sources
                    SET display_name = @name, address = @address, address_key = @key,
                        username = @username, secret_protected = @secret
                    WHERE id = @id AND kind = 'smb';
                    """;
                update.Parameters.AddWithValue("@name", input.DisplayName);
                update.Parameters.AddWithValue("@address", input.ShareRoot);
                update.Parameters.AddWithValue("@key", addressKey);
                update.Parameters.AddWithValue("@username", input.Username);
                update.Parameters.AddWithValue("@secret", secretProtected);
                update.Parameters.AddWithValue("@id", id);
                if (update.ExecuteNonQuery() == 0) return null;
                transaction.Commit();
                return existing with
                {
                    DisplayName = input.DisplayName,
                    Address = input.ShareRoot,
                    Username = input.Username,
                    SecretProtected = secretProtected,
                };
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                throw new InvalidOperationException("已存在相同共享地址与用户名的 SMB 连接", ex);
            }
        }
    }

    private static SmbInput ValidateSmbInput(
        string displayName,
        string shareRoot,
        string username,
        string password)
    {
        var nameError = SmbPathPolicy.ValidateDisplayName(displayName, out var name);
        if (nameError is not null) throw new ArgumentException(nameError, nameof(displayName));
        var rootValidation = SmbPathPolicy.ValidateShareRoot(shareRoot);
        if (!rootValidation.IsValid)
        {
            throw new ArgumentException(rootValidation.ErrorMessage ?? "共享地址无效", nameof(shareRoot));
        }
        var usernameError = SmbPathPolicy.ValidateUsername(username, out var normalizedUsername);
        if (usernameError is not null) throw new ArgumentException(usernameError, nameof(username));
        var passwordError = SmbPathPolicy.ValidatePassword(password, out var normalizedPassword);
        if (passwordError is not null) throw new ArgumentException(passwordError, nameof(password));
        return new SmbInput(name, rootValidation.NormalizedRoot!, normalizedUsername, normalizedPassword);
    }

    private static MediaSourceRecord? FindSmbByAddressKeyLocked(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string addressKey)
    {
        using var find = connection.CreateCommand();
        find.Transaction = transaction;
        find.CommandText = """
            SELECT id, kind, display_name, address, username, secret_protected, created_at, last_used_at
            FROM media_sources
            WHERE kind = 'smb' AND address_key = @key
            LIMIT 1;
            """;
        find.Parameters.AddWithValue("@key", addressKey);
        using var reader = find.ExecuteReader();
        return reader.Read() ? ReadRecord(reader, MediaSourceKind.Smb) : null;
    }

    private static void EnsureExistingSmbSecretReadable(MediaSourceRecord existing)
    {
        if (existing.SecretProtected.Length == 0) return;
        try
        {
            SecretVault.Unprotect(SmbPasswordPurpose(existing.Id), existing.SecretProtected);
        }
        catch (SecretProtectionException)
        {
            throw new SecretProtectionException("已存在相同共享地址与用户名的 SMB 连接，但凭据已失效，请编辑并重新输入密码");
        }
    }

    private static string BuildSmbAddressKey(string normalizedShareRoot, string username)
    {
        var root = normalizedShareRoot.ToLowerInvariant();
        var user = username.ToLowerInvariant();
        return $"{root.Length}:{root}{user.Length}:{user}";
    }

    private static string SmbPasswordPurpose(string id) => $"smb:{id}:password";

    private static string ResolveUpdatedSmbSecret(
        string purpose,
        string existingSecret,
        SmbSecretChange secretChange,
        string password)
    {
        switch (secretChange)
        {
            case SmbSecretChange.Clear:
                return string.Empty;
            case SmbSecretChange.KeepExisting:
                if (existingSecret.Length == 0) return string.Empty;
                try
                {
                    SecretVault.Unprotect(purpose, existingSecret);
                    return existingSecret;
                }
                catch (SecretProtectionException)
                {
                    throw new SecretProtectionException("SMB 凭据已失效，请重新输入密码");
                }
            case SmbSecretChange.Replace:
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

    private sealed record SmbInput(
        string DisplayName,
        string ShareRoot,
        string Username,
        string Password);
}
