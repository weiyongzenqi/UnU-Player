namespace UnUPlayer.App.Media;

/// <summary>一次手选只接受本次列举得到的候选实例，播放代次变化后拒绝旧列表和迟到的下载。</summary>
internal sealed class SiblingSubtitleSelection(long generation) : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private Task? _cancellation;
    private readonly TaskCompletionSource<SiblingSubtitleCandidate> _choice =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public CancellationToken Token => _cts.Token;
    public IReadOnlyList<SiblingSubtitleCandidate> Candidates { get; private set; } = [];
    public bool IsSelected => _choice.Task.IsCompletedSuccessfully;

    public bool IsCurrent(long current) =>
        current > 0 && generation == current && !_cts.IsCancellationRequested;

    public Task<SiblingSubtitleCandidate> ChooseAsync(IReadOnlyList<SiblingSubtitleCandidate> candidates)
    {
        Candidates = candidates;
        return _choice.Task.WaitAsync(Token);
    }

    public bool TrySelect(long current, SiblingSubtitleCandidate candidate) =>
        IsCurrent(current) && Candidates.Any(item => ReferenceEquals(item, candidate)) &&
        _choice.TrySetResult(candidate);

    public void Cancel() => _cancellation ??= _cts.CancelAsync();

    public async ValueTask DisposeAsync()
    {
        Cancel();
        try { await _cancellation!.ConfigureAwait(false); }
        finally { _cts.Dispose(); }
    }
}
