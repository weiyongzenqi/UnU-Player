using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace UnUPlayer.App.Services;

internal readonly record struct WindowBounds(int X, int Y, int Width, int Height)
{
    public bool IsValid => Width > 0 && Height > 0;

    public RectInt32 ToRectInt32() => new(X, Y, Width, Height);
}

/// <summary>
/// 按显示器工作区恢复窗口位置与大小；无历史记录时在首选屏幕居中。
/// 保存物理像素矩形，跨不同缩放比例显示器迁移时暂不做 DIP 换算。
/// </summary>
internal static class WindowPlacementPolicy
{
    private const int MaxCoordinate = 1_000_000;

    public static WindowBounds Resolve(
        WindowSettings? saved,
        int defaultWidth,
        int defaultHeight,
        IReadOnlyList<WindowBounds> workAreas,
        WindowBounds primaryWorkArea,
        int minWidth,
        int minHeight)
    {
        var areas = new List<WindowBounds>();
        foreach (var area in workAreas)
        {
            if (area.IsValid && !areas.Contains(area)) areas.Add(area);
        }
        var primary = primaryWorkArea.IsValid ? primaryWorkArea : areas.FirstOrDefault();
        if (!primary.IsValid)
        {
            primary = new WindowBounds(
                0,
                0,
                Math.Max(1, defaultWidth > 0 ? defaultWidth : 1280),
                Math.Max(1, defaultHeight > 0 ? defaultHeight : 800));
            areas.Add(primary);
        }

        if (saved is { HasPosition: true })
        {
            var width = saved.Width > 0 ? saved.Width : defaultWidth;
            var height = saved.Height > 0 ? saved.Height : defaultHeight;
            var raw = new WindowBounds(
                Math.Clamp(saved.X, -MaxCoordinate, MaxCoordinate),
                Math.Clamp(saved.Y, -MaxCoordinate, MaxCoordinate),
                Math.Clamp(width, 1, MaxCoordinate),
                Math.Clamp(height, 1, MaxCoordinate));
            var target = ChooseTarget(raw, areas, primary);
            return Fit(raw.X, raw.Y, raw.Width, raw.Height, target, minWidth, minHeight, center: false);
        }

        var defaultWidthClamped = Math.Clamp(defaultWidth > 0 ? defaultWidth : 1280, 1, MaxCoordinate);
        var defaultHeightClamped = Math.Clamp(defaultHeight > 0 ? defaultHeight : 800, 1, MaxCoordinate);
        return Fit(0, 0, defaultWidthClamped, defaultHeightClamped, primary, minWidth, minHeight, center: true);
    }

    private static WindowBounds ChooseTarget(WindowBounds saved, List<WindowBounds> areas, WindowBounds primary)
    {
        WindowBounds? best = null;
        long bestScore = 0;
        foreach (var area in areas)
        {
            var score = IntersectionArea(saved, area);
            if (score <= 0) continue;
            if (score > bestScore || (score == bestScore && area == primary))
            {
                best = area;
                bestScore = score;
            }
        }
        return best ?? primary;
    }

    private static WindowBounds Fit(
        int x,
        int y,
        int width,
        int height,
        WindowBounds area,
        int minWidth,
        int minHeight,
        bool center)
    {
        var effectiveMinWidth = Math.Clamp(minWidth, 1, area.Width);
        var effectiveMinHeight = Math.Clamp(minHeight, 1, area.Height);
        var fittedWidth = Math.Clamp(width, effectiveMinWidth, area.Width);
        var fittedHeight = Math.Clamp(height, effectiveMinHeight, area.Height);
        int fittedX;
        int fittedY;
        if (center)
        {
            fittedX = area.X + (area.Width - fittedWidth) / 2;
            fittedY = area.Y + (area.Height - fittedHeight) / 2;
        }
        else
        {
            fittedX = Math.Clamp(x, area.X, area.X + area.Width - fittedWidth);
            fittedY = Math.Clamp(y, area.Y, area.Y + area.Height - fittedHeight);
        }
        return new WindowBounds(fittedX, fittedY, fittedWidth, fittedHeight);
    }

    private static long IntersectionArea(WindowBounds a, WindowBounds b)
    {
        var left = Math.Max(a.X, b.X);
        var top = Math.Max(a.Y, b.Y);
        var right = Math.Min((long)a.X + a.Width, (long)b.X + b.Width);
        var bottom = Math.Min((long)a.Y + a.Height, (long)b.Y + b.Height);
        if (right <= left || bottom <= top) return 0;
        return (right - left) * (bottom - top);
    }
}

internal static class WindowPlacement
{
    public static (List<WindowBounds> WorkAreas, WindowBounds Primary) ReadWorkAreas()
    {
        var areas = new List<WindowBounds>();
        WindowBounds primary = default;
        try
        {
            var infoSize = Marshal.SizeOf<NativeMethods.MONITORINFO>();
            NativeMethods.MonitorEnumProc callback = (monitor, _, _, _) =>
            {
                var info = new NativeMethods.MONITORINFO { cbSize = infoSize };
                if (!NativeMethods.GetMonitorInfoW(monitor, ref info)) return true;
                var bounds = FromRect(info.rcWork);
                if (!bounds.IsValid) return true;
                if ((info.dwFlags & NativeMethods.MONITORINFOF_PRIMARY) != 0) primary = bounds;
                if (!areas.Contains(bounds)) areas.Add(bounds);
                return true;
            };
            if (!NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero))
            {
                AppLog.Warn($"枚举显示器工作区失败: {Marshal.GetLastWin32Error()}");
            }
            GC.KeepAlive(callback);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"读取显示器工作区失败: {ex.Message}");
        }
        if (areas.Count == 0 &&
            NativeMethods.SystemParametersInfoW(
                NativeMethods.SPI_GETWORKAREA, 0, out var workArea, 0))
        {
            primary = FromRect(workArea);
            if (primary.IsValid) areas.Add(primary);
        }
        if (areas.Count == 0)
        {
            var width = Math.Max(640, NativeMethods.GetSystemMetrics(0));
            var height = Math.Max(480, NativeMethods.GetSystemMetrics(1));
            primary = new WindowBounds(0, 0, width, height);
            areas.Add(primary);
        }
        if (!primary.IsValid) primary = areas[0];
        return (areas, primary);
    }

    private static WindowBounds FromRect(NativeMethods.RECT rect) =>
        new(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
}

/// <summary>跟踪窗口普通状态矩形与最大化标记，避免最大化/最小化/全屏尺寸污染恢复状态。</summary>
internal sealed class WindowPlacementState
{
    private readonly WindowSettings _settings;
    private WindowBounds _normalBounds;
    private bool _maximized;
    private bool _startupMaximized;

    public WindowPlacementState(WindowSettings settings, WindowBounds normalBounds)
    {
        _settings = settings;
        _normalBounds = normalBounds;
        _startupMaximized = settings.HasPosition && settings.Maximized;
        SyncSettings();
    }

    public bool StartupMaximized => _startupMaximized;

    public void CompleteStartupMaximize(bool maximized)
    {
        _startupMaximized = false;
        _maximized = maximized;
        SyncSettings();
    }

    public void ObserveMaximized()
    {
        if (_startupMaximized || _maximized) return;
        _maximized = true;
        SyncSettings();
    }

    public void ObserveRestored(WindowBounds bounds)
    {
        if (_startupMaximized) return;
        if (bounds == _normalBounds && !_maximized) return;
        _normalBounds = bounds;
        _maximized = false;
        SyncSettings();
    }

    public void SyncSettings()
    {
        _settings.X = _normalBounds.X;
        _settings.Y = _normalBounds.Y;
        _settings.Width = _normalBounds.Width;
        _settings.Height = _normalBounds.Height;
        _settings.HasPosition = true;
        _settings.Maximized = _maximized || _startupMaximized;
    }
}

/// <summary>
/// 跟踪窗口的普通状态位置与大小，避免最大化/全屏/最小化尺寸污染下次恢复；
/// 只有退出、隐藏或关闭时才请求写盘，移动与缩放期间仅更新内存快照。
/// </summary>
internal sealed class WindowPlacementController : IDisposable
{
    private readonly AppWindow _window;
    private readonly Func<bool>? _isFullscreen;
    private readonly WindowPlacementState _state;
    private bool _applying;
    private bool _disposed;

    public WindowPlacementController(
        AppWindow window,
        WindowSettings settings,
        int defaultWidth,
        int defaultHeight,
        int minWidth,
        int minHeight,
        Func<bool>? isFullscreen = null)
    {
        _window = window;
        _isFullscreen = isFullscreen;
        var (areas, primary) = WindowPlacement.ReadWorkAreas();
        var normalBounds = WindowPlacementPolicy.Resolve(
            settings, defaultWidth, defaultHeight, areas, primary, minWidth, minHeight);
        _applying = true;
        try
        {
            _window.MoveAndResize(normalBounds.ToRectInt32());
        }
        catch (Exception ex)
        {
            AppLog.Warn($"恢复窗口位置与大小失败: {ex.Message}");
        }
        finally
        {
            _applying = false;
        }
        _state = new WindowPlacementState(settings, normalBounds);
        _window.Changed += OnWindowChanged;
    }

    /// <summary>窗口真正激活后再应用最大化，避免延迟构建主界面时提前显示空白窗口。</summary>
    public void ApplyStartupMaximize()
    {
        if (_disposed || !_state.StartupMaximized) return;
        var maximized = false;
        if (_window.Presenter is OverlappedPresenter presenter)
        {
            _applying = true;
            try
            {
                if (presenter.State != OverlappedPresenterState.Maximized) presenter.Maximize();
                maximized = true;
            }
            catch (Exception ex)
            {
                maximized = presenter.State == OverlappedPresenterState.Maximized;
                AppLog.Warn($"恢复窗口最大化状态失败: {ex.Message}");
            }
            finally
            {
                _applying = false;
            }
        }
        _state.CompleteStartupMaximize(maximized);
    }

    public void CaptureNow()
    {
        if (_disposed) return;
        SyncFromWindowSafely();
        _state.SyncSettings();
    }

    private void OnWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_disposed || _applying || _state.StartupMaximized) return;
        if (!args.DidPositionChange && !args.DidSizeChange && !args.DidPresenterChange && !args.DidVisibilityChange)
            return;
        SyncFromWindowSafely();
    }

    private void SyncFromWindowSafely()
    {
        try
        {
            SyncFromWindow();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"读取窗口位置失败: {ex.Message}");
        }
    }

    private void SyncFromWindow()
    {
        if (_state.StartupMaximized) return;
        if (_isFullscreen?.Invoke() == true) return;
        if (_window.Presenter is not OverlappedPresenter presenter) return;
        if (presenter.Kind == AppWindowPresenterKind.FullScreen) return;
        switch (presenter.State)
        {
            case OverlappedPresenterState.Minimized:
                return;
            case OverlappedPresenterState.Maximized:
                _state.ObserveMaximized();
                return;
            default:
                var size = _window.Size;
                if (size.Width <= 0 || size.Height <= 0) return;
                var position = _window.Position;
                _state.ObserveRestored(new WindowBounds(position.X, position.Y, size.Width, size.Height));
                return;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _window.Changed -= OnWindowChanged;
    }
}
