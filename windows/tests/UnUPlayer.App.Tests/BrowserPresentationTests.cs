using UnUPlayer.App.Media;
using UnUPlayer.App.WebDav;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class BrowserPresentationTests
{
    [Theory]
    [InlineData(long.MaxValue)]
    [InlineData(253402300800000L)]
    [InlineData(-1)]
    public void InvalidServerDateDoesNotBreakItemTemplate(long modified)
    {
        var entry = new MediaEntry("a.mkv", "/a.mkv", false, 100, modified);
        Assert.Equal("100 B", entry.DetailText);
    }

    [Theory]
    [InlineData(401, "认证")]
    [InlineData(403, "权限")]
    [InlineData(404, "移动")]
    [InlineData(503, "暂时")]
    public void FriendlyMessageDoesNotExposeServerDetails(int status, string hint)
    {
        var error = new WebDavException("private-path", statusCode: status);
        var message = BrowserDirectory.WebDavFailure(error);
        Assert.Contains(hint, message);
        Assert.DoesNotContain("private-path", message);
    }

    [Fact]
    public void RepeatedLabelsRetainTheirEncodedAncestorPaths()
    {
        var crumbs = BrowserCrumb.Build(MediaSourceKind.WebDav, "/", "/A%20B/A%20B/");
        Assert.Equal(["根目录", "A B", "A B"], crumbs.Select(item => item.Label).ToArray());
        Assert.Equal("/A%20B/", crumbs[1].Path);
        Assert.Equal("/A%20B/A%20B/", crumbs[2].Path);
    }
}
