using UnUPlayer.App.Smb;

namespace UnUPlayer.App.Media;

/// <summary>播放记录 media_key 生成契约，与 Android 侧公式保持一致。</summary>
public static class MediaKeys
{
    public static string WebDav(string connectionId, string path) => $"webdav:{connectionId}:{path}";

    /// <summary>构造可被 TryParseWebDav 完整还原的 key：连接 Id 不含冒号/控制字符且路径以 / 开头。</summary>
    public static bool TryCreateWebDav(string? connectionId, string? path, out string mediaKey)
    {
        mediaKey = string.Empty;
        var id = (connectionId ?? string.Empty).Trim();
        var normalizedPath = path ?? string.Empty;
        if (id.Length == 0 || id.Length > 128 || id.Any(char.IsControl) || id.Contains(':'))
        {
            return false;
        }
        if (!normalizedPath.StartsWith('/') || normalizedPath.Length > 4096 ||
            normalizedPath.Any(char.IsControl))
        {
            return false;
        }
        mediaKey = WebDav(id, normalizedPath);
        return true;
    }

    /// <summary>解析 WebDAV media_key；连接 Id 不含冒号，后续部分整体作为挂载相对路径。</summary>
    public static bool TryParseWebDav(string? mediaKey, out string connectionId, out string path)
    {
        connectionId = string.Empty;
        path = string.Empty;
        const string prefix = "webdav:";
        if (string.IsNullOrEmpty(mediaKey) ||
            !mediaKey.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }
        var rest = mediaKey[prefix.Length..];
        var separator = rest.IndexOf(':');
        if (separator <= 0) return false;
        connectionId = rest[..separator];
        path = rest[(separator + 1)..];
        if (connectionId.Length == 0 || connectionId.Length > 128 ||
            connectionId.Any(char.IsControl) ||
            !path.StartsWith('/') || path.Length > 4096 || path.Any(char.IsControl))
        {
            connectionId = string.Empty;
            path = string.Empty;
            return false;
        }
        return true;
    }

    public static string Smb(string connectionId, string path) => $"smb:{connectionId}:{path}";

    /// <summary>解析 SMB media_key；连接 Id 不含冒号，后续部分为共享内以 / 开头的挂载路径。</summary>
    public static bool TryParseSmb(string? mediaKey, out string connectionId, out string path)
    {
        connectionId = string.Empty;
        path = string.Empty;
        const string prefix = "smb:";
        if (string.IsNullOrEmpty(mediaKey) ||
            !mediaKey.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }
        var rest = mediaKey[prefix.Length..];
        var separator = rest.IndexOf(':');
        if (separator <= 0) return false;
        connectionId = rest[..separator];
        path = rest[(separator + 1)..];
        if (connectionId.Length == 0 || connectionId.Length > 128 || connectionId.Any(char.IsControl))
        {
            connectionId = string.Empty;
            path = string.Empty;
            return false;
        }
        if (!path.StartsWith('/') ||
            !SmbPathPolicy.TryNormalizeMountPath(path, out var normalized) ||
            !string.Equals(normalized, path, StringComparison.Ordinal))
        {
            connectionId = string.Empty;
            path = string.Empty;
            return false;
        }
        return true;
    }

    public static string Local(string path) => "local:" + LocalPathUtil.Normalize(path);
}
