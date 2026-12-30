namespace UnUPlayer.App.Library;

/// <summary>Bangumi 社区覆盖层的宿主页面：本地番剧详情与时间表条目详情共用同一套只读社区视图。</summary>
public enum BangumiCommunityHost
{
    Library,
    Schedule,
}

/// <summary>社区标签页。时间表按在线剧集 ID 选集，番剧库保留本地季与集号映射。</summary>
public enum BangumiCommunityTab
{
    Comments,
    Topics,
    Reviews,
    Episodes,
}

/// <summary>社区覆盖层打开时直接操作背景控件 IsEnabled 的动作，避免异步回调把背景控件重新启用。</summary>
public enum BackgroundControlAction
{
    /// <summary>覆盖层未打开，按调用方期望值设置。</summary>
    SetDesiredState,
    /// <summary>覆盖层已打开且期望启用：保持禁用并登记，关闭覆盖层时恢复启用。</summary>
    SuppressAndTrack,
    /// <summary>覆盖层已打开且期望禁用：保持禁用并撤销登记，关闭覆盖层后仍保持禁用。</summary>
    SuppressAndUntrack,
}

/// <summary>Bangumi 社区覆盖层与宿主页面无关的导航规则，便于单元测试。</summary>
public static class BangumiCommunityNavigation
{
    public static string HostPageName(BangumiCommunityHost host) =>
        host == BangumiCommunityHost.Schedule ? "schedule" : "library";

    public static bool IsTabAvailable(BangumiCommunityHost host, BangumiCommunityTab tab) =>
        Enum.IsDefined(host) && Enum.IsDefined(tab);

    public static BangumiCommunityTab ResolveInitialTab(BangumiCommunityHost host, BangumiCommunityTab requested) =>
        IsTabAvailable(host, requested) ? requested : BangumiCommunityTab.Comments;

    /// <summary>
    /// 决定背景控件在社区覆盖层打开期间的启用处理；覆盖层打开且期望启用时必须登记，
    /// 否则关闭覆盖层后按钮会停留在禁用状态。
    /// </summary>
    public static BackgroundControlAction ResolveBackgroundControlAction(bool overlayOpen, bool desiredEnabled)
    {
        if (!overlayOpen) return BackgroundControlAction.SetDesiredState;
        return desiredEnabled
            ? BackgroundControlAction.SuppressAndTrack
            : BackgroundControlAction.SuppressAndUntrack;
    }

    public static string BuildTitle(BangumiCommunityTab tab, string? showTitle)
    {
        var prefix = tab switch
        {
            BangumiCommunityTab.Comments => "Bangumi 吐槽箱",
            BangumiCommunityTab.Topics => "Bangumi 讨论版",
            BangumiCommunityTab.Reviews => "Bangumi 长评",
            _ => "Bangumi 单集吐槽",
        };
        var title = (showTitle ?? string.Empty).Trim();
        return title.Length == 0 ? prefix : $"{prefix} · {title}";
    }
}
