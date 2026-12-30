using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using UnUPlayer.App.Player;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

public sealed partial class PlayerWindow
{
    private DispatcherQueueTimer? _smokeRightArrowTimer;
    private double _exerciseRightHoldOriginal = -1;
    private double _exerciseRightHoldSpeed = -1;
    private double _exerciseRightHoldRestored = -1;
    private long _exerciseRightHoldMs = -1;
    private bool _exerciseRightHoldPassed;

    // 借用现有倍速测试的 1.25×，验证按键释放恢复的是原速而非固定 1×。
    // 只模拟按下和松开，不发送系统按键，不激活窗口，也不直接改动 mpv 倍速。
    private async Task ExerciseRightArrowAsync(PlayerSession session)
    {
        var generation = session.LoadGeneration;
        bool Playing() => !_closed && !_ended && _running && ReferenceEquals(session, _session) &&
            generation == session.LoadGeneration && !session.IsStopping && !session.UserPaused &&
            _appWindow.IsVisible && _appWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized };

        try
        {
            if (!Playing() || _rightArrow.IsPressed || !CanUsePlaybackArrows(allowNoFocus: true) ||
                Math.Abs(session.CurrentSpeed - 1.25) > 0.001)
            {
                AppLog.Warn("smoke 右方向键长按未执行，窗口、播放状态或初始倍速不符合预期");
                return;
            }
            _exerciseRightHoldOriginal = session.CurrentSpeed;
            var expected = SettingsStore.Current.Playback.HoldSpeedPercent / 100d;
            var started = Environment.TickCount64;
            BeginRightArrow(repeat: false);
            if (_rightArrowTimer is not { } timer) return;
            _smokeRightArrowTimer = timer;

            // 使用实际属性观察值判断成功，不能只检查按压状态或定时器是否触发。
            while (Playing() && ReferenceEquals(_smokeRightArrowTimer, timer) && _rightArrow.IsPressed &&
                   Environment.TickCount64 - started < RightArrowPress.HoldMilliseconds + 1000)
            {
                if (_rightArrow.RestoreSpeed.HasValue && Math.Abs(session.CurrentSpeed - expected) < 0.001)
                {
                    _exerciseRightHoldMs = Environment.TickCount64 - started;
                    _exerciseRightHoldSpeed = session.CurrentSpeed;
                    break;
                }
                await Task.Delay(25);
            }
            if (_exerciseRightHoldMs < 0) return;
            FinishRightArrow(released: true);
            var deadline = Environment.TickCount64 + 1000;
            while (Playing() && Environment.TickCount64 < deadline &&
                   Math.Abs(session.CurrentSpeed - _exerciseRightHoldOriginal) > 0.001)
            {
                await Task.Delay(25);
            }
            _exerciseRightHoldRestored = session.CurrentSpeed;
            _exerciseRightHoldPassed = Playing() && !_rightArrow.IsPressed &&
                Math.Abs(_exerciseRightHoldRestored - _exerciseRightHoldOriginal) < 0.001;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"smoke 右方向键长按异常: {ex.Message}");
        }
        finally
        {
            // 失活、切集或用户提前松开时，常规结束路径会先解除归属，不能取消之后的新按键。
            if (_smokeRightArrowTimer is not null) CancelRightArrow();
        }
    }
}
