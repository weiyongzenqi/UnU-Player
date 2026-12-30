namespace UnUPlayer.App.Player;

/// <summary>帧在收到 FRAME 更新时绑定加载代次和门控令牌，合成时不可重新从当前文件领取。</summary>
internal readonly record struct VideoFrameRequest(long Generation, PauseGate.FrameToken Token, bool Prepared = false)
{
    // 已经交给 mpv 渲染的旧帧可以直接作废；尚未渲染的 FRAME 必须消费后再检查代次。
    public bool CanReuse(long generation, VideoFrameSource source) =>
        Prepared && Generation == generation && source == VideoFrameSource.Cached;
}

/// <summary>正常滚动跟随 DXGI 的可用帧信号。仅不支持帧等待或禁用垂直同步的诊断路径使用定时器。</summary>
internal static class DanmakuFrameClock
{
    internal const int FollowDisplay = -2;
    internal const int StallTimeoutMs = 50;

    // 纯视频、暂停重绘和首帧由 mpv 或界面唤醒，仍需消费本次翻转已有的 DXGI 信号。
    // 否则滚动刚开始时可能连续取得旧信号，把等待转移到 Present 内部。
    // 已经由 WaitAny 取得的信号不能重复领取。重建交换链后只操作当前句柄。
    // 暂停中重新匹配、恢复播放或立即调整布局时，信号可能比重绘请求晚到。
    // 正常就绪时立即返回；只有这类未领信号的翻转才允许短暂等待。已超时的帧不再等。
    internal static bool ConsumeReadySignal(WaitHandle? current, WaitHandle? acquired, bool timedOut = false)
    {
        if (current is null || ReferenceEquals(current, acquired)) return false;
        return current.WaitOne(timedOut ? 0 : 17);
    }

    // 以最近一次推进时间为起点，期间的任意次 mpv 唤醒都不能重置等待上限。
    internal static int RemainingWaitMs(double elapsedMs) =>
        (int)Math.Clamp(Math.Ceiling(StallTimeoutMs - elapsedMs), 0, StallTimeoutMs);

    // 只合并正常播放中的早到更新。暂停和隐藏可能不再收到交换链信号。
    internal static bool CanCoalesce(int schedule, bool visible, bool paused, bool pendingLoad, double elapsedMs) =>
        schedule == FollowDisplay && visible && !paused && !pendingLoad && elapsedMs < StallTimeoutMs;

    // 扣除刚才的绘制和 Present 耗时，不再每帧额外睡眠一个刷新周期。
    internal static int FallbackDelay(double elapsedMs) =>
        (int)Math.Clamp(Math.Ceiling(1000d / 60 - elapsedMs), 1, 17);
}
