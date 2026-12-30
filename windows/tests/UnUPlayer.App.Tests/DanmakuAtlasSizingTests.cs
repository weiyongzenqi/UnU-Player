using System.Numerics;
using UnUPlayer.App.Danmaku;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class DanmakuAtlasSizingTests
{
    [Theory]
    [InlineData(1, 1)]
    [InlineData(588, 64)]
    [InlineData(2046, 2046)]
    public void FittingTextKeepsNativePixels(int width, int height)
    {
        var size = Assert.IsType<DanmakuTextAtlas.RegionSize>(DanmakuTextAtlas.SizeFor(width, height));
        Assert.Equal(width, size.RasterWidth);
        Assert.Equal(width, size.Width);
        Assert.Equal(height, size.Height);
        Assert.Equal(Matrix3x2.Identity, size.RasterTransform(17));
    }

    [Theory]
    [InlineData(2047)]
    [InlineData(2408)]
    [InlineData(4092)]
    [InlineData(8184)]
    public void WideTextFitsOneRowWithoutChangingLaneGeometry(int width)
    {
        const int left = 1;
        const int height = 83;
        var size = Assert.IsType<DanmakuTextAtlas.RegionSize>(DanmakuTextAtlas.SizeFor(width, height));
        Assert.Equal(width, size.Width);
        Assert.Equal(height, size.Height);
        Assert.Equal(2046, size.RasterWidth);
        var transform = size.RasterTransform(left);
        var start = Vector2.Transform(new Vector2(left, 23), transform);
        var end = Vector2.Transform(new Vector2(left + width, 23 + height), transform);
        Assert.Equal(left, start.X, 3);
        Assert.Equal(left + size.RasterWidth, end.X, 3);
        Assert.Equal(23f, start.Y);
        Assert.Equal(23f + height, end.Y);
    }

    [Theory]
    [InlineData(0, 83)]
    [InlineData(200, -1)]
    [InlineData(2047, 2047)]
    [InlineData(8185, 83)]
    [InlineData(int.MaxValue, 83)]
    public void InvalidOrExcessiveDimensionsAreSkipped(int width, int height)
    {
        Assert.Null(DanmakuTextAtlas.SizeFor(width, height));
    }
}
