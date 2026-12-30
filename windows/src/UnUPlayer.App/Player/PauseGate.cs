namespace UnUPlayer.App.Player;

/// <summary>
/// 首帧暂停门控状态机（线程安全）：显式区分用户暂停意图与加载门控暂停。
/// 每次加载使用递增代次；只有当前代次 START_FILE 之后开始渲染的帧才能释放门控，
/// 无视频轨/加载失败/结束/用户操作/超时由调用方取消，避免暂停状态锁死。
/// </summary>
public sealed class PauseGate
{
    public readonly record struct FrameToken(long Epoch, long Generation, bool Armed);

    private readonly object _sync = new();
    private long _pendingGeneration;
    private long _epoch;
    private bool _active;
    private bool _frameArmed;
    private bool _userPaused;

    public bool UserPaused
    {
        get { lock (_sync) return _userPaused; }
    }

    public bool IsActive
    {
        get { lock (_sync) return _active; }
    }

    public long PendingGeneration
    {
        get { lock (_sync) return _pendingGeneration; }
    }

    /// <summary>开始一次加载：返回 true 表示需要把 mpv 置为 pause=yes；用户本已暂停时不门控。</summary>
    public bool BeginLoad(long generation)
    {
        lock (_sync)
        {
            _epoch++;
            _pendingGeneration = 0;
            _frameArmed = false;
            if (_userPaused)
            {
                _active = false;
                return false;
            }
            _active = true;
            _pendingGeneration = generation;
            return true;
        }
    }

    public void ArmFailed()
    {
        lock (_sync)
        {
            _epoch++;
            _active = false;
            _pendingGeneration = 0;
            _frameArmed = false;
        }
    }

    /// <summary>新文件开始加载（START_FILE）：在首帧渲染前允许当前代次的帧释放门控。</summary>
    public void OnFileStarted(long generation)
    {
        lock (_sync)
        {
            if (_active && _pendingGeneration == generation) _frameArmed = true;
        }
    }

    /// <summary>
    /// 文件加载完成：无视频轨则取消门控；返回 true 表示原本处于门控且用户未暂停，应恢复播放。
    /// </summary>
    public bool OnFileLoaded(long generation, bool hasVideoTrack)
    {
        lock (_sync)
        {
            if (!_active || _pendingGeneration != generation) return false;
            if (!hasVideoTrack)
            {
                _epoch++;
                _active = false;
                _pendingGeneration = 0;
                _frameArmed = false;
                return !_userPaused;
            }
            if (!_frameArmed) _frameArmed = true;
            return false;
        }
    }

    /// <summary>在开始渲染一帧前捕获门控令牌，用于确认该帧属于当前门控代次。</summary>
    public FrameToken CaptureFrameToken()
    {
        lock (_sync)
        {
            return new FrameToken(_epoch, _pendingGeneration, _active && _frameArmed);
        }
    }

    /// <summary>
    /// 首帧 Present 后尝试释放当前加载代次的门控；帧令牌必须与当前门控状态一致。
    /// 返回应恢复播放的代次，0 表示未释放。
    /// </summary>
    public long TryReleaseOnPresent(long currentGeneration, FrameToken frame)
    {
        lock (_sync)
        {
            if (!frame.Armed || frame.Epoch != _epoch) return 0;
            if (!_active || !_frameArmed || _pendingGeneration == 0) return 0;
            if (frame.Generation != _pendingGeneration || _pendingGeneration != currentGeneration) return 0;
            if (_userPaused) return 0;
            var generation = _pendingGeneration;
            _epoch++;
            _active = false;
            _frameArmed = false;
            _pendingGeneration = 0;
            return generation;
        }
    }

    /// <summary>取消门控：返回 true 表示应恢复播放（原处于门控且用户未暂停）。</summary>
    public bool Cancel()
    {
        lock (_sync)
        {
            _epoch++;
            var restore = _active && !_userPaused;
            _active = false;
            _pendingGeneration = 0;
            _frameArmed = false;
            return restore;
        }
    }

    /// <summary>仅当门控仍属于指定加载代次时取消；返回 true 表示应恢复播放。</summary>
    public bool CancelForGeneration(long generation)
    {
        lock (_sync)
        {
            if (_pendingGeneration != generation) return false;
            _epoch++;
            var restore = _active && !_userPaused;
            _active = false;
            _pendingGeneration = 0;
            _frameArmed = false;
            return restore;
        }
    }

    /// <summary>用户请求暂停/恢复：取消门控并更新用户意图；返回请求前是否处于门控状态。</summary>
    public bool RequestPause(bool paused)
    {
        lock (_sync)
        {
            _epoch++;
            var wasGate = _active;
            _active = false;
            _pendingGeneration = 0;
            _frameArmed = false;
            _userPaused = paused;
            return wasGate;
        }
    }

    /// <summary>pause 属性事件是否与用户意图一致（不一致说明是内部门控暂停，不应上报 UI）。</summary>
    public bool ShouldPublishPause(bool paused)
    {
        lock (_sync) return paused == _userPaused;
    }
}
