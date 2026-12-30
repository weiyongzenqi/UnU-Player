using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using UnUPlayer.App.Player;
using UnUPlayer.App.Services;
using VirtualKey = Windows.System.VirtualKey;

namespace UnUPlayer.App;

public sealed partial class PlayerWindow
{
    private readonly RightArrowPress _rightArrow = new();
    private DispatcherQueueTimer? _rightArrowTimer;

    // 方向键只在画面获得焦点时控制播放，保留滑块、下拉框、列表和文本框自身的按键行为。
    private bool CanUsePlaybackArrows(bool allowNoFocus = false) =>
        !_closed && !_ended && _sessionReady && _session is { IsStopping: false, LoadGeneration: > 0 } &&
        !_manualMatchOpen && !AnyPanelOpen && !Timeline.IsSeeking && Root.XamlRoot is { } root &&
        (FocusManager.GetFocusedElement(root) is { } focused ? ReferenceEquals(focused, Root) : allowNoFocus);

    private void BeginRightArrow(bool repeat)
    {
        if (!_rightArrow.Begin(Environment.TickCount64, repeat)) return;
        var timer = _uiQueue.CreateTimer();
        timer.IsRepeating = false;
        timer.Interval = TimeSpan.FromMilliseconds(RightArrowPress.HoldMilliseconds);
        _rightArrowTimer = timer;
        timer.Tick += RightArrowTimer_Tick;
        timer.Start();
    }

    private void RightArrowTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (!ReferenceEquals(sender, _rightArrowTimer)) return;
        StopRightArrowTimer();
        // 只有本次冒烟主动创建的定时器可在无焦点时继续，实际键盘输入始终要求画面持有焦点。
        if (!CanUsePlaybackArrows(allowNoFocus: ReferenceEquals(sender, _smokeRightArrowTimer)) ||
            _session is not { } session)
        {
            CancelRightArrow();
            return;
        }
        var speed = SettingsStore.Current.Playback.HoldSpeedPercent / 100d;
        if (!_rightArrow.TryHold(session.CurrentSpeed, session.UserPaused, speed)) return;
        session.SetSpeed(speed);
        RightHoldText.Text = $"{speed:0.#}× 倍速播放";
        RightHoldHint.Visibility = Visibility.Visible;
    }

    private void StopRightArrowTimer()
    {
        if (_rightArrowTimer is not { } timer) return;
        _rightArrowTimer = null;
        timer.Stop();
        timer.Tick -= RightArrowTimer_Tick;
    }

    private void Root_KeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Right || !_rightArrow.IsPressed) return;
        FinishRightArrow(released: CanUsePlaybackArrows());
        e.Handled = true;
    }

    private void Root_LostFocus(object sender, RoutedEventArgs e) => CancelRightArrow();

    private void CancelRightArrow() => FinishRightArrow(released: false);

    private void FinishRightArrow(bool released)
    {
        _smokeRightArrowTimer = null;
        if (!_rightArrow.IsPressed) return;
        StopRightArrowTimer();
        var (seek, restore) = _rightArrow.Finish(Environment.TickCount64, released);
        if (restore is double speed)
        {
            _session?.SetSpeed(speed);
            RightHoldHint.Visibility = Visibility.Collapsed;
        }
        if (seek) SeekBySeconds(SettingsStore.Current.Playback.SeekStepSeconds);
    }

    private void SeekBySeconds(double seconds)
    {
        CancelRightArrow();
        if (_session is null || _ended || !_sessionReady) return;
        _session.SeekRelative(seconds);
        ShowSeekFeedback(seconds);
    }
}
