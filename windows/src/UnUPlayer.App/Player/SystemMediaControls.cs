using System.Runtime.InteropServices;
using System.Text;
using UnUPlayer.App.Services;
using Windows.Foundation;
using Windows.Media;
using WinRT;

namespace UnUPlayer.App.Player;

/// <summary>系统媒体控制回传给播放器的命令。</summary>
public enum MediaControlCommand
{
    Play,
    Pause,
    Previous,
    Next,
}

/// <summary>系统媒体控制展示的播放状态。</summary>
public enum MediaControlPlaybackStatus
{
    Closed,
    Stopped,
    Playing,
    Paused,
}

/// <summary>播放器向系统媒体控制同步的状态快照。</summary>
public readonly record struct MediaControlSnapshot(
    bool HasMedia,
    string? Title,
    bool Ended,
    bool Paused,
    double PositionSeconds,
    double DurationSeconds,
    bool CanGoPrevious,
    bool CanGoNext);

/// <summary>归一化后的系统媒体控制时间线（秒）。</summary>
public readonly record struct MediaControlTimeline(double PositionSeconds, double DurationSeconds);

/// <summary>系统媒体控制的状态映射、标题清理、时间线与跳转边界纯逻辑策略。</summary>
public static class MediaControlPolicy
{
    public const int MaxTitleLength = 256;
    private const double MaxTimelineSeconds = 9_000_000_000d;
    private const string FallbackTitle = "UnU-Player";

    public static MediaControlPlaybackStatus ResolveStatus(MediaControlSnapshot snapshot)
    {
        if (!snapshot.HasMedia) return MediaControlPlaybackStatus.Closed;
        if (snapshot.Ended) return MediaControlPlaybackStatus.Stopped;
        return snapshot.Paused ? MediaControlPlaybackStatus.Paused : MediaControlPlaybackStatus.Playing;
    }

    public static MediaControlTimeline ResolveTimeline(double positionSeconds, double durationSeconds)
    {
        var duration = double.IsFinite(durationSeconds) && durationSeconds > 0
            ? Math.Min(durationSeconds, MaxTimelineSeconds)
            : 0;
        if (duration <= 0) return new MediaControlTimeline(0, 0);
        var position = double.IsFinite(positionSeconds)
            ? Math.Clamp(positionSeconds, 0, duration)
            : 0;
        return new MediaControlTimeline(position, duration);
    }

    /// <summary>按快照解析时间线：无媒体归零，已结束且时长有效时固定在片尾，避免迟到时间事件回退结束位置。</summary>
    public static MediaControlTimeline ResolveTimeline(MediaControlSnapshot snapshot)
    {
        if (!snapshot.HasMedia) return new MediaControlTimeline(0, 0);
        var timeline = ResolveTimeline(snapshot.PositionSeconds, snapshot.DurationSeconds);
        if (!snapshot.Ended || timeline.DurationSeconds <= 0) return timeline;
        return new MediaControlTimeline(timeline.DurationSeconds, timeline.DurationSeconds);
    }

    public static bool TryResolveSeekPosition(double requestedSeconds, double durationSeconds, out double seconds)
    {
        if (!double.IsFinite(requestedSeconds) || requestedSeconds < 0)
        {
            seconds = 0;
            return false;
        }
        var max = double.IsFinite(durationSeconds) && durationSeconds > 0
            ? Math.Min(durationSeconds, MaxTimelineSeconds)
            : MaxTimelineSeconds;
        seconds = Math.Clamp(requestedSeconds, 0, max);
        return true;
    }

    public static string NormalizeTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return FallbackTitle;
        var builder = new StringBuilder(Math.Min(title.Length, MaxTitleLength));
        var pendingSpace = false;
        for (var index = 0; index < title.Length && builder.Length < MaxTitleLength; index++)
        {
            var ch = title[index];
            if (char.IsWhiteSpace(ch))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }
            if (char.IsControl(ch)) continue;
            if (char.IsHighSurrogate(ch))
            {
                if (index + 1 >= title.Length || !char.IsLowSurrogate(title[index + 1])) continue;
                var required = (pendingSpace ? 1 : 0) + 2;
                if (builder.Length + required > MaxTitleLength) break;
                if (pendingSpace)
                {
                    builder.Append(' ');
                    pendingSpace = false;
                }
                builder.Append(ch);
                builder.Append(title[++index]);
                continue;
            }
            if (char.IsLowSurrogate(ch)) continue;
            var needed = (pendingSpace ? 1 : 0) + 1;
            if (builder.Length + needed > MaxTitleLength) break;
            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }
            builder.Append(ch);
        }
        var normalized = builder.ToString().TrimEnd();
        return normalized.Length == 0 ? FallbackTitle : normalized;
    }
}

/// <summary>
/// 通过 ISystemMediaTransportControlsInterop::GetForWindow 接入桌面窗口的系统媒体控制（SMTC）：
/// 标题/副标题/播放状态/时间线与播放、暂停、上一集、下一集、时间线跳转请求；
/// 使用原生 vtable 调用互操作工厂并通过 CsWinRT 投影访问 SMTC，失败仅记录一次告警并停用。
/// 必须在 UI/STA 线程创建、更新与释放；窗口关闭时释放并禁用。
/// </summary>
internal sealed class SystemMediaControls : IDisposable
{
    private const string ControlsClassName = "Windows.Media.SystemMediaTransportControls";
    private static readonly Guid IidInterop = new("ddb0472d-c911-4a1f-86d9-dc3d71a95f5a");
    private static readonly Guid IidControls = new("99fa3ff4-1742-42a6-902e-087d41f965ec");

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetForWindowDelegate(IntPtr self, IntPtr hwnd, ref Guid riid, out IntPtr result);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReleaseDelegate(IntPtr self);

    [DllImport("combase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WindowsCreateString(string sourceString, int length, out IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    private readonly IntPtr _hwnd;
    private SystemMediaTransportControls? _controls;
    private TypedEventHandler<SystemMediaTransportControls, SystemMediaTransportControlsButtonPressedEventArgs>? _buttonPressedHandler;
    private TypedEventHandler<SystemMediaTransportControls, PlaybackPositionChangeRequestedEventArgs>? _positionRequestedHandler;
    private MediaControlPlaybackStatus _appliedStatus = MediaControlPlaybackStatus.Closed;
    private string _appliedTitle = string.Empty;
    private bool _appliedCanGoPrevious;
    private bool _appliedCanGoNext;
    private long _appliedTimelinePositionKey;
    private long _appliedTimelineDurationKey;
    private bool _failureLogged;
    private bool _disposed;

    public event Action<MediaControlCommand>? ButtonPressed;

    public event Action<double>? PositionRequested;

    public SystemMediaControls(IntPtr hwnd)
    {
        _hwnd = hwnd;
        if (hwnd != IntPtr.Zero) Initialize();
    }

    public void Apply(MediaControlSnapshot snapshot)
    {
        if (_disposed || _controls is null) return;
        try
        {
            var status = MediaControlPolicy.ResolveStatus(snapshot);
            var enabled = status != MediaControlPlaybackStatus.Closed;
            var title = enabled ? MediaControlPolicy.NormalizeTitle(snapshot.Title) : string.Empty;
            var timeline = enabled
                ? MediaControlPolicy.ResolveTimeline(snapshot)
                : new MediaControlTimeline(0, 0);
            var positionKey = TimelinePositionKey(status, timeline.PositionSeconds);
            var durationKey = (long)Math.Round(timeline.DurationSeconds * 1000, MidpointRounding.AwayFromZero);
            if (status == _appliedStatus &&
                string.Equals(title, _appliedTitle, StringComparison.Ordinal) &&
                snapshot.CanGoPrevious == _appliedCanGoPrevious &&
                snapshot.CanGoNext == _appliedCanGoNext &&
                positionKey == _appliedTimelinePositionKey &&
                durationKey == _appliedTimelineDurationKey)
            {
                return;
            }
            ApplyCore(status, title, timeline, snapshot.CanGoPrevious, snapshot.CanGoNext, positionKey, durationKey);
        }
        catch (Exception ex)
        {
            Fail(ex.GetType().Name);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var controls = _controls;
        _controls = null;
        var buttonHandler = _buttonPressedHandler;
        var positionHandler = _positionRequestedHandler;
        _buttonPressedHandler = null;
        _positionRequestedHandler = null;
        if (controls is null) return;
        if (buttonHandler is not null)
        {
            TryCleanup(() => controls.ButtonPressed -= buttonHandler, "退订按钮事件");
        }
        if (positionHandler is not null)
        {
            TryCleanup(() => controls.PlaybackPositionChangeRequested -= positionHandler, "退订跳转事件");
        }
        TryCleanup(() => controls.IsEnabled = false, "禁用媒体控制");
        TryCleanup(() =>
        {
            controls.PlaybackStatus = MediaPlaybackStatus.Closed;
            controls.IsPlayEnabled = false;
            controls.IsPauseEnabled = false;
            controls.IsPreviousEnabled = false;
            controls.IsNextEnabled = false;
        }, "重置播放状态");
        TryCleanup(() =>
        {
            var updater = controls.DisplayUpdater;
            updater.ClearAll();
            updater.Update();
        }, "清空媒体信息");
    }

    private static void TryCleanup(Action action, string step)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"释放系统媒体控制失败（{step}）: {ex.GetType().Name}");
        }
    }

    private void Initialize()
    {
        var classId = IntPtr.Zero;
        var factory = IntPtr.Zero;
        try
        {
            var createHr = WindowsCreateString(ControlsClassName, ControlsClassName.Length, out classId);
            if (createHr < 0)
            {
                LogInitFailure($"WindowsCreateString=0x{createHr:X8}");
                return;
            }
            var interopIid = IidInterop;
            var activationHr = RoGetActivationFactory(classId, ref interopIid, out factory);
            if (activationHr < 0 || factory == IntPtr.Zero)
            {
                LogInitFailure($"RoGetActivationFactory=0x{activationHr:X8}");
                return;
            }
            var vtable = Marshal.ReadIntPtr(factory);
            if (vtable == IntPtr.Zero)
            {
                LogInitFailure("激活工厂虚表为空");
                return;
            }
            var getForWindow = Marshal.GetDelegateForFunctionPointer<GetForWindowDelegate>(
                Marshal.ReadIntPtr(vtable, 6 * IntPtr.Size));
            var controlsIid = IidControls;
            var windowHr = getForWindow(factory, _hwnd, ref controlsIid, out var controlsPointer);
            if (windowHr < 0 || controlsPointer == IntPtr.Zero)
            {
                LogInitFailure($"GetForWindow=0x{windowHr:X8}");
                return;
            }
            try
            {
                var controls = MarshalInspectable<SystemMediaTransportControls>.FromAbi(controlsPointer);
                if (controls is null)
                {
                    LogInitFailure("投影对象为空");
                    return;
                }
                controls.IsEnabled = false;
                var buttonHandler = new TypedEventHandler<SystemMediaTransportControls, SystemMediaTransportControlsButtonPressedEventArgs>(OnButtonPressed);
                var positionHandler = new TypedEventHandler<SystemMediaTransportControls, PlaybackPositionChangeRequestedEventArgs>(OnPlaybackPositionChangeRequested);
                try
                {
                    controls.ButtonPressed += buttonHandler;
                    controls.PlaybackPositionChangeRequested += positionHandler;
                }
                catch
                {
                    try
                    {
                        controls.ButtonPressed -= buttonHandler;
                        controls.PlaybackPositionChangeRequested -= positionHandler;
                    }
                    catch
                    {
                        // 初始化回滚卸载事件失败不影响后续释放原始接口。
                    }
                    throw;
                }
                _buttonPressedHandler = buttonHandler;
                _positionRequestedHandler = positionHandler;
                _controls = controls;
                AppLog.Info("系统媒体控制已初始化");
            }
            finally
            {
                MarshalInspectable<SystemMediaTransportControls>.DisposeAbi(controlsPointer);
            }
        }
        catch (Exception ex)
        {
            _controls = null;
            _buttonPressedHandler = null;
            _positionRequestedHandler = null;
            LogInitFailure(ex.GetType().Name);
        }
        finally
        {
            if (classId != IntPtr.Zero) WindowsDeleteString(classId);
            if (factory != IntPtr.Zero) ReleaseComPointer(factory);
        }
    }

    private void ApplyCore(
        MediaControlPlaybackStatus status,
        string title,
        MediaControlTimeline timeline,
        bool canGoPrevious,
        bool canGoNext,
        long positionKey,
        long durationKey)
    {
        var controls = _controls;
        if (controls is null) return;
        var enabled = status != MediaControlPlaybackStatus.Closed;
        if (!enabled)
        {
            if (_appliedStatus != MediaControlPlaybackStatus.Closed)
            {
                controls.IsEnabled = false;
                controls.PlaybackStatus = MediaPlaybackStatus.Closed;
                controls.IsPlayEnabled = false;
                controls.IsPauseEnabled = false;
                controls.IsPreviousEnabled = false;
                controls.IsNextEnabled = false;
                var updater = controls.DisplayUpdater;
                updater.ClearAll();
                updater.Update();
                _appliedTitle = string.Empty;
            }
            _appliedStatus = MediaControlPlaybackStatus.Closed;
            _appliedCanGoPrevious = false;
            _appliedCanGoNext = false;
            _appliedTimelinePositionKey = 0;
            _appliedTimelineDurationKey = 0;
            return;
        }

        controls.IsPlayEnabled = true;
        controls.IsPauseEnabled = status != MediaControlPlaybackStatus.Stopped;
        controls.IsPreviousEnabled = canGoPrevious;
        controls.IsNextEnabled = canGoNext;
        controls.IsStopEnabled = false;
        controls.PlaybackStatus = status switch
        {
            MediaControlPlaybackStatus.Paused => MediaPlaybackStatus.Paused,
            MediaControlPlaybackStatus.Stopped => MediaPlaybackStatus.Stopped,
            _ => MediaPlaybackStatus.Playing,
        };
        if (!string.Equals(_appliedTitle, title, StringComparison.Ordinal))
        {
            var updater = controls.DisplayUpdater;
            updater.Type = MediaPlaybackType.Video;
            updater.VideoProperties.Title = title;
            updater.VideoProperties.Subtitle = "UnU-Player";
            updater.Update();
            _appliedTitle = title;
        }
        var timelineProperties = new SystemMediaTransportControlsTimelineProperties
        {
            StartTime = TimeSpan.Zero,
            MinSeekTime = TimeSpan.Zero,
            Position = TimeSpan.FromSeconds(timeline.PositionSeconds),
            MaxSeekTime = TimeSpan.FromSeconds(timeline.DurationSeconds),
            EndTime = TimeSpan.FromSeconds(timeline.DurationSeconds),
        };
        controls.UpdateTimelineProperties(timelineProperties);
        if (_appliedStatus == MediaControlPlaybackStatus.Closed)
        {
            controls.IsEnabled = true;
        }
        _appliedStatus = status;
        _appliedCanGoPrevious = canGoPrevious;
        _appliedCanGoNext = canGoNext;
        _appliedTimelinePositionKey = positionKey;
        _appliedTimelineDurationKey = durationKey;
    }

    private void OnButtonPressed(
        SystemMediaTransportControls sender,
        SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        if (_disposed) return;
        var command = args.Button switch
        {
            SystemMediaTransportControlsButton.Play => (MediaControlCommand?)MediaControlCommand.Play,
            SystemMediaTransportControlsButton.Pause => MediaControlCommand.Pause,
            SystemMediaTransportControlsButton.Next => MediaControlCommand.Next,
            SystemMediaTransportControlsButton.Previous => MediaControlCommand.Previous,
            _ => null,
        };
        if (command is null) return;
        try
        {
            ButtonPressed?.Invoke(command.Value);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"处理系统媒体控制命令失败: {ex.GetType().Name}");
        }
    }

    private void OnPlaybackPositionChangeRequested(
        SystemMediaTransportControls sender,
        PlaybackPositionChangeRequestedEventArgs args)
    {
        if (_disposed) return;
        var seconds = args.RequestedPlaybackPosition.TotalSeconds;
        if (!double.IsFinite(seconds) || seconds < 0) return;
        try
        {
            PositionRequested?.Invoke(seconds);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"处理系统媒体控制跳转请求失败: {ex.GetType().Name}");
        }
    }

    private static long TimelinePositionKey(MediaControlPlaybackStatus status, double positionSeconds)
    {
        // 播放中按秒去重避免跟随 5Hz 进度事件频繁跨进程调用；暂停/结束时保留毫秒以反映 seek 与停止位置。
        if (status == MediaControlPlaybackStatus.Playing)
        {
            return (long)Math.Floor(positionSeconds);
        }
        return (long)Math.Round(positionSeconds * 1000, MidpointRounding.AwayFromZero);
    }

    private void Fail(string detail)
    {
        if (_failureLogged) return;
        _failureLogged = true;
        AppLog.Warn($"更新系统媒体控制失败，停用系统媒体控制: {detail}");
        Dispose();
    }

    private void LogInitFailure(string detail)
    {
        if (_failureLogged) return;
        _failureLogged = true;
        AppLog.Warn($"初始化系统媒体控制失败: {detail}");
    }

    private static void ReleaseComPointer(IntPtr pointer)
    {
        if (pointer == IntPtr.Zero) return;
        try
        {
            var vtable = Marshal.ReadIntPtr(pointer);
            if (vtable == IntPtr.Zero) return;
            var release = Marshal.GetDelegateForFunctionPointer<ReleaseDelegate>(
                Marshal.ReadIntPtr(vtable, 2 * IntPtr.Size));
            release(pointer);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"释放系统媒体控制互操作工厂失败: {ex.GetType().Name}");
        }
    }
}
