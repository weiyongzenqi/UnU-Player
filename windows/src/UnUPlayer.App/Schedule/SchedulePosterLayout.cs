namespace UnUPlayer.App.Schedule;

/// <summary>按可用宽度选择最接近主题目标的列数，减去卡片两侧各 5 像素间距后保持 2:3。</summary>
internal readonly record struct SchedulePosterLayout(int Columns, double Width, double Height)
{
    public static SchedulePosterLayout Measure(double availableWidth, string density)
    {
        var target = density switch { "compact" => 162, "relaxed" => 222, _ => 190 };
        var width = double.IsFinite(availableWidth) ? Math.Max(12, availableWidth - 18) : target;
        var columns = Math.Max(1, (int)Math.Round(width / target, MidpointRounding.AwayFromZero));
        var tileWidth = Math.Floor(width / columns);
        return new(columns, tileWidth, (tileWidth - 10) * 1.5 + 10);
    }
}
