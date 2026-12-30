using System.Net;
using System.Text;
using UnUPlayer.App.Library;
using UnUPlayer.App.Schedule;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class ScheduleSeasonTests
{
    [Fact]
    public void QuarterHelpersValidateAndStepAcrossYears()
    {
        Assert.Equal(1, ScheduleSeason.QuarterStartMonth(1));
        Assert.Equal(1, ScheduleSeason.QuarterStartMonth(3));
        Assert.Equal(4, ScheduleSeason.QuarterStartMonth(4));
        Assert.Equal(7, ScheduleSeason.QuarterStartMonth(9));
        Assert.Equal(10, ScheduleSeason.QuarterStartMonth(12));
        Assert.Throws<ArgumentOutOfRangeException>(() => ScheduleSeason.QuarterStartMonth(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ScheduleSeason.QuarterStartMonth(13));

        Assert.True(ScheduleSeason.IsValidQuarter(2025, 7));
        Assert.False(ScheduleSeason.IsValidQuarter(1999, 1));
        Assert.False(ScheduleSeason.IsValidQuarter(2025, 2));

        Assert.Equal(new ScheduleQuarter(2024, 10), ScheduleSeason.PreviousQuarter(new ScheduleQuarter(2025, 1)));
        Assert.Equal(new ScheduleQuarter(2025, 4), ScheduleSeason.PreviousQuarter(new ScheduleQuarter(2025, 7)));
        Assert.Equal("2025 夏", ScheduleSeason.ChipLabel(2025, 7));
        Assert.Equal("2025年夏季番", ScheduleSeason.TitleLabel(2025, 7));
        Assert.Equal(string.Empty, ScheduleSeason.QuarterName(2));

        var recent = ScheduleSeason.BuildRecentQuarters(
            new DateTimeOffset(2025, 7, 15, 12, 0, 0, TimeSpan.FromHours(8)),
            3);
        Assert.Equal(
            [
                new ScheduleQuarter(2025, 7),
                new ScheduleQuarter(2025, 4),
                new ScheduleQuarter(2025, 1),
                new ScheduleQuarter(2024, 10),
            ],
            recent);
        Assert.Equal(
            new ScheduleQuarter(2000, 1),
            ScheduleSeason.CurrentQuarter(new DateTimeOffset(2000, 2, 1, 0, 0, 0, TimeSpan.Zero)));
        Assert.Equal(
            [new ScheduleQuarter(2000, 1)],
            ScheduleSeason.BuildRecentQuarters(new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero), 3));
        Assert.Equal(
            new ScheduleQuarter(2000, 1),
            ScheduleSeason.CurrentQuarter(new DateTimeOffset(1999, 12, 31, 23, 0, 0, TimeSpan.Zero)));
        Assert.Equal(
            new ScheduleQuarter(2100, 10),
            ScheduleSeason.CurrentQuarter(new DateTimeOffset(2200, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        Assert.Equal(
            [new ScheduleQuarter(2000, 1)],
            ScheduleSeason.BuildRecentQuarters(new DateTimeOffset(1999, 12, 1, 0, 0, 0, TimeSpan.Zero), 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => ScheduleSeason.BuildRecentQuarters(
            new DateTimeOffset(2025, 7, 1, 0, 0, 0, TimeSpan.Zero),
            -1));

        var selectable = ScheduleSeason.BuildSelectableYears(
            new DateTimeOffset(2025, 7, 15, 12, 0, 0, TimeSpan.FromHours(8)));
        Assert.Equal(26, selectable.Count);
        Assert.Equal(2025, selectable[0]);
        Assert.Equal(2000, selectable[^1]);
        Assert.Equal([2000], ScheduleSeason.BuildSelectableYears(
            new DateTimeOffset(1999, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        var futureYears = ScheduleSeason.BuildSelectableYears(
            new DateTimeOffset(2200, 1, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal(2100, futureYears[0]);
        Assert.Equal(101, futureYears.Count);
    }

    [Fact]
    public void BuildEntriesMapsWatchAndFiltersInvalidNsfwAndOptionalTheatrical()
    {
        var subjects = new List<BangumiScrapeSubject>
        {
            Subject(101, "夏番A", "Summer A", "2025-07-06", 8.2, 10, 100, "TV"),
            Subject(102, "夏番B", null, "2025-07-07", null, null, 500, "剧场"),
            Subject(103, "NSFW", null, "2025-07-08", 7.0, null, 10, "TV", nsfw: true),
            Subject(104, "No Date", null, null, 7.0, null, 10, "TV"),
            Subject(105, "Weekend", null, "2025-07-12", 0, 0, 500, "WEB"),
            Subject(101, "重复", null, "2025-07-06", 9.0, 1, 999, "TV"),
            Subject(0, "坏 id", null, "2025-07-06", 9.0, null, 999, "TV"),
        };
        var watches = new[]
        {
            new ScheduleWatch(101, "夏番A", 7, 900, 55, 1, ScheduleStatus.Watching, 1),
            new ScheduleWatch(102, "夏番B", 1, 901, null, 2, ScheduleStatus.Want, 1),
        };

        var entries = ScheduleSeason.BuildEntries(subjects, watches);
        Assert.Equal([102L, 105L, 101L], entries.Select(entry => entry.SubjectId));
        var theatrical = entries[0];
        Assert.True(theatrical.IsTheatrical);
        Assert.Equal(ScheduleStatus.Want, theatrical.Status);
        Assert.Equal(901, theatrical.AnimeId);
        Assert.Null(theatrical.TmdbId);

        var weekend = entries[1];
        Assert.False(weekend.IsTheatrical);
        Assert.Null(weekend.Rating);
        Assert.Null(weekend.Rank);
        Assert.Equal(500, weekend.WatchingCount);

        var summer = entries[2];
        Assert.Equal("Summer A", summer.OriginalTitle);
        Assert.Equal("TV", summer.Platform);
        Assert.Equal(8.2, summer.Rating);
        Assert.Equal(ScheduleStatus.Watching, summer.Status);
        Assert.Equal(900, summer.AnimeId);
        Assert.Equal(55, summer.TmdbId);
        Assert.Equal(7, summer.Weekday);

        var filtered = ScheduleSeason.FilterTheatrical(entries, hideTheatrical: true);
        Assert.Equal([105L, 101L], filtered.Select(entry => entry.SubjectId));
        Assert.Equal(3, ScheduleSeason.FilterTheatrical(entries, hideTheatrical: false).Count);

        var marked = ScheduleWatchMerge.BuildMarkedEntries(watches, [], entries);
        var markedSummer = marked.Single(entry => entry.SubjectId == 101);
        Assert.Equal(8.2, markedSummer.Rating);
        Assert.Equal(101, markedSummer.SubjectId);
    }

    [Fact]
    public void BuildEntriesRejectsInvalidBeforeSeenAndSortsTiesDeterministically()
    {
        var subjects = new List<BangumiScrapeSubject>
        {
            Subject(301, "", null, "2025-07-06", null, null, 10, "TV"),
            Subject(302, "BadDate", null, "not-a-date", null, null, 10, "TV"),
            Subject(303, "Beta", null, "2025-07-06", null, null, 10, "TV"),
            Subject(304, "Gamma", null, "2025-07-06", null, null, 50, "TV"),
            Subject(305, "Alpha", null, "2025-07-06", null, null, 10, "TV"),
            Subject(306, "", null, "2025-07-06", null, null, 10, "TV"),
            Subject(306, "Zeta", null, "2025-07-06", null, null, 10, "TV"),
            Subject(307, "Alpha", null, "2025-07-06", null, null, 10, "WEB"),
        };

        var entries = ScheduleSeason.BuildEntries(subjects);
        Assert.Equal([304L, 305L, 307L, 303L, 306L], entries.Select(entry => entry.SubjectId));
        Assert.All(entries, entry => Assert.Equal(7, entry.Weekday));
        Assert.All(entries, entry => Assert.Equal("2025-07-06", entry.AirDate));
        Assert.Equal("WEB", entries.Single(entry => entry.SubjectId == 307).Platform);
    }

    [Fact]
    public void ApplyWatchStatusesOverridesStaleSnapshotsAndClearsRemovedWatches()
    {
        var entries = new[]
        {
            Entry(101, ScheduleStatus.Watching),
            Entry(102, ScheduleStatus.Want),
            Entry(103, ScheduleStatus.Dropped),
            Entry(104, ScheduleStatus.None),
        };
        var watches = new[]
        {
            new ScheduleWatch(101, "A", 1, null, null, 1, ScheduleStatus.Want, 1),
            new ScheduleWatch(104, "D", 1, null, null, 1, ScheduleStatus.Want, 1),
        };
        var pending = new Dictionary<long, ScheduleLocalWatchWrite>
        {
            [101] = new(2, ScheduleStatus.Dropped, null),
            [102] = new(3, ScheduleStatus.None, null),
            [103] = new(4, ScheduleStatus.Want, null),
        };

        var applied = ScheduleSeason.ApplyWatchStatuses(entries, watches, pending);
        Assert.Equal(
            [ScheduleStatus.Dropped, ScheduleStatus.None, ScheduleStatus.Want, ScheduleStatus.Want],
            applied.Select(entry => entry.Status));
        Assert.Equal(
            [ScheduleStatus.Want, ScheduleStatus.None, ScheduleStatus.None, ScheduleStatus.Want],
            ScheduleSeason.ApplyWatchStatuses(entries, watches).Select(entry => entry.Status));
        Assert.Empty(ScheduleSeason.ApplyWatchStatuses([], watches, pending));
    }

    [Fact]
    public void SelectEvictionCandidateKeepsPinnedAndPrefersOldestThenEarliestQuarter()
    {
        var snapshots = new (ScheduleQuarter Quarter, long RefreshedAtMs)[]
        {
            (new ScheduleQuarter(2025, 1), 100),
            (new ScheduleQuarter(2025, 4), 300),
            (new ScheduleQuarter(2025, 7), 200),
            (new ScheduleQuarter(2024, 10), 100),
        };

        Assert.Equal(
            new ScheduleQuarter(2025, 7),
            ScheduleSeason.SelectEvictionCandidate(
                snapshots,
                new ScheduleQuarter(2025, 1),
                new ScheduleQuarter(2024, 10)));
        Assert.Equal(
            new ScheduleQuarter(2024, 10),
            ScheduleSeason.SelectEvictionCandidate(snapshots, null, null));
        Assert.Null(ScheduleSeason.SelectEvictionCandidate(
            [snapshots[0], snapshots[3]],
            snapshots[0].Quarter,
            snapshots[3].Quarter));
        Assert.Null(ScheduleSeason.SelectEvictionCandidate([], null, null));
    }

    [Fact]
    public void BuildMarkedEntriesPrefersWeekMetadataOverSeasonMetadata()
    {
        var watches = new[]
        {
            new ScheduleWatch(201, "已标记", 1, 900, 55, 1, ScheduleStatus.Want, 1),
            new ScheduleWatch(202, "季度独有", 2, 901, null, 1, ScheduleStatus.Watching, 1),
        };
        var weekEntries = new[]
        {
            Entry(201, ScheduleStatus.Want, "本周标题", rating: 7.5, watching: 88, platform: "TV"),
        };
        var seasonEntries = new[]
        {
            Entry(201, ScheduleStatus.None, "季度标题", rating: 9.9, watching: 123, platform: "剧场"),
            Entry(202, ScheduleStatus.Watching, "季度独有", rating: 8.1, watching: 44, platform: "TV", animeId: 901),
        };

        var marked = ScheduleWatchMerge.BuildMarkedEntries(watches, weekEntries, seasonEntries);
        var preferred = marked.Single(entry => entry.SubjectId == 201);
        Assert.Equal("本周标题", preferred.Title);
        Assert.Equal(7.5, preferred.Rating);
        Assert.Equal(88, preferred.WatchingCount);
        Assert.Equal("TV", preferred.Platform);
        Assert.Equal(ScheduleStatus.Want, preferred.Status);

        var seasonOnly = marked.Single(entry => entry.SubjectId == 202);
        Assert.Equal("季度独有", seasonOnly.Title);
        Assert.Equal(8.1, seasonOnly.Rating);
        Assert.Equal(44, seasonOnly.WatchingCount);
        Assert.Equal(901, seasonOnly.AnimeId);
    }

    [Fact]
    public void ScheduleDetailMetaShowsPlatformFromSubjectOrEntry()
    {
        var entry = Entry(401, ScheduleStatus.Want, "条目", rating: 8.2, platform: "剧场");
        var fromEntry = ScheduleDetailState.BuildMetaLine(entry, null);
        Assert.Contains("剧场", fromEntry);
        Assert.Contains("评分 8.2", fromEntry);

        var subject = Subject(401, "条目", null, "2025-07-06", 8.2, 10, 100, "TV");
        var fromSubject = ScheduleDetailState.BuildMetaLine(entry, subject);
        Assert.Contains("TV", fromSubject);
        Assert.DoesNotContain("剧场", fromSubject);
    }

    [Fact]
    public void ScheduleSettingsPersistHideTheatricalAndNormalizeMissingSection()
    {
        var root = TestFiles.CreateDirectory("schedule-settings-");
        try
        {
            SettingsStore.LoadFrom(root);
            Assert.False(SettingsStore.Current.Schedule.HideTheatrical);
            SettingsStore.Current.Schedule.HideTheatrical = true;
            SettingsStore.RequestSave();
            SettingsStore.SaveNow();

            SettingsStore.LoadFrom(root);
            Assert.True(SettingsStore.Current.Schedule.HideTheatrical);

            File.WriteAllText(Path.Combine(root, "settings.json"), """{"version":1}""");
            SettingsStore.LoadFrom(root);
            Assert.False(SettingsStore.Current.Schedule.HideTheatrical);
        }
        finally
        {
            SettingsStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task SeasonFetchAggregatesThreeMonthsPaginatesDedupesAndMarksTruncated()
    {
        var requests = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = new SeasonHandler(request =>
        {
            requests.Enqueue(request.RequestUri!.PathAndQuery);
            var query = ParseQuery(request.RequestUri.Query);
            var month = int.Parse(query["month"]);
            var offset = int.Parse(query["offset"]);
            var year = int.Parse(query["year"]);
            Assert.Equal("2", query["type"]);
            Assert.Equal("100", query["limit"]);
            Assert.Equal(2025, year);
            if (month == 10)
            {
                var items = Enumerable.Range(0, 100)
                    .Select(index => SubjectJson(
                        1000 + offset + index,
                        "十月" + (offset + index),
                        "2025-10-01",
                        index == 0 ? "剧场" : "TV"))
                    .ToList();
                return JsonResponse("{\"data\":[" + string.Join(",", items) + "]}");
            }
            if (month == 11 && offset == 0)
            {
                var items = Enumerable.Range(0, 100)
                    .Select(index => SubjectJson(
                        2000 + index,
                        "十一月" + index,
                        "2025-11-01",
                        "TV"))
                    .ToList();
                return JsonResponse("{\"data\":[" + string.Join(",", items) + "]}");
            }
            if (month == 11 && offset == 100)
            {
                return JsonResponse("""
                    {"data":[
                        {"id":1000,"type":2,"name":"Duplicate","name_cn":"重复","date":"2025-10-01"},
                        {"id":3000,"type":2,"name":"NSFW","name_cn":"隐藏","date":"2025-11-02","nsfw":true}
                    ]}
                    """);
            }
            return JsonResponse("{\"data\":[]}");
        });
        using var client = new BangumiScrapeClient(new HttpClient(handler), "https://api.bgm.tv", TimeSpan.Zero);
        var result = await client.GetSeasonSubjectsAsync(2025, 10);

        Assert.True(result.Truncated);
        Assert.Equal(501, result.Subjects.Count);
        Assert.Equal(1000, result.Subjects[0].SubjectId);
        Assert.Equal("剧场", result.Subjects[0].Platform);
        Assert.True(result.Subjects.Last().IsNsfw);
        Assert.Equal(7, requests.Count);
        Assert.All(requests, request => Assert.Contains("/v0/subjects?", request));
        int[] Offsets(int month) => requests.Select(path => ParseQuery(new Uri("https://example.invalid" + path).Query))
            .Where(query => int.Parse(query["month"]) == month)
            .Select(query => int.Parse(query["offset"])).ToArray();
        Assert.Equal([0, 100, 200, 300], Offsets(10));
        Assert.Equal([0, 100], Offsets(11));
        Assert.Equal([0], Offsets(12));

        var monthError = await Assert.ThrowsAsync<ArgumentException>(() => client.GetSeasonSubjectsAsync(2025, 2));
        Assert.Equal("quarterMonth", monthError.ParamName);
        var yearError = await Assert.ThrowsAsync<ArgumentException>(() => client.GetSeasonSubjectsAsync(1999, 1));
        Assert.Equal("year", yearError.ParamName);
        Assert.Equal(7, requests.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeasonMonthsOverlapWithOrderedMergeOrCancelPeersOnFailure(bool fail)
    {
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lastResponded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var canceled = 0;
        var handler = new AsyncSeasonHandler(async (request, token) =>
        {
            var month = int.Parse(ParseQuery(request.RequestUri!.Query)["month"]);
            if (Interlocked.Increment(ref started) == 3) allStarted.TrySetResult();
            if (fail && month != 3)
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                catch (OperationCanceledException) { Interlocked.Increment(ref canceled); throw; }
            }
            await allStarted.Task.WaitAsync(token);
            if (month == 3)
            {
                lastResponded.TrySetResult();
                if (fail) return new HttpResponseMessage(HttpStatusCode.BadGateway);
            }
            else await lastResponded.Task.WaitAsync(token);
            return JsonResponse("{\"data\":[" + SubjectJson(1, $"第{month}月", "2025-01-01", "TV") + "]}");
        });
        using var http = new HttpClient(handler);
        using var client = new BangumiScrapeClient(http, "https://example.invalid", TimeSpan.Zero);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var load = client.GetSeasonSubjectsAsync(2025, 1, timeout.Token);
        if (fail)
        {
            var error = await Assert.ThrowsAsync<BangumiApiException>(() => load);
            Assert.Equal(502, error.StatusCode);
            Assert.Equal(2, canceled);
        }
        else
        {
            var result = await load;
            Assert.Equal("第1月", Assert.Single(result.Subjects).Title);
        }
        Assert.Equal(3, started);
    }

    [Fact]
    public async Task SeasonFetchRejectsMalformedDataAndCancels()
    {
        var handler = new SeasonHandler(_ => JsonResponse("""{"data":{}}"""));
        using var client = new BangumiScrapeClient(new HttpClient(handler), "https://api.bgm.tv", TimeSpan.Zero);
        var error = await Assert.ThrowsAsync<BangumiApiException>(() => client.GetSeasonSubjectsAsync(2025, 1));
        Assert.Contains("解析失败", error.Message);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetSeasonSubjectsAsync(2025, 1, cts.Token));
    }

    [Fact]
    public async Task SeasonFetchSkipsNonAnimeMalformedAndDuplicateItems()
    {
        var requests = 0;
        var handler = new SeasonHandler(request =>
        {
            Interlocked.Increment(ref requests);
            var query = ParseQuery(request.RequestUri!.Query);
            if (query["month"] == "1")
            {
                return JsonResponse("""
                    {"data":[
                        {"id":1,"type":1,"name":"other"},
                        {"id":0,"type":2,"name":"bad"},
                        "not-an-object",
                        {"id":2,"type":2,"name":"Good","name_cn":"好","date":"2025-01-01","platform":"TV","nsfw":false},
                        {"id":2,"type":2,"name":"Good","name_cn":"重复","date":"2025-01-01","platform":"TV","nsfw":false}
                    ]}
                    """);
            }
            if (query["month"] == "2")
            {
                return JsonResponse("""
                    {"data":[{"id":2,"type":2,"name":"Again","name_cn":"跨月重复","date":"2025-01-01"}]}
                    """);
            }
            return JsonResponse("""{"data":[]}""");
        });
        using var client = new BangumiScrapeClient(new HttpClient(handler), "https://api.bgm.tv", TimeSpan.Zero);
        var result = await client.GetSeasonSubjectsAsync(2025, 1);
        Assert.False(result.Truncated);
        var subject = Assert.Single(result.Subjects);
        Assert.Equal(2, subject.SubjectId);
        Assert.Equal("好", subject.Title);
        Assert.Equal("TV", subject.Platform);
        Assert.False(subject.IsNsfw);
        Assert.Equal(3, requests);
    }

    [Fact]
    public async Task SeasonFetchTruncationBoundaryFollowsPageSizeAndPageLimit()
    {
        async Task<(int Count, bool Truncated, List<string> Requests)> RunAsync(int total)
        {
            var requests = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var handler = new SeasonHandler(request =>
            {
                requests.Enqueue(request.RequestUri!.PathAndQuery);
                var query = ParseQuery(request.RequestUri.Query);
                var month = int.Parse(query["month"]);
                var offset = int.Parse(query["offset"]);
                if (month != 1)
                {
                    return JsonResponse("""{"data":[]}""");
                }
                var count = Math.Min(100, Math.Max(0, total - offset));
                if (count == 0) return JsonResponse("""{"data":[]}""");
                var items = Enumerable.Range(0, count)
                    .Select(index => SubjectJson(7000 + offset + index, "条目" + (offset + index), "2025-01-01", "TV"));
                return JsonResponse("{\"data\":[" + string.Join(",", items) + "]}");
            });
            using var client = new BangumiScrapeClient(new HttpClient(handler), "https://api.bgm.tv", TimeSpan.Zero);
            var result = await client.GetSeasonSubjectsAsync(2025, 1);
            return (result.Subjects.Count, result.Truncated, requests.ToList());
        }

        var boundary399 = await RunAsync(399);
        Assert.Equal(399, boundary399.Count);
        Assert.False(boundary399.Truncated);
        Assert.Equal(4, boundary399.Requests.Count(request => request.Contains("month=1")));
        Assert.Equal(6, boundary399.Requests.Count);

        var boundary400 = await RunAsync(400);
        Assert.Equal(400, boundary400.Count);
        Assert.True(boundary400.Truncated);
        Assert.Equal(4, boundary400.Requests.Count(request => request.Contains("month=1")));

        var boundary401 = await RunAsync(401);
        Assert.Equal(400, boundary401.Count);
        Assert.True(boundary401.Truncated);
        Assert.Equal(4, boundary401.Requests.Count(request => request.Contains("month=1")));
        Assert.DoesNotContain(boundary401.Requests, request => request.Contains("month=1") && request.Contains("offset=400"));
    }

    [Fact]
    public async Task SeasonFetchRejectsOversizedPageEmptyBodyAndHttpErrors()
    {
        var oversizedCalls = 0;
        var oversizedHandler = new SeasonHandler(_ =>
        {
            Interlocked.Increment(ref oversizedCalls);
            var items = Enumerable.Range(0, 101)
                .Select(index => SubjectJson(8000 + index, "超额" + index, "2025-01-01", "TV"));
            return JsonResponse("{\"data\":[" + string.Join(",", items) + "]}");
        });
        using (var client = new BangumiScrapeClient(
                   new HttpClient(oversizedHandler),
                   "https://api.bgm.tv",
                   TimeSpan.Zero))
        {
            var error = await Assert.ThrowsAsync<BangumiApiException>(() => client.GetSeasonSubjectsAsync(2025, 1));
            Assert.Contains("解析失败", error.Message);
            Assert.InRange(oversizedCalls, 1, 3);
        }

        var emptyHandler = new SeasonHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([]),
        });
        using (var client = new BangumiScrapeClient(
                   new HttpClient(emptyHandler),
                   "https://api.bgm.tv",
                   TimeSpan.Zero))
        {
            var error = await Assert.ThrowsAsync<BangumiApiException>(() => client.GetSeasonSubjectsAsync(2025, 1));
            Assert.Contains("解析失败", error.Message);
        }

        var serverErrorHandler = new SeasonHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("oops", Encoding.UTF8, "text/plain"),
        });
        using (var client = new BangumiScrapeClient(
                   new HttpClient(serverErrorHandler),
                   "https://api.bgm.tv",
                   TimeSpan.Zero))
        {
            var error = await Assert.ThrowsAsync<BangumiApiException>(() => client.GetSeasonSubjectsAsync(2025, 1));
            Assert.Equal(500, error.StatusCode);
            Assert.Contains("HTTP 500", error.Message);
        }

        var notFoundHandler = new SeasonHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("missing", Encoding.UTF8, "text/plain"),
        });
        using (var client = new BangumiScrapeClient(
                   new HttpClient(notFoundHandler),
                   "https://api.bgm.tv",
                   TimeSpan.Zero))
        {
            var error = await Assert.ThrowsAsync<BangumiApiException>(() => client.GetSeasonSubjectsAsync(2025, 1));
            Assert.Equal(404, error.StatusCode);
            Assert.Contains("HTTP 404", error.Message);
        }
    }

    [Fact]
    public async Task SeasonFetchMapsTimeoutAndCancelsMidPagination()
    {
        var timeoutHandler = new AsyncSeasonHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return JsonResponse("""{"data":[]}""");
        });
        using (var client = new BangumiScrapeClient(
                   new HttpClient(timeoutHandler),
                   "https://api.bgm.tv",
                   TimeSpan.Zero,
                   TimeSpan.FromMilliseconds(50)))
        {
            var error = await Assert.ThrowsAsync<BangumiApiException>(() => client.GetSeasonSubjectsAsync(2025, 1));
            Assert.Contains("超时", error.Message);
        }

        var secondRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelHandler = new AsyncSeasonHandler(async (request, ct) =>
        {
            var query = ParseQuery(request.RequestUri!.Query);
            var offset = int.Parse(query["offset"]);
            if (offset == 0)
            {
                var items = Enumerable.Range(0, 100)
                    .Select(index => SubjectJson(9000 + index, "分页" + index, "2025-01-01", "TV"));
                return JsonResponse("{\"data\":[" + string.Join(",", items) + "]}");
            }
            secondRequestStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return JsonResponse("""{"data":[]}""");
        });
        using (var client = new BangumiScrapeClient(
                   new HttpClient(cancelHandler),
                   "https://api.bgm.tv",
                   TimeSpan.Zero))
        {
            using var cts = new CancellationTokenSource();
            var task = client.GetSeasonSubjectsAsync(2025, 1, cts.Token);
            await secondRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        }
    }

    private static ScheduleEntry Entry(
        long id,
        ScheduleStatus status,
        string title = "条目",
        double? rating = null,
        int? watching = null,
        string? platform = null,
        long? animeId = null) =>
        new(
            id,
            title,
            null,
            7,
            "2025-07-06",
            null,
            rating,
            null,
            watching,
            animeId,
            null,
            status,
            null,
            platform);

    private static BangumiScrapeSubject Subject(
        long id,
        string title,
        string? originalTitle,
        string? date,
        double? rating,
        int? rank,
        int? watching,
        string? platform,
        bool nsfw = false) =>
        new(
            id,
            title,
            originalTitle,
            date,
            null,
            rating,
            "https://lain.bgm.tv/pic/cover/l/" + id + ".jpg",
            12,
            [],
            [],
            rank,
            watching,
            platform,
            nsfw);

    private static string SubjectJson(long id, string title, string date, string platform) =>
        "{\"id\":" + id +
        ",\"type\":2,\"name\":\"" + title +
        "\",\"name_cn\":\"" + title +
        "\",\"date\":\"" + date +
        "\",\"platform\":\"" + platform +
        "\",\"nsfw\":false,\"images\":{\"large\":\"https://lain.bgm.tv/pic/cover/l/" + id + ".jpg\"}}";

    private static Dictionary<string, string> ParseQuery(string query) =>
        query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .Where(parts => parts.Length == 2)
            .ToDictionary(parts => parts[0], parts => Uri.UnescapeDataString(parts[1]));

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private sealed class SeasonHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public SeasonHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(_responder(request));
        }
    }

    private sealed class AsyncSeasonHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

        public AsyncSeasonHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) =>
            _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            _responder(request, ct);
    }
}
