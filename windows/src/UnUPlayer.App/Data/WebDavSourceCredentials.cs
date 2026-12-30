namespace UnUPlayer.App.Data;

/// <summary>更新 WebDAV 连接时对密码字段的显式操作，避免把空字符串误当作修改或清空。</summary>
public enum WebDavSecretChange
{
    /// <summary>保留既有密文；既有密文不可解密时要求重新输入密码。</summary>
    KeepExisting,
    /// <summary>替换为新密码（必须非空）；若与可解密的现有密码相同则复用原密文。</summary>
    Replace,
    /// <summary>清空密码，转为匿名连接。</summary>
    Clear,
}

/// <summary>WebDAV 连接及其解密后的明文密码；出现日志/调试输出时密码始终脱敏。</summary>
public sealed record WebDavSourceCredentials(
    MediaSourceRecord Record,
    string Password,
    bool CredentialUnavailable)
{
    public override string ToString() =>
        $"WebDavSourceCredentials(record={Record}, password=<redacted>, credentialUnavailable={CredentialUnavailable})";
}
