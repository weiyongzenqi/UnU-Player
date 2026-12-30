namespace UnUPlayer.App.Player;

/// <summary>
/// 从渲染线程有界投递到 UI。独立持有新旧交换链，排队过期由投递者释放，
/// 已进入回调则由 UI 释放。超时与挂载结果只允许一方提交。
/// </summary>
internal sealed class SwapChainUiBinding(
    Func<Action, bool> enqueue,
    Action<nint> bind,
    Action<nint> retain,
    Action<nint> release,
    Action<Exception> reportRollbackFailure)
{
    public void Apply(nint next, nint previous, int timeoutMs, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var claimed = 0;

        void ReleaseReferences()
        {
            if (previous != 0) release(previous);
            if (next != 0) release(next);
        }

        void OnUi()
        {
            if (Interlocked.Exchange(ref claimed, 1) != 0) return;
            try
            {
                if (completion.Task.IsCompleted || stop.IsCancellationRequested) return;
                bind(next);
                if (stop.IsCancellationRequested) completion.TrySetResult(new OperationCanceledException(stop));
                if (!completion.TrySetResult(null) && next != 0)
                {
                    // SetSwapChain 已经开始，不能中断。若调用期间超时，恢复仍有效的旧链，关闭则解挂。
                    bind(stop.IsCancellationRequested ? 0 : previous);
                }
            }
            catch (Exception ex)
            {
                if (!completion.TrySetResult(ex)) reportRollbackFailure(ex);
            }
            finally
            {
                ReleaseReferences();
            }
        }

        if (next != 0) retain(next);
        try
        {
            if (previous != 0) retain(previous);
        }
        catch
        {
            if (next != 0) release(next);
            throw;
        }
        try
        {
            if (!enqueue(OnUi)) throw new InvalidOperationException("UI 队列拒绝交换链操作");
            try
            {
                if (!completion.Task.Wait(timeoutMs, stop))
                {
                    completion.TrySetResult(new TimeoutException("等待 UI 线程切换交换链超时"));
                }
            }
            catch (OperationCanceledException ex)
            {
                completion.TrySetResult(ex);
            }
            if (completion.Task.Result is { } failure) throw failure;
        }
        finally
        {
            if (Interlocked.Exchange(ref claimed, 1) == 0) ReleaseReferences();
        }
    }
}
