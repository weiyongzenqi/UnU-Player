using System.Text;

namespace UnUPlayer.App.Player;

/// <summary>构建 mpv sub-add 命令参数：清理标题/语言控制字符并限制长度，支持默认外部字幕选中。</summary>
public static class PlayerSubtitleCommand
{
    public const int MaxTitleLength = 120;
    public const int MaxLanguageLength = 32;

    public static string[] BuildAddArgs(
        string path,
        string? title = null,
        string? language = null,
        bool select = false)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("字幕路径不能为空", nameof(path));
        var safeTitle = Sanitize(title, MaxTitleLength);
        var safeLanguage = Sanitize(language, MaxLanguageLength);
        if (!select && safeTitle.Length == 0 && safeLanguage.Length == 0)
        {
            // 保持本地/外部手动添加字幕的既有行为。
            return ["sub-add", path];
        }
        var args = new List<string> { "sub-add", path, select ? "select" : "auto" };
        if (safeTitle.Length > 0 || safeLanguage.Length > 0)
        {
            args.Add(safeTitle.Length > 0 ? safeTitle : "外挂字幕");
            if (safeLanguage.Length > 0) args.Add(safeLanguage);
        }
        return args.ToArray();
    }

    internal static string Sanitize(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (!char.IsControl(ch)) builder.Append(ch);
        }
        var trimmed = builder.ToString().Trim();
        return trimmed.Length > maxLength ? trimmed[..maxLength] : trimmed;
    }
}
