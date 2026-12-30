using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LocalLibraryServiceTests
{
    [Fact]
    public async Task ScansLocalSourcePersistsShowsAndRemovesDeletedShowOnCleanRescan()
    {
        var dataRoot = TestFiles.CreateDirectory("library-service-data-");
        var mediaRoot = TestFiles.CreateDirectory("library-service-media-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(dataRoot);
            var showDir = Path.Combine(mediaRoot, "示例番剧");
            var seasonDir = Path.Combine(showDir, "Season 1");
            Directory.CreateDirectory(seasonDir);
            File.WriteAllText(Path.Combine(showDir, "tvshow.nfo"), "<tvshow><title>示例番剧</title></tvshow>");
            File.WriteAllBytes(Path.Combine(showDir, "poster.jpg"), [1]);
            File.WriteAllText(Path.Combine(seasonDir, "season.nfo"),
                "<season><seasonnumber>1</seasonnumber></season>");
            File.WriteAllText(Path.Combine(seasonDir, "示例 - 01.mkv"), "");
            var (record, added) = SourcesStore.AddLocalFolder(mediaRoot);
            Assert.True(added);
            var target = LibraryScanTarget.Add(record, mediaRoot, "本地", LibraryScanMode.Automatic, []);

            var outcome = await target.ScanAsync(default);
            Assert.False(outcome.Stopped);
            Assert.Equal(1, outcome.StoredShows);
            Assert.Equal(1, outcome.Episodes);
            Assert.Equal(0, outcome.RemovedShows);
            Assert.Empty(outcome.Errors);
            var summary = Assert.Single(SourcesStore.ListLibraryShows(record.Id));
            Assert.Equal("示例番剧", summary.Title);
            Assert.Equal(1, summary.EpisodeCount);

            Directory.Delete(showDir, recursive: true);
            var rescan = await target.ScanAsync(default);
            Assert.Equal(0, rescan.StoredShows);
            Assert.Equal(1, rescan.RemovedShows);
            Assert.Empty(SourcesStore.ListLibraryShows(record.Id));
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(dataRoot);
            TestFiles.TryDeleteDirectory(mediaRoot);
        }
    }

    [Fact]
    public async Task ScanAfterSourceRemovalDoesNotWriteStaleLibraryRecords()
    {
        var dataRoot = TestFiles.CreateDirectory("library-service-stale-data-");
        var mediaRoot = TestFiles.CreateDirectory("library-service-stale-media-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(dataRoot);
            var showDir = Path.Combine(mediaRoot, "已移除来源番剧");
            Directory.CreateDirectory(showDir);
            File.WriteAllText(Path.Combine(showDir, "tvshow.nfo"), "<tvshow><title>已移除来源番剧</title></tvshow>");
            File.WriteAllText(Path.Combine(showDir, "已移除来源番剧 - 01.mkv"), "");
            var (record, _) = SourcesStore.AddLocalFolder(mediaRoot);
            var target = LibraryScanTarget.Add(record, mediaRoot, "本地", LibraryScanMode.Automatic, []);
            Assert.True(SourcesStore.RemoveSource(record.Id));
            Assert.Equal(0, SourcesStore.ClearLibrary(record.Id));

            var outcome = await target.ScanAsync(default);
            Assert.Equal(0, outcome.StoredShows);
            Assert.Equal(0, outcome.RemovedShows);
            Assert.Empty(SourcesStore.ListLibraryShows(record.Id));
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(dataRoot);
            TestFiles.TryDeleteDirectory(mediaRoot);
        }
    }

    [Fact]
    public async Task AutomaticScanFindsShowsWithoutTvShowNfo()
    {
        var dataRoot = TestFiles.CreateDirectory("library-service-anchor-data-");
        var mediaRoot = TestFiles.CreateDirectory("library-service-anchor-media-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(dataRoot);
            var showDir = Path.Combine(mediaRoot, "无NFO番剧");
            Directory.CreateDirectory(showDir);
            File.WriteAllText(Path.Combine(showDir, "无NFO番剧 - 01.mkv"), "");
            File.WriteAllText(Path.Combine(showDir, "无NFO番剧 - 02.mkv"), "");
            var (record, _) = SourcesStore.AddLocalFolder(mediaRoot);
            var target = LibraryScanTarget.Add(record, mediaRoot, "本地", LibraryScanMode.Automatic, []);

            var outcome = await target.ScanAsync(default);
            Assert.Equal(1, outcome.StoredShows);
            Assert.Equal(2, outcome.Episodes);
            var summary = Assert.Single(SourcesStore.ListLibraryShows(record.Id));
            Assert.Equal("无NFO番剧", summary.Title);
            Assert.Equal(2, summary.EpisodeCount);
            var detail = SourcesStore.GetLibraryShow(summary.Id);
            Assert.NotNull(detail);
            Assert.Equal([1, 2], detail!.Seasons.Single().Episodes.Select(item => item.EpisodeNumber));
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(dataRoot);
            TestFiles.TryDeleteDirectory(mediaRoot);
        }
    }
}
