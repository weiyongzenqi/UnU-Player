namespace UnUPlayer.App.Player;

/// <summary>播放器错误严重级别：非致命错误不终止当前播放，致命错误需要结束播放上报。</summary>
public enum PlayerErrorKind
{
    NonFatal,
    Fatal,
}

/// <summary>播放器上报生命周期决策的纯策略，便于单测覆盖代次与错误分级边界。</summary>
public static class PlayerReportingPolicy
{
    /// <summary>仅当前加载代次的“播放中”状态允许启动媒体服务器会话上报。</summary>
    public static bool ShouldStartFromStatus(string? status, long eventGeneration, long currentGeneration) =>
        !string.IsNullOrEmpty(status) &&
        status.StartsWith("播放中", StringComparison.Ordinal) &&
        eventGeneration != 0 &&
        eventGeneration == currentGeneration;

    /// <summary>只有致命错误才停止并标记失败上报；非致命错误保持当前会话继续上报。</summary>
    public static bool ShouldStopOnError(PlayerErrorKind kind) => kind == PlayerErrorKind.Fatal;
}
