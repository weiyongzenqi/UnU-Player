using System.Globalization;

namespace UnUPlayer.App.Danmaku;

internal static class ManualMatchLabels
{
    // 放送日期按来源的日历日显示，不因本机时区再跨日。
    internal static string Day(string value) =>
        (value.Length == 10 || value.Length > 10 && value[10] is 'T' or ' ') &&
        DateOnly.TryParseExact(value.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out _) ? value[..10] : string.Empty;

    internal static string Episode(string number, string title, string airDate, long id)
    {
        var label = title;
        if (number.Length > 0)
        {
            var prefix = $"第 {number} 话";
            var compact = title.Replace(" ", "", StringComparison.Ordinal);
            var hasNumber = new[] { "话", "話", "集" }.Any(unit =>
                compact.StartsWith($"第{number}{unit}", StringComparison.Ordinal));
            if (!hasNumber) label = title.Length == 0 ? prefix : $"{prefix}  {title}";
        }
        if (label.Length == 0) label = $"条目 {id}";
        var day = Day(airDate);
        return day.Length == 0 ? label : $"{label}    ·    {day}";
    }
}
