using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LibraryMaintenanceTests
{
    [Fact]
    public void DeleteAllScrapedDataClearsShowsButPreservesSourcesAndOverrides()
    {
        var root = TestFiles.CreateDirectory("library-maintenance-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var folder = Directory.CreateDirectory(Path.Combine(root, "show")).FullName;
            var (source, added) = SourcesStore.AddLocalFolder(folder);
            Assert.True(added);
            var show = new ScannedShow(
                ShowPath: folder,
                FolderName: "示例番剧",
                Title: "示例番剧",
                OriginalTitle: null,
                Year: 2024,
                Plot: null,
                Rating: null,
                ReleaseDate: null,
                TmdbId: 12345,
                PosterPath: null,
                FanartPath: null,
                ClearlogoPath: null,
                Genres: [],
                Studios: [],
                Seasons:
                [
                    new ScannedSeason(
                        1,
                        "第一季",
                        2024,
                        null,
                        Path.Combine(folder, "S1"),
                        null,
                        null,
                        [new ScannedEpisode(1, 1, Path.Combine(folder, "S1", "01.mkv"), "01.mkv",
                            null, null, 1, null, null, null, null, null, null)]),
                ],
                Complete: true,
                ScannedAtMs: 1700000000000);
            var stored = SourcesStore.UpsertScannedShow(source.Id, "local", show);
            Assert.NotNull(stored);
            var overrideKey = ShowOverrideIdentity.Tmdb(12345);
            SourcesStore.UpsertShowOverride(overrideKey, """{"danmakuOpacity":0.5}""", 1);
            Assert.Single(SourcesStore.ListLibraryShows(null));

            var removed = SourcesStore.DeleteAllScrapedData();

            Assert.Equal(1, removed);
            Assert.Empty(SourcesStore.ListLibraryShows(null));
            Assert.Null(SourcesStore.GetLibraryShow(stored!.Id));
            Assert.NotNull(SourcesStore.GetSource(source.Id));
            Assert.NotNull(SourcesStore.GetShowOverride(overrideKey));
            Assert.Equal(0, SourcesStore.DeleteAllScrapedData());
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void CheckpointTruncateSucceedsOnHealthyDatabase()
    {
        var root = TestFiles.CreateDirectory("library-checkpoint-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var folder = Directory.CreateDirectory(Path.Combine(root, "show")).FullName;
            SourcesStore.AddLocalFolder(folder);
            Assert.Single(SourcesStore.ListSources());
            Assert.True(SourcesStore.CheckpointTruncate());
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }
}
