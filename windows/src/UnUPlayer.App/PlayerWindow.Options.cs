using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using UnUPlayer.App.Player;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

public sealed partial class PlayerWindow
{
    private readonly PlaybackSubtitleEdits _subtitleEdits = new();
    private bool _syncingOptions;
    private DispatcherQueueTimer _technicalTimer = null!;
    private CancellationTokenSource? _technicalLifetime;
    private VideoFrameSample? _previousVideoSample;
    private TechnicalSampling _sampling;
    private long _optionsVisibilityToken;

    private void InitializePlaybackOptions()
    {
        ZoomSlider.Maximum = PlaybackViewPolicy.MaxZoom;
        ZoomSlider.Minimum = PlaybackViewPolicy.MinZoom;
        ZoomSlider.Value = PlaybackViewPolicy.DefaultZoom;
        ZoomSlider.ValueChanged += (_, args) =>
        {
            var percent = (int)Math.Round(args.NewValue);
            ZoomText.Text = $"画面缩放  {percent}%";
            ResetZoom.IsEnabled = percent != PlaybackViewPolicy.DefaultZoom;
            _session?.SetVideoZoom(percent);
        };
        BrightnessSlider.Minimum = PlaybackViewPolicy.MinBrightness;
        BrightnessSlider.Maximum = PlaybackViewPolicy.MaxBrightness;
        BrightnessSlider.ValueChanged += (_, args) =>
        {
            var value = (int)Math.Round(args.NewValue);
            BrightnessText.Text = $"画面亮度  {value:+0;-0;0}";
            ResetBrightness.IsEnabled = value != 0;
            _session?.SetVideoBrightness(value);
        };
        _technicalTimer = Once(1000, RequestTechnicalInfo);
        PerformanceToggle.Toggled += (_, _) => UpdateTechnicalInfoSampling();
        _optionsVisibilityToken = PlaybackOptions.RegisterPropertyChangedCallback(
            UIElement.VisibilityProperty, (_, _) => UpdateTechnicalInfoSampling());
        OptionsTabs.SelectedItem = PlaybackTab;
        OptionsTabs.SelectionChanged += (tabs, _) =>
        {
            if (tabs.SelectedItem is not { } tab) return;
            PlaybackPage.Visibility = VisibleWhen(tab == PlaybackTab);
            SubtitlePage.Visibility = VisibleWhen(tab == SubtitleTab);
            KeyboardPage.Visibility = VisibleWhen(tab == KeyboardTab);
            TechnicalPage.Visibility = VisibleWhen(tab == TechnicalTab);
            UpdateTechnicalInfoSampling();
            OptionsScroll.ChangeView(null, 0, null, true);
        };

        foreach (var seconds in PlaybackSettings.SeekSteps)
            SeekStepCombo.Items.Add(new ComboBoxItem { Content = $"{seconds} 秒", Tag = seconds });
        foreach (var percent in PlaybackSettings.HoldSpeedsPercent)
            HoldSpeedCombo.Items.Add(new ComboBoxItem { Content = $"{percent / 100d:0.#}×", Tag = percent });
        SeekStepCombo.SelectionChanged += KeyboardPreferenceChanged;
        HoldSpeedCombo.SelectionChanged += KeyboardPreferenceChanged;

        SubtitleScale.Minimum = SubtitleStyle.MinScale;
        SubtitleScale.Maximum = SubtitleStyle.MaxScale;
        SubtitleBorder.Minimum = SubtitleStyle.MinBorderSize;
        SubtitleBorder.Maximum = SubtitleStyle.MaxBorderSize;
        SubtitleScale.ValueChanged += (_, args) =>
        {
            if (_syncingOptions) return;
            _subtitleEdits.Scale = args.NewValue;
            ApplySubtitleStyleFromStore();
        };
        SubtitleBorder.ValueChanged += (_, args) =>
        {
            if (_syncingOptions) return;
            _subtitleEdits.BorderSize = args.NewValue;
            ApplySubtitleStyleFromStore();
        };
        SubtitleBold.Click += (_, _) =>
        {
            _subtitleEdits.Bold = SubtitleBold.IsChecked;
            ApplySubtitleStyleFromStore();
        };
    }

    private void ResetZoom_Click(object sender, RoutedEventArgs args) =>
        ZoomSlider.Value = PlaybackViewPolicy.DefaultZoom;

    private void AdjustZoom(int delta)
    {
        ZoomSlider.Value = delta == 0 ? PlaybackViewPolicy.DefaultZoom :
            Math.Clamp(ZoomSlider.Value + delta, ZoomSlider.Minimum, ZoomSlider.Maximum);
        ShowPlaybackHint(ZoomText.Text);
    }

    private void ResetBrightness_Click(object sender, RoutedEventArgs args) => BrightnessSlider.Value = 0;

    private bool ShowPerformanceOverlay => PerformanceToggle.IsOn && Root.ActualHeight >= 175;

    private TechnicalSampling CurrentSampling() => PlaybackViewPolicy.Sampling(
        !_closed && _sessionReady && !_loading && !_ended && !_taskbarSuppressed &&
        _session is { IsStopping: false, LoadGeneration: > 0 } && _appWindow.IsVisible &&
        _appWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized },
        _running, PlaybackOptions.Visibility == Visibility.Visible && OptionsTabs.SelectedItem == TechnicalTab,
        ShowPerformanceOverlay);

    private void UpdateTechnicalInfoSampling()
    {
        var mode = CurrentSampling();
        PerformanceHint.Visibility = VisibleWhen(ShowPerformanceOverlay &&
            mode is TechnicalSampling.Overlay or TechnicalSampling.Details);
        if (mode == _sampling) return;
        var previous = _previousVideoSample;
        StopTechnicalInfoSampling();
        if (mode == TechnicalSampling.None) return;
        _sampling = mode;
        _technicalLifetime = new CancellationTokenSource();
        // 信息页和常驻浮层之间切换时沿用连续样本，暂停恢复或换片必须重新起算。
        if (mode != TechnicalSampling.Snapshot && previous?.Generation == _session?.LoadGeneration)
            _previousVideoSample = previous;
        if (_previousVideoSample is null) PerformanceText.Text = "正在采样…";
        RequestTechnicalInfo();
    }

    private void StopTechnicalInfoSampling()
    {
        if (_technicalLifetime is null) return;
        _technicalTimer.Stop();
        _technicalLifetime.Cancel();
        _technicalLifetime.Dispose();
        _technicalLifetime = null;
        _sampling = TechnicalSampling.None;
        _previousVideoSample = null;
    }

    private void RequestTechnicalInfo()
    {
        if (_technicalLifetime is not { } lifetime || _sampling != CurrentSampling())
        {
            UpdateTechnicalInfoSampling();
            return;
        }
        // 一次只排一个读取请求。事件线程返回后再开始下一次计时，繁忙时不会积压。
        _session!.RequestTechnicalInfo(_previousVideoSample, _sampling == TechnicalSampling.Overlay, lifetime.Token, info =>
        {
            if (!ReferenceEquals(_technicalLifetime, lifetime)) return;
            if (_sampling != CurrentSampling())
            {
                UpdateTechnicalInfoSampling();
                return;
            }
            ShowTechnicalInfo(info);
            if (_sampling != TechnicalSampling.Snapshot) _technicalTimer.Start();
        });
    }

    private void ShowTechnicalInfo(MediaTechnicalInfo? info)
    {
        if (PerformanceHint.Visibility == Visibility.Visible && info is not null)
        {
            var rate = info.Sample.FramesPerSecond(_previousVideoSample);
            var fps = rate.HasValue ? $"{rate:0.#} fps" : "采样中";
            PerformanceText.Text = $"{fps}  ·  丢帧 {Math.Max(0, _session!.DroppedFrames)}";
        }
        _previousVideoSample = _sampling == TechnicalSampling.Snapshot ? null : info?.Sample;
        if (_sampling == TechnicalSampling.Overlay) return;
        TechnicalVideo.Text = info?.Video ?? "未知";
        TechnicalRendering.Text = info?.Rendering ?? "未知";
        TechnicalAudio.Text = info?.Audio ?? "未知";
    }

    private void SyncKeyboardOptions()
    {
        var settings = SettingsStore.Current.Playback;
        Timeline.SeekStepSeconds = settings.SeekStepSeconds;
        _syncingOptions = true;
        try
        {
            Select(SeekStepCombo, settings.SeekStepSeconds);
            Select(HoldSpeedCombo, settings.HoldSpeedPercent);
        }
        finally
        {
            _syncingOptions = false;
        }

        static void Select(ComboBox combo, int value)
        {
            foreach (var item in combo.Items.OfType<ComboBoxItem>())
            {
                if (item.Tag is not int tag || tag != value) continue;
                combo.SelectedItem = item;
                break;
            }
        }
    }

    private void KeyboardPreferenceChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_closed || _syncingOptions || sender is not ComboBox { SelectedItem: ComboBoxItem { Tag: int value } })
            return;
        var settings = SettingsStore.Current.Playback;
        if (ReferenceEquals(sender, SeekStepCombo))
        {
            if (settings.SeekStepSeconds == value) return;
            settings.SeekStepSeconds = value;
        }
        else
        {
            if (settings.HoldSpeedPercent == value) return;
            settings.HoldSpeedPercent = value;
        }
        SettingsStore.RequestSave();
    }

    private void SyncSubtitleOptions(SubtitleStyleSnapshot style)
    {
        _syncingOptions = true;
        try
        {
            SubtitleScale.Value = style.Scale;
            SubtitleScaleText.Text = $"{style.Scale:0.0}×";
            SubtitleBorder.Value = style.BorderSize;
            SubtitleBorderText.Text = $"{style.BorderSize:0.0}";
            SubtitleBold.IsChecked = style.Bold;
            ResetSubtitle.IsEnabled = _subtitleEdits.HasChanges;
        }
        finally
        {
            _syncingOptions = false;
        }
    }

    private void ResetSubtitle_Click(object sender, RoutedEventArgs args)
    {
        _subtitleEdits.Clear();
        ApplySubtitleStyleFromStore();
    }
}
