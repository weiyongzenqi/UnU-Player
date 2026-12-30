using UnUPlayer.App.Library;
using UnUPlayer.App.Schedule;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class PosterScrollingTests
{
    [Theory]
    [InlineData(172, 1, 176)]
    [InlineData(190, 1.25, 240)]
    [InlineData(190, 2, 340)]
    [InlineData(double.NaN, 1, 256)]
    [InlineData(16, 1, 128)]
    public void TileDecodeFollowsPhysicalPixelsAndPreservesUpperBound(double width, double scale, int expected) =>
        Assert.Equal(expected, LibraryWallPosters.TileDecodeWidth(width, scale));

    [Fact]
    public void ReplacedImageIsNotReplayedFromWallCache()
    {
        var frames = new SchedulePosterFrames<object>();
        var image = new object();
        frames.Remember("path", image, 240, 360, 1);
        Assert.Same(image, frames.Peek("path"));
        Assert.Same(image, frames.Find("path", 1));
        Assert.Null(frames.Find("path", 2));
        Assert.Null(frames.Peek("path"));
        Assert.Equal(0, frames.Count);
        var updated = new object();
        frames.Remember("path", updated, 240, 360, 2);
        frames.Forget("path", image);
        Assert.Same(updated, frames.Peek("path"));
        frames.Forget("path", updated);
        Assert.Null(frames.Peek("path"));
    }

    [Fact]
    public void WallKeepsSmallTilesLongerButDoesNotExpandPixelBudget()
    {
        var frames = new SchedulePosterFrames<object>(SchedulePosterFrames<object>.LibraryLimit);
        for (var i = 0; i < 64; i++) frames.Remember(i.ToString(), new object(), 144, 216);
        Assert.Equal(64, frames.Count);
        Assert.NotNull(frames.Find("0"));
        frames.Remember("64", new object(), 144, 216);
        Assert.NotNull(frames.Peek("0"));
        Assert.Null(frames.Peek("1"));
        Assert.Equal(64, frames.Count);
        for (var i = 0; i < 64; i++) frames.Remember("large" + i, new object(), 320, 480);
        Assert.Equal(SchedulePosterFrames<object>.PixelBudget / (320 * 480), frames.Count);
        Assert.Null(frames.Peek("0"));
    }

    [Fact]
    public void FirstScreenSurvivesDeepScrollingInsideTheExistingPixelBudget()
    {
        var frames = new SchedulePosterFrames<object>(SchedulePosterFrames<object>.LibraryLimit);
        var first = Enumerable.Range(0, 8).Select(i => i.ToString()).ToHashSet();
        for (var i = 0; i < 200; ++i) frames.Remember(i.ToString(), new(), 192, 288, preferred: first);
        Assert.All(first, key => Assert.NotNull(frames.Peek(key)));
        Assert.Null(frames.Peek("8"));
        Assert.NotNull(frames.Peek("199"));
        Assert.Equal(SchedulePosterFrames<object>.PixelBudget / (192 * 288), frames.Count);
        frames.Remember("large", new(), 2048, 1280, preferred: first);
        Assert.Equal(1, frames.Count);
        Assert.NotNull(frames.Peek("large"));
        frames.Clear();
        Assert.Equal(0, frames.Count);
    }

    [Fact]
    public void WebDavCandidateAndRealFileShareOneFrameButSuffixChangeForcesDecode()
    {
        var frames = new SchedulePosterFrames<object>();
        var image = new object();
        const string candidate = "source-hash.jpg";
        const string file = "source-hash.webp";
        frames.Remember(candidate, image, 240, 360, 42, file);
        Assert.Equal(1, frames.Count);
        Assert.Same(image, frames.Peek(candidate));
        Assert.Same(image, frames.Find(candidate, 42, file));
        Assert.Null(frames.Find(candidate, 42, "source-hash.png"));
        Assert.Null(frames.Peek(candidate));
        frames.Remember(candidate, image, 240, 360, 42, file);
        Assert.Null(frames.Find(candidate, 43, file));
        Assert.Equal(0, frames.Count);
    }

    [Fact]
    public void ReturnAnchorSurvivesPreviewPromotionAndGroupingWithoutFollowingAnotherSource()
    {
        var anchor = new LibraryShowSummary("scan:2", "lib", "webdav", "节目", null, 2026, null,
            null, [], 1, 1, 0, null, 0, false) { IsScanPreview = true, ShowPath = "/part2/" };
        var saved = anchor with { Id = "saved", IsScanPreview = false };
        var first = saved with { Id = "first", ShowPath = "/part1/" };
        LibraryPosterCard[] cards =
        [
            new(saved with { LibraryId = "other" }),
            new(saved with { SourceKind = "smb" }),
            new(first, [first, saved]),
        ];
        Assert.Equal(2, LibraryWallState.FindReturnAnchor(cards, anchor, 0));
        Assert.Equal(2, LibraryWallState.FindReturnAnchor(cards, saved, 2));
        Assert.Equal(-1, LibraryWallState.FindReturnAnchor(cards, saved with { Id = "new" }));
        Assert.Equal(-1, LibraryWallState.FindReturnAnchor(cards, anchor with { ShowPath = "/part3/" }));
        Assert.Equal(-1, LibraryWallState.FindReturnAnchor([], anchor));
    }

    [Fact]
    public void UnverifiedLookupsCannotPinOldPosters()
    {
        var frames = new SchedulePosterFrames<object>();
        for (var i = 0; i < SchedulePosterFrames<object>.Limit; i++)
            frames.Remember(i.ToString(), new object(), 64, 96, i + 1);
        Assert.NotNull(frames.Peek("0"));
        frames.Remember("new", new object(), 64, 96, 8);
        Assert.Null(frames.Peek("0"));
        Assert.NotNull(frames.Find("1", 2));
    }

    [Fact]
    public void RebindingPreservesVerifiedPixelsOnlyForTheSameArtworkOwner()
    {
        var preview = new LibraryShowSummary("show", "lib", "local", "节目", null, 2026, null,
            @"D:\shows\show\poster.jpg", [], 1, 1, 0, null, 0, false)
            { IsScanPreview = true, ShowPath = @"D:\shows\show", LocalRoot = @"D:\shows" };
        var saved = preview with { Id = "stored", IsScanPreview = false, IsFavorite = true, EpisodeCount = 12, ScannedAtMs = 20 };
        Assert.True(LibraryWallState.SameArtwork(preview, saved));
        Assert.False(LibraryWallState.SameArtwork(saved, saved with { Id = "part2" }));
        Assert.False(LibraryWallState.SameArtwork(preview, saved with { LibraryId = "other" }));
        Assert.False(LibraryWallState.SameArtwork(preview, saved with { SourceKind = "webdav" }));
        Assert.False(LibraryWallState.SameArtwork(preview, saved with { ShowPath = @"D:\shows\other" }));
        Assert.False(LibraryWallState.SameArtwork(preview, saved with { LocalRoot = @"D:\other" }));
        Assert.False(LibraryWallState.SameArtwork(preview, saved with { PosterPath = null }));
        Assert.False(LibraryWallState.SameArtwork(preview, saved with { BangumiSubjectId = 2 }));
        Assert.False(LibraryWallState.SameArtwork(preview, saved with { TmdbId = 3 }));
        Assert.False(LibraryWallState.SameArtwork(preview, saved with { PosterUrl = "https://example.org/poster" }));
        Assert.False(LibraryWallState.SameArtwork(preview, saved with { PosterSeasonNumber = 2 }));
        Assert.False(LibraryWallState.SameArtwork(preview, saved with { SeasonFolderPath = "season-2" }));
        Assert.False(LibraryWallState.SameArtwork(preview, saved with { DefaultPosterPath = "total.jpg" }));
        Assert.False(LibraryWallState.SameArtwork(preview, saved with { FanartPath = "backdrop.jpg" }));
    }

    [Fact]
    public void BurstsUseOneCallbackAtATimeAndYieldBetweenBatches()
    {
        var dispatcher = new Queue<Action>();
        var shown = new List<long>();
        var batch = new SchedulePosterBatch(action => { dispatcher.Enqueue(action); return true; },
            () => true, (id, _) => shown.Add(id));
        const int count = 6 * SchedulePosterBatch.BatchSize + 1;
        Parallel.For(0, count, id => batch.Publish(new(id, null), "path"));
        var turns = 0;
        while (dispatcher.Count != 0)
        {
            Assert.Single(dispatcher);
            dispatcher.Dequeue()();
            turns++;
            Assert.Equal(Math.Min(count, turns * SchedulePosterBatch.BatchSize), shown.Count);
        }
        Assert.Equal(7, turns);
        Assert.Equal(count, shown.Distinct().Count());
        batch.Publish(new(count, null), "path");
        dispatcher.Dequeue()();
        Assert.Equal(count + 1, shown.Count);
    }

    [Fact]
    public void LeavingPageDiscardsQueuedPathsAndIgnoresLateResults()
    {
        var dispatcher = new Queue<Action>();
        var current = true;
        var shown = 0;
        var batch = new SchedulePosterBatch(action => { dispatcher.Enqueue(action); return true; },
            () => current, (_, _) => shown++);
        for (var i = 0; i < 100; i++) batch.Publish(new(i, null), "path");
        dispatcher.Dequeue()();
        current = false;
        dispatcher.Dequeue()();
        batch.Publish(new(101, null), "late");
        Assert.Empty(dispatcher);
        Assert.Equal(SchedulePosterBatch.BatchSize, shown);
    }
}
