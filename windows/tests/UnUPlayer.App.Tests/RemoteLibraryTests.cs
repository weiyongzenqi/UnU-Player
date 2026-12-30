using System.Collections.Concurrent;
using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using UnUPlayer.App.WebDav;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class RemoteLibraryTests : IDisposable
{
    private readonly string _root = TestFiles.CreateDirectory("remote-library-");
    private string Cache => Path.Combine(_root, "cache", "library", "posters");

    public RemoteLibraryTests()
    {
        SourcesStore.ResetForTests();
        SourcesStore.Configure(_root);
    }

    public void Dispose()
    {
        SourcesStore.ResetForTests();
        TestFiles.TryDeleteDirectory(_root);
    }

    [Theory]
    [InlineData(MediaSourceKind.WebDav, "/anime/", "/anime/A%20B/01.mkv", true)]
    [InlineData(MediaSourceKind.WebDav, "/anime/", "/Anime/01.mkv", false)]
    [InlineData(MediaSourceKind.WebDav, "/anime/", "/anime2/01.mkv", false)]
    [InlineData(MediaSourceKind.WebDav, "/", "/anime/../other", false)]
    [InlineData(MediaSourceKind.WebDav, "/", "/anime/%2E%2E/other", false)]
    [InlineData(MediaSourceKind.WebDav, "/", "/anime/%252E%252E/other", false)]
    [InlineData(MediaSourceKind.WebDav, "/", "/anime/%2Fother", false)]
    [InlineData(MediaSourceKind.WebDav, "/", "/anime/title?token=invalid", false)]
    [InlineData(MediaSourceKind.WebDav, "/", "https://example.invalid/file", false)]
    [InlineData(MediaSourceKind.Smb, "/Anime", "/anime/S1/01.mkv", true)]
    [InlineData(MediaSourceKind.Smb, "/Anime", "/anime/../Other/01.mkv", false)]
    [InlineData(MediaSourceKind.Smb, "/", "//server/share", false)]
    public void MountBoundariesFollowSourceSemantics(MediaSourceKind kind, string root, string path, bool allowed) =>
        Assert.Equal(allowed, RemoteLibraryPath.Contains(kind, root, path));

    [Theory]
    [InlineData(MediaSourceKind.WebDav)]
    [InlineData(MediaSourceKind.Smb)]
    public async Task ExplicitRemoteModeControlsDiscoveryAndEditingInvalidatesPendingScan(MediaSourceKind kind)
    {
        var source = kind == MediaSourceKind.WebDav
            ? SourcesStore.AddWebDavSource("远程", "https://example.invalid/dav", "", "").Record
            : SourcesStore.AddSmbSource("远程", @"\\nas\anime", "", "").Record;
        var nfo = LibraryScanTarget.Add(source, "/anime", "自选", LibraryScanMode.Nfo, []);
        using var fixture = new Fixture(kind);
        var scan = await RemoteLibraryScanner.ScanAndPublishAsync(nfo.Remote!, fixture, Cache, default);
        Assert.Empty(scan.Errors);
        Assert.Empty(scan.AnchorShowIds);
        Assert.False(Assert.Single(SourcesStore.ListLibraryShows()).IsAnchorScan);
        Assert.Equal("节目", Assert.Single(SourcesStore.ListLibraryShows()).Title);
        var anchor = nfo.Edit("锚点", LibraryScanMode.Anchor, ["POSTER.jpg"]);
        var restored = Assert.Single(LibraryScanTarget.Load());
        Assert.Equal(anchor.Remote, restored.Remote);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RemoteLibraryScanner.ScanAndPublishAsync(nfo.Remote!, fixture, Cache, default));
        var next = await RemoteLibraryScanner.ScanAndPublishAsync(restored.Remote!, fixture, Cache, default);
        Assert.Empty(next.Errors);
        Assert.Equal(2, next.StoredShows);
        Assert.Equal(2, next.AnchorShowIds.Count);
        Assert.All(SourcesStore.ListLibraryShows(), item => Assert.True(item.IsAnchorScan));
        Assert.True(File.Exists(Assert.Single(SourcesStore.ListLibraryShows(), item => item.Title == "A").PosterPath));
        Assert.False(nfo.Remove());
        Assert.True(anchor.IsCurrent());
    }

    [Fact]
    public async Task WebDavWallVerifiesSeasonAndFallsBackToCachedShowArtwork()
    {
        var source = SourcesStore.AddWebDavSource("远程", "https://example.invalid/dav", "", "").Record;
        var nfo = LibraryScanTarget.Add(source, "/anime", "分季", LibraryScanMode.Nfo, []);
        using var fixture = new Fixture(MediaSourceKind.WebDav) { OnlyFirst = true, SeasonPoster = true };
        var scan = await RemoteLibraryScanner.ScanAndPublishAsync(nfo.Remote!, fixture, Cache, default);
        Assert.Empty(scan.Errors);
        Assert.Empty(scan.AnchorShowIds);
        var summary = Assert.Single(SourcesStore.ListLibraryShows(source.Id, preferSeason: true));
        var show = SourcesStore.GetLibraryShow(summary.Id)!;
        var season = Assert.Single(show.Seasons);
        Assert.Equal(1, summary.PosterSeasonNumber);
        Assert.Equal(season.SeasonPosterPath, summary.PosterPath);
        Assert.True(File.Exists(summary.PosterPath));
        Assert.Equal(show.PosterPath, summary.DefaultPosterPath);
        Assert.NotEqual(show.PosterPath, summary.PosterPath);
        Task<string?> Find(LibraryShowSummary item) => LibraryWallPosters.FindAsync(item, Cache, null, default);
        Assert.Equal(summary.PosterPath, await Find(summary));
        var alternate = Path.ChangeExtension(summary.PosterPath, Path.GetExtension(summary.PosterPath) == ".png" ? ".jpg" : ".png");
        Assert.Equal(summary.PosterPath, await Find(summary with { PosterPath = alternate }));
        Assert.Equal(show.PosterPath, await Find(summary with { PosterSeasonNumber = 2 }));
        Assert.Null(await Find(summary with { LibraryId = "other" }));
        File.Delete(summary.PosterPath!);
        Assert.Equal(show.PosterPath, await Find(summary));
        File.Delete(show.PosterPath!);
        Assert.True(File.Exists(show.FanartPath));
        Assert.Equal(show.FanartPath, await Find(summary));
    }

    [Theory]
    [InlineData(MediaSourceKind.WebDav)]
    [InlineData(MediaSourceKind.Smb)]
    public async Task MixedLibraryRetainsShowIdentityKeysAndSafeArtwork(MediaSourceKind kind)
    {
        var source = kind == MediaSourceKind.WebDav
            ? SourcesStore.AddWebDavSource("远程", "https://example.invalid/dav", "", "").Record
            : SourcesStore.AddSmbSource("远程", @"\\nas\anime", "", "").Record;
        Assert.True(SourcesStore.AddRemoteLibraryRoot(source, "/anime"));
        Assert.False(SourcesStore.AddRemoteLibraryRoot(source, "/anime/"));
        Assert.Throws<InvalidOperationException>(() => SourcesStore.AddRemoteLibraryRoot(source, "/anime/A"));
        Assert.Throws<InvalidOperationException>(() => SourcesStore.AddRemoteLibraryRoot(source, "/"));
        var root = Assert.Single(SourcesStore.ListRemoteLibraryRoots());
        using var fixture = new Fixture(kind);
        var scan = await RemoteLibraryScanner.ScanAndPublishAsync(root, fixture, Cache, default);
        Assert.Empty(scan.Errors);
        Assert.True(scan.CanBackfillAfterWarnings);
        Assert.Equal(2, scan.StoredShows);
        Assert.Equal(2, scan.Episodes);
        var summaries = SourcesStore.ListLibraryShows(source.Id);
        var nfo = Assert.Single(summaries, item => item.TmdbId == 123);
        Assert.False(nfo.IsAnchorScan);
        Assert.Equal(Assert.Single(summaries, item => item.IsAnchorScan).Id, Assert.Single(scan.AnchorShowIds));
        Assert.Equal(202607, nfo.ReleaseMonth);
        Assert.Equal(nfo.ReleaseMonth, SourcesStore.ListLibraryShows().Single(s => s.Id == nfo.Id).ReleaseMonth);
        Assert.Contains(summaries, item => item.Title == "B");
        var show = SourcesStore.GetLibraryShow(nfo.Id)!;
        var season = Assert.Single(show.Seasons);
        var episode = Assert.Single(season.Episodes);
        Assert.Equal("第一集", episode.Title);
        Assert.Equal($"{show.SourceKind}:{source.Id}:/anime/A/Season1/S01E01.mkv", episode.MediaKey);
        Assert.True(SourcesStore.IsRemoteLibraryEpisodeCurrent(source, show.Id, episode.Id, episode.VideoPath, episode.MediaKey!));
        Assert.False(SourcesStore.IsRemoteLibraryEpisodeCurrent(
            source with { Username = "changed" }, show.Id, episode.Id, episode.VideoPath, episode.MediaKey!));
        Assert.True(File.Exists(show.PosterPath));
        Assert.True(File.Exists(show.FanartPath));
        Assert.True(File.Exists(episode.ThumbPath));
        Assert.Same(show, RemoteLibraryArtwork.FilterThumbnailReferences(show, Cache));
        var episodeSlot = $"s{season.SeasonNumber}e{episode.EpisodeNumber}";
        Assert.Equal(episode.ThumbPath, RemoteLibraryArtwork.Resolve(Cache, episode.ThumbPath!, show.LibraryId, show.ShowPath, episodeSlot));
        foreach (var other in new[]
        {
            show with { LibraryId = "other" },
            show with { ShowPath = "/anime/B/" },
            show with { Seasons = [season with { ShowId = "other" }] },
        })
            Assert.Null(RemoteLibraryArtwork.FilterThumbnailReferences(other, Cache).Seasons.Single().Episodes.Single().ThumbPath);
        var swapped = show with { Seasons = [season with { Episodes = [
            episode with { ThumbPath = show.PosterPath },
            episode with { EpisodeNumber = 2 },
            episode with { SeasonId = "other" },
            episode with { SeasonNumber = 99 },
            episode with { ThumbPath = Path.Combine(_root, "外部", Path.GetFileName(episode.ThumbPath!)) },
        ] }] };
        Assert.All(RemoteLibraryArtwork.FilterThumbnailReferences(swapped, Cache).Seasons.Single().Episodes,
            entry => Assert.Null(entry.ThumbPath));
        Assert.Equal(episode.ThumbPath, swapped.Seasons.Single().Episodes[1].ThumbPath);
        Assert.Equal(show.PosterPath, await LibraryWallPosters.FindAsync(nfo, Cache, null, default));
        Assert.Null(await LibraryWallPosters.FindAsync(nfo with { LibraryId = "other" }, Cache, null, default));
        Assert.Equal(show.FanartPath, LibraryDetailPosterResolver.ResolveFile(show.FanartPath!, show, null, true,
            null, _root, Cache));
        Assert.True(AppCacheManager.Inspect(_root).TotalFiles >= 3);
        Assert.Empty(Directory.EnumerateFiles(Cache, "*.part"));
        if (kind == MediaSourceKind.WebDav)
        {
            File.Delete(show.PosterPath!);
            File.Delete(show.FanartPath!);
            Assert.Null(await WebDavArtworkRepair.RecoverAsync(Cache, show.PosterPath!, show.Id, show.LibraryId,
                show.ShowPath, "backdrop", default, _ => throw new InvalidDataException()));
            foreach (var (slot, path) in new[] { ("poster", show.PosterPath!), ("backdrop", show.FanartPath!) })
            {
                var restored = await WebDavArtworkRepair.RecoverAsync(Cache, path, show.Id, show.LibraryId,
                    show.ShowPath, slot, default, _ => new Fixture(kind));
                Assert.Equal(path, restored);
                Assert.True(File.Exists(restored));
            }
            File.Delete(show.PosterPath!);
            var attempts = 0;
            for (var i = 0; i < 2; i++)
            {
                Assert.Null(await WebDavArtworkRepair.RecoverAsync(Cache, show.PosterPath!, show.Id, show.LibraryId,
                    show.ShowPath, "poster", default, _ =>
                    {
                        attempts++;
                        throw new WebDavException("离线测试");
                    }));
            }
            Assert.Equal(1, attempts);
        }
        Assert.Equal(2, (await RemoteLibraryScanner.ScanAndPublishAsync(root, fixture, Cache, default)).StoredShows);
        Assert.True(SourcesStore.IsRemoteLibraryEpisodeCurrent(source, show.Id, episode.Id, episode.VideoPath, episode.MediaKey!));

        fixture.Offline = true;
        var offline = await RemoteLibraryScanner.ScanAndPublishAsync(root, fixture, Cache, default);
        Assert.NotEmpty(offline.Errors);
        Assert.DoesNotContain("secret", string.Join("", offline.Errors));
        Assert.Equal(2, SourcesStore.ListLibraryShows().Count);
        fixture.Offline = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RemoteLibraryScanner.ScanAndPublishAsync(root, fixture, Cache, new CancellationToken(true)));
        Assert.Equal(2, SourcesStore.ListLibraryShows().Count);
        Assert.True(SourcesStore.RemoveRemoteLibraryRoot(root));
        Assert.Empty(SourcesStore.ListLibraryShows());
        Assert.True(SourcesStore.AddRemoteLibraryRoot(source, "/anime"));
        Assert.False(SourcesStore.RemoveRemoteLibraryRoot(root));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RemoteLibraryScanner.ScanAndPublishAsync(root, fixture, Cache, default));
        Assert.Empty(SourcesStore.ListLibraryShows());
    }

    [Theory]
    [InlineData("甲", false)]
    [InlineData("甲 第二季", false)]
    [InlineData("A 第二季", true)]
    public async Task CategoryArtworkAndTrailerNeverHideNestedShowsAndPartialListingKeepsThem(
        string folder, bool hasNfo)
    {
        var record = SourcesStore.AddSmbSource("动漫", @"\\nas\anime", "", "").Record;
        SourcesStore.AddRemoteLibraryRoot(record, "/anime");
        var root = Assert.Single(SourcesStore.ListRemoteLibraryRoots());
        using var fixture = new Fixture(MediaSourceKind.Smb) { NestedFolder = folder, NestedNfo = hasNfo };
        var title = hasNfo ? "节目" : folder;
        Task<LocalLibraryScanOutcome> Refresh() => RemoteLibraryScanner.ScanAndPublishAsync(root, fixture, Cache, default);
        Assert.Equal(2, (await Refresh()).StoredShows);
        var id = Assert.Single(SourcesStore.ListLibraryShows(), item => item.Title == title).Id;
        foreach (var added in new[] { "folder.jpg", "trailer.mkv" })
        {
            fixture.CategoryExtra = added;
            Assert.Empty((await Refresh()).Errors);
            Assert.Equal(id, Assert.Single(SourcesStore.ListLibraryShows(), item => item.Title == title).Id);
        }
        fixture.FailNested = true;
        Assert.NotEmpty((await Refresh()).Errors);
        Assert.Equal(id, Assert.Single(SourcesStore.ListLibraryShows(), item => item.Title == title).Id);
    }

    [Theory]
    [InlineData(MediaSourceKind.Smb, false)]
    [InlineData(MediaSourceKind.WebDav, true)]
    public async Task SeasonWithTrailerKeepsNestedPrograms(MediaSourceKind kind, bool parentNfo)
    {
        var record = kind == MediaSourceKind.WebDav
            ? SourcesStore.AddWebDavSource("动漫", "https://example.invalid/dav", "", "").Record
            : SourcesStore.AddSmbSource("动漫", @"\\nas\anime", "", "").Record;
        SourcesStore.AddRemoteLibraryRoot(record, "/anime");
        var root = Assert.Single(SourcesStore.ListRemoteLibraryRoots());
        using var fixture = new Fixture(kind) { MixedSeason = true, ParentNfo = parentNfo };
        Task<LocalLibraryScanOutcome> Refresh() => RemoteLibraryScanner.ScanAndPublishAsync(root, fixture, Cache, default);
        Assert.Empty((await Refresh()).Errors);
        var id = Assert.Single(SourcesStore.ListLibraryShows(), show => show.Title == "Nested").Id;
        LibraryEpisodeRecord Original() => Assert.Single(Assert.Single(SourcesStore.GetLibraryShow(id)!.Seasons).Episodes);
        var episode = Original();
        fixture.CategoryExtra = "S02E01-trailer.mkv";
        Assert.Empty((await Refresh()).Errors);
        Assert.Equal(episode.Id, Original().Id);
        fixture.FailNested = true;
        Assert.NotEmpty((await Refresh()).Errors);
        Assert.Equal(episode.Id, Original().Id);
        fixture.FailNested = false;
        fixture.NestedNfo = true;
        Assert.Empty((await Refresh()).Errors);
        Assert.Equal(episode.Id, Original().Id);
        Assert.Contains(SourcesStore.ListLibraryShows(), show => show.Title == "独立节目");
    }

    [Theory]
    [InlineData(MediaSourceKind.Smb, false)]
    [InlineData(MediaSourceKind.WebDav, false)]
    [InlineData(MediaSourceKind.WebDav, true)]
    public async Task TrailerInOuterSeasonPreservesInnerSeasonAndShowIdentity(MediaSourceKind kind, bool parentNfo)
    {
        var record = kind == MediaSourceKind.WebDav
            ? SourcesStore.AddWebDavSource("动漫", "https://example.invalid/dav", "", "").Record
            : SourcesStore.AddSmbSource("动漫", @"\\nas\anime", "", "").Record;
        SourcesStore.AddRemoteLibraryRoot(record, "/anime");
        var root = Assert.Single(SourcesStore.ListRemoteLibraryRoots());
        using var fixture = new Fixture(kind) { MixedSeason = true, ParentNfo = parentNfo, MixedChild = "Season1" };
        Task<LocalLibraryScanOutcome> Refresh() => RemoteLibraryScanner.ScanAndPublishAsync(root, fixture, Cache, default);
        Assert.Empty((await Refresh()).Errors);
        var id = Assert.Single(SourcesStore.ListLibraryShows(), show => show.Title == "Season2").Id;
        LibraryEpisodeRecord InnerEpisode()
        {
            var show = Assert.IsType<LibraryShowRecord>(SourcesStore.GetLibraryShow(id));
            Assert.Equal("/anime/A/Season2", show.ShowPath.TrimEnd('/'));
            var season = Assert.Single(show.Seasons);
            Assert.Equal(1, season.SeasonNumber);
            var episode = Assert.Single(season.Episodes);
            Assert.Equal(1, episode.SeasonNumber);
            Assert.Equal("/anime/A/Season2/Season1/01.mkv", episode.VideoPath);
            return episode;
        }
        var original = InnerEpisode();
        fixture.CategoryExtra = "S02E01-trailer.mkv";
        var refreshed = await Refresh();
        Assert.Empty(refreshed.Errors);
        // 外层的独立预告不应改变内层的季归属，也不计入正片总数。
        Assert.Equal(2, refreshed.Episodes);
        Assert.DoesNotContain(SourcesStore.ListLibraryShows()
            .SelectMany(item => SourcesStore.GetLibraryShow(item.Id)!.Seasons)
            .SelectMany(season => season.Episodes), episode => episode.VideoName.EndsWith("-trailer.mkv", StringComparison.Ordinal));
        Assert.Equal(original.Id, InnerEpisode().Id);
        fixture.CategoryExtra = null;
        Assert.Empty((await Refresh()).Errors);
        Assert.Equal(original.Id, InnerEpisode().Id);
    }

    [Theory]
    [InlineData(MediaSourceKind.WebDav, LibraryScanMode.Nfo, false)]
    [InlineData(MediaSourceKind.WebDav, LibraryScanMode.Automatic, false)]
    [InlineData(MediaSourceKind.Smb, LibraryScanMode.Nfo, false)]
    [InlineData(MediaSourceKind.Smb, LibraryScanMode.Automatic, false)]
    [InlineData(MediaSourceKind.WebDav, LibraryScanMode.Nfo, true)]
    [InlineData(MediaSourceKind.WebDav, LibraryScanMode.Automatic, true)]
    [InlineData(MediaSourceKind.Smb, LibraryScanMode.Nfo, true)]
    [InlineData(MediaSourceKind.Smb, LibraryScanMode.Automatic, true)]
    public async Task TrailerOnlySiblingAllowsPublishingButBrokenSeasonMetadataKeepsSnapshot(
        MediaSourceKind kind, LibraryScanMode mode, bool inferFirstSeason)
    {
        var source = kind == MediaSourceKind.WebDav
            ? SourcesStore.AddWebDavSource("远程", "https://example.invalid/dav", "", "").Record
            : SourcesStore.AddSmbSource("远程", @"\\nas\anime", "", "").Record;
        var target = LibraryScanTarget.Add(source, "/anime/A", "节目", mode, []);
        using var fixture = new Fixture(kind) { TrailerSeason = true, InferFirstSeason = inferFirstSeason };
        Task<LocalLibraryScanOutcome> Refresh() =>
            RemoteLibraryScanner.ScanAndPublishAsync(target.Remote!, fixture, Cache, default);

        var first = await Refresh();
        Assert.Empty(first.Errors);
        Assert.Equal(1, first.StoredShows);
        Assert.Equal(1, first.Episodes);
        var id = Assert.Single(SourcesStore.ListLibraryShows()).Id;
        LibraryEpisodeRecord Episode()
        {
            var season = Assert.Single(SourcesStore.GetLibraryShow(id)!.Seasons);
            Assert.Equal(1, season.SeasonNumber);
            return Assert.Single(season.Episodes);
        }
        var original = Episode();
        Assert.Equal("/anime/A/Season1/S01E01.mkv", original.VideoPath);
        fixture.EpisodeTitle = "修订版";
        Assert.Empty((await Refresh()).Errors);
        Assert.Equal("修订版", Episode().Title);
        Assert.Equal(original.Id, Episode().Id);

        fixture.BrokenTrailerNfo = true;
        fixture.EpisodeTitle = "不应发布";
        var broken = await Refresh();
        Assert.NotEmpty(broken.Errors);
        Assert.Equal(0, broken.StoredShows);
        Assert.Equal(0, broken.RemovedShows);
        Assert.Equal("修订版", Episode().Title);
        Assert.Equal(original.Id, Episode().Id);
    }

    [Theory]
    [InlineData(MediaSourceKind.WebDav)]
    [InlineData(MediaSourceKind.Smb)]
    public async Task BrokenMetadataOnlyAllowsAppendingOtherCompleteShows(MediaSourceKind kind)
    {
        var source = kind == MediaSourceKind.WebDav
            ? SourcesStore.AddWebDavSource("远程", "https://example.invalid/dav", "", "").Record
            : SourcesStore.AddSmbSource("远程", @"\\nas\anime", "", "").Record;
        var root = LibraryScanTarget.Add(source, "/anime", "番剧", LibraryScanMode.Automatic, []).Remote!;
        using var fixture = new Fixture(kind) { TrailerSeason = true, BrokenTrailerNfo = true };
        Task<LocalLibraryScanOutcome> Refresh() => RemoteLibraryScanner.ScanAndPublishAsync(root, fixture, Cache, default);
        var first = await Refresh();
        Assert.NotEmpty(first.Errors);
        Assert.Equal(1, first.StoredShows);
        Assert.Equal(1, first.Episodes);
        var sibling = Assert.Single(SourcesStore.ListLibraryShows());
        Assert.Equal("B", sibling.Title);
        Assert.Equal(0, (await Refresh()).StoredShows);

        fixture.BrokenTrailerNfo = false;
        Assert.Equal(2, (await Refresh()).StoredShows);
        var original = Assert.Single(SourcesStore.ListLibraryShows(), show => show.Title == "节目");
        fixture.BrokenTrailerNfo = true;
        fixture.OnlyFirst = true;
        var failed = await Refresh();
        Assert.NotEmpty(failed.Errors);
        Assert.Equal(0, failed.RemovedShows);
        Assert.Equal(0, failed.StoredShows);
        Assert.NotNull(SourcesStore.GetLibraryShow(sibling.Id));
        Assert.NotNull(SourcesStore.GetLibraryShow(original.Id));
    }

    [Fact]
    public async Task ZeroEpisodeWarningKeepsBackfillEligibilityAndOldLibrary()
    {
        var record = SourcesStore.AddSmbSource("动漫", @"\\nas\anime", "", "").Record;
        SourcesStore.AddRemoteLibraryRoot(record, "/anime");
        var root = Assert.Single(SourcesStore.ListRemoteLibraryRoots());
        using var fixture = new Fixture(MediaSourceKind.Smb);
        Assert.Equal(2, (await RemoteLibraryScanner.ScanAndPublishAsync(root, fixture, Cache, default)).StoredShows);
        fixture.EmptyRoot = true;
        var outcome = await RemoteLibraryScanner.ScanAndPublishAsync(root, fixture, Cache, default);
        Assert.Equal(0, outcome.StoredShows);
        Assert.Contains("未发现可播放剧集", Assert.Single(outcome.Errors));
        Assert.True(outcome.CanBackfillAfterWarnings);
        Assert.Equal(2, SourcesStore.ListLibraryShows().Count);
    }

    [Theory]
    [InlineData(MediaSourceKind.WebDav)]
    [InlineData(MediaSourceKind.Smb)]
    public async Task ConnectionErrorBlocksPartialPublishingEvenWithBadMetadata(MediaSourceKind kind)
    {
        var source = kind == MediaSourceKind.WebDav
            ? SourcesStore.AddWebDavSource("远程", "https://example.invalid/dav", "", "").Record
            : SourcesStore.AddSmbSource("远程", @"\\nas\anime", "", "").Record;
        var root = LibraryScanTarget.Add(source, "/anime", "番剧", LibraryScanMode.Automatic, []).Remote!;
        using var fixture = new Fixture(kind) { TrailerSeason = true, BrokenTrailerNfo = true, UnreadableSeason = true };
        var failed = await RemoteLibraryScanner.ScanAndPublishAsync(root, fixture, Cache, default);
        Assert.NotEmpty(failed.Errors);
        Assert.Equal(0, failed.StoredShows);
        Assert.False(failed.CanBackfillAfterWarnings);
        Assert.Empty(SourcesStore.ListLibraryShows());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConflictingSeasonFolderKeepsPreviouslyIndexedDirectVideos(bool withVideo)
    {
        var record = SourcesStore.AddSmbSource("动漫", @"\\nas\anime", "", "").Record;
        SourcesStore.AddRemoteLibraryRoot(record, "/anime");
        var root = Assert.Single(SourcesStore.ListRemoteLibraryRoots());
        using var fixture = new Fixture(MediaSourceKind.Smb);
        Task<LocalLibraryScanOutcome> Refresh() => RemoteLibraryScanner.ScanAndPublishAsync(root, fixture, Cache, default);
        Assert.Equal(2, (await Refresh()).StoredShows);
        var id = Assert.Single(SourcesStore.ListLibraryShows(), item => item.Title == "B").Id;
        LibraryEpisodeRecord Original() => Assert.Single(Assert.Single(SourcesStore.GetLibraryShow(id)!.Seasons).Episodes);
        var original = Original();
        fixture.ConflictingSeasonWithVideo = withVideo;
        var outcome = await Refresh();
        Assert.NotEmpty(outcome.Errors);
        Assert.Equal(0, outcome.StoredShows);
        Assert.True(outcome.CanBackfillAfterWarnings);
        Assert.Equal(original.Id, Original().Id);
        Assert.Equal("/anime/B/episode01.mkv", Original().VideoPath);
    }

    [Theory]
    [InlineData("<response><href>/A/</href><status>HTTP/1.1 403 Forbidden</status></response>")]
    [InlineData("<response><href>/A/</href><propstat><prop><resourcetype/></prop><status>HTTP/1.1 404 Not Found</status></propstat></response>")]
    [InlineData("<response><propstat><prop><resourcetype/></prop></propstat></response>")]
    public void StrictEnumerationDoesNotSilentlyDropResources(string invalid)
    {
        var body = "<multistatus><response><href>/B/</href><propstat><prop><resourcetype><collection/></resourcetype>" +
            "</prop></propstat></response>" + invalid + "</multistatus>";
        Assert.NotEmpty(PropfindParser.Parse(body));
        Assert.Throws<System.Xml.XmlException>(() => PropfindParser.ParseForScan(body));
    }

    [Fact]
    public async Task InvalidEpisodeInLastShowRollsBackTheWholeScan()
    {
        var record = SourcesStore.AddWebDavSource("动漫", "https://example.invalid/dav", "", "").Record;
        SourcesStore.AddRemoteLibraryRoot(record, "/anime");
        var root = Assert.Single(SourcesStore.ListRemoteLibraryRoots());
        using var source = new Fixture(MediaSourceKind.WebDav);
        var scan = await LocalLibraryScanner.ScanAsync(source, new LibraryScanRequest(
            record.Id, record.Kind, record.Id, root.RootPath, LibraryScanMode.Automatic), default);
        var first = scan.Shows[0];
        var last = scan.Shows[1];
        var season = Assert.Single(last.Seasons);
        var episode = Assert.Single(season.Episodes);
        var invalid = last with
        {
            Seasons = [season with { Episodes = [episode with { MediaKey = "webdav:other:/01.mkv" }] }],
        };
        Assert.Throws<InvalidDataException>(() => SourcesStore.PublishRemoteLibrary(root, [first, invalid], default));
        Assert.Empty(SourcesStore.ListLibraryShows());
    }

    [Fact]
    public async Task RemovingOneRootDoesNotTouchOtherRootsAndRetargetingInvalidatesSnapshots()
    {
        var record = SourcesStore.AddWebDavSource("动漫", "https://example.invalid/dav", "", "").Record;
        SourcesStore.AddRemoteLibraryRoot(record, "/anime/A/");
        SourcesStore.AddRemoteLibraryRoot(record, "/anime/B/");
        var roots = SourcesStore.ListRemoteLibraryRoots();
        using var source = new Fixture(MediaSourceKind.WebDav);
        foreach (var root in roots)
            Assert.Equal(1, (await RemoteLibraryScanner.ScanAndPublishAsync(root, source, Cache, default)).StoredShows);
        Assert.True(SourcesStore.RemoveRemoteLibraryRoot(roots[0]));
        Assert.Equal("B", Assert.Single(SourcesStore.ListLibraryShows()).Title);
        SourcesStore.UpdateWebDavSource(record.Id, "动漫", "https://example.invalid/other", "", WebDavSecretChange.Clear);
        Assert.Empty(SourcesStore.ListRemoteLibraryRoots());
        Assert.Empty(SourcesStore.ListLibraryShows());
        Assert.Throws<InvalidOperationException>(() => SourcesStore.AddRemoteLibraryRoot(record, "/anime"));
    }

    [Theory]
    [InlineData(LibraryScanMode.Nfo)]
    [InlineData(LibraryScanMode.Anchor)]
    public async Task RemoteDepthStopsSeasonPrefetchWithoutClearingOldData(LibraryScanMode mode)
    {
        var source = SourcesStore.AddWebDavSource("远程", "https://example.invalid/dav", "", "").Record;
        var root = LibraryScanTarget.Add(source, "/anime", "动画", mode, []).Remote!;
        using var fixture = new Fixture(MediaSourceKind.WebDav) { OnlyFirst = true };
        Assert.Equal(1, (await RemoteLibraryScanner.ScanAndPublishAsync(root, fixture, Cache, default)).StoredShows);
        var before = Assert.Single(SourcesStore.ListLibraryShows());
        foreach (var incremental in new[] { false, true })
        {
            fixture.Visited.Clear();
            var policy = new RemoteScanPolicy(new LibrarySettings { ScanDepth = 1 });
            var outcome = await RemoteLibraryScanner.ScanAndPublishAsync(root, fixture, Cache, default, incremental, policy: policy);
            Assert.True(outcome.Stopped);
            Assert.Contains("递归深度", Assert.Single(outcome.Errors));
            Assert.DoesNotContain("/anime/A/Season1/", fixture.Visited);
            Assert.Equal(before.Id, Assert.Single(SourcesStore.ListLibraryShows()).Id);
        }
    }

    [Theory]
    [InlineData(MediaSourceKind.WebDav)]
    [InlineData(MediaSourceKind.Smb)]
    public async Task IncrementalConflictingHeaderSkipsOldShowBeforeReadingAnyEpisode(MediaSourceKind kind)
    {
        var source = kind == MediaSourceKind.WebDav
            ? SourcesStore.AddWebDavSource("远程", "https://example.invalid/dav", "", "").Record
            : SourcesStore.AddSmbSource("远程", @"\\nas\anime", "", "").Record;
        var target = LibraryScanTarget.Add(source, "/anime", "动画", LibraryScanMode.Nfo, []);
        using var fixture = new Fixture(kind) { OnlyFirst = true, TrailerSeason = true };
        Task<LocalLibraryScanOutcome> Increment() =>
            RemoteLibraryScanner.ScanAndPublishAsync(target.Remote!, fixture, Cache, default, incremental: true);
        Assert.Equal(1, (await Increment()).StoredShows);
        fixture.Reads.Clear();
        fixture.Downloads.Clear();
        fixture.Replaced = true;
        Assert.Empty((await Increment()).Errors);
        Assert.Empty(fixture.Reads);
        fixture.SecondEpisode = true;
        var conflict = await Increment();
        var warning = Assert.Single(conflict.Errors);
        Assert.Contains("全量扫描", warning);
        Assert.DoesNotContain("另一部", warning);
        Assert.DoesNotContain("/anime", warning);
        Assert.Equal("/anime/A/tvshow.nfo", Assert.Single(fixture.Reads));
        Assert.Empty(fixture.Downloads);
        Assert.Equal(1, Assert.Single(SourcesStore.ListLibraryShows()).EpisodeCount);
    }

    [Theory]
    [InlineData(MediaSourceKind.WebDav)]
    [InlineData(MediaSourceKind.Smb)]
    public async Task IncrementalListsKnownDirectoriesButOnlyReadsNewEpisodesAndKeepsRemoteIds(MediaSourceKind kind)
    {
        var source = kind == MediaSourceKind.WebDav
            ? SourcesStore.AddWebDavSource("远程", "https://example.invalid/dav", "", "").Record
            : SourcesStore.AddSmbSource("远程", @"\\nas\anime", "", "").Record;
        var target = LibraryScanTarget.Add(source, "/anime", "动画", LibraryScanMode.Automatic, []);
        using var fixture = new Fixture(kind) { OnlyFirst = true };
        Task<LocalLibraryScanOutcome> Increment(CancellationToken token = default) =>
            RemoteLibraryScanner.ScanAndPublishAsync(target.Remote!, fixture, Cache, token, incremental: true);
        Assert.Equal(1, (await Increment()).StoredShows);
        var showId = Assert.Single(SourcesStore.ListLibraryShows()).Id;
        var existing = SourcesStore.GetLibraryShow(showId)!.Seasons.Single().Episodes.Single();
        fixture.Reads.Clear();
        fixture.Downloads.Clear();
        fixture.OnlyFirst = false;
        fixture.Visited.Clear();
        var next = await Increment();
        Assert.Empty(next.Errors);
        Assert.Equal(1, next.StoredShows);
        Assert.Contains("/anime/A/Season1/", fixture.Visited);
        Assert.Contains("/anime/B/", fixture.Visited);
        Assert.Empty(fixture.Reads);
        Assert.Empty(fixture.Downloads);
        Assert.Equal(2, SourcesStore.ListLibraryShows().Count);
        fixture.Visited.Clear();
        var repeated = await Increment();
        Assert.Empty(repeated.Errors);
        Assert.Equal(0, repeated.StoredShows);
        Assert.Contains("/anime/A/Season1/", fixture.Visited);
        Assert.Empty(fixture.Reads);
        Assert.Empty(fixture.Downloads);
        fixture.SecondEpisode = true;
        fixture.UnreadableSeason = true;
        Assert.NotEmpty((await Increment()).Errors);
        Assert.Single(SourcesStore.GetLibraryShow(showId)!.Seasons.Single().Episodes);
        fixture.UnreadableSeason = false;
        var addition = await Increment();
        Assert.Empty(addition.Errors);
        Assert.Equal((0, 1, 1), (addition.StoredShows, addition.UpdatedShows, addition.Episodes));
        Assert.Empty(addition.AnchorShowIds);
        Assert.Empty(fixture.Downloads);
        Assert.Contains("/anime/A/Season1/S01E02.nfo", fixture.Reads);
        Assert.DoesNotContain("/anime/A/Season1/S01E01.nfo", fixture.Reads);
        var stored = SourcesStore.GetLibraryShow(showId)!;
        Assert.Equal(existing, stored.Seasons.Single().Episodes[0]);
        Assert.Equal("第二集", stored.Seasons.Single().Episodes[1].Title);
        fixture.Reads.Clear();
        Assert.Equal(0, (await Increment()).Episodes);
        Assert.Empty(fixture.Reads);
        fixture.Offline = true;
        Assert.NotEmpty((await Increment()).Errors);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Increment(new CancellationToken(true)));
        Assert.Equal(2, SourcesStore.ListLibraryShows().Count);
        Assert.True(target.Remove());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Increment());
        Assert.Empty(SourcesStore.ListLibraryShows());
    }

    [Theory]
    [InlineData(MediaSourceKind.WebDav)]
    [InlineData(MediaSourceKind.Smb)]
    public async Task ReplacingNfoIdentityIsolatesFreshPostersBackdropsAndThumbnails(MediaSourceKind kind)
    {
        var source = kind == MediaSourceKind.WebDav
            ? SourcesStore.AddWebDavSource("远程", "https://example.invalid/dav", "", "").Record
            : SourcesStore.AddSmbSource("远程", @"\\nas\anime", "", "").Record;
        var target = LibraryScanTarget.Add(source, "/anime", "测试", LibraryScanMode.Nfo, []);
        using var fixture = new Fixture(kind) { OnlyFirst = true };
        async Task<LibraryShowRecord> Scan()
        {
            var result = await RemoteLibraryScanner.ScanAndPublishAsync(target.Remote!, fixture, Cache, default);
            Assert.Empty(result.Errors);
            return SourcesStore.GetLibraryShow(Assert.Single(SourcesStore.ListLibraryShows()).Id)!;
        }
        var original = await Scan();
        Assert.Equal(123L, original.SourceNfoTmdbId);
        Assert.Equal(123L, Assert.Single(SourcesStore.ListLibraryShows()).SourceNfoTmdbId);
        var originalThumb = original.Seasons.Single().Episodes.Single().ThumbPath;
        fixture.Downloads.Clear();
        var same = await Scan();
        Assert.Equal(original.PosterPath, same.PosterPath);
        Assert.Empty(fixture.Downloads);

        fixture.Replaced = true;
        var replacement = await Scan();
        Assert.Equal(456L, replacement.SourceNfoTmdbId);
        Assert.Equal(456L, Assert.Single(SourcesStore.ListLibraryShows()).SourceNfoTmdbId);
        var replacementThumb = replacement.Seasons.Single().Episodes.Single().ThumbPath;
        Assert.NotEqual(original.PosterPath, replacement.PosterPath);
        Assert.NotEqual(original.FanartPath, replacement.FanartPath);
        Assert.NotEqual(originalThumb, replacementThumb);
        Assert.True(File.Exists(original.PosterPath));
        Assert.True(File.Exists(replacement.PosterPath));
        Assert.True(File.Exists(replacementThumb));
        Assert.Contains("/anime/A/poster.jpg", fixture.Downloads);
        Assert.Contains("/anime/A/fanart.jpg", fixture.Downloads);
        Assert.Contains("/anime/A/Season1/S01E01-thumb.jpg", fixture.Downloads);
        fixture.Downloads.Clear();
        Assert.Equal(replacement.PosterPath, (await Scan()).PosterPath);
        Assert.Empty(fixture.Downloads);
    }

    [Fact]
    public async Task DetailRecoversEvictedThumbAndSharesOneListingButRefusesStaleOrChangedEpisode()
    {
        var source = SourcesStore.AddWebDavSource("测试", "https://example.invalid/dav", "", "").Record;
        var target = LibraryScanTarget.Add(source, "/anime", "测试", LibraryScanMode.Nfo, []);
        using var fixture = new Fixture(MediaSourceKind.WebDav) { OnlyFirst = true };
        var scan = await RemoteLibraryScanner.ScanAndPublishAsync(target.Remote!, fixture, Cache, default);
        Assert.Empty(scan.Errors);
        var show = SourcesStore.GetLibraryShow(Assert.Single(SourcesStore.ListLibraryShows()).Id)!;
        var season = Assert.Single(show.Seasons);
        var episode = Assert.Single(season.Episodes);
        File.Delete(episode.ThumbPath!);
        // 条目仍可承载合法索引，但可见项读取必须拒绝失效文件，随后由同季共享目录补图。
        Assert.Same(show, RemoteLibraryArtwork.FilterThumbnailReferences(show, Cache));
        var slot = $"s{season.SeasonNumber}e{episode.EpisodeNumber}";
        Assert.Null(RemoteLibraryArtwork.Resolve(Cache, episode.ThumbPath!, show.LibraryId, show.ShowPath, slot));
        fixture.Visited.Clear();
        using var loader = new RemoteSeasonThumbnails(show, season, _ => fixture, Cache);
        Assert.Null(await loader.LoadAsync(episode with { VideoPath = "/other/file.mkv" }, default));
        Assert.Empty(fixture.Visited);
        var paths = await Task.WhenAll(loader.LoadAsync(episode, default), loader.LoadAsync(episode, default));
        Assert.Equal("/anime/A/Season1/", Assert.Single(fixture.Visited));
        Assert.All(paths, path =>
        {
            Assert.Equal(episode.ThumbPath, path);
            Assert.True(File.Exists(path));
            Assert.Equal(path, RemoteLibraryArtwork.Resolve(Cache, path!, show.LibraryId, show.ShowPath, slot));
        });
        loader.Dispose();
        Assert.Null(await loader.LoadAsync(episode, default));
        Assert.True(target.Remove());
        using var stale = new RemoteSeasonThumbnails(show, season, _ => throw new InvalidOperationException(), Cache);
        Assert.Null(await stale.LoadAsync(episode, default));
    }

    private sealed class Fixture(MediaSourceKind kind) : MediaSource
    {
        public List<string> Visited { get; } = [];
        public ConcurrentQueue<string> Reads { get; } = new();
        public ConcurrentQueue<string> Downloads { get; } = new();
        public bool SecondEpisode { get; set; }
        public bool SeasonPoster { get; init; }
        public bool Replaced { get; set; }
        public bool OnlyFirst { get; set; }
        public bool EmptyRoot { get; set; }
        public bool Offline { get; set; }
        public string? NestedFolder { get; init; }
        public bool NestedNfo { get; set; }
        public bool MixedSeason { get; init; }
        public bool TrailerSeason { get; init; }
        public bool InferFirstSeason { get; init; }
        public bool BrokenTrailerNfo { get; set; }
        public bool UnreadableSeason { get; set; }
        public string EpisodeTitle { get; set; } = "第一集";
        public string MixedChild { get; init; } = "Nested";
        public bool ParentNfo { get; init; }
        public bool? ConflictingSeasonWithVideo { get; set; }
        public string? CategoryExtra { get; set; }
        public bool FailNested { get; set; }
        public string DisplayName => "测试来源";
        public MediaSourceKind Kind => kind;
        public Task<IReadOnlyList<MediaEntry>> ListFolderAllAsync(string path, CancellationToken ct = default)
        {
            if (Offline) throw new IOException("secret");
            var prefix = path.TrimEnd('/') + "/";
            Visited.Add(prefix);
            MediaEntry Item(string name, bool directory = false) =>
                new(name, prefix + name + (directory && Kind == MediaSourceKind.WebDav ? "/" : ""), directory);
            return Task.FromResult<IReadOnlyList<MediaEntry>>(prefix switch
            {
                "/anime/" when EmptyRoot => [Item("folder.jpg")],
                "/anime/" when OnlyFirst => [Item("A", true)],
                "/anime/" => [Item("folder.jpg"), Item("A", true), Item("B", true)],
                "/anime/A/" when SeasonPoster => [Item("tvshow.nfo"), Item("poster.jpg"), Item("fanart.jpg"),
                    Item("season01-poster.jpg"), Item("Season1", true)],
                "/anime/A/" when TrailerSeason => [Item("tvshow.nfo"), Item("Season1", true), Item("Season2", true)],
                "/anime/A/Season2/" when TrailerSeason => BrokenTrailerNfo
                    ? [Item("S02E01-trailer.mkv"), Item("season.nfo")] : [Item("S02E01-trailer.mkv")],
                "/anime/A/" when MixedSeason => ParentNfo
                    ? [Item("tvshow.nfo"), Item("Season2", true)] : [Item("Season2", true)],
                "/anime/A/Season2/" when NestedNfo => [Item("tvshow.nfo"), Item("S02E01.mkv"), Item(MixedChild, true)],
                "/anime/A/Season2/" => CategoryExtra is { } trailer
                    ? [Item(MixedChild, true), Item(trailer)] : [Item(MixedChild, true)],
                _ when prefix == $"/anime/A/Season2/{MixedChild}/" => FailNested ? throw new IOException("secret") : [Item("01.mkv")],
                "/anime/A/" when NestedFolder is { } folder => CategoryExtra is { } extra
                    ? [Item(folder, true), Item(extra)] : [Item(folder, true)],
                _ when prefix == $"/anime/A/{NestedFolder}/" => FailNested ? throw new IOException("secret") :
                    NestedNfo ? [Item("tvshow.nfo"), Item("S02E01.mkv")] : [Item("01.mkv")],
                "/anime/A/" => [Item("tvshow.nfo"), Item("poster.jpg"), Item("fanart.jpg"), Item("Season1", true)],
                "/anime/A/Season1/" when UnreadableSeason => throw new IOException("secret"),
                "/anime/A/Season1/" when SecondEpisode => [Item("season.nfo"), Item("S01E01.nfo"), Item("S01E01.mkv"),
                    Item("S01E01-thumb.jpg"), Item("S01E02.mkv"), Item("S01E02.nfo")],
                "/anime/A/Season1/" when InferFirstSeason => [Item("S01E01.nfo"), Item("S01E01.mkv")],
                "/anime/A/Season1/" => [Item("season.nfo"), Item("S01E01.nfo"), Item("S01E01.mkv"), Item("S01E01-thumb.jpg")],
                "/anime/B/" when ConflictingSeasonWithVideo.HasValue => [Item("episode01.mkv"), Item("Season 1", true)],
                "/anime/B/Season 1/" => ConflictingSeasonWithVideo == true ? [Item("02.mkv")] : [],
                "/anime/B/" => [Item("episode01.mkv")],
                _ => throw new InvalidOperationException("超出预期的目录访问"),
            });
        }

        public Task<string?> ReadTextFileAsync(string path, CancellationToken ct = default)
        {
            Reads.Enqueue(path);
            return Task.FromResult<string?>(Path.GetFileName(path) switch
            {
                "tvshow.nfo" when path.Contains("Season2/") => "<tvshow><title>独立节目</title></tvshow>",
                "tvshow.nfo" when Replaced => "<tvshow><title>另一部</title><tmdbid>456</tmdbid></tvshow>",
                "tvshow.nfo" => """<tvshow><title>节目</title><uniqueid type="tmdb">123</uniqueid></tvshow>""",
                "season.nfo" when path.Contains("Season2/") => "<season>",
                "season.nfo" => "<season><seasonnumber>1</seasonnumber><premiered>2026-07-03</premiered></season>",
                "S01E01.nfo" => $"<episodedetails><title>{EpisodeTitle}</title><episode>1</episode></episodedetails>",
                "S01E02.nfo" => "<episodedetails><title>第二集</title><episode>2</episode></episodedetails>",
                _ => null,
            });
        }

        public Task<bool> DownloadToFileAsync(string path, string target, long maxBytes = long.MaxValue,
            CancellationToken ct = default)
        {
            Assert.Equal(LibraryPosterCache.MaxPosterBytes, maxBytes);
            Downloads.Enqueue(path);
            File.WriteAllBytes(target, Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
            return Task.FromResult(true);
        }

        public PlayableMedia CreateQueueItem(MediaEntry entry) => throw new NotSupportedException();
        public Task<PlayableMedia> ResolvePlayMediaAsync(MediaEntry entry, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<MediaEntry>> ListFolderAsync(string path, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<bool> DeleteFileAsync(string path, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> TestConnectionAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
