using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace UnUPlayer.App.Services;

/// <summary>仅限离线验证。采集 UI 渲染回调间隔，不用容器数或视频合成帧率替代滚动测量。</summary>
internal static class ScrollSmoke
{
    internal static async Task MeasureAsync(GridView grid, string label)
    {
        if (!AppPaths.Options.SmokePackage && !AppPaths.Options.SmokeLibrary) return;
        await MeasurePassAsync(grid, label + "首次");
        await MeasurePassAsync(grid, label + "回看");
    }

    private static async Task MeasurePassAsync(GridView grid, string label)
    {
        if (FindScroller(grid) is not { } scroll || scroll.ScrollableHeight < 1 || scroll.ViewportHeight < 1)
            throw new InvalidOperationException($"{label}没有可测量的滚动区域");
        var origin = scroll.VerticalOffset;
        var distance = Math.Min(scroll.ScrollableHeight, 4 * scroll.ViewportHeight);
        var frames = new List<double>(384);
        var previous = -1d;
        var farthest = 0d;
        const double duration = 1600;
        var watch = Stopwatch.StartNew();
        void Render(object? sender, object args)
        {
            var now = watch.Elapsed.TotalMilliseconds;
            if (previous >= 0) frames.Add(now - previous);
            previous = now;
            farthest = Math.Max(farthest, scroll.VerticalOffset);
            var progress = Math.Min(now / duration, 1);
            scroll.ChangeView(null, distance * (1 - Math.Abs(2 * progress - 1)), null, true);
        }
        CompositionTarget.Rendering += Render;
        try { await Task.Delay((int)duration); }
        finally
        {
            CompositionTarget.Rendering -= Render;
            scroll.ChangeView(null, origin, null, true);
        }
        await Task.Delay(120);
        if (frames.Count < 2 || farthest <= 0)
        {
            AppLog.Warn($"{label}滚动采样不足，渲染间隔数 {frames.Count}，最远位移 {farthest:F0}");
            return;
        }
        frames.Sort();
        double Quantile(double q) => frames[(int)Math.Ceiling(frames.Count * q) - 1];
        using var process = Process.GetCurrentProcess();
        AppLog.Info($"{label}连续滚动 UI 渲染间隔，样本 {frames.Count}，最远位移 {farthest:F0}，" +
            $"P50 {Quantile(0.5):F1} ms，P95 {Quantile(0.95):F1} ms，最大 {frames[^1]:F1} ms，" +
            $"超过 33 ms 的间隔 {frames.Count(value => value > 33)}，进程专用内存 {process.PrivateMemorySize64 / 1048576d:F1} MiB");
    }

    private static ScrollViewer? FindScroller(DependencyObject root)
    {
        if (root is ScrollViewer scroll) return scroll;
        var children = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < children; i++)
            if (FindScroller(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        return null;
    }
}
