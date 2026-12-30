namespace UnUPlayer.App.Library;

/// <summary>
/// 社区覆盖层打开期间的背景控件抑制登记。
/// 覆盖层激活时登记需要恢复的控件，关闭时一次性返回并清空；覆盖层未激活时
/// 直接清理陈旧登记，避免已脱离视觉树的控件残留。
/// </summary>
public sealed class OverlayBackgroundSuppression<T>
    where T : class
{
    private readonly List<T> _suppressed = [];

    public bool IsActive { get; private set; }

    public int Count => _suppressed.Count;

    public void Begin()
    {
        IsActive = true;
    }

    /// <summary>按覆盖层状态与期望启用值登记/撤销控件，并返回调用方应执行的启用动作。</summary>
    public BackgroundControlAction Apply(T control, bool desiredEnabled)
    {
        var action = BangumiCommunityNavigation.ResolveBackgroundControlAction(IsActive, desiredEnabled);
        switch (action)
        {
            case BackgroundControlAction.SetDesiredState:
            case BackgroundControlAction.SuppressAndUntrack:
                _suppressed.Remove(control);
                break;
            case BackgroundControlAction.SuppressAndTrack:
                if (!_suppressed.Contains(control))
                {
                    _suppressed.Add(control);
                }
                break;
        }
        return action;
    }

    /// <summary>遍历到当前可用的背景控件时登记并返回 true；覆盖层未激活时不登记。</summary>
    public bool Track(T control)
    {
        if (!IsActive) return false;
        if (!_suppressed.Contains(control))
        {
            _suppressed.Add(control);
        }
        return true;
    }

    public void Forget(T control)
    {
        _suppressed.Remove(control);
    }

    /// <summary>结束当前会话并返回需要恢复启用的控件快照，同时清空登记。</summary>
    public IReadOnlyList<T> End()
    {
        IsActive = false;
        var snapshot = _suppressed.ToArray();
        _suppressed.Clear();
        return snapshot;
    }
}
