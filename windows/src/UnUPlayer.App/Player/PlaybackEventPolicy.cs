namespace UnUPlayer.App.Player;

/// <summary>mpv 播放事件归属与结束语义的纯策略，便于单测覆盖旧代次与重定向边界。</summary>
public enum EndFileDisposition
{
    /// <summary>旧代次或无法归属的事件，应忽略。</summary>
    Ignore,
    /// <summary>重定向/列表展开的中间结束，保留门控与挂起状态。</summary>
    Redirect,
    /// <summary>当前代次的真正结束（EOF/ERROR/STOP 等）。</summary>
    Terminal,
}

public static class PlaybackEventPolicy
{
    /// <summary>
    /// 解析未知 START_FILE 应归属的加载代次；返回 0 表示忽略。
    /// entryId 非 0 时只有在等待关联最新代次，或它确实是当前 playlist 条目（redirect/列表展开）时才归属最新代次；
    /// entryId 为 0 时仅接受等待关联最新代次的兜底路径。
    /// </summary>
    public static long ResolveStartGeneration(
        long entryId,
        long awaitingGeneration,
        long latestGeneration,
        long activeEntryId,
        bool pendingOrGate,
        long currentPlaylistEntryId)
    {
        if (awaitingGeneration != 0 && awaitingGeneration == latestGeneration)
        {
            return awaitingGeneration;
        }
        if (entryId != 0 &&
            entryId != activeEntryId &&
            pendingOrGate &&
            currentPlaylistEntryId == entryId)
        {
            return latestGeneration;
        }
        return 0;
    }

    /// <summary>
    /// 分类 END_FILE：重定向始终不取消门控、不上报结束；未知/旧代次返回 Ignore；
    /// 仅当前代次返回 Terminal，并通过 resolvedGeneration 返回归属代次。
    /// </summary>
    public static EndFileDisposition ClassifyEndFile(
        bool isRedirect,
        long endGeneration,
        long latestGeneration,
        long entryId,
        bool pendingOrGate,
        out long resolvedGeneration)
    {
        resolvedGeneration = endGeneration;
        if (isRedirect) return EndFileDisposition.Redirect;
        if (resolvedGeneration == 0)
        {
            if (entryId != 0 || pendingOrGate) return EndFileDisposition.Ignore;
            resolvedGeneration = latestGeneration;
        }
        return resolvedGeneration == latestGeneration ? EndFileDisposition.Terminal : EndFileDisposition.Ignore;
    }
}
