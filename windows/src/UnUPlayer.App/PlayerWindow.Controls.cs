using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using UnUPlayer.App.Player;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

public sealed partial class PlayerWindow
{
    private DispatcherQueueTimer _hideTimer = null!;
    private DispatcherQueueTimer _seekTimer = null!;
    private DispatcherQueueTimer _statusTimer = null!;
    private DispatcherQueueTimer _tapTimer = null!;
    private long _statusToken;
    private DispatcherQueueTimer? _bufferTimer;
    private bool _loading;
    private bool _buffering;
    private bool _keyboardNavigation;
    private bool _pointerInside;
    private bool _playerActive;
    private readonly HashSet<uint> _pressedControls = new();
    private bool _speedMenuOpen;
    private bool? _displayedRunning;
    private long _controlGeneration = -1;
    private long _displayedSecond = -1;
    private long _displayedDuration = -1;
    private bool AnyPanelOpen => PlaybackOptions.Visibility == Visibility.Visible ||
        QueuePanel.Visibility == Visibility.Visible || DanmakuPanel.Visibility == Visibility.Visible ||
        EpisodeInfoPanel.Visibility == Visibility.Visible;

    private void InitializeControls()
    {
        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(PlayerDragRegion);
            var bar = _appWindow.TitleBar;
            bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = Colors.Transparent;
            bar.ButtonForegroundColor = bar.ButtonHoverForegroundColor = bar.ButtonPressedForegroundColor = Colors.White;
            bar.ButtonInactiveForegroundColor = Colors.LightGray;
            bar.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(100, 60, 65, 75);
            bar.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(160, 60, 65, 75);
        }

        _hideTimer = Once(PlaybackViewPolicy.HideDelayMs, HideControls);
        _seekTimer = Once(800, () => SeekHint.Visibility = Visibility.Collapsed);
        _statusTimer = Once(3000, () =>
        {
            if (_sessionReady && !_ended && !_taskbarSuppressed && _session is { IsStopping: false })
                StatusText.Text = string.Empty;
        });
        _tapTimer = Once((int)NativeMethods.GetDoubleClickTime(), TogglePlayback);
        // 第二次按下时即撤销待执行的单击，避免等到双击释放时已切换播放状态。
        VideoPanel.PointerPressed += (_, _) => _tapTimer.Stop();
        _statusToken = StatusText.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
        {
            if (_closed) return;
            _statusTimer.Stop();
            var show = !string.IsNullOrWhiteSpace(StatusText.Text);
            StatusHint.Visibility = VisibleWhen(show);
            if (show && !_ended) _statusTimer.Start();
        });
        SpeedButton.Flyout = BuildSpeedMenu();
        CompactSpeed.Flyout = BuildSpeedMenu();
        Timeline.SeekRequested += SeekTo;
        Timeline.ScrubChanged += OnScrubChanged;
        Root.PointerEntered += (_, _) =>
        {
            _pointerInside = true;
            WakeControls();
        };
        Root.PointerExited += (_, _) =>
        {
            _pointerInside = false;
            Root.SetHidden(false);
        };
        Root.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, args) =>
        {
            // 按下空白区域后移出窗口再松开时，控件不一定收到 Released。
            if (!args.Pointer.IsInContact) _pressedControls.Remove(args.Pointer.PointerId);
            WakeControls();
        }), true);
        // 轻微移动鼠标不应打断 Tab 导航，仅在确实按下指针时交还控制权。
        Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            _keyboardNavigation = false;
            WakeControls();
        }), true);
        ControlsBar.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, args) =>
        {
            _pressedControls.Add(args.Pointer.PointerId);
        }), true);
        Root.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(FinishControlPress), true);
        Root.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(FinishControlPress), true);
        Root.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(FinishControlPress), true);
        Root.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Windows.System.VirtualKey.Tab ||
                (Root.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is Control { FocusState: FocusState.Keyboard }))
            {
                _keyboardNavigation = true;
                WakeControls();
            }
        };
        Root.GotFocus += (_, _) => WakeControls();
        Root.LostFocus += (_, _) => WakeControls();
        VolumeSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) =>
            Root.Focus(FocusState.Programmatic)), true);
    }

    private void FinishControlPress(object sender, PointerRoutedEventArgs args)
    {
        if (_pressedControls.Remove(args.Pointer.PointerId)) WakeControls();
    }

    private void ResetBufferHint()
    {
        if (_bufferTimer is { } timer)
        {
            _bufferTimer = null;
            timer.Stop();
            timer.Tick -= BufferDelayElapsed;
        }
        BufferHint.Visibility = Visibility.Collapsed;
    }

    private void UpdateBufferHint()
    {
        if (!_loading && !_buffering || _ended || _taskbarSuppressed)
        {
            ResetBufferHint();
            return;
        }
        BufferText.Text = _loading ? "正在加载…" : "正在缓冲…";
        if (_bufferTimer is not null || BufferHint.Visibility == Visibility.Visible) return;
        var timer = _uiQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(PlaybackViewPolicy.BufferDelayMs);
        timer.IsRepeating = false;
        timer.Tick += BufferDelayElapsed;
        _bufferTimer = timer;
        timer.Start();
    }

    private void BufferDelayElapsed(DispatcherQueueTimer sender, object args)
    {
        // 切换视频时旧计时器的回调可能已经入队，不能提前显示新片的加载提示。
        if (!ReferenceEquals(sender, _bufferTimer)) return;
        sender.Tick -= BufferDelayElapsed;
        _bufferTimer = null;
        if (!_closed && (_loading || _buffering) && !_ended && !_taskbarSuppressed)
            BufferHint.Visibility = Visibility.Visible;
    }

    private void OnBufferingChanged(bool buffering, long generation)
    {
        if (_closed || _ended || _session?.LoadGeneration != generation) return;
        _buffering = buffering;
        UpdateBufferHint();
    }

    private DispatcherQueueTimer Once(int milliseconds, Action callback)
    {
        var timer = _uiQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(milliseconds);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => { if (!_closed) callback(); };
        return timer;
    }

    private static Visibility VisibleWhen(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void WakeControls()
    {
        if (_closed || _hideTimer is null) return;
        Root.SetHidden(false);
        if (ControlsBar.Visibility != Visibility.Visible)
            TopBar.Visibility = ControlsBar.Visibility = Visibility.Visible;
        _hideTimer.Stop();
        if (!_ended && !_taskbarSuppressed && _sessionReady) _hideTimer.Start();
    }

    private void HideControls()
    {
        if (Root.XamlRoot is not { } root || _taskbarSuppressed ||
            !PlaybackViewPolicy.CanHide(_ended, _pressedControls.Count > 0 || Timeline.IsSeeking,
                AnyPanelOpen || _speedMenuOpen || _manualMatchOpen,
                _keyboardNavigation && FocusManager.GetFocusedElement(root) is Control { FocusState: FocusState.Keyboard })) return;
        if (FocusManager.GetFocusedElement(root) is Control) Root.Focus(FocusState.Programmatic);
        _hideTimer.Stop();
        TopBar.Visibility = ControlsBar.Visibility = Visibility.Collapsed;
        RefreshCursorVisibility();
    }

    private void RefreshCursorVisibility()
    {
        if (_closed || _hideTimer is null) return;
        Root.SetHidden(PlaybackViewPolicy.HideCursor(ControlsBar.Visibility == Visibility.Collapsed,
            _running && _session is { UserPaused: false, IsStopping: false }, _playerActive, _pointerInside));
    }

    private MenuFlyout BuildSpeedMenu()
    {
        var menu = new MenuFlyout();
        foreach (var speed in SpeedPresets)
        {
            var item = new ToggleMenuFlyoutItem { Text = speed == 1 ? "正常  1×" : $"{speed:0.##}×" };
            item.Click += (_, _) =>
            {
                CancelRightArrow();
                _session?.SetSpeed(speed);
            };
            menu.Opening += (_, _) => item.IsChecked = Math.Abs(_speed - speed) < 0.01;
            menu.Items.Add(item);
        }
        menu.Opened += (_, _) =>
        {
            _speedMenuOpen = true;
            WakeControls();
        };
        menu.Closed += (_, _) =>
        {
            _speedMenuOpen = false;
            if (_closed) return;
            if (PlaybackOptions.Visibility == Visibility.Visible && CompactSpeed.Visibility == Visibility.Visible)
                CompactSpeed.Focus(FocusState.Programmatic);
            else Root.Focus(FocusState.Programmatic);
            WakeControls();
        };
        return menu;
    }

    private void LayoutControls(double width, double height)
    {
        if (PlaybackOptions is null || width <= 0) return;
        var margin = width < 440 ? 4 : 14;
        ControlsBar.Padding = new Thickness(margin, 16, margin, 6);
        QueueTransport.Visibility = VisibleWhen(width >= 740);
        EpisodeInfoButton.Visibility = VisibleWhen(width >= 820);
        CompactEpisodeInfo.Visibility = VisibleWhen(width < 820);
        VolumeSlider.Visibility = VisibleWhen(width >= 600);
        CompactVolume.Visibility = VisibleWhen(width < 600);
        ScreenshotButton.Visibility = VisibleWhen(width >= 540);
        CompactActions.Visibility = VisibleWhen(width < 540);
        SpeedButton.Visibility = VisibleWhen(width >= 480);
        CompactSpeed.Visibility = VisibleWhen(width < 480);
        DanmakuButton.Visibility = VisibleWhen(width >= 420);
        CompactDanmaku.Visibility = VisibleWhen(width < 420);
        MuteButton.Visibility = VisibleWhen(width >= 360);
        TimeText.Visibility = VisibleWhen(width >= 300);
        var panelWidth = Math.Max(0, width - 24);
        PlaybackOptions.Width = Math.Min(300, panelWidth);
        QueuePanel.Width = DanmakuPanel.Width = EpisodeInfoPanel.Width = Math.Min(360, panelWidth);
        var maxHeight = Math.Max(0, height - 128);
        PlaybackOptions.MaxHeight = maxHeight;
        PlayerDragRegion.Visibility = VisibleWhen(ExtendsContentIntoTitleBar && !_isFullscreen);
        TitleText.Margin = new Thickness(0, 0, PlayerDragRegion.Visibility == Visibility.Visible ? 148 : 14, 0);
    }

    private static void LabelButton(Button button, string name, string key)
    {
        AutomationProperties.SetName(button, name);
        ToolTipService.SetToolTip(button, $"{name} ({key})");
    }

    private void UpdatePlaybackControls()
    {
        if (_closed) return;
        var generation = _session?.LoadGeneration ?? 0;
        if (_controlGeneration != generation || _ended)
        {
            ResetBufferHint();
            StopTechnicalInfoSampling();
            ShowTechnicalInfo(null);
            if (_controlGeneration != generation)
            {
                ApplySubtitleStyleFromStore();
                ZoomSlider.Value = PlaybackViewPolicy.DefaultZoom;
                BrightnessSlider.Value = 0;
            }
            _loading = generation > 0 && !_ended;
            _buffering = false;
            UpdateBufferHint();
            if (generation > 0 && _controlGeneration != generation && !_ended && !_taskbarSuppressed)
                StatusText.Text = string.Empty;
            _controlGeneration = generation;
            CancelPointerActions();
            _displayedRunning = null;
            WakeControls();
        }
        Timeline.SetPosition(_lastPosition, _duration);
        var seekable = !_ended || (_endReason == "EOF" && HasCurrentMedia());
        if (Timeline.IsHitTestVisible != seekable) Timeline.IsHitTestVisible = seekable;
        if (Timeline.IsTabStop != seekable) Timeline.IsTabStop = seekable;
        if (_displayedSecond != (long)_lastPosition || _displayedDuration != (long)_duration ||
            _lastTimeText.Length == 0)
        {
            _displayedSecond = (long)_lastPosition;
            _displayedDuration = (long)_duration;
            _lastTimeText = $"{FormatTime(_lastPosition)} / {FormatTime(_duration)}";
            TimeText.Text = _lastTimeText;
        }
        if (_displayedRunning == _running) return;
        _displayedRunning = _running;
        UpdateTechnicalInfoSampling();
        PlayGlyph.Glyph = _running ? "\uE769" : "\uE768";
        var action = _ended && _endReason.StartsWith("ERROR", StringComparison.Ordinal) ? "重试" :
            _running ? "暂停" : _ended ? "重新播放" : "播放";
        LabelButton(PlayPauseButton, action, "空格");
        WakeControls();
    }

    private void UpdateVolumeIcon()
    {
        VolumeGlyph.Glyph = _muted || _volume <= 0 ? "\uE74F" : _volume < 34 ? "\uE993" :
            _volume < 67 ? "\uE994" : "\uE767";
        LabelButton(MuteButton, _muted ? "取消静音" : "静音", "M");
    }

    private void UpdateFullscreenButton()
    {
        FullscreenGlyph.Glyph = _isFullscreen ? "\uE73F" : "\uE740";
        LabelButton(FullscreenButton, _isFullscreen ? "退出全屏" : "全屏", "F");
        LayoutControls(Root.ActualWidth, Root.ActualHeight);
        WakeControls();
    }

    private void ReplayFrom(double position)
    {
        if (_currentPlayable?.MediaServerPlayback is not null && _playbackQueue?.PrepareItemAsync is not null)
        {
            StartQueueIndexSelection(_queueIndex, automatic: false, retryAt: position);
            return;
        }
        CancelQueueOperations();
        if (_currentPlayable is not null) LoadPlayable(_currentPlayable, position);
        else if (!string.IsNullOrEmpty(_currentFile)) LoadPath(_currentFile, position);
        else LoadTestPattern();
    }

    private void SeekTo(double seconds)
    {
        if (_closed || _taskbarSuppressed || _session is null ||
            !MediaControlPolicy.TryResolveSeekPosition(seconds, _duration, out var target)) return;
        if (_ended)
        {
            if (_endReason == "EOF" && HasCurrentMedia()) ReplayFrom(target);
            return;
        }
        CancelRightArrow();
        _lastPosition = target;
        _session.SeekAbsolute(target);
        UpdateTransportIndicators();
        WakeControls();
    }

    private void OnScrubChanged(bool dragging)
    {
        if (_closed) return;
        if (dragging)
        {
            CancelRightArrow();
            Root.Focus(FocusState.Programmatic);
        }
        WakeControls();
    }

    private void ShowSeekFeedback(double seconds)
        => ShowPlaybackHint(seconds >= 0 ? $"快进 {seconds:0} 秒" : $"后退 {-seconds:0} 秒");

    private void ShowPlaybackHint(string text)
    {
        SeekHintText.Text = text;
        SeekHint.Visibility = Visibility.Visible;
        _seekTimer.Stop();
        _seekTimer.Start();
        WakeControls();
    }

    private void UpdateQuickDanmaku(bool enabled)
    {
        DanmakuStrike.Visibility = VisibleWhen(!enabled);
        QuickDanmaku.Opacity = enabled ? 1 : 0.65;
        LabelButton(QuickDanmaku, enabled ? "关闭弹幕" : "开启弹幕", "D");
    }

    private void ToggleDanmaku()
    {
        PlayerDanmakuEnabledToggle.IsOn = !PlayerDanmakuEnabledToggle.IsOn;
        ShowPlaybackHint(PlayerDanmakuEnabledToggle.IsOn ? "已开启弹幕" : "已关闭弹幕");
    }

    private void QuickDanmaku_Click(object sender, RoutedEventArgs args)
    {
        ToggleDanmaku();
        Root.Focus(FocusState.Programmatic);
    }

    private void Options_Click(object sender, RoutedEventArgs args)
    {
        var opening = PlaybackOptions.Visibility != Visibility.Visible;
        ClosePanels();
        if (opening)
        {
            PlaybackOptions.Visibility = Visibility.Visible;
            OptionsTabs.SelectedItem?.Focus(FocusState.Programmatic);
        }
    }

    private void ClosePanels()
    {
        CloseEpisodeInfo();
        QueuePanel.Visibility = DanmakuPanel.Visibility = PlaybackOptions.Visibility = Visibility.Collapsed;
        Root.Focus(FocusState.Programmatic);
        WakeControls();
    }

    private void VideoPanel_Tapped(object sender, TappedRoutedEventArgs args)
    {
        if (AnyPanelOpen)
        {
            ClosePanels();
            return;
        }
        Root.Focus(FocusState.Programmatic);
        WakeControls();
        _tapTimer.Stop();
        _tapTimer.Interval = TimeSpan.FromMilliseconds(NativeMethods.GetDoubleClickTime());
        _tapTimer.Start();
    }

    private void VideoPanel_DoubleTapped(object sender, DoubleTappedRoutedEventArgs args)
    {
        _tapTimer.Stop();
        ToggleFullscreen();
    }

    private void CancelPointerActions()
    {
        _pressedControls.Clear();
        _tapTimer.Stop();
        Timeline.CancelScrub();
    }

    private void StopControls()
    {
        Root.SetHidden(false);
        StatusText.UnregisterPropertyChangedCallback(TextBlock.TextProperty, _statusToken);
        Timeline.SeekRequested -= SeekTo;
        Timeline.ScrubChanged -= OnScrubChanged;
        CancelPointerActions();
        _hideTimer.Stop();
        ResetBufferHint();
        _seekTimer.Stop();
        _statusTimer.Stop();
    }
}
