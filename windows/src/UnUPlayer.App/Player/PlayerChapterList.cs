using System.Globalization;
using System.Text;

namespace UnUPlayer.App.Player;

/// <summary>mpv chapter-list 中的章节摘要；Index 对应 mpv chapter 序号（从 0 开始）。</summary>
public sealed record PlayerChapterInfo(int Index, string Title, double StartSeconds)
{
    public string DisplayLabel
    {
        get
        {
            var prefix = $"章节 {Index + 1} · {PlayerChapterListParser.FormatTime(StartSeconds)}";
            return Title.Length == 0 ? prefix : $"{prefix} · {Title}";
        }
    }
}

/// <summary>把 MpvNodeReader 读取的 chapter-list 节点转换为章节列表并定位当前章节，纯逻辑便于单测。</summary>
public static class PlayerChapterListParser
{
    private const int MaxTitleLength = 120;

    public static List<PlayerChapterInfo> Parse(object? node)
    {
        var result = new List<PlayerChapterInfo>();
        if (node is not List<object?> items) return result;
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is not Dictionary<string, object?> map) continue;
            var time = GetDouble(map, "time");
            if (time is null || double.IsNaN(time.Value) || double.IsInfinity(time.Value) || time.Value < 0)
            {
                continue;
            }
            result.Add(new PlayerChapterInfo(i, SanitizeTitle(GetString(map, "title")), time.Value));
        }
        return result;
    }

    /// <summary>按播放位置定位所属章节在列表中的下标（不是 mpv 序号）；早于首章或列表为空返回 -1。</summary>
    public static int FindCurrentPosition(IReadOnlyList<PlayerChapterInfo> chapters, double positionSeconds)
    {
        if (chapters.Count == 0 || double.IsNaN(positionSeconds) || double.IsInfinity(positionSeconds)) return -1;
        var found = -1;
        for (var i = 0; i < chapters.Count; i++)
        {
            if (chapters[i].StartSeconds <= positionSeconds + 0.0001)
            {
                found = i;
            }
            else
            {
                break;
            }
        }
        return found;
    }

    internal static string FormatTime(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0) seconds = 0;
        var total = seconds >= int.MaxValue ? int.MaxValue : (int)seconds;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{total / 3600:00}:{total % 3600 / 60:00}:{total % 60:00}");
    }

    private static string GetString(Dictionary<string, object?> map, string key) =>
        map.TryGetValue(key, out var value) && value is string s ? s : string.Empty;

    private static double? GetDouble(Dictionary<string, object?> map, string key)
    {
        if (!map.TryGetValue(key, out var value)) return null;
        return value switch
        {
            long l => l,
            int i => i,
            double d => d,
            float f => f,
            _ => null,
        };
    }

    private static string SanitizeTitle(string raw)
    {
        if (raw.Length == 0) return string.Empty;
        var builder = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (!char.IsControl(ch)) builder.Append(ch);
        }
        var text = builder.ToString().Trim();
        if (text.Length <= MaxTitleLength) return text;
        var cut = MaxTitleLength;
        if (char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut].TrimEnd();
    }
}
