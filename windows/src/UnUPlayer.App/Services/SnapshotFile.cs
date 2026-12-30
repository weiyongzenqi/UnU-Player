using System.Text;

namespace UnUPlayer.App.Services;

/// <summary>仅确认文件缺失时允许初始化。读取或解析失败时使用临时状态，保护原文件直到重新加载。</summary>
internal static class SnapshotFile
{
    private static readonly UTF8Encoding StrictUtf8 = new(true, true);

    public static T Load<T>(string path, string label, Func<string?, T> parse, out bool saveBlocked)
    {
        saveBlocked = false;
        try
        {
            string json;
            try
            {
                // File.Exists 会把访问失败误判成文件不存在。
                // 允许 UTF-8 前导码，但禁止自动探测替换严格解码器，避免坏字节被静默改写成替换字符。
                using var reader = new StreamReader(path, StrictUtf8, detectEncodingFromByteOrderMarks: false);
                json = reader.ReadToEnd();
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return parse(null);
            }
            return parse(json);
        }
        catch (Exception ex)
        {
            saveBlocked = true;
            AppLog.Warn($"读取{label}失败，本次仅在内存中更新，原文件保持不变: {ex.GetType().Name}");
            return parse(null);
        }
    }
}
