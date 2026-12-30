namespace UnUPlayer.App.Player;

/// <summary>核心与渲染器分两步就绪。终止后不再接受迟到的初始化结果。</summary>
internal sealed class PlayerStartup
{
    private readonly object _gate = new();
    private readonly TaskCompletionSource<bool> _core = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stop = new();
    private volatile bool _stopping;

    public Task ReadyTask => _ready.Task;
    public bool IsStopping => _stopping;
    public CancellationToken StopToken => _stop.Token;
    // 启动与停止使用同一把锁，停止后这两个标记不再变化。
    public bool EventThreadStarted { get; private set; }
    public bool RenderThreadStarted { get; private set; }

    public void StartThreads(Action startEvents, Action startRendering)
    {
        lock (_gate)
        {
            if (_stopping || EventThreadStarted) return;
            startEvents();
            EventThreadStarted = true;
            startRendering();
            RenderThreadStarted = true;
        }
    }

    /// <summary>入队和停止互斥。只提交内存中的命令，不等待 mpv 执行。</summary>
    public bool TryQueueLoad(Action enqueue)
    {
        lock (_gate)
        {
            if (_stopping || !ReadyTask.IsCompletedSuccessfully) return false;
            enqueue();
            return true;
        }
    }

    public bool CoreInitialized()
    {
        lock (_gate) return !_stopping && _core.TrySetResult(true);
    }

    public bool WaitForCore(int timeoutMs)
    {
        if (!_core.Task.Wait(timeoutMs))
        {
            // 即便事件线程随后完成初始化，也不再启动渲染。调用方负责发布失败并清理。
            _core.TrySetResult(false);
            throw new TimeoutException("等待 mpv 核心初始化超时");
        }
        return _core.Task.Result && !_stopping;
    }

    public bool RendererInitialized()
    {
        lock (_gate)
        {
            return !_stopping && _core.Task.IsCompletedSuccessfully && _core.Task.Result && _ready.TrySetResult();
        }
    }

    public bool TryStop(Exception? error)
    {
        lock (_gate)
        {
            if (_stopping) return false;
            _stopping = true;
            _core.TrySetResult(false);
            if (error is null) _ready.TrySetCanceled();
            else _ready.TrySetException(error);
        }
        _stop.Cancel();
        return true;
    }
}
