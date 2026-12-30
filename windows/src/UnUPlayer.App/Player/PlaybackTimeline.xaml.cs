using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI;

namespace UnUPlayer.App.Player;

public sealed partial class PlaybackTimeline : UserControl
{
    private readonly PlaybackTimelineState _state = new();
    private Pointer? _captured;
    private double? _hoverX;
    private long _previewSecond = -1;

    public event Action<double>? SeekRequested;
    public event Action<bool>? ScrubChanged;
    public bool IsSeeking => _state.IsSeeking;
    internal int SeekStepSeconds { get; set; } = Services.PlaybackSettings.DefaultSeekStepSeconds;

    public PlaybackTimeline()
    {
        InitializeComponent();
        Surface.SizeChanged += (_, _) => Draw();
        Unloaded += (_, _) => CancelScrub();
        SetPosition(0, 0);
    }

    public void SetAccent(Color color)
    {
        Played.Background = Knob.Stroke = new SolidColorBrush(color);
    }

    public void SetPosition(double position, double duration)
    {
        if (!(duration > 0 && double.IsFinite(duration))) CancelScrub();
        _state.Update(position, duration);
        if (IsEnabled != (_state.Duration > 0))
        {
            IsEnabled = _state.Duration > 0;
            Knob.Visibility = IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            Surface.Opacity = IsEnabled ? 1 : 0.5;
        }
        Draw();
    }

    private void Draw()
    {
        var width = Surface.ActualWidth;
        var x = _state.Duration > 0 ? width * (_state.Position / _state.Duration) : 0;
        Played.Width = x;
        KnobOffset.X = PlaybackTimelineState.BubbleLeft(x, width, Knob.Width);
        if (_hoverX is not double hover || _state.Duration <= 0 || width <= 0)
        {
            Track.Height = 4;
            Bubble.Visibility = Visibility.Collapsed;
            return;
        }
        Track.Height = 6;
        var seconds = (long)(PlaybackTimelineState.Fraction(hover, width) * _state.Duration);
        if (_previewSecond != seconds)
        {
            _previewSecond = seconds;
            PreviewTime.Text = PlaybackTimelineState.FormatTime(seconds);
        }
        Bubble.Width = Math.Min(width, seconds >= 3600 ? 90 : 62);
        BubbleOffset.X = PlaybackTimelineState.BubbleLeft(hover, width, Bubble.Width);
        Bubble.Visibility = Visibility.Visible;
    }

    private void Surface_Pressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(Surface);
        if (_captured is not null || !IsEnabled || Surface.ActualWidth <= 0 ||
            !point.Properties.IsLeftButtonPressed || !Surface.CapturePointer(e.Pointer)) return;
        _captured = e.Pointer;
        _hoverX = point.Position.X;
        _state.Preview(point.Position.X, Surface.ActualWidth);
        e.Handled = true;
        Draw();
        ScrubChanged?.Invoke(true);
    }

    private void Surface_Moved(object sender, PointerRoutedEventArgs e)
    {
        if (_captured is not null && _captured.PointerId != e.Pointer.PointerId) return;
        var x = e.GetCurrentPoint(Surface).Position.X;
        _hoverX = x;
        if (IsSeeking) _state.Preview(x, Surface.ActualWidth);
        Draw();
    }

    private void Surface_Exited(object sender, PointerRoutedEventArgs e)
    {
        if (IsSeeking) return;
        _hoverX = null;
        Draw();
    }

    private void Surface_Released(object sender, PointerRoutedEventArgs e)
    {
        if (_captured?.PointerId != e.Pointer.PointerId) return;
        e.Handled = true;
        _state.Preview(e.GetCurrentPoint(Surface).Position.X, Surface.ActualWidth);
        EndScrub(commit: Surface.ActualWidth > 0);
    }

    private void Surface_Canceled(object sender, PointerRoutedEventArgs e)
    {
        if (_captured?.PointerId == e.Pointer.PointerId) CancelScrub();
    }

    public void CancelScrub() => EndScrub(commit: false);

    private void EndScrub(bool commit)
    {
        if (_captured is null && _hoverX is null) return;
        var pointer = _captured;
        _captured = null;
        _hoverX = null;
        var target = _state.Finish(commit);
        Draw();
        if (pointer is null) return;
        // 释放捕获可能同步触发 CaptureLost，必须先结束当前拖动。
        Surface.ReleasePointerCapture(pointer);
        ScrubChanged?.Invoke(false);
        if (target.HasValue) SeekRequested?.Invoke(target.Value);
    }

    protected override void OnKeyDown(KeyRoutedEventArgs e)
    {
        double? target = e.Key switch
        {
            VirtualKey.Left or VirtualKey.Down => _state.Position - SeekStepSeconds,
            VirtualKey.Right or VirtualKey.Up => _state.Position + SeekStepSeconds,
            VirtualKey.Home => 0,
            VirtualKey.End => _state.Duration,
            _ => null,
        };
        if (target.HasValue)
        {
            e.Handled = true;
            RequestSeek(target.Value);
        }
        else if (IsSeeking && e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            CancelScrub();
        }
        else base.OnKeyDown(e);
    }

    private void RequestSeek(double seconds)
    {
        if (!IsEnabled || IsSeeking || !double.IsFinite(seconds)) return;
        var previous = _state.Position;
        SetPosition(seconds, _state.Duration);
        if (FrameworkElementAutomationPeer.FromElement(this) is TimelinePeer peer)
            peer.RaisePropertyChangedEvent(RangeValuePatternIdentifiers.ValueProperty, previous, _state.Position);
        SeekRequested?.Invoke(_state.Position);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new TimelinePeer(this);

    private sealed partial class TimelinePeer : FrameworkElementAutomationPeer, IRangeValueProvider
    {
        public TimelinePeer(PlaybackTimeline timeline) : base(timeline) { }
        private PlaybackTimeline Timeline => (PlaybackTimeline)Owner;
        protected override string GetClassNameCore() => nameof(PlaybackTimeline);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;
        protected override object GetPatternCore(PatternInterface pattern) =>
            pattern == PatternInterface.RangeValue ? this : base.GetPatternCore(pattern);
        public bool IsReadOnly => !Timeline.IsEnabled || Timeline.IsSeeking;
        public double SmallChange => Timeline.SeekStepSeconds;
        public double LargeChange => Math.Max(30, Timeline.SeekStepSeconds);
        public double Minimum => 0;
        public double Maximum => Timeline._state.Duration;
        public double Value => Timeline._state.Position;
        public void SetValue(double value) => Timeline.RequestSeek(value);
    }
}
