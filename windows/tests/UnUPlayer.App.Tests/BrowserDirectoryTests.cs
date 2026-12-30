using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class BrowserDirectoryTests
{
    private static readonly MediaEntry[] Entries =
    [
        new("S10.mkv", "/10", false, 20, 30),
        new("S2.mkv", "/2", false, 30, 10),
        new("S02.mkv", "/02", false, 20, 30),
        new("S20", "/20", true, 0, 20),
    ];

    [Theory]
    [InlineData("default", "0123")]
    [InlineData("name_asc", "1203")]
    [InlineData("name_desc", "3021")]
    [InlineData("modified_desc", "2031")]
    [InlineData("modified_asc", "1320")]
    [InlineData("size_desc", "1203")]
    [InlineData("size_asc", "3201")]
    public void SortMatchesPresetAndPreservesMediaObjects(string sort, string indices)
    {
        var result = new BrowserDirectory(Entries).Project(sort, "", default);
        Assert.Equal(indices.Length, result.Visible.Count);
        for (var i = 0; i < indices.Length; i++)
            Assert.Same(Entries[indices[i] - '0'], result.Visible[i]);
    }

    [Fact]
    public void FilterUsesOnlyFileNamesAndClearingRestoresSourceOrderAndQueueIdentity()
    {
        var sorted = new BrowserDirectory(Entries).Project("name_asc", "", default);
        var filtered = sorted.Project("name_asc", "  .MKV ", default);
        Assert.Equal(4, filtered.Count);
        Assert.Equal(3, filtered.Visible.Count);
        Assert.Empty(filtered.Project("name_asc", "/2", default).Visible);
        var queue = PlaybackQueueBuilder.SelectQueueEntries(Entries[2], filtered.Visible);
        Assert.Same(Entries[1], queue[0]);
        Assert.Same(Entries[2], queue[1]);
        Assert.Same(Entries[0], queue[2]);
        Assert.Same(sorted.Visible, filtered.Project("name_asc", "", default).Visible);
        Assert.Same(Entries, filtered.Project("default", "", default).Visible);
        Assert.Throws<OperationCanceledException>(() => sorted.Project("size_asc", "S", new CancellationToken(true)));
    }

    [Fact]
    public void ProjectionSupersedesProbeButNotNavigationOrSuspension()
    {
        var session = new SourceBrowserSession();
        using var probe = session.BeginProbe()!;
        using var sorting = session.BeginProjection()!;
        Assert.True(probe.Token.IsCancellationRequested);
        Assert.Null(session.BeginProbe());
        using var filtered = session.BeginProjection()!;
        Assert.False(session.TryPublishEntries(sorting, Entries));
        Assert.True(session.TryPublishEntries(filtered, [Entries[0]]));
        Assert.False(session.ContainsEntry(Entries[1]));
        Assert.False(session.Suspend());
        Assert.False(session.TryPublishEntries(filtered, Entries));
        Assert.Null(session.BeginProjection());
        Assert.False(session.Resume());
        Assert.True(session.ContainsEntry(Entries[0]));
        using var loading = session.BeginLoad()!;
        Assert.Null(session.BeginProjection());
        Assert.True(loading.IsCurrent);
    }

    [Fact]
    public void BreadcrumbsStayInsideSourceAndPreserveEncodedWebDavPaths()
    {
        var local = BrowserCrumb.Build(MediaSourceKind.Local, @"D:\Videos", @"D:\Videos\A\B");
        Assert.Equal(new[] { @"D:\Videos", @"D:\Videos\A", @"D:\Videos\A\B" }, local.Select(c => c.Path));
        Assert.Empty(BrowserCrumb.Build(MediaSourceKind.Local, @"D:\Videos", @"D:\Videos2\A"));
        Assert.Empty(BrowserCrumb.Build(MediaSourceKind.Local, @"D:\Videos", @"D:\Videos\..\A"));
        var web = BrowserCrumb.Build(MediaSourceKind.WebDav, "/", "/S%201/%E5%8A%A8%E7%94%BB/");
        Assert.Equal(new[] { "根目录", "S 1", "动画" }, web.Select(c => c.Label));
        Assert.Equal("/S%201/", web[1].Path);
        Assert.Empty(BrowserCrumb.Build(MediaSourceKind.WebDav, "/", "/%2E%2E/test/"));
        Assert.Empty(BrowserCrumb.Build(MediaSourceKind.WebDav, "/", "/test/?key=value"));
        Assert.Empty(BrowserCrumb.Build(MediaSourceKind.WebDav, "/", "https://example.com/test/"));
        var smb = BrowserCrumb.Build(MediaSourceKind.Smb, "/", "/S 1/动画");
        Assert.Equal(new[] { "/", "/S 1", "/S 1/动画" }, smb.Select(c => c.Path));
        Assert.Empty(BrowserCrumb.Build(MediaSourceKind.Smb, "/", "/S 1/../动画"));
        Assert.Single(BrowserCrumb.Build(MediaSourceKind.Smb, "/", "/"));
    }

    [Fact]
    public void ArchivedProgressOnlyMatchesTheExactFileAndSourceAndNeverOverridesARecentReplay()
    {
        var archive = new EpisodeProgressArchive();
        var item = new MediaEntry("A.mkv", "/A.mkv", false);
        archive.Archive(new PlaybackHistoryEntry
        {
            SourceKind = "webdav", ConnectionId = "one", EntryPath = item.Path, Path = "webdav:one:/A.mkv",
            Position = 50, Duration = 100, ShowOverrideKey = "tmdb:7",
        });
        archive.Archive(new PlaybackHistoryEntry
        {
            Path = @"D:\A.mkv", Position = 115, Duration = 120, ShowOverrideKey = "tmdb:7",
        });
        var snapshot = archive.Snapshot();
        var dav = new BrowserProgress(MediaSourceKind.WebDav, "one", [], snapshot);
        Assert.Equal("已看 50%", dav.Label(item));
        Assert.Empty(dav.Label(item with { IsDirectory = true }));
        Assert.Empty(dav.Label(item with { Path = "/a.mkv" }));
        Assert.Empty(new BrowserProgress(MediaSourceKind.Smb, "one", [], snapshot).Label(item));
        Assert.Empty(new BrowserProgress(MediaSourceKind.WebDav, "two", [], snapshot).Label(item));
        var local = new BrowserProgress(MediaSourceKind.Local, "", [], snapshot);
        Assert.Equal("已看完", local.Label(item with { Path = @"d:\a.mkv" }));
        Assert.Empty(local.Label(item with { Path = "webdav:one:/A.mkv" }));
        var replay = new BrowserProgress(MediaSourceKind.WebDav, "one",
            [new() { Path = "webdav:one:/A.mkv", Position = 1, Duration = 100 }], snapshot);
        Assert.Empty(replay.Label(item));
    }

    [Fact]
    public void ProgressIsolatedByConnectionAndUsesResumeCompletionRules()
    {
        PlaybackHistoryEntry[] history =
        [
            new() { Path = "webdav:one:/A.mkv", Position = 20, Duration = 100 },
            new() { Path = "webdav:two:/A.mkv", Position = 90, Duration = 100 },
            new() { Path = "smb:one:/A.mkv", Position = 83 },
            new() { Path = @"D:\A.mkv", Position = 50, Duration = 60 },
            new() { Path = @"D:\B.mkv", Position = 5, Duration = 60 },
        ];
        var file = new MediaEntry("A.mkv", "/A.mkv", false);
        var first = new BrowserProgress(MediaSourceKind.WebDav, "one", history);
        Assert.Equal("已看 20%", first.Label(file));
        Assert.Empty(first.Label(file with { IsDirectory = true }));
        Assert.Empty(first.Label(file with { Path = "/a.mkv" }));
        Assert.Equal("已看完", new BrowserProgress(MediaSourceKind.WebDav, "two", history).Label(file));
        Assert.Equal("看到 01:23", new BrowserProgress(MediaSourceKind.Smb, "one", history).Label(file));
        var local = new BrowserProgress(MediaSourceKind.Local, "local", history);
        Assert.Equal("已看完", local.Label(file with { Path = @"d:\a.mkv" }));
        Assert.Empty(local.Label(file with { Path = @"D:\B.mkv" }));
        Assert.Empty(new BrowserProgress(MediaSourceKind.Jellyfin, "one", history).Label(file));
    }
}
