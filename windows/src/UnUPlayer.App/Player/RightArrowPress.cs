namespace UnUPlayer.App.Player;

/// <summary>一次右方向键按压只能触发一次短按定位或一次临时倍速。由播放器 UI 线程使用。</summary>
internal sealed class RightArrowPress
{
    public const int HoldMilliseconds = 500;

    private long _startMilliseconds;
    public bool IsPressed { get; private set; }
    public double? RestoreSpeed { get; private set; }

    public bool Begin(long nowMilliseconds, bool repeat)
    {
        // 失焦或切集取消后，按键尚未弹起时系统仍可能派发连发消息。
        if (repeat || IsPressed) return false;
        IsPressed = true;
        _startMilliseconds = nowMilliseconds;
        return true;
    }

    public bool TryHold(double speed, bool paused, double holdSpeed = 2)
    {
        if (!IsPressed || RestoreSpeed.HasValue) return false;
        // 临时加速不能让已经在高倍速播放的画面减速。
        if (paused || !double.IsFinite(speed) || speed <= 0 || speed > holdSpeed ||
            !double.IsFinite(holdSpeed) || holdSpeed is < 1.5 or > 4)
        {
            IsPressed = false;
            return false;
        }
        RestoreSpeed = speed;
        return true;
    }

    public (bool Seek, double? Restore) Finish(long nowMilliseconds, bool released)
    {
        // UI 繁忙时弹起可能先于已经到期的定时器送达，不能将长按补算成短按。
        var seek = released && IsPressed && !RestoreSpeed.HasValue &&
                   nowMilliseconds - _startMilliseconds < HoldMilliseconds;
        var restore = RestoreSpeed;
        IsPressed = false;
        RestoreSpeed = null;
        return (seek, restore);
    }
}
