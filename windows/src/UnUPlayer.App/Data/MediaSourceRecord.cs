using UnUPlayer.App.Media;

namespace UnUPlayer.App.Data;

/// <summary>已保存的媒体来源配置记录；敏感字段只保存平台密文（当前本地来源为空）。</summary>
public sealed record MediaSourceRecord(
    string Id,
    MediaSourceKind Kind,
    string DisplayName,
    string Address,
    string Username = "",
    string SecretProtected = "",
    long CreatedAt = 0,
    long LastUsedAt = 0)
{
    public override string ToString() =>
        $"MediaSourceRecord(Id={Id}, Kind={Kind}, DisplayName={DisplayName}, Address={Address}, " +
        $"Username={Username}, SecretProtected=<redacted>, CreatedAt={CreatedAt}, LastUsedAt={LastUsedAt})";
}
