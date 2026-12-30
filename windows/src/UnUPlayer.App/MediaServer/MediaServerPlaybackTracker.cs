using UnUPlayer.App.Services;

namespace UnUPlayer.App.MediaServer;

/// <summary>播放器侧媒体服务器播放会话绑定：来自 DirectPlay 计划，不含 token/URL/请求头。</summary>
public sealed record MediaServerPlaybackBinding(
    MediaServerVendor Vendor,
    string ConnectionId,
    string ServerId,
    string UserId,
    string ItemId,
    string MediaSourceId,
    string? PlaySessionId,
    MediaServerPlayMethod PlayMethod)
{
    public void Validate()
    {
        if (Vendor is not (MediaServerVendor.Jellyfin or MediaServerVendor.Emby))
        {
            throw new ArgumentException("媒体服务器类型无效", nameof(Vendor));
        }
        if (string.IsNullOrWhiteSpace(ConnectionId)) throw new ArgumentException("媒体服务器连接 ID 不能为空", nameof(ConnectionId));
        if (string.IsNullOrWhiteSpace(ServerId)) throw new ArgumentException("媒体服务器 ID 不能为空", nameof(ServerId));
        if (string.IsNullOrWhiteSpace(UserId)) throw new ArgumentException("媒体服务器用户 ID 不能为空", nameof(UserId));
        if (string.IsNullOrWhiteSpace(ItemId)) throw new ArgumentException("媒体 item ID 不能为空", nameof(ItemId));
        if (string.IsNullOrWhiteSpace(MediaSourceId)) throw new ArgumentException("媒体源 ID 不能为空", nameof(MediaSourceId));
        if (PlayMethod is not (MediaServerPlayMethod.DirectPlay or MediaServerPlayMethod.DirectStream or MediaServerPlayMethod.Transcode))
        {
            throw new ArgumentException("媒体服务器播放方式无效", nameof(PlayMethod));
        }
    }

    internal MediaServerTrackMap? TrackMap { get; init; }

    public MediaServerPlaybackState CreateState(long positionMs, bool isPaused, bool isMuted,
        (int? Audio, int? Subtitle) selected = default) => new(
        ItemId,
        MediaSourceId,
        PlaySessionId,
        PlayMethod,
        Math.Max(0, positionMs),
        AudioStreamIndex: selected.Audio,
        SubtitleStreamIndex: selected.Subtitle,
        IsPaused: isPaused,
        IsMuted: isMuted,
        CanSeek: true);

    public override string ToString() =>
        $"MediaServerPlaybackBinding(Vendor={Vendor}, ConnectionId={ConnectionId}, ServerId={ServerId}, " +
        $"UserId={UserId}, ItemId={ItemId}, MediaSourceId={MediaSourceId}, PlaySessionId=<redacted>, " +
        $"PlayMethod={PlayMethod})";
}

/// <summary>
/// 播放器侧媒体服务器上报协调器：所有网络/会话创建操作在后台线程池按事件顺序串行执行，
/// 不阻塞 UI 线程；Started 成功后置位（支持有限重试），Progress 仅在 Started 成功后上报并合并积压的最新状态，
/// Stop 最多上报一次并在取消 Started 重试后仍尽力上报。
/// </summary>
public sealed class MediaServerPlaybackTracker
{
    public const int DefaultMaxStartedAttempts = 5;
    public const int DefaultStartedRetryDelayMs = 1_000;
    public const int DefaultMaxStartedRetryDelayMs = 60_000;

    private readonly MediaServerPlaybackBinding _binding;
    private readonly Func<CancellationToken, Task<MediaServerSession>> _sessionFactory;
    private readonly Func<MediaServerVendor, MediaServerApi> _apiFactory;
    private readonly int _maxStartedAttempts;
    private readonly int _startedRetryDelayMs;
    private readonly int _maxStartedRetryDelayMs;
    private readonly object _gate = new();
    private readonly object _progressGate = new();
    private readonly CancellationTokenSource _startedCancel = new();
    private Task _tail = Task.CompletedTask;
    private MediaServerSessionReporter? _reporter;
    private MediaServerPlaybackState? _pendingProgress;
    private TaskCompletionSource<bool>? _progressCompletion;
    private bool _progressQueued;
    private volatile bool _stopRequested;
    private int _started;
    private int _stopEnqueued;

    public MediaServerPlaybackTracker(
        MediaServerPlaybackBinding binding,
        Func<CancellationToken, Task<MediaServerSession>> sessionFactory,
        Func<MediaServerVendor, MediaServerApi>? apiFactory = null,
        int maxStartedAttempts = DefaultMaxStartedAttempts,
        int startedRetryDelayMs = DefaultStartedRetryDelayMs,
        int maxStartedRetryDelayMs = DefaultMaxStartedRetryDelayMs)
    {
        _binding = binding ?? throw new ArgumentNullException(nameof(binding));
        binding.Validate();
        _sessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));
        _apiFactory = apiFactory ?? (vendor => MediaServerApiFactory.Create(vendor));
        if (maxStartedAttempts <= 0) throw new ArgumentOutOfRangeException(nameof(maxStartedAttempts));
        if (startedRetryDelayMs <= 0) throw new ArgumentOutOfRangeException(nameof(startedRetryDelayMs));
        if (maxStartedRetryDelayMs < startedRetryDelayMs)
        {
            throw new ArgumentOutOfRangeException(nameof(maxStartedRetryDelayMs));
        }
        _maxStartedAttempts = maxStartedAttempts;
        _startedRetryDelayMs = startedRetryDelayMs;
        _maxStartedRetryDelayMs = maxStartedRetryDelayMs;
    }

    public MediaServerPlaybackBinding Binding => _binding;

    public Task StartAsync(MediaServerPlaybackState state)
    {
        if (_stopRequested || Volatile.Read(ref _started) != 0) return Task.CompletedTask;
        return EnqueueAsync(() => RunStartedAsync(state));
    }

    /// <summary>上报进度；已有待处理/在途进度时只保留最新状态，避免服务器慢响应造成队列无限增长。</summary>
    public Task ReportProgressAsync(MediaServerPlaybackState state)
    {
        if (_stopRequested) return Task.CompletedTask;
        TaskCompletionSource<bool> completion;
        lock (_progressGate)
        {
            if (_stopRequested) return Task.CompletedTask;
            _pendingProgress = state;
            if (_progressQueued && _progressCompletion is not null)
            {
                return _progressCompletion.Task;
            }
            _progressQueued = true;
            completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _progressCompletion = completion;
        }
        EnqueueAsync(() => RunProgressDrainAsync(completion));
        return completion.Task;
    }

    public Task StopAsync(MediaServerPlaybackState state, bool failed = false)
    {
        Task task;
        lock (_gate)
        {
            _stopRequested = true;
            if (_stopEnqueued == 0)
            {
                _stopEnqueued = 1;
                task = EnqueueLocked(() => RunStoppedAsync(state, failed));
            }
            else
            {
                task = _tail;
            }
        }
        RequestCancelStarted();
        return task;
    }

    private Task EnqueueAsync(Func<Task> action)
    {
        lock (_gate)
        {
            return EnqueueLocked(action);
        }
    }

    private Task EnqueueLocked(Func<Task> action)
    {
        var previous = _tail;
        _tail = Task.Run(async () =>
        {
            try
            {
                await previous.ConfigureAwait(false);
            }
            catch
            {
                // 前序上报失败已记录，继续后续事件。
            }
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 取消/停止时忽略。
            }
            catch (Exception ex)
            {
                AppLog.Warn($"媒体服务器播放上报失败: {ex.Message}");
            }
        });
        return _tail;
    }

    private void RequestCancelStarted()
    {
        try
        {
            var cancel = _startedCancel.CancelAsync();
            _ = cancel.ContinueWith(
                static task =>
                {
                    var error = task.Exception?.GetBaseException();
                    if (error is not null)
                    {
                        AppLog.Warn($"取消媒体服务器开始播放重试失败: {error.Message}");
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn($"取消媒体服务器开始播放重试失败: {ex.Message}");
        }
    }

    private async Task RunStartedAsync(MediaServerPlaybackState state)
    {
        if (_stopRequested || Volatile.Read(ref _started) != 0) return;
        var delay = Math.Min(_startedRetryDelayMs, _maxStartedRetryDelayMs);
        for (var attempt = 1; attempt <= _maxStartedAttempts; attempt++)
        {
            if (_stopRequested) return;
            try
            {
                var reporter = await EnsureReporterAsync(_startedCancel.Token).ConfigureAwait(false);
                if (reporter is null || _stopRequested) return;
                if (await reporter.ReportStartedAsync(state, _startedCancel.Token).ConfigureAwait(false))
                {
                    Interlocked.Exchange(ref _started, 1);
                    return;
                }
                return;
            }
            catch (MediaServerSessionRefreshUnavailableException)
            {
                AppLog.Warn("媒体服务器播放上报遇到 401 且存储的访问令牌未更新，停止重试");
                return;
            }
            catch (MediaServerPlaybackBindingException ex)
            {
                AppLog.Warn($"媒体服务器播放绑定校验失败，停止重试: {ex.Message}");
                return;
            }
            catch (OperationCanceledException) when (_stopRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"媒体服务器开始播放上报失败 (attempt={attempt}): {ex.Message}");
                if (attempt >= _maxStartedAttempts) return;
                try
                {
                    await Task.Delay(delay, _startedCancel.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                delay = delay >= _maxStartedRetryDelayMs / 2
                    ? _maxStartedRetryDelayMs
                    : Math.Min(delay * 2, _maxStartedRetryDelayMs);
            }
        }
    }

    private async Task RunProgressDrainAsync(TaskCompletionSource<bool> completion)
    {
        try
        {
            while (true)
            {
                MediaServerPlaybackState? state;
                lock (_progressGate)
                {
                    state = _pendingProgress;
                    _pendingProgress = null;
                    if (state is null || _stopRequested)
                    {
                        _progressQueued = false;
                        _pendingProgress = null;
                        _progressCompletion = null;
                        break;
                    }
                }
                try
                {
                    await RunProgressAsync(state).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_stopRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // 单次进度失败不影响之后合并的最新状态；继续 drain 以保持服务端进度。
                    AppLog.Warn($"媒体服务器进度上报失败: {ex.Message}");
                }
            }
        }
        finally
        {
            lock (_progressGate)
            {
                if (ReferenceEquals(_progressCompletion, completion))
                {
                    _progressQueued = false;
                    _pendingProgress = null;
                    _progressCompletion = null;
                }
            }
            completion.TrySetResult(true);
        }
    }

    private async Task RunProgressAsync(MediaServerPlaybackState state)
    {
        if (_stopRequested || Volatile.Read(ref _started) == 0) return;
        var reporter = _reporter;
        if (reporter is null) return;
        await reporter.ReportProgressAsync(state, _startedCancel.Token).ConfigureAwait(false);
    }

    private async Task RunStoppedAsync(MediaServerPlaybackState state, bool failed)
    {
        if (Volatile.Read(ref _started) == 0) return;
        var reporter = _reporter;
        if (reporter is null) return;
        await reporter.ReportStoppedAsync(state, failed, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<MediaServerSessionReporter?> EnsureReporterAsync(CancellationToken ct)
    {
        if (_reporter is not null) return _reporter;
        var session = ValidateSession(await _sessionFactory(ct).ConfigureAwait(false));
        if (_stopRequested) return null;
        var api = _apiFactory(_binding.Vendor);
        if (api.Vendor != _binding.Vendor)
        {
            throw new MediaServerPlaybackBindingException("媒体服务器 API 类型与播放绑定不匹配");
        }
        _reporter = new MediaServerSessionReporter(api, session, async (failedSession, refreshCt) =>
        {
            try
            {
                var refreshed = ValidateSession(await _sessionFactory(refreshCt).ConfigureAwait(false));
                if (string.Equals(refreshed.AccessToken, failedSession.AccessToken, StringComparison.Ordinal))
                {
                    throw new MediaServerSessionRefreshUnavailableException();
                }
                return refreshed;
            }
            catch (MediaServerSessionRefreshUnavailableException)
            {
                throw;
            }
            catch (MediaServerPlaybackBindingException)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"刷新媒体服务器播放会话失败: {ex.Message}");
                return null;
            }
        });
        return _reporter;
    }

    private MediaServerSession ValidateSession(MediaServerSession session)
    {
        if (session is null) throw new MediaServerPlaybackBindingException("媒体服务器会话为空");
        try
        {
            session.Validate();
        }
        catch (ArgumentException ex)
        {
            throw new MediaServerPlaybackBindingException("媒体服务器会话字段无效", ex);
        }
        if (session.Vendor != _binding.Vendor ||
            !string.Equals(session.ConnectionId, _binding.ConnectionId, StringComparison.Ordinal) ||
            !string.Equals(session.ServerId, _binding.ServerId, StringComparison.Ordinal) ||
            !string.Equals(session.UserId, _binding.UserId, StringComparison.Ordinal))
        {
            throw new MediaServerPlaybackBindingException("媒体服务器会话身份与播放绑定不匹配");
        }
        return session;
    }
}
