using UnUPlayer.App.Media;
using UnUPlayer.App.Smb;
using UnUPlayer.App.WebDav;

namespace UnUPlayer.App.Library;

/// <summary>库根、扫描目录和播放入口共用挂载内路径规范。WebDAV 路径保持原始转义。</summary>
internal static class RemoteLibraryPath
{
    public static string NormalizeRoot(MediaSourceKind kind, string path)
    {
        if (!IsValid(kind, path) || (kind == MediaSourceKind.WebDav && path.TrimEnd('/').Length >= 4096))
            throw new ArgumentException("远程库根必须是有效的挂载内目录");
        var trimmed = path.TrimEnd('/');
        return trimmed.Length == 0 ? "/" : kind == MediaSourceKind.WebDav ? trimmed + "/" : trimmed;
    }

    public static bool Contains(MediaSourceKind kind, string rootPath, string path)
    {
        if (!IsValid(kind, rootPath) || !IsValid(kind, path)) return false;
        var comparison = kind == MediaSourceKind.Smb ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var prefix = rootPath.TrimEnd('/');
        return path.Equals(prefix, comparison) || path.StartsWith(prefix + "/", comparison);
    }

    private static bool IsValid(MediaSourceKind kind, string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 4096 || !path.StartsWith('/') ||
            path.Contains("//", StringComparison.Ordinal) || path.Any(char.IsControl)) return false;
        if (kind == MediaSourceKind.Smb) return SmbPathPolicy.TryNormalizeMountPath(path, out _);
        if (kind != MediaSourceKind.WebDav) return false;
        try
        {
            if (!string.Equals(WebDavUrlPolicy.NormalizeWebDavPath(path), path, StringComparison.Ordinal)) return false;
            var decoded = Uri.UnescapeDataString(path);
            return !decoded.Any(char.IsControl) &&
                !decoded.Contains("%2f", StringComparison.OrdinalIgnoreCase) &&
                !decoded.Contains("%5c", StringComparison.OrdinalIgnoreCase) &&
                !decoded.Contains("%2e", StringComparison.OrdinalIgnoreCase);
        }
        catch (WebDavException) { return false; }
    }
}
