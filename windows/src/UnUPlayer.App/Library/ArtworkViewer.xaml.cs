using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using UnUPlayer.App.Services;
using Windows.Foundation;
using Windows.Storage.Pickers;
using Windows.System;

namespace UnUPlayer.App.Library;

public sealed partial class ArtworkViewer : UserControl
{
    private const double ZoomStep = 1.2;
    private const string Help = "滚轮缩放  ·  拖动平移  ·  双击复位  ·  Esc 关闭";
    private readonly ArtworkViewport _view = new();
    private CancellationTokenSource? _load;
    private ArtworkOriginal? _original;
    private ArtworkOriginal? _saving;
    private Control? _previousFocus;
    private nint _hwnd;
    private Pointer? _captured;
    private Point _last;

    internal bool IsOpen => Visibility == Visibility.Visible;
    internal bool IsReady => IsOpen && _original is not null;
    internal double ZoomFactor => _view.Zoom;

    public ArtworkViewer()
    {
        InitializeComponent();
        Unloaded += (_, _) => Dismiss(restoreFocus: false);
    }

    internal void Show(string path, string? caption, nint hwnd)
    {
        if (!IsOpen && XamlRoot is { } root) _previousFocus = FocusManager.GetFocusedElement(root) as Control;
        ClearPicture();
        _hwnd = hwnd;
        Caption.Text = string.IsNullOrWhiteSpace(caption) ? "查看大图" : caption;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Picture, Caption.Text);
        Resolution.Text = ErrorMessage.Text = string.Empty;
        Hint.Text = Help;
        Spinner.IsActive = true;
        Visibility = Visibility.Visible;
        CloseButton.Focus(FocusState.Programmatic);
        _ = LoadPictureAsync(path);
    }

    internal void Dismiss(bool restoreFocus = true)
    {
        if (!IsOpen) return;
        ClearPicture();
        Spinner.IsActive = false;
        Visibility = Visibility.Collapsed;
        var target = _previousFocus;
        _previousFocus = null;
        if (restoreFocus && target is { IsLoaded: true, IsEnabled: true, Visibility: Visibility.Visible })
            target.Focus(FocusState.Programmatic);
    }

    private void ClearPicture()
    {
        EndPan();
        _load?.Cancel();
        _load = null;
        Picture.Source = null;
        if (_original != _saving) _original?.Dispose();
        _original = null;
        _view.Reset();
        RefreshTransform();
        Save.IsEnabled = false;
    }

    private async Task LoadPictureAsync(string path)
    {
        using var request = _load = new CancellationTokenSource();
        var token = request.Token;
        ArtworkOriginal? pending = null;
        try
        {
            pending = await Task.Run(() => ArtworkOriginal.OpenAsync(path, token), token);
            token.ThrowIfCancellationRequested();
            var bitmap = new BitmapImage
            {
                AutoPlay = false,
                DecodePixelWidth = pending.DecodeWidth,
                DecodePixelHeight = pending.DecodeHeight,
            };
            using var preview = pending.Stream.CloneStream();
            preview.Seek(0);
            await bitmap.SetSourceAsync(preview).AsTask(token);
            token.ThrowIfCancellationRequested();
            _original = pending;
            pending = null;
            Picture.Source = bitmap;
            Resolution.Text = _original.Dimensions;
            Save.IsEnabled = _saving is null;
            FitSurface();
            if (new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
            {
                var animation = new DoubleAnimation
                {
                    From = 0, To = 1, Duration = TimeSpan.FromMilliseconds(150), FillBehavior = FillBehavior.Stop,
                };
                Storyboard.SetTarget(animation, Picture);
                Storyboard.SetTargetProperty(animation, "Opacity");
                var storyboard = new Storyboard();
                storyboard.Children.Add(animation);
                storyboard.Begin();
            }
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            ErrorMessage.Text = "无法打开这张图片，请检查文件是否仍可用。";
            Hint.Text = "按 Esc 返回详情";
            AppLog.Warn($"打开大图失败（{ex.GetType().Name}）");
        }
        finally
        {
            pending?.Dispose();
            if (_load == request)
            {
                _load = null;
                Spinner.IsActive = false;
            }
        }
    }

    private void Surface_SizeChanged(object sender, SizeChangedEventArgs args) => FitSurface();

    private void FitSurface()
    {
        ViewportClip.Rect = new Rect(0, 0, Surface.ActualWidth, Surface.ActualHeight);
        if (Picture.Source is BitmapImage bitmap)
        {
            _view.Arrange(Surface.ActualWidth, Surface.ActualHeight, bitmap.PixelWidth, bitmap.PixelHeight);
            RefreshTransform();
        }
    }

    private void RefreshTransform()
    {
        Transform.ScaleX = Transform.ScaleY = _view.Zoom;
        Transform.TranslateX = _view.X;
        Transform.TranslateY = _view.Y;
        ZoomIn.IsEnabled = IsReady && _view.Zoom < ArtworkViewport.Maximum;
        ZoomOut.IsEnabled = IsReady && _view.Zoom > ArtworkViewport.Minimum;
        ZoomLabel.IsEnabled = IsReady;
        ZoomLabel.Content = $"{_view.Zoom * 100:0}%";
    }

    internal void ZoomBy(double factor) => ZoomAt(factor, null);

    private void ZoomAt(double factor, Point? point)
    {
        if (!IsReady) return;
        _view.ZoomBy(factor, point?.X, point?.Y);
        RefreshTransform();
    }

    private void ResetZoom()
    {
        EndPan();
        _view.Reset();
        RefreshTransform();
    }

    private void Surface_Wheel(object sender, PointerRoutedEventArgs e)
    {
        e.Handled = true;
        var point = e.GetCurrentPoint(Surface);
        ZoomAt(Math.Pow(ZoomStep, point.Properties.MouseWheelDelta / 120d), point.Position);
    }

    private void Surface_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        e.Handled = true;
        ResetZoom();
    }

    private void Surface_Pressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(Surface);
        if (!IsReady || !_view.CanPan || _captured is not null || !point.Properties.IsLeftButtonPressed ||
            !Surface.CapturePointer(e.Pointer)) return;
        _captured = e.Pointer;
        _last = point.Position;
        e.Handled = true;
    }

    private void Surface_Moved(object sender, PointerRoutedEventArgs e)
    {
        if (_captured?.PointerId != e.Pointer.PointerId) return;
        var position = e.GetCurrentPoint(Surface).Position;
        _view.Pan(position.X - _last.X, position.Y - _last.Y);
        _last = position;
        // 拖动只更新合成位移，不重新布局图片和缩放按钮。
        Transform.TranslateX = _view.X;
        Transform.TranslateY = _view.Y;
        e.Handled = true;
    }

    private void Surface_Released(object sender, PointerRoutedEventArgs e)
    {
        if (_captured?.PointerId == e.Pointer.PointerId) EndPan();
    }

    private void EndPan()
    {
        var pointer = _captured;
        _captured = null;
        if (pointer is not null) Surface.ReleasePointerCapture(pointer);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Dismiss();
    private void ZoomIn_Click(object sender, RoutedEventArgs e) => ZoomBy(ZoomStep);
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => ZoomBy(1 / ZoomStep);
    private void Fit_Click(object sender, RoutedEventArgs e) => ResetZoom();

    protected override void OnKeyDown(KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Escape: Dismiss(); break;
            case VirtualKey.Add or (VirtualKey)0xBB: ZoomBy(ZoomStep); break;
            case VirtualKey.Subtract or (VirtualKey)0xBD: ZoomBy(1 / ZoomStep); break;
            case VirtualKey.Number0 or VirtualKey.NumberPad0: ResetZoom(); break;
            default: base.OnKeyDown(e); return;
        }
        e.Handled = true;
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_original is not { } original || _saving is not null) return;
        _saving = original;
        Save.IsEnabled = false;
        Hint.Text = Help;
        try
        {
            var picker = new FileSavePicker { SuggestedFileName = ArtworkOriginal.SuggestedName(Caption.Text) };
            picker.FileTypeChoices.Add("图片文件", new List<string> { original.Extension });
            WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
            var target = await picker.PickSaveFileAsync();
            if (target is null || _original != original) return;
            Hint.Text = "正在保存…";
            await Task.Run(() => original.SaveAsync(target));
            if (_original == original) Hint.Text = "图片已保存";
        }
        catch (Exception ex)
        {
            if (_original == original) Hint.Text = "保存失败，请检查文件类型，或选择其他目录";
            AppLog.Warn($"保存图片失败（{ex.GetType().Name}）");
        }
        finally
        {
            _saving = null;
            if (_original != original) original.Dispose();
            if (IsOpen) Save.IsEnabled = IsReady;
        }
    }
}
