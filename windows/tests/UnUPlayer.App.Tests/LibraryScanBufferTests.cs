using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LibraryScanBufferTests
{
    private static LibraryShowSummary Preview(string id, string? path = null) =>
        new(id, "source", "webdav", "样本", null, null, null, path, [], 1, 2, 1, null, 0, false)
            { IsScanPreview = true, ShowPath = "/test/" + id };

    [Fact]
    public void FirstPreviewSignalIgnoresDirectoryNotificationsAndSurvivesHiddenRead()
    {
        var buffer = new LibraryScanBuffer();
        var first = buffer.FirstPreview;
        buffer.Report(new(1, 0, 0, null));
        Assert.True(buffer.Changed.IsCompleted);
        Assert.False(first.IsCompleted);
        buffer.Read(false);
        buffer.Report(new(2, 1, 2, Preview("a")));
        buffer.Read(false);
        Assert.True(first.IsCompletedSuccessfully);
        Assert.Equal("a", Assert.Single(buffer.Read(true).Previews!).Id);
    }

    [Fact]
    public void CoalescesWhileHiddenAndUsesLatestCoverWithoutDuplicatingShows()
    {
        var buffer = new LibraryScanBuffer();
        var first = buffer.Changed;
        Assert.False(first.IsCompleted);
        buffer.Report(new(1, 1, 2, Preview("a")));
        buffer.Report(new(2, 2, 4, Preview("b")));
        buffer.Report(new(2, 2, 4, Preview("a", "cached")));
        Assert.True(first.IsCompleted);
        var hidden = buffer.Read(false);
        Assert.Null(hidden.Previews);
        Assert.Equal(4, hidden.Progress.Episodes);
        Assert.False(buffer.Changed.IsCompleted);

        var visible = buffer.Read(true);
        Assert.Equal(["a", "b"], visible.Previews!.Select(show => show.Id));
        Assert.Equal("cached", visible.Previews![0].PosterPath);
        buffer.Report(new(3, 2, 4, null));
        Assert.Same(visible.Previews, buffer.Read(true).Previews);
        buffer.Report(new(4, 3, 6, Preview("c")));
        Assert.Equal(3, buffer.Read(true).Previews!.Count);
        Assert.Equal(2, visible.Previews.Count);
    }

    [Fact]
    public async Task FastProducerDoesNotLoseLastSignalOrKeepPreviousRootAlive()
    {
        var buffer = new LibraryScanBuffer();
        var first = buffer.Changed;
        await Task.Run(() =>
        {
            for (var i = 1; i <= 1000; i++) buffer.Report(new(i, i, i * 2, Preview(i.ToString())));
        });
        await first.WaitAsync(TimeSpan.FromSeconds(1));
        var (progress, shows) = buffer.Read(true);
        Assert.Equal(1000, progress.Directories);
        Assert.Equal(1000, shows!.Count);
        var next = new LibraryScanBuffer();
        buffer.Report(new(1001, 1001, 2002, Preview("late")));
        Assert.Empty(next.Read(true).Previews!);
        Assert.False(next.Changed.IsCompleted);
    }
}
