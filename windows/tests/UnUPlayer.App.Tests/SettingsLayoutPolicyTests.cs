using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class SettingsLayoutPolicyTests
{
    [Theory]
    [InlineData("presets", 350, 1, 2)]
    [InlineData("presets", 560, 2, 3)]
    [InlineData("options", 370, 1, 2)]
    [InlineData("options", 760, 2, 4)]
    [InlineData("thumbs", 630, 1, 3)]
    [InlineData("sliders", 360, 1, 2)]
    [InlineData("colors", 760, 1, 2)]
    [InlineData("danmaku", 460, 1, 2)]
    public void ColumnsFitCardContent(string kind, double threshold, int narrow, int wide)
    {
        Assert.Equal(narrow, SettingsLayoutPolicy.Columns(kind, threshold - 1));
        Assert.Equal(wide, SettingsLayoutPolicy.Columns(kind, threshold));
    }
}
