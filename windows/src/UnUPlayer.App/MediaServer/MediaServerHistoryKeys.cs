using System.Security.Cryptography;
using System.Text;
using UnUPlayer.App.Media;

namespace UnUPlayer.App.MediaServer;

/// <summary>可跨安装同步的媒体服务器历史定位；连接身份为 vendor/serverId/userId 的无凭据摘要。</summary>
public sealed record MediaServerHistoryKey(
    MediaSourceKind SourceKind,
    string? ConnectionId,
    string? StableConnectionKey,
    string ItemId);

public sealed record MediaServerConnectionIdentity(
    string Id,
    MediaServerVendor Vendor,
    string ServerId,
    string UserId,
    bool CredentialUnavailable = false);

public static class MediaServerHistoryKeys
{
    private const string StableKeyVersion = "v2";
    private const char IdentitySeparator = '\u001f';

    public static string ConnectionKey(MediaServerVendor vendor, string serverId, string userId)
    {
        if (string.IsNullOrWhiteSpace(serverId)) throw new ArgumentException("服务器 ID 不能为空", nameof(serverId));
        if (string.IsNullOrWhiteSpace(userId)) throw new ArgumentException("用户 ID 不能为空", nameof(userId));
        var material = string.Join(IdentitySeparator, vendor.ToString().ToUpperInvariant(), serverId, userId);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return Convert.ToBase64String(hash).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    public static string MediaKey(MediaServerVendor vendor, string serverId, string userId, string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId)) throw new ArgumentException("媒体 item ID 不能为空", nameof(itemId));
        if (itemId.Any(char.IsControl)) throw new ArgumentException("媒体 item ID 包含非法字符", nameof(itemId));
        var prefix = vendor switch
        {
            MediaServerVendor.Jellyfin => "jellyfin",
            MediaServerVendor.Emby => "emby",
            _ => throw new ArgumentOutOfRangeException(nameof(vendor)),
        };
        return $"{prefix}:{StableKeyVersion}:{ConnectionKey(vendor, serverId, userId)}:{itemId}";
    }

    public static MediaServerHistoryKey? Parse(string? mediaKey)
    {
        if (string.IsNullOrEmpty(mediaKey)) return null;
        MediaSourceKind sourceKind;
        if (mediaKey.StartsWith("jellyfin:", StringComparison.Ordinal))
        {
            sourceKind = MediaSourceKind.Jellyfin;
        }
        else if (mediaKey.StartsWith("emby:", StringComparison.Ordinal))
        {
            sourceKind = MediaSourceKind.Emby;
        }
        else
        {
            return null;
        }

        var payload = mediaKey[(mediaKey.IndexOf(':') + 1)..];
        var stablePrefix = StableKeyVersion + ":";
        if (payload.StartsWith(stablePrefix, StringComparison.Ordinal))
        {
            var stablePayload = payload[stablePrefix.Length..];
            var separator = stablePayload.IndexOf(':');
            if (separator <= 0 || separator == stablePayload.Length - 1) return null;
            var stableKey = stablePayload[..separator];
            var itemId = stablePayload[(separator + 1)..];
            if (!IsValidStableConnectionKey(stableKey) || itemId.Any(char.IsControl)) return null;
            return new MediaServerHistoryKey(
                SourceKind: sourceKind,
                ConnectionId: null,
                StableConnectionKey: stableKey,
                ItemId: itemId);
        }

        var legacySeparator = payload.IndexOf(':');
        if (legacySeparator <= 0 || legacySeparator == payload.Length - 1) return null;
        var legacyItemId = payload[(legacySeparator + 1)..];
        if (legacyItemId.Any(char.IsControl)) return null;
        return new MediaServerHistoryKey(
            SourceKind: sourceKind,
            ConnectionId: payload[..legacySeparator],
            StableConnectionKey: null,
            ItemId: legacyItemId);
    }

    private static bool IsValidStableConnectionKey(string value)
    {
        if (value.Length != 43) return false;
        foreach (var ch in value)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch != '-' && ch != '_') return false;
        }
        return true;
    }

    public static string? ResolveConnectionId(
        MediaServerHistoryKey key,
        IReadOnlyList<MediaServerConnectionIdentity> connections)
    {
        if (key.ConnectionId is not null)
        {
            return connections.FirstOrDefault(c =>
                c.Vendor.SourceKind() == key.SourceKind &&
                string.Equals(c.Id, key.ConnectionId, StringComparison.Ordinal))?.Id;
        }
        if (key.StableConnectionKey is null) return null;
        var matches = connections.Where(c =>
            c.Vendor.SourceKind() == key.SourceKind &&
            string.Equals(ConnectionKey(c.Vendor, c.ServerId, c.UserId), key.StableConnectionKey, StringComparison.Ordinal)).ToList();
        return matches.FirstOrDefault(c => !c.CredentialUnavailable)?.Id ?? matches.FirstOrDefault()?.Id;
    }
}
