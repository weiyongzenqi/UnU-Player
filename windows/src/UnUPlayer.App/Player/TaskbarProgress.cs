using System.Runtime.InteropServices;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Player;

public enum TaskbarProgressState
{
    NoProgress = 0,
    Normal = 2,
    Paused = 8,
}

/// <summary>任务栏进度快照：NoProgress 时 Completed/Total 为 0，其余 Completed 范围 0..Scale。</summary>
public readonly record struct TaskbarProgressSnapshot(TaskbarProgressState State, ulong Completed, ulong Total);

/// <summary>播放位置/暂停/结束状态到任务栏进度快照的纯逻辑映射。</summary>
public static class TaskbarProgressPolicy
{
    public const ulong Scale = 1000;

    /// <summary>加载新媒体时的运行态初始化：用户已暂停则保持暂停，避免任务栏/媒体控制误显示播放态。</summary>
    public static bool ResolveRunningOnLoad(bool userPaused) => !userPaused;

    public static TaskbarProgressSnapshot Resolve(
        bool ended,
        bool paused,
        double positionSeconds,
        double durationSeconds)
    {
        if (ended || !double.IsFinite(durationSeconds) || durationSeconds <= 0)
        {
            return new TaskbarProgressSnapshot(TaskbarProgressState.NoProgress, 0, 0);
        }
        var position = double.IsFinite(positionSeconds)
            ? Math.Clamp(positionSeconds, 0, durationSeconds)
            : 0;
        var completed = (ulong)Math.Round(position / durationSeconds * Scale, MidpointRounding.AwayFromZero);
        if (completed > Scale) completed = Scale;
        return new TaskbarProgressSnapshot(
            paused ? TaskbarProgressState.Paused : TaskbarProgressState.Normal,
            completed,
            Scale);
    }
}

/// <summary>
/// 通过经典 COM ITaskbarList3 更新播放器窗口在 Windows 任务栏的进度条；
/// 使用原生 vtable 委托调用避免 NativeAOT 下 ComImport 限制，失败仅记录告警并停用。
/// 必须在 UI/STA 线程创建与调用，窗口关闭时 Dispose 清除进度。
/// </summary>
internal sealed class TaskbarProgress : IDisposable
{
    private const uint ClsCtxInprocServer = 1;
    private static readonly Guid ClsidTaskbarList = new("56FDF344-FD6D-11D0-958A-006097C9A090");
    private static readonly Guid IidTaskbarList3 = new("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF");

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int HrInitDelegate(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetProgressValueDelegate(IntPtr self, IntPtr hwnd, ulong completed, ulong total);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetProgressStateDelegate(IntPtr self, IntPtr hwnd, int state);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReleaseDelegate(IntPtr self);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(
        ref Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        ref Guid riid,
        out IntPtr ppv);

    private readonly IntPtr _hwnd;
    private IntPtr _instance;
    private SetProgressValueDelegate? _setProgressValue;
    private SetProgressStateDelegate? _setProgressState;
    private TaskbarProgressSnapshot _last = new(TaskbarProgressState.NoProgress, 0, 0);
    private bool _applied;
    private bool _failureLogged;
    private bool _disposed;

    public TaskbarProgress(IntPtr hwnd)
    {
        _hwnd = hwnd;
        if (hwnd == IntPtr.Zero) return;
        try
        {
            var clsid = ClsidTaskbarList;
            var iid = IidTaskbarList3;
            var hr = CoCreateInstance(ref clsid, IntPtr.Zero, ClsCtxInprocServer, ref iid, out var instance);
            if (hr < 0 || instance == IntPtr.Zero)
            {
                AppLog.Warn($"初始化任务栏进度失败: HRESULT=0x{hr:X8}");
                return;
            }
            _instance = instance;
            var hrInit = GetDelegate<HrInitDelegate>(instance, 3);
            _setProgressValue = GetDelegate<SetProgressValueDelegate>(instance, 9);
            _setProgressState = GetDelegate<SetProgressStateDelegate>(instance, 10);
            var initHr = hrInit(instance);
            if (initHr < 0)
            {
                AppLog.Warn($"初始化任务栏进度失败: HrInit HRESULT=0x{initHr:X8}");
                Dispose();
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"初始化任务栏进度异常: {ex.GetType().Name}");
            Dispose();
        }
    }

    public void Apply(TaskbarProgressSnapshot snapshot)
    {
        if (_disposed || _instance == IntPtr.Zero || _setProgressValue is null || _setProgressState is null) return;
        if (_applied && snapshot == _last) return;
        try
        {
            if (snapshot.State == TaskbarProgressState.NoProgress)
            {
                var clearHr = _setProgressState(_instance, _hwnd, (int)TaskbarProgressState.NoProgress);
                if (clearHr < 0)
                {
                    LogFailureOnce($"SetProgressState=0x{clearHr:X8}");
                    return;
                }
                _last = snapshot;
                _applied = true;
                return;
            }
            var valueHr = _setProgressValue(_instance, _hwnd, snapshot.Completed, snapshot.Total);
            var stateHr = _setProgressState(_instance, _hwnd, (int)snapshot.State);
            if (valueHr < 0 || stateHr < 0)
            {
                LogFailureOnce(valueHr < 0 ? $"SetProgressValue=0x{valueHr:X8}" : $"SetProgressState=0x{stateHr:X8}");
                return;
            }
            _last = snapshot;
            _applied = true;
        }
        catch (Exception ex)
        {
            LogFailureOnce(ex.GetType().Name);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var instance = _instance;
        _instance = IntPtr.Zero;
        _setProgressValue = null;
        _setProgressState = null;
        if (instance == IntPtr.Zero) return;
        try
        {
            if (_applied && _last.State != TaskbarProgressState.NoProgress)
            {
                var releaseState = GetDelegate<SetProgressStateDelegate>(instance, 10);
                releaseState(instance, _hwnd, (int)TaskbarProgressState.NoProgress);
            }
            var release = GetDelegate<ReleaseDelegate>(instance, 2);
            release(instance);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"释放任务栏进度接口异常: {ex.GetType().Name}");
        }
    }

    private void LogFailureOnce(string detail)
    {
        if (_failureLogged) return;
        _failureLogged = true;
        AppLog.Warn($"更新任务栏进度失败，停用任务栏进度: {detail}");
        Dispose();
    }

    private static T GetDelegate<T>(IntPtr instance, int vtableIndex) where T : Delegate
    {
        var vtable = Marshal.ReadIntPtr(instance);
        var function = Marshal.ReadIntPtr(vtable, vtableIndex * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(function);
    }
}
