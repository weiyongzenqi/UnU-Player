using UnUPlayer.App.Schedule;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class SchedulePosterLayoutTests
{
    [Theory]
    [InlineData(280, "normal", 1)]
    [InlineData(400, "normal", 2)]
    [InlineData(960, "normal", 5)]
    [InlineData(960, "compact", 6)]
    [InlineData(960, "relaxed", 4)]
    [InlineData(1920, "normal", 10)]
    public void PosterColumnsFitViewportAndKeepImageRatio(double viewport, string density, int expected)
    {
        var layout = SchedulePosterLayout.Measure(viewport, density);
        Assert.Equal(expected, layout.Columns);
        Assert.InRange(viewport - 18 - layout.Columns * layout.Width, 0, layout.Columns - 1);
        Assert.Equal(1.5, (layout.Height - 10) / (layout.Width - 10));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(0)]
    public void UnmeasuredViewportHasFinitePositiveFallback(double viewport)
    {
        var layout = SchedulePosterLayout.Measure(viewport, "normal");
        Assert.Equal(1, layout.Columns);
        Assert.True(double.IsFinite(layout.Height) && layout.Height > 10);
    }
}
