namespace UnUPlayer.App.Media;

/// <summary>本地路径规范化与根目录包含判断（Windows 路径大小写不敏感，统一去除多余尾部分隔符）。</summary>
public static class LocalPathUtil
{
    /// <summary>返回绝对路径；非盘符根目录去除尾部分隔符，盘符根保留 "X:\"。</summary>
    public static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("路径不能为空", nameof(path));
        }
        var full = Path.GetFullPath(path.Trim());
        if (full.Length > 3)
        {
            full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        return full;
    }

    /// <summary>判断绝对路径是否位于指定根目录内（含根目录本身）。</summary>
    public static bool IsWithinRoot(string rootPath, string fullPath)
    {
        var root = Normalize(rootPath);
        var candidate = Normalize(fullPath);
        if (candidate.Equals(root, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) || root.EndsWith(Path.AltDirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}
