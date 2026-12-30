using System.Net.Http;
using UnUPlayer.App.Media;
using UnUPlayer.App.WebDav;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class WebDavTreeSearchTests
{
    [Fact]
    public async Task SearchPreservesEncodedPathAndIgnoresLocalFilterAndOutOfTreeEntries()
    {
        var directory = new BrowserDirectory([
            new("Show", "/TV/Show%201/", true),
            new("Show", "/TV/Show%201/", true),
            new("Show", "/TV/other/Show/", true),
            new("Show", "/TV2/Show/", true),
            new("Show", "/TV/%252e%252e/", true),
            new("Show", "/TV/fake%2fShow/", true),
            new("Show", "https://example.invalid/Show/", true),
            new("Show.txt", "/TV/Show.txt", false)
        ]).Project("default", "no matches", default);
        List<string> reads = [];
        var search = new WebDavTreeSearch((path, _) =>
        {
            reads.Add(path);
            return Task.FromResult<IReadOnlyList<MediaEntry>>([
                new("show.mkv", path + "show.mkv", false),
                new("deeper", path + "deeper/", true),
            ]);
        });
        List<MediaEntry> results = [];
        await foreach (var batch in search.SearchAsync("/TV/", " SHOW ", 1, directory))
            results.AddRange(batch.Matches);

        Assert.Empty(directory.Visible);
        Assert.Equal("/TV/Show%201/", Assert.Single(reads));
        Assert.Equal(2, results.Count);
        Assert.Equal("/TV/Show%201/show.mkv", results[1].Path);
        Assert.Equal("/TV/Show 1/", results[1].DetailText);
    }

    [Fact]
    public async Task SearchLimitsResultsBeforeReadingDescendants()
    {
        var root = new BrowserDirectory(Enumerable.Range(0, 1000)
            .Select(i => new MediaEntry($"Show{i}", $"/Show{i}/", true)).ToList());
        var search = new WebDavTreeSearch((_, _) => throw new InvalidOperationException());
        var matches = 0;
        await foreach (var batch in search.SearchAsync("/", "show", 3, root))
        {
            matches += batch.Matches.Count;
            Assert.True(batch.Limited);
            Assert.Equal(1, batch.Directories);
        }
        Assert.Equal(WebDavTreeSearch.MaxResults, matches);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(404)]
    public async Task SearchBoundsParallelReadsAndContinuesPastInaccessibleDirectory(int status)
    {
        var root = new BrowserDirectory(Enumerable.Range(0, 5)
            .Select(i => new MediaEntry($"Show{i}", $"/Show{i}/", true)).ToList());
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var concurrent = 0;
        var search = new WebDavTreeSearch(async (path, ct) =>
        {
            var count = Interlocked.Increment(ref concurrent);
            try
            {
                Assert.InRange(count, 1, 3);
                if (count == 3) started.TrySetResult();
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                if (path == "/Show2/") throw new WebDavException("目录不可访问", statusCode: status);
                return [new MediaEntry("video.mkv", path + "video.mkv", false)];
            }
            finally { Interlocked.Decrement(ref concurrent); }
        });
        WebDavTreeSearch.Batch? last = null;
        var matches = 0;
        await foreach (var batch in search.SearchAsync("/", "video", 3, root))
        {
            matches += batch.Matches.Count;
            last = batch;
        }
        Assert.Equal(4, matches);
        Assert.Equal(6, last!.Directories);
        Assert.Equal(1, last.Skipped);
    }

    [Fact]
    public async Task FasterDirectoriesArePublishedAndReplacedWhileOneReadIsBlocked()
    {
        var root = new BrowserDirectory(new[] { "A", "B", "C", "D" }.Select(name =>
            new MediaEntry(name, $"/{name}/", true)).ToList());
        var releaseC = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var search = new WebDavTreeSearch(async (path, ct) =>
        {
            if (path == "/C/")
            {
                var timeout = Task.Delay(TimeSpan.FromSeconds(5), ct);
                Assert.Same(releaseC.Task, await Task.WhenAny(releaseC.Task, timeout));
                throw new WebDavException("远端目录暂不可用", statusCode: 500);
            }
            return [new MediaEntry("video.mkv", path + "video.mkv", false)];
        });
        var results = new List<string>();
        WebDavTreeSearch.Batch? last = null;
        await foreach (var batch in search.SearchAsync("/", "video", 1, root))
        {
            results.AddRange(batch.Matches.Select(entry => entry.Path));
            if (results.Count == 3) releaseC.TrySetResult();
            last = batch;
        }
        Assert.Equal(["/A/video.mkv", "/B/video.mkv", "/D/video.mkv"], results.Order());
        Assert.Equal(5, last!.Directories);
        Assert.Equal(1, last.Skipped);
        Assert.Empty(last.Matches);
    }

    [Fact]
    public async Task DisposingSearchCancelsAndDrainsUnfinishedReads()
    {
        var root = new BrowserDirectory([new("A", "/A/", true), new("B", "/B/", true), new("C", "/C/", true)]);
        var stopped = 0;
        var search = new WebDavTreeSearch(async (path, ct) =>
        {
            if (path == "/A/") return [new MediaEntry("video.mkv", path + "video.mkv", false)];
            try { await Task.Delay(TimeSpan.FromSeconds(5), ct); }
            finally
            {
                await Task.Yield();
                if (ct.IsCancellationRequested) Interlocked.Increment(ref stopped);
            }
            return [];
        });
        await foreach (var batch in search.SearchAsync("/", "video", 1, root))
            if (batch.Matches.Count != 0) break;
        Assert.Equal(2, stopped);
    }

    [Fact]
    public async Task NetworkErrorIsSkippedOnlyForChildDirectories()
    {
        var root = new BrowserDirectory([new("A", "/A/", true)]);
        var search = new WebDavTreeSearch((_, _) => throw new WebDavException("连接失败",
            new HttpRequestException(HttpRequestError.ConnectionError)));
        WebDavTreeSearch.Batch? last = null;
        await foreach (var batch in search.SearchAsync("/", "video", 1, root)) last = batch;
        Assert.Equal(1, last!.Skipped);
        await Assert.ThrowsAsync<WebDavException>(async () =>
        {
            await foreach (var _ in search.SearchAsync("/", "video", 1)) { }
        });
    }

    [Theory]
    [InlineData(401, false)]
    [InlineData(407, false)]
    [InlineData(403, true)]
    [InlineData(500, true)]
    public async Task SecurityAndAuthenticationFailuresStopTraversal(int code, bool security)
    {
        var root = new BrowserDirectory([new("Show", "/Show/", true)]);
        var search = new WebDavTreeSearch((_, _) => throw new WebDavException("停止", statusCode: code, securityViolation: security));
        await Assert.ThrowsAsync<WebDavException>(async () =>
        {
            await foreach (var _ in search.SearchAsync("/", "video", 3, root)) { }
        });
    }

    [Fact]
    public async Task CancellationReachesInFlightListing()
    {
        using var cancel = new CancellationTokenSource();
        var search = new WebDavTreeSearch(async (_, token) =>
        {
            cancel.Cancel();
            await Task.Delay(Timeout.Infinite, token);
            return [];
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in search.SearchAsync("/", "video", 3, ct: cancel.Token)) { }
        });
    }

    [Fact]
    public async Task SearchTargetsFilterMatchesWithoutStoppingDirectoryTraversal()
    {
        var root = new BrowserDirectory([
            new("match-dir", "/match-dir/", true),
            new("match.mkv", "/match.mkv", false),
        ]);
        var search = new WebDavTreeSearch((path, _) => Task.FromResult<IReadOnlyList<MediaEntry>>(
            [new("match-child.mkv", path + "match-child.mkv", false)]));
        List<MediaEntry> videos = [];
        await foreach (var batch in search.SearchAsync("/", "match", 1,
            new WebDavSearchOptions(IncludeFolders: false, IncludeVideos: true), root))
            videos.AddRange(batch.Matches);
        Assert.Equal(["/match-dir/match-child.mkv", "/match.mkv"], videos.Select(item => item.Path).Order());

        List<MediaEntry> folders = [];
        await foreach (var batch in search.SearchAsync("/", "match", 1,
            new WebDavSearchOptions(IncludeFolders: true, IncludeVideos: false), root))
            folders.AddRange(batch.Matches);
        Assert.Equal("/match-dir/", Assert.Single(folders).Path);
    }

    [Fact]
    public async Task SearchHonorsConfiguredResultLimitAndDepthZero()
    {
        var root = new BrowserDirectory(Enumerable.Range(0, 60)
            .Select(i => new MediaEntry($"Show{i}", $"/Show{i}/", true)).ToList());
        var search = new WebDavTreeSearch((_, _) => throw new InvalidOperationException());
        var count = 0;
        WebDavTreeSearch.Batch? last = null;
        await foreach (var batch in search.SearchAsync("/", "show", 0, new WebDavSearchOptions(MaxResults: 50), root))
        {
            count += batch.Matches.Count;
            last = batch;
        }
        Assert.Equal(50, count);
        Assert.True(last!.Limited);
    }

    [Fact]
    public async Task SearchWithCurrentDirectoryDepthDoesNotReadChildren()
    {
        List<string> reads = [];
        var search = new WebDavTreeSearch((path, _) =>
        {
            reads.Add(path);
            return Task.FromResult<IReadOnlyList<MediaEntry>>([
                new("match.mkv", path + "match.mkv", false),
                new("child", path + "child/", true),
            ]);
        });
        var matches = 0;
        await foreach (var batch in search.SearchAsync("/", "match", 0))
            matches += batch.Matches.Count;
        Assert.Equal(1, matches);
        Assert.Equal("/", Assert.Single(reads));
    }

    [Fact]
    public async Task SearchSpacesChildRequestsByConfiguredInterval()
    {
        var root = new BrowserDirectory(Enumerable.Range(0, 3)
            .Select(i => new MediaEntry($"Dir{i}", $"/Dir{i}/", true)).ToList());
        var starts = new List<long>();
        var search = new WebDavTreeSearch((path, _) =>
        {
            lock (starts) starts.Add(Environment.TickCount64);
            return Task.FromResult<IReadOnlyList<MediaEntry>>(
                [new MediaEntry("match.mkv", path + "match.mkv", false)]);
        });
        var found = 0;
        await foreach (var batch in search.SearchAsync("/", "match", 1,
            new WebDavSearchOptions(RequestIntervalMs: 40, TimeoutSeconds: 10), root))
            found += batch.Matches.Count;
        Assert.Equal(3, found);
        starts.Sort();
        Assert.Equal(3, starts.Count);
        Assert.True(starts[^1] - starts[0] >= 60, $"请求间隔未生效: {string.Join(",", starts)}");
    }

    [Fact]
    public async Task SearchTimeoutCancelsTraversal()
    {
        var root = new BrowserDirectory([new MediaEntry("slow", "/slow/", true)]);
        var search = new WebDavTreeSearch(async (_, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), token);
            return [];
        });
        var started = Environment.TickCount64;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in search.SearchAsync("/", "x", 1,
                new WebDavSearchOptions(TimeoutSeconds: 1), root)) { }
        });
        Assert.True(Environment.TickCount64 - started < 5000);
    }

    [Fact]
    public void BrowserOwnsSearchSeparatelyFromFilterAndInvalidatesOldResultsOnNavigation()
    {
        var session = new SourceBrowserSession();
        var video = new MediaEntry("video.mkv", "/video.mkv", false);
        using (var load = session.BeginLoad()!)
        {
            Assert.Null(session.BeginSearch());
            Assert.True(session.TryPublishEntries(load, [video]));
        }
        using var old = session.BeginSearch()!;
        using var projection = session.BeginProjection()!;
        Assert.True(old.IsCurrent);
        Assert.False(session.TryPublishEntries(old, []));
        Assert.True(session.ContainsEntry(video));
        using var replacement = session.BeginSearch()!;
        Assert.False(old.IsCurrent);
        using (var load = session.BeginLoad()!) Assert.False(replacement.IsCurrent);
        using var pending = session.BeginSearch()!;
        Assert.False(session.Suspend());
        Assert.False(pending.IsCurrent);
        Assert.Null(session.BeginSearch());
        Assert.True(session.ContainsEntry(video));
        session.Resume();
        using var resumed = session.BeginSearch()!;
        session.ResetBrowser();
        Assert.False(resumed.IsCurrent);
        Assert.Empty(session.Entries);
    }
}
