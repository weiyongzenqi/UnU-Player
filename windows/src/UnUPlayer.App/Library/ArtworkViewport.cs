namespace UnUPlayer.App.Library;

// 使用相对「适应窗口」的缩放倍率。位移以视口中心为原点，缩放时保持指针下的像素不动。
internal sealed class ArtworkViewport
{
    internal const double Minimum = 0.25;
    internal const double Maximum = 12;
    private double _width;
    private double _height;
    private double _fitWidth;
    private double _fitHeight;
    internal double Zoom { get; private set; } = 1;
    internal double X { get; private set; }
    internal double Y { get; private set; }
    internal bool CanPan => _fitWidth * Zoom > _width || _fitHeight * Zoom > _height;

    internal void Arrange(double width, double height, double imageWidth, double imageHeight)
    {
        if (!(width > 0 && height > 0 && imageWidth > 0 && imageHeight > 0)) return;
        var fit = Math.Min(width / imageWidth, height / imageHeight);
        var ratio = _fitWidth > 0 ? imageWidth * fit / _fitWidth : 1;
        _width = width;
        _height = height;
        _fitWidth = imageWidth * fit;
        _fitHeight = imageHeight * fit;
        MoveTo(X * ratio, Y * ratio);
    }

    internal void Reset()
    {
        Zoom = 1;
        X = Y = 0;
    }

    internal void ZoomBy(double factor, double? pointerX = null, double? pointerY = null)
    {
        if (!double.IsFinite(factor) || factor <= 0) return;
        var next = Math.Clamp(Zoom * factor, Minimum, Maximum);
        var ratio = next / Zoom;
        Zoom = next;
        var pivotX = (pointerX ?? _width / 2) - _width / 2;
        var pivotY = (pointerY ?? _height / 2) - _height / 2;
        MoveTo(X * ratio + pivotX * (1 - ratio), Y * ratio + pivotY * (1 - ratio));
    }

    internal void Pan(double dx, double dy) => MoveTo(X + dx, Y + dy);

    private void MoveTo(double x, double y)
    {
        var maxX = Math.Max(0, (_fitWidth * Zoom - _width) / 2);
        var maxY = Math.Max(0, (_fitHeight * Zoom - _height) / 2);
        X = Math.Clamp(x, -maxX, maxX);
        Y = Math.Clamp(y, -maxY, maxY);
    }
}
