namespace UnUPlayer.App.MediaServer;

/// <summary>
/// 串行化媒体服务器播放上报：started 成功后置位（失败可重试），stop 最多尝试一次；
/// 遇到 401 时通过刷新回调重建会话并重试一次。
/// </summary>
public sealed class MediaServerSessionReporter
{
    public const int UnauthorizedStatus = 401;
    private readonly SemaphoreSlim _mutex = new(1, 1);
    private readonly MediaServerApi _api;
    private readonly Func<MediaServerSession, CancellationToken, Task<MediaServerSession?>>? _sessionRefresher;
    private MediaServerSession _session;
    private bool _startAttempted;
    private bool _started;
    private bool _stopAttempted;

    public MediaServerSessionReporter(
        MediaServerApi api,
        MediaServerSession session,
        Func<MediaServerSession, CancellationToken, Task<MediaServerSession?>>? sessionRefresher = null)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _sessionRefresher = sessionRefresher;
    }

    public async Task<bool> ReportStartedAsync(MediaServerPlaybackState state, CancellationToken ct = default)
    {
        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_startAttempted || _stopAttempted) return false;
            // 成功后置位；失败不置位，允许有限重试。
            await WithUnauthorizedRetryAsync(s => _api.ReportPlaybackStartedAsync(s, state, ct), ct).ConfigureAwait(false);
            _startAttempted = true;
            _started = true;
            return true;
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task<bool> HasActiveStartedSessionAsync(CancellationToken ct = default)
    {
        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return _started && !_stopAttempted;
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task<bool> ReportProgressAsync(MediaServerPlaybackState state, CancellationToken ct = default)
    {
        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_started || _stopAttempted) return false;
            await WithUnauthorizedRetryAsync(s => _api.ReportPlaybackProgressAsync(s, state, ct), ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task<bool> ReportStoppedAsync(
        MediaServerPlaybackState state,
        bool failed = false,
        CancellationToken ct = default)
    {
        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_stopAttempted) return false;
            _stopAttempted = true;
            await WithUnauthorizedRetryAsync(s => _api.ReportPlaybackStoppedAsync(s, state, failed, ct), ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _mutex.Release();
        }
    }

    private async Task WithUnauthorizedRetryAsync(
        Func<MediaServerSession, Task> block,
        CancellationToken ct)
    {
        var failedSession = _session;
        try
        {
            await block(failedSession).ConfigureAwait(false);
        }
        catch (MediaServerHttpException ex) when (ex.StatusCode == UnauthorizedStatus)
        {
            if (_sessionRefresher is null) throw;
            var refreshed = await _sessionRefresher(failedSession, ct).ConfigureAwait(false);
            if (refreshed is null) throw;
            _session = refreshed;
            await block(refreshed).ConfigureAwait(false);
        }
    }
}
