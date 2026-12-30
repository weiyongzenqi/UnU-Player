using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LibraryDetailPosterResolverTests
{
    [Fact]
    public void BoundsDecodeWithoutStretchingSmallImagesOrOverflowingPixelCount()
    {
        Assert.Equal((1280, 720), LibraryDetailPosterResolver.DecodeSize(3840, 2160, true));
        Assert.Equal((1280, 320), LibraryDetailPosterResolver.DecodeSize(4000, 1000, true));
        Assert.Equal((360, 720), LibraryDetailPosterResolver.DecodeSize(1000, 2000, true));
        Assert.Equal((340, 510), LibraryDetailPosterResolver.DecodeSize(1000, 1500, false));
        Assert.Equal((32, 16), LibraryDetailPosterResolver.DecodeSize(32, 16, false));
        Assert.Null(LibraryDetailPosterResolver.DecodeSize(uint.MaxValue, uint.MaxValue, true));
        Assert.Null(LibraryDetailPosterResolver.DecodeSize(0, 400, false));
    }

    [Fact]
    public void RecognizesOnlyArtworkOwnedByThisLibraryShowOrCurrentCacheIdentity()
    {
        var root = TestFiles.CreateDirectory("detail-art-");
        try
        {
            var library = Directory.CreateDirectory(Path.Combine(root, "library")).FullName;
            var folder = Directory.CreateDirectory(Path.Combine(library, "番剧 #1")).FullName;
            var cache = Directory.CreateDirectory(Path.Combine(root, "cache", "posters")).FullName;
            var season = new LibrarySeasonRecord("s", "show", 0, null, null, null, folder, null, null, []);
            var show = new LibraryShowRecord("show", "library", "local", "番剧 #1", folder, "番剧", null,
                null, null, null, null, 123, null, null, null, [], [], [season], 0, 111, null, null, 0, false);
            string? Resolve(string path, bool backdrop) =>
                LibraryDetailPosterResolver.ResolveFile(path, show, season, backdrop, library, root, cache);
            static string Create(string dir, string name)
            {
                var path = Path.Combine(dir, name);
                File.WriteAllBytes(path, [1]);
                return path;
            }

            var local = Create(folder, "Fanart.JPG");
            var banner = Create(cache, "tmdb-123-backdrop.webp");
            var poster = Create(cache, "tmdb-123-s0.png");
            var bgm = Create(cache, "bangumi-111.jpg");
            Assert.Equal(local, Resolve(local, true));
            Assert.Equal(banner, Resolve(banner, true));
            Assert.Equal(poster, Resolve(poster, false));
            Assert.Equal(bgm, Resolve(bgm, false));
            Assert.Null(Resolve(poster, true));
            Assert.Null(Resolve(banner, false));
            Assert.Null(Resolve(Create(cache, "tmdb-123-s1.png"), false));
            Assert.Null(Resolve(Create(cache, "tmdb-124-backdrop.webp"), true));
            Assert.Null(Resolve(Create(cache, "bangumi-222.jpg"), false));
            Assert.Null(Resolve(Create(library, "fanart.jpg"), true));
            Assert.Null(Resolve("https://example.invalid/fanart.jpg", true));
            Assert.Null(LibraryDetailPosterResolver.ResolveFile(local, show, season, true, null, root, cache));
            Assert.Null(LibraryDetailPosterResolver.ResolveFile(local, show, season, true, cache, root, cache));
            File.Delete(banner);
            Assert.Null(Resolve(banner, true));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void ResolvesReplacementOnlyForValidatedSubjectSeasonAndArtworkKind()
    {
        var root = TestFiles.CreateDirectory("detail-replacement-");
        try
        {
            var cache = Directory.CreateDirectory(Path.Combine(root, "cache", "posters")).FullName;
            var season = new LibrarySeasonRecord("s", "show", 1, null, null, null, root, null, null, []);
            var show = new LibraryShowRecord("show", "library", "local", "番剧", root, "番剧", null,
                null, null, null, null, 123, null, null, null, [], [], [season], 0, 111, null, null, 0, false);
            string? Resolve(string path, bool backdrop = false) =>
                LibraryDetailPosterResolver.ResolveFile(path, show, season, backdrop, null, root, cache);

            foreach (var key in new[] { "bangumi-111", "tmdb-123-poster", "tmdb-123-s1", "tmdb-123-backdrop" })
            {
                var original = Path.Combine(cache, key + ".jpg");
                var replacement = Path.Combine(cache, key + ".webp");
                File.WriteAllBytes(original, [1]);
                File.SetLastWriteTimeUtc(original, DateTime.UtcNow.AddDays(-1));
                File.WriteAllBytes(replacement, [2]);
                var backdrop = key.EndsWith("-backdrop", StringComparison.Ordinal);
                Assert.Equal(replacement, Resolve(original, backdrop));
                File.Delete(original);
                Assert.Equal(replacement, Resolve(original, backdrop));
                Assert.Null(Resolve(original, !backdrop));
            }

            Assert.Null(Resolve(Path.Combine(cache, "nested", "bangumi-111.jpg")));
            Assert.Null(Resolve(Path.Combine(cache, "bangumi-111.gif")));
            Assert.Null(Resolve(Path.Combine(cache, "tmdb-123-s2.jpg")));
            Assert.Null(Resolve(Path.Combine(cache, "tmdb-124-poster.jpg")));
            var firstSeason = Path.Combine(cache, "tmdb-123-s1.jpg");
            Assert.Null(LibraryDetailPosterResolver.ResolveFile(firstSeason, show, season with { ShowId = "other" },
                false, null, root, cache));
            Assert.Null(LibraryDetailPosterResolver.ResolveFile(firstSeason, show, season,
                false, null, Path.Combine(root, "other"), cache));
            var legacy = Path.Combine(cache, "bangumi-111.jpeg");
            File.WriteAllBytes(legacy, [1]);
            File.Delete(Path.Combine(cache, "bangumi-111.webp"));
            Assert.Equal(legacy, Resolve(legacy));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task SeasonSwitchCancelsOnlyPosterAndLateBackdropSupersedesFallback()
    {
        var changes = new List<(string? Poster, string? Banner)>();
        var errors = new List<Exception>();
        var artwork = new LibraryDetailArtwork<string>((p, b) => changes.Add((p, b)), errors.Add);
        var fanart = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stale = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken first = default;
        CancellationToken background = default;
        var pending = artwork.LoadBackdropAsync("fanart", (_, ct) => { background = ct; return fanart.Task; });
        var previous = artwork.LoadPosterAsync(["season1", "unused"], (_, ct) => { first = ct; return stale.Task; });
        await artwork.LoadPosterAsync(["season2"], (path, _) => Task.FromResult<string?>(path));
        Assert.True(first.IsCancellationRequested);
        Assert.False(background.IsCancellationRequested);
        Assert.Equal(("season2", "season2"), Assert.Single(changes));
        stale.SetResult("season1");
        await previous;
        Assert.Single(changes);
        fanart.SetResult("wide");
        await pending;
        Assert.Equal(("season2", "wide"), changes[^1]);
        await artwork.LoadPosterAsync([], (_, _) => throw new InvalidOperationException());
        Assert.Equal((null, "wide"), changes[^1]);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task ChangingSeasonRetainsCurrentImageUntilReplacementOrFinalFailure()
    {
        var changes = new List<string?>();
        var artwork = new LibraryDetailArtwork<string>((poster, _) => changes.Add(poster), _ => { });
        await artwork.LoadPosterAsync(["first"], (path, _) => Task.FromResult<string?>(path));
        var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var change = artwork.LoadPosterAsync(["second"], (_, _) => pending.Task);
        Assert.Equal("first", Assert.Single(changes));
        pending.SetResult("second");
        await change;
        Assert.Equal(["first", "second"], changes);
        await artwork.LoadPosterAsync(["missing"], (_, _) => Task.FromResult<string?>(null));
        Assert.Equal(["first", "second", null], changes);
    }

    [Fact]
    public async Task DamagedBackdropFallsBackToDecodedPosterAndClearRejectsBothLateResults()
    {
        var changes = new List<(string? Poster, string? Banner)>();
        var errors = new List<Exception>();
        var artwork = new LibraryDetailArtwork<string>((p, b) => changes.Add((p, b)), errors.Add);
        await artwork.LoadBackdropAsync("bad", (_, _) => throw new InvalidDataException());
        await artwork.LoadPosterAsync(["bad", "show"], (path, _) => path == "bad"
            ? throw new IOException() : Task.FromResult<string?>(path));
        Assert.Equal(("show", "show"), changes[^1]);
        Assert.Same(changes[^1].Poster, changes[^1].Banner);
        Assert.Collection(errors, x => Assert.IsType<InvalidDataException>(x), x => Assert.IsType<IOException>(x));

        var late = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokens = new List<CancellationToken>();
        Task<string?> Hold(string path, CancellationToken ct) { tokens.Add(ct); return late.Task; }
        var poster = artwork.LoadPosterAsync(["old"], Hold);
        var backdrop = artwork.LoadBackdropAsync("old", Hold);
        artwork.Clear();
        Assert.Null(changes[^1].Banner);
        Assert.Null(changes[^1].Poster);
        Assert.Equal(2, tokens.Count);
        Assert.All(tokens, token => Assert.True(token.IsCancellationRequested));
        await artwork.LoadBackdropAsync("new", (path, _) => Task.FromResult<string?>(path));
        var count = changes.Count;
        late.SetResult("old");
        await Task.WhenAll(poster, backdrop);
        Assert.Equal(count, changes.Count);
        Assert.Equal((null, "new"), changes[^1]);
    }

    [Fact]
    public void PrefersSeasonPosterThenFallsBackToShowPosterWithoutDuplicates()
    {
        Assert.Equal(
            [@"D:\lib\show\season01-poster.jpg", @"D:\lib\show\poster.jpg"],
            LibraryDetailPosterResolver.ResolvePaths(@"D:\lib\show\poster.jpg", @"D:\lib\show\season01-poster.jpg"));
        Assert.Equal(
            [@"D:\lib\show\poster.jpg"],
            LibraryDetailPosterResolver.ResolvePaths(@"D:\lib\show\poster.jpg", null));
        Assert.Equal(
            [@"D:\lib\show\poster.jpg"],
            LibraryDetailPosterResolver.ResolvePaths(@"D:\lib\show\poster.jpg", "   "));
        Assert.Equal(
            [@"D:\lib\show\season02-poster.jpg"],
            LibraryDetailPosterResolver.ResolvePaths(null, @"D:\lib\show\season02-poster.jpg"));
        Assert.Empty(LibraryDetailPosterResolver.ResolvePaths(null, null));
        Assert.Empty(LibraryDetailPosterResolver.ResolvePaths("", " \t "));
        Assert.Equal(
            [@"d:\lib\show\poster.jpg"],
            LibraryDetailPosterResolver.ResolvePaths(@"D:\Lib\Show\Poster.jpg", @"d:\lib\show\poster.jpg"));
        Assert.Equal(
            [@"D:\lib\show\poster.jpg"],
            LibraryDetailPosterResolver.ResolvePaths("  D:\\lib\\show\\poster.jpg  ", " \t "));
        Assert.Equal(
            [@"d:\lib\show\poster.jpg"],
            LibraryDetailPosterResolver.ResolvePaths("  D:\\Lib\\Show\\Poster.jpg ", " d:\\lib\\show\\poster.jpg "));
    }

    [Fact]
    public async Task LoadsFirstAvailableCandidateInOrderAndContinuesAfterFailures()
    {
        var attempts = new List<string>();
        var failures = new List<Exception>();
        var result = await LibraryDetailPosterResolver.LoadFirstAvailableAsync(
            ["season", "show", "unused"],
            path =>
            {
                attempts.Add(path);
                if (path == "season") return Task.FromException<string?>(new IOException("missing"));
                return Task.FromResult<string?>("loaded:" + path);
            },
            () => true,
            failures.Add);

        Assert.Equal(["season", "show"], attempts);
        Assert.Equal("loaded:show", result);
        var failure = Assert.Single(failures);
        Assert.IsType<IOException>(failure);
    }

    [Fact]
    public async Task LoadFirstAvailableReturnsNullForEmptyOrMissingCandidates()
    {
        var attempts = 0;
        var failures = new List<Exception>();
        var empty = await LibraryDetailPosterResolver.LoadFirstAvailableAsync<string>(
            [],
            _ =>
            {
                attempts++;
                return Task.FromResult<string?>("unexpected");
            },
            () => true,
            failures.Add);
        Assert.Null(empty);
        Assert.Equal(0, attempts);
        Assert.Empty(failures);

        var missing = await LibraryDetailPosterResolver.LoadFirstAvailableAsync<string>(
            ["season", "show"],
            _ =>
            {
                attempts++;
                return Task.FromResult<string?>(null);
            },
            () => true,
            failures.Add);
        Assert.Null(missing);
        Assert.Equal(2, attempts);
        Assert.Empty(failures);
    }

    [Fact]
    public async Task LoadFirstAvailableStopsWhenRequestIsNoLongerCurrent()
    {
        var attempts = new List<string>();
        var current = true;
        var result = await LibraryDetailPosterResolver.LoadFirstAvailableAsync(
            ["first", "second"],
            path =>
            {
                attempts.Add(path);
                current = false;
                return Task.FromResult<string?>("loaded");
            },
            () => current);

        Assert.Null(result);
        Assert.Equal(["first"], attempts);

        attempts.Clear();
        var staleBeforeStart = await LibraryDetailPosterResolver.LoadFirstAvailableAsync(
            ["third"],
            path =>
            {
                attempts.Add(path);
                return Task.FromResult<string?>("late");
            },
            () => false);
        Assert.Null(staleBeforeStart);
        Assert.Empty(attempts);
    }

    [Fact]
    public async Task LoadFirstAvailablePropagatesCancellationWithoutTryingNextCandidate()
    {
        var attempts = 0;
        var failures = new List<Exception>();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            LibraryDetailPosterResolver.LoadFirstAvailableAsync<string>(
                ["first", "second"],
                _ =>
                {
                    attempts++;
                    return Task.FromException<string?>(new OperationCanceledException("stop"));
                },
                () => true,
                failures.Add));

        Assert.Equal(1, attempts);
        Assert.Empty(failures);
    }

    [Fact]
    public async Task LoadFirstAvailableCollectsAllFailuresWhenAllCandidatesThrow()
    {
        var attempts = new List<string>();
        var failures = new List<Exception>();
        var result = await LibraryDetailPosterResolver.LoadFirstAvailableAsync<string>(
            ["first", "second"],
            path =>
            {
                attempts.Add(path);
                return Task.FromException<string?>(new IOException("missing:" + path));
            },
            () => true,
            failures.Add);

        Assert.Null(result);
        Assert.Equal(["first", "second"], attempts);
        Assert.Equal(2, failures.Count);
        Assert.All(failures, failure => Assert.IsType<IOException>(failure));
    }
}
