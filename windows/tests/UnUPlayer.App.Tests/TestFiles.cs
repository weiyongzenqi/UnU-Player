namespace UnUPlayer.App.Tests;

internal static class TestFiles
{
    public static string CreateDirectory(string prefix)
    {
        var anchor = new DirectoryInfo(AppContext.BaseDirectory);
        while (anchor is not null && !Directory.Exists(Path.Combine(anchor.FullName, "tools")))
        {
            anchor = anchor.Parent;
        }
        if (anchor is null)
        {
            // 找不到仓库 tools 目录时拒绝运行，避免回落到 AppContext.BaseDirectory 写 C 盘。
            throw new InvalidOperationException("测试必须在包含 tools 目录的仓库工作区内运行");
        }
        var baseRoot = Path.Combine(anchor.FullName, "tools", "tmp", "unu-tests");
        var path = Path.Combine(baseRoot, prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    public static void TryDeleteDirectory(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
            // 清理失败不影响断言结果。
        }
    }

    public static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 清理失败不影响断言结果。
        }
    }
}
