using Microsoft.Data.Sqlite;
using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Schedule;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class ScheduleTests
{
    [Fact]
    public void CalendarParserFiltersInvalidItemsAndAppliesWatchStatuses()
    {
        const string json = """
            [
              {
                "weekday": { "id": 1, "cn": "星期一" },
                "items": [
                  {
                    "id": 101, "type": 2, "name": "Sample A", "name_cn": "示例 A",
                    "air_date": "2026-01-05", "air_weekday": 9,
                    "images": { "large": "https://lain.bgm.tv/l/101.jpg", "common": "https://lain.bgm.tv/c/101.jpg" },
                    "rating": { "score": 8.4 }, "rank": 120, "collection": { "doing": 5000 }
                  },
                  {
                    "id": 102, "type": 2, "name": "No CN",
                    "images": { "large": "https://user:pass@example.invalid/l.jpg", "common": "http://lain.bgm.tv/c/102.jpg" },
                    "rating": { "score": 0 }, "rank": 0, "collection": { "doing": 0 }
                  },
                  { "id": 103, "type": 1, "name": "Book" },
                  { "id": 0, "type": 2, "name": "Bad Id" },
                  { "id": 101, "type": 2, "name": "Duplicate", "name_cn": "重复" },
                  { "id": 104, "type": 2, "name": "\u0001Formatted ", "name_cn": "  标题\u0002 " },
                  { "id": 105.5, "type": 2, "name": "Fractional Id", "name_cn": "小数 ID" },
                  { "id": 106, "type": 2, "name": "Original", "name_cn": "本篇" }
                ]
              },
              {
                "weekday": { "id": 2 },
                "items": [
                  { "id": 201, "type": 2, "name": "Tuesday", "name_cn": "", "rating": { "score": 7.1 }, "collection": { "doing": 100 } }
                ]
              },
              { "weekday": { "id": 8 }, "items": [ { "id": 301, "name": "Bad Day" } ] }
            ]
            """;
        var watches = new[]
        {
            new ScheduleWatch(102, "No CN", 1, null, null, 1000, ScheduleStatus.Watching, 1),
            new ScheduleWatch(201, "Tuesday", 2, null, null, 1000, ScheduleStatus.Want, 1),
            new ScheduleWatch(999, "Not In Calendar", 3, null, null, 1000, ScheduleStatus.Dropped, 1),
            new ScheduleWatch(101, "Ignored None", 1, null, null, 1000, ScheduleStatus.None, 1),
        };

        var entries = ScheduleCalendarParser.Parse(json, watches);

        Assert.Equal([101, 102, 106, 104, 201], entries.Select(entry => entry.SubjectId));
        Assert.DoesNotContain(entries, entry => entry.SubjectId == 105);
        var first = entries[0];
        Assert.Equal("示例 A", first.Title);
        Assert.Equal("Sample A", first.OriginalTitle);
        Assert.Equal(1, first.Weekday);
        Assert.Equal("2026-01-05", first.AirDate);
        Assert.Equal("https://lain.bgm.tv/l/101.jpg", first.PosterUrl);
        Assert.Equal(8.4, first.Rating);
        Assert.Equal(120, first.Rank);
        Assert.Equal(5000, first.WatchingCount);
        Assert.Equal(ScheduleStatus.None, first.Status);

        var second = entries[1];
        Assert.Equal("No CN", second.Title);
        Assert.Null(second.OriginalTitle);
        Assert.Equal("http://lain.bgm.tv/c/102.jpg", second.PosterUrl);
        Assert.Null(second.Rating);
        Assert.Null(second.Rank);
        Assert.Null(second.WatchingCount);
        Assert.Equal(ScheduleStatus.Watching, second.Status);
        Assert.True(second.Watched);

        var fourth = entries[4];
        Assert.Equal("Tuesday", fourth.Title);
        Assert.Equal(2, fourth.Weekday);
        Assert.Equal(ScheduleStatus.Want, fourth.Status);
    }

    [Fact]
    public void CalendarParserKeepsTitleWithinLimitWithoutSplittingSurrogatePairs()
    {
        var title = new string('长', 499) + "😀";
        var json = "[{\"weekday\":{\"id\":1},\"items\":[{\"id\":7,\"type\":2,\"name\":\"x\",\"name_cn\":\""
            + title + "\"}]}]";
        var entry = Assert.Single(ScheduleCalendarParser.Parse(json));
        Assert.Equal(new string('长', 499), entry.Title);
        Assert.DoesNotContain(entry.Title, char.IsSurrogate);
    }

    [Fact]
    public void SyncVersionHelpersApplyUnifiedSafeRangeAndRepairBoundaries()
    {
        const long max = SourcesStore.MaxScheduleWatchSyncVersion;
        const long repaired = SourcesStore.RepairedScheduleWatchSyncVersion;
        Assert.False(SourcesStore.IsScheduleWatchSyncVersionSafe(-1));
        Assert.True(SourcesStore.IsScheduleWatchSyncVersionSafe(0));
        Assert.True(SourcesStore.IsScheduleWatchSyncVersionSafe(max - 2));
        Assert.True(SourcesStore.IsScheduleWatchSyncVersionSafe(max - 1));
        Assert.False(SourcesStore.IsScheduleWatchSyncVersionSafe(max));

        Assert.Equal(1, SourcesStore.NextScheduleWatchSyncVersion(0));
        Assert.Equal(max - 1, SourcesStore.NextScheduleWatchSyncVersion(max - 2));
        Assert.Equal(repaired + 1, SourcesStore.NextScheduleWatchSyncVersion(max - 1));
        Assert.Equal(repaired + 1, SourcesStore.NextScheduleWatchSyncVersion(max));
        Assert.Equal(repaired + 1, SourcesStore.NextScheduleWatchSyncVersion(-1));

        Assert.Equal(max - 1, SourcesStore.SafeScheduleWatchSyncVersion(max - 1));
        Assert.Equal(repaired, SourcesStore.SafeScheduleWatchSyncVersion(max));
        Assert.Equal(repaired, SourcesStore.SafeScheduleWatchSyncVersion(-1));
    }

    [Fact]
    public void CalendarParserRejectsMalformedPayloadsAndHandlesEmptyArray()
    {
        Assert.Throws<ArgumentNullException>(() => ScheduleCalendarParser.Parse(null!));
        Assert.Throws<FormatException>(() => ScheduleCalendarParser.Parse("{}"));
        Assert.Throws<FormatException>(() => ScheduleCalendarParser.Parse("not-json"));
        Assert.Throws<FormatException>(() => ScheduleCalendarParser.Parse("[{\"weekday\":"));
        Assert.Empty(ScheduleCalendarParser.Parse("[]"));
    }

    [Fact]
    public void WeekdayAndStatusPureHelpersMatchContract()
    {
        Assert.Equal(7, ScheduleTime.CurrentWeekday(new DateTimeOffset(2025, 7, 6, 12, 0, 0, TimeSpan.Zero)));
        Assert.Equal(1, ScheduleTime.CurrentWeekday(new DateTimeOffset(2025, 7, 7, 12, 0, 0, TimeSpan.Zero)));
        Assert.Equal("周一", ScheduleTime.WeekdayLabel(1));
        Assert.Equal("周日", ScheduleTime.WeekdayLabel(7));
        Assert.Equal("未知", ScheduleTime.WeekdayLabel(0));
        Assert.True(ScheduleTime.IsValidWeekday(1));
        Assert.False(ScheduleTime.IsValidWeekday(0));
        Assert.False(ScheduleTime.IsValidWeekday(8));

        Assert.True(ScheduleStatuses.TryParseStorage("want", out var want));
        Assert.Equal(ScheduleStatus.Want, want);
        Assert.Equal("WANT", ScheduleStatuses.ToStorage(want));
        Assert.Equal("想看", ScheduleStatuses.Label(want));
        Assert.True(ScheduleStatuses.TryParseStorage("WATCHING", out var watching));
        Assert.Equal(ScheduleStatus.Watching, watching);
        Assert.True(ScheduleStatuses.TryParseStorage("dropped", out var dropped));
        Assert.Equal(ScheduleStatus.Dropped, dropped);
        Assert.False(ScheduleStatuses.TryParseStorage("NONE", out var none));
        Assert.Equal(ScheduleStatus.None, none);
        Assert.False(ScheduleStatuses.TryParseStorage("unknown", out none));
        Assert.Equal("未标记", ScheduleStatuses.Label(ScheduleStatus.None));
        Assert.Equal(string.Empty, ScheduleStatuses.ToStorage(ScheduleStatus.None));
    }

    [Fact]
    public void StoreMigratesVersionFiveDatabaseWithEmptyScheduleTables()
    {
        var root = TestFiles.CreateDirectory("schedule-migrate-");
        try
        {
            var dbPath = Path.Combine(root, "library.db");
            using (var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                connection.Open();
                using var create = connection.CreateCommand();
                create.CommandText = """
                    CREATE TABLE media_sources (
                        id TEXT PRIMARY KEY NOT NULL,
                        kind TEXT NOT NULL,
                        display_name TEXT NOT NULL,
                        address TEXT NOT NULL,
                        address_key TEXT NOT NULL,
                        username TEXT NOT NULL DEFAULT '',
                        secret_protected TEXT NOT NULL DEFAULT '',
                        created_at INTEGER NOT NULL,
                        last_used_at INTEGER NOT NULL DEFAULT 0
                    );
                    PRAGMA user_version = 5;
                    """;
                create.ExecuteNonQuery();
            }
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            Assert.Empty(SourcesStore.ListScheduleWatches());
            Assert.Empty(SourcesStore.ListScheduleWatchDeletions());
            var watch = SourcesStore.UpsertScheduleWatch(
                501, "迁移番剧", 3, null, null, ScheduleStatus.Want, 1234);
            Assert.Equal(1, watch.SyncVersion);
            Assert.Equal(501, Assert.Single(SourcesStore.ListScheduleWatches()).SubjectId);
            using (var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                connection.Open();
                using var version = connection.CreateCommand();
                version.CommandText = "PRAGMA user_version;";
                Assert.Equal(12L, Convert.ToInt64(version.ExecuteScalar()));
            }
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void StorePersistsWatchesTombstonesMonotonicVersionsAndReaddClearsTombstone()
    {
        var root = TestFiles.CreateDirectory("schedule-store-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            Assert.Empty(SourcesStore.ListScheduleWatches());
            Assert.Empty(SourcesStore.ListScheduleWatchDeletions());

            var first = SourcesStore.UpsertScheduleWatch(
                101,
                "  示例\u0001番剧  ",
                1,
                5001,
                7001,
                ScheduleStatus.Want,
                -50);
            Assert.Equal("示例番剧", first.Title);
            Assert.Equal(0, first.WatchedAtMs);
            Assert.Equal(1, first.SyncVersion);
            Assert.Equal(ScheduleStatuses.WantStorage, ScheduleStatuses.ToStorage(first.Status));

            var second = SourcesStore.UpsertScheduleWatch(
                101, "示例番剧", 1, null, null, ScheduleStatus.Watching, 2000);
            Assert.Equal(2, second.SyncVersion);
            Assert.Equal(ScheduleStatus.Watching, second.Status);
            var listed = Assert.Single(SourcesStore.ListScheduleWatches());
            Assert.Equal(2, listed.SyncVersion);
            Assert.Null(listed.AnimeId);
            Assert.Null(listed.TmdbId);
            Assert.Equal(2000, listed.WatchedAtMs);

            Assert.True(SourcesStore.DeleteScheduleWatch(101, 1500));
            Assert.Empty(SourcesStore.ListScheduleWatches());
            var tombstone = Assert.Single(SourcesStore.ListScheduleWatchDeletions());
            Assert.Equal(101, tombstone.SubjectId);
            Assert.Equal(2000, tombstone.DeletedAtMs);
            Assert.Equal(3, tombstone.SyncVersion);
            Assert.False(SourcesStore.DeleteScheduleWatch(101, 9000));
            Assert.Equal(3, Assert.Single(SourcesStore.ListScheduleWatchDeletions()).SyncVersion);

            var revived = SourcesStore.UpsertScheduleWatch(
                101, "示例番剧", 1, null, null, ScheduleStatus.Dropped, 3000);
            Assert.Equal(4, revived.SyncVersion);
            Assert.Empty(SourcesStore.ListScheduleWatchDeletions());
            Assert.Equal(4, Assert.Single(SourcesStore.ListScheduleWatches()).SyncVersion);

            var other = SourcesStore.UpsertScheduleWatch(
                202, "Other", 7, null, null, ScheduleStatus.Want, 100);
            Assert.Equal(1, other.SyncVersion);
            Assert.Equal([101, 202], SourcesStore.ListScheduleWatches().Select(watch => watch.SubjectId));

            Assert.Throws<ArgumentException>(() => SourcesStore.UpsertScheduleWatch(
                0, "title", 1, null, null, ScheduleStatus.Want, 1));
            Assert.Throws<ArgumentException>(() => SourcesStore.UpsertScheduleWatch(
                1, "title", 8, null, null, ScheduleStatus.Want, 1));
            Assert.Throws<ArgumentException>(() => SourcesStore.UpsertScheduleWatch(
                1, "title", 1, 0, null, ScheduleStatus.Want, 1));
            Assert.Throws<ArgumentException>(() => SourcesStore.UpsertScheduleWatch(
                1, "title", 1, null, 0, ScheduleStatus.Want, 1));
            Assert.Throws<ArgumentException>(() => SourcesStore.UpsertScheduleWatch(
                1, " \u0001 ", 1, null, null, ScheduleStatus.Want, 1));
            Assert.Throws<ArgumentException>(() => SourcesStore.UpsertScheduleWatch(
                1, "title", 1, null, null, ScheduleStatus.None, 1));
            Assert.Throws<ArgumentException>(() => SourcesStore.UpsertScheduleWatch(
                1, "title", 1, null, null, (ScheduleStatus)99, 1));

            var longTitle = new string('长', 499) + "😀";
            var truncated = SourcesStore.UpsertScheduleWatch(
                303, longTitle, 4, null, null, ScheduleStatus.Want, 100);
            Assert.Equal(new string('长', 499), truncated.Title);
            Assert.DoesNotContain(truncated.Title, char.IsSurrogate);

            using (var connection = new SqliteConnection($"Data Source={Path.Combine(root, "library.db")};Pooling=False"))
            {
                connection.Open();
                using var version = connection.CreateCommand();
                version.CommandText = "PRAGMA user_version;";
                Assert.Equal(12L, Convert.ToInt64(version.ExecuteScalar()));
            }
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void SearchHistoryPolicyNormalizesDedupesCapsAndTruncatesSafely()
    {
        Assert.Equal("foo bar", ScheduleSearchHistoryPolicy.NormalizeQuery("  foo\nbar\r "));
        Assert.Equal("a b c", ScheduleSearchHistoryPolicy.NormalizeQuery("a\tb\u0001c"));
        Assert.Equal("ab", ScheduleSearchHistoryPolicy.NormalizeQuery("a\uD83Db"));
        Assert.Equal("a b", ScheduleSearchHistoryPolicy.NormalizeQuery("a\u0000b"));
        Assert.Equal(new string('x', 99), ScheduleSearchHistoryPolicy.TruncateSafe(new string('x', 99) + "\uD83D", 100));
        Assert.Equal(1, ScheduleSearchQuery.TryParseSubjectId("001"));
        Assert.Equal(123456789L, ScheduleSearchQuery.TryParseSubjectId("123456789"));
        Assert.Null(ScheduleSearchQuery.TryParseSubjectId("1234567890"));
        Assert.Null(ScheduleSearchQuery.TryParseSubjectId("0"));
        Assert.Null(ScheduleSearchQuery.TryParseSubjectId(""));
        Assert.Null(ScheduleSearchQuery.TryParseSubjectId("12a"));
        Assert.Null(ScheduleSearchQuery.TryParseSubjectId("١٢٣"));
        Assert.Equal(new string('a', 98) + "😀", ScheduleSearchQuery.Normalize(new string('a', 98) + "😀"));
        Assert.Equal(new string('a', 99), ScheduleSearchQuery.Normalize(new string('a', 99) + "😀"));
        Assert.Null(ScheduleTime.IsoDateToWeekday(null));
        Assert.Equal(7, ScheduleTime.IsoDateToWeekday("2025-07-06"));
        Assert.Equal(1, ScheduleTime.IsoDateToWeekday("2025-07-07"));
        Assert.Equal(4, ScheduleTime.IsoDateToWeekday("2024-02-29"));
        Assert.Null(ScheduleTime.IsoDateToWeekday("2025-02-29"));
        Assert.Null(ScheduleTime.IsoDateToWeekday("not-a-date"));

        var longQuery = new string('a', 119) + "😀";
        var normalizedLong = ScheduleSearchHistoryPolicy.NormalizeQuery(longQuery);
        Assert.Equal(new string('a', 119), normalizedLong);
        Assert.DoesNotContain(normalizedLong, char.IsSurrogate);

        var history = new List<string> { "One", "two", "", "ONE", "three" };
        var updated = ScheduleSearchHistoryPolicy.Update(history, " two\nline ");
        Assert.Equal(["two line", "One", "two", "three"], updated);
        Assert.Equal(["NEW", "two line", "One"], ScheduleSearchHistoryPolicy.Update(updated, "NEW", 3));
        Assert.Empty(ScheduleSearchHistoryPolicy.Update(updated, "new", 0));

        var settings = new LibrarySettings
        {
            ScheduleSearchHistory = ["  One ", "two\nline", "one", "", new string('x', 150)],
        };
        settings.Normalize();
        Assert.Equal(3, settings.ScheduleSearchHistory.Count);
        Assert.Equal("One", settings.ScheduleSearchHistory[0]);
        Assert.Equal("two line", settings.ScheduleSearchHistory[1]);
        Assert.Equal(new string('x', 120), settings.ScheduleSearchHistory[2]);
    }

    [Fact]
    public void SearchMapperMapsFieldsLimitsDuplicatesAndWatchStatuses()
    {
        var subjects = new[]
        {
            new BangumiScrapeSubject(101, "示例 A", "Sample A", "2025-07-06", "简介", 8.4, "https://lain.bgm.tv/a.jpg", 12, ["动画"], ["Studio"], 42, 1234),
            new BangumiScrapeSubject(101, "重复", null, null, null, null, null, null, [], []),
            new BangumiScrapeSubject(102, "同名", "同名", null, null, 7.0, null, null, [], [], 0, -1),
            new BangumiScrapeSubject(0, "Bad", null, null, null, null, null, null, [], []),
            new BangumiScrapeSubject(103, "   ", null, null, null, null, null, null, [], []),
            new BangumiScrapeSubject(104, "\u0001 清洗\t标题 \u0002", "Original\nLine", "bad-date", null, -1, "https://user:pass@example.invalid/a.jpg", null, [], []),
            new BangumiScrapeSubject(105, new string('长', 501), null, null, null, null, null, null, [], []),
        };
        var watches = new[]
        {
            new ScheduleWatch(102, "同名", 1, null, null, 100, ScheduleStatus.Want, 1),
        };

        var entries = ScheduleSearchMapper.BuildEntries(subjects, watches);

        Assert.Equal([101L, 102L, 104L, 105L], entries.Select(entry => entry.SubjectId));
        var first = entries[0];
        Assert.Equal("示例 A", first.Title);
        Assert.Equal("Sample A", first.OriginalTitle);
        Assert.Equal("2025-07-06", first.AirDate);
        Assert.Equal(7, first.Weekday);
        Assert.Equal(8.4, first.Rating);
        Assert.Equal(42, first.Rank);
        Assert.Equal(1234, first.WatchingCount);
        Assert.Equal(ScheduleStatus.None, first.Status);
        var second = entries[1];
        Assert.Null(second.OriginalTitle);
        Assert.Equal(0, second.Weekday);
        Assert.Null(second.Rank);
        Assert.Null(second.WatchingCount);
        Assert.Equal(ScheduleStatus.Want, second.Status);
        var sanitized = entries[2];
        Assert.Equal("清洗标题", sanitized.Title);
        Assert.Equal("OriginalLine", sanitized.OriginalTitle);
        Assert.Equal("bad-date", sanitized.AirDate);
        Assert.Null(sanitized.PosterUrl);
        Assert.Null(sanitized.Rating);
        Assert.Equal(0, sanitized.Weekday);
        Assert.Equal(new string('长', 500), entries[3].Title);

        Assert.Single(ScheduleSearchMapper.BuildEntries(subjects, watches, 1));
        Assert.Empty(ScheduleSearchMapper.BuildEntries([]));
    }

    [Fact]
    public void WatchMergeBuildsMarkedEntriesFromWeekAndWatchOnlyItems()
    {
        var week = new[]
        {
            new ScheduleEntry(101, "周表标题", "Original", 1, "2026-01-05", "https://lain.bgm.tv/101.jpg", 8.2, 10, 500, 501, 601, ScheduleStatus.None),
        };
        var watches = new[]
        {
            new ScheduleWatch(303, "乙番剧", 0, null, null, 10, ScheduleStatus.Dropped, 1),
            new ScheduleWatch(101, "旧标题", 1, 501, 601, 20, ScheduleStatus.Watching, 1),
            new ScheduleWatch(202, "甲番剧", 3, null, null, 30, ScheduleStatus.Want, 1),
            new ScheduleWatch(404, "已删除", 2, null, null, 40, ScheduleStatus.None, 1),
        };

        var marked = ScheduleWatchMerge.BuildMarkedEntries(watches, week);

        Assert.Equal([202L, 101L, 303L], marked.Select(entry => entry.SubjectId));
        var weekBacked = marked[1];
        Assert.Equal("周表标题", weekBacked.Title);
        Assert.Equal("https://lain.bgm.tv/101.jpg", weekBacked.PosterUrl);
        Assert.Equal(8.2, weekBacked.Rating);
        Assert.Equal(ScheduleStatus.Watching, weekBacked.Status);
        var watchOnly = marked[0];
        Assert.Equal("甲番剧", watchOnly.Title);
        Assert.Equal(3, watchOnly.Weekday);
        Assert.Null(watchOnly.PosterUrl);
        Assert.Equal(ScheduleStatus.Want, watchOnly.Status);
        Assert.Equal(0, marked[2].Weekday);
        Assert.Empty(ScheduleWatchMerge.BuildMarkedEntries([], week));
    }

    [Fact]
    public void DetailStateResolvesStaleWatchOnlyEntryAndBuildsMetaLine()
    {
        var detailOnly = new ScheduleEntry(
            303, "只看标记", null, 2, null, null, null, null, null, null, null, ScheduleStatus.Want);
        var marked = ScheduleDetailState.ResolveEntry(
            303,
            null,
            detailOnly,
            [new ScheduleWatch(303, "只看标记", 2, null, null, 10, ScheduleStatus.Want, 1)]);
        Assert.Same(detailOnly, marked);
        var unmarked = ScheduleDetailState.ResolveEntry(303, null, detailOnly, []);
        Assert.NotNull(unmarked);
        Assert.Equal(ScheduleStatus.None, unmarked!.Status);
        var remark = ScheduleDetailState.ResolveEntry(
            303,
            null,
            unmarked,
            [new ScheduleWatch(303, "只看标记", 2, null, null, 10, ScheduleStatus.Dropped, 2)]);
        Assert.NotNull(remark);
        Assert.Equal(ScheduleStatus.Dropped, remark!.Status);
        var listed = detailOnly with { Status = ScheduleStatus.Watching };
        Assert.Same(listed, ScheduleDetailState.ResolveEntry(303, listed, unmarked, []));
        var wrongListed = listed with { SubjectId = 999 };
        var resolvedWrong = ScheduleDetailState.ResolveEntry(303, wrongListed, marked, []);
        Assert.NotNull(resolvedWrong);
        Assert.Equal(303, resolvedWrong!.SubjectId);
        Assert.Equal(ScheduleStatus.None, resolvedWrong.Status);
        Assert.Null(ScheduleDetailState.ResolveEntry(0, listed, detailOnly, []));
        Assert.Null(ScheduleDetailState.ResolveEntry(303, null, null, []));

        var local = new ScheduleEntry(
            101, "示例", null, 1, "2026-01-05", null, 7.0, 120, 5000, null, null, ScheduleStatus.Watching);
        var subject = new BangumiScrapeSubject(
            101, "示例", null, "2026-01-01", null, 8.4, null, 12, [], [], 42, 4321);
        Assert.Equal(
            "周一 · 首播 2026-01-01 · 评分 8.4 · 共 12 集 · 排名 #42 · 在看 4321 · 在看",
            ScheduleDetailState.BuildMetaLine(local, subject));
        Assert.Equal(
            "周一 · 首播 2026-01-05 · 评分 7.0 · 排名 #120 · 在看 5000 · 在看",
            ScheduleDetailState.BuildMetaLine(local, null));
        var zeroSubject = new BangumiScrapeSubject(
            101, "示例", null, null, null, 0, null, null, [], [], 0, 0);
        Assert.Equal(
            "周一 · 首播 2026-01-05 · 评分 7.0 · 排名 #120 · 在看 5000 · 在看",
            ScheduleDetailState.BuildMetaLine(local, zeroSubject));
        Assert.Equal("暂无更多信息", ScheduleDetailState.BuildMetaLine(null, null));
    }

    [Fact]
    public void LibraryIndexResolvesSubjectBindingsSeasonLinksAndTitleHints()
    {
        var frieren = LibraryShow("show-a", "葬送的芙莉莲", "Sousou no Frieren", 2023, 1, 28, bangumiSubjectId: 400602);
        var other = LibraryShow("show-b", "Example Anime", "Sample", 2024, 2, 24);
        var index = ScheduleLibraryIndex.Build(
            [frieren, other],
            [new LibrarySeasonBangumiLink("show-b", 400603, 2, 1)]);
        var entry = new ScheduleEntry(
            400602, "葬送的芙莉莲", null, 5, null, null, null, null, null, null, null, ScheduleStatus.None);
        var confirmed = index.Resolve(entry);
        Assert.NotNull(confirmed);
        Assert.Equal("show-a", confirmed!.ShowId);
        Assert.True(confirmed.Confirmed);
        Assert.Equal(ScheduleLibraryMatchSource.BangumiSubject, confirmed.Source);
        Assert.Null(confirmed.SeasonNumber);
        Assert.Equal(2023, confirmed.Year);
        Assert.Equal(1, confirmed.SeasonCount);
        Assert.Equal(28, confirmed.EpisodeCount);

        var season = index.Resolve(entry with { SubjectId = 400603, Title = "别名", OriginalTitle = null });
        Assert.NotNull(season);
        Assert.Equal("show-b", season!.ShowId);
        Assert.True(season.Confirmed);
        Assert.Equal(ScheduleLibraryMatchSource.SeasonBangumi, season.Source);
        Assert.Equal(2, season.SeasonNumber);
        Assert.Equal(1, season.BangumiOffset);

        var hint = index.Resolve(entry with
        {
            SubjectId = 999,
            Title = "Example Anime Season 1",
            OriginalTitle = null,
        });
        Assert.NotNull(hint);
        Assert.False(hint!.Confirmed);
        Assert.Equal(ScheduleLibraryMatchSource.TitleHint, hint.Source);
        Assert.Equal("show-b", hint.ShowId);
        Assert.Null(hint.SeasonNumber);
        Assert.Equal(0, hint.BangumiOffset);

        var originalHint = index.Resolve(entry with
        {
            SubjectId = 999,
            Title = "不存在的名字",
            OriginalTitle = "Sousou no Frieren",
        });
        Assert.NotNull(originalHint);
        Assert.Equal("show-a", originalHint!.ShowId);
        Assert.False(originalHint.Confirmed);

        Assert.Null(index.Resolve(entry with
        {
            SubjectId = 999,
            Title = "Example Anime",
            OriginalTitle = "葬送的芙莉莲",
        }));
        Assert.Null(index.Resolve(entry with { SubjectId = 999, Title = "短名", OriginalTitle = null }));
        var applied = index.Apply([entry, entry with { SubjectId = 400603, Title = "Example Anime" }]);
        Assert.Equal("show-a", applied[0].LibraryMatch!.ShowId);
        Assert.Equal("show-b", applied[1].LibraryMatch!.ShowId);
        Assert.Equal("本地库：葬送的芙莉莲", ScheduleLibraryMatchText.CardLabel(confirmed));
        Assert.Equal("本地库：Example Anime 第 2 季", ScheduleLibraryMatchText.CardLabel(season));
        Assert.Equal("本地库候选：Example Anime", ScheduleLibraryMatchText.CardLabel(hint));
        Assert.Equal(
            "本地库：葬送的芙莉莲 · 2023 · 1 季 · 28 集",
            ScheduleLibraryMatchText.DetailLine(confirmed));
        Assert.Equal(
            "本地库：Example Anime · 2024 · 第 2 季 · 24 集",
            ScheduleLibraryMatchText.DetailLine(season));
        Assert.Equal(
            "本地库候选：Example Anime（按标题匹配，未确认） · 2024 · 2 季 · 24 集",
            ScheduleLibraryMatchText.DetailLine(hint));
        Assert.Equal("mushokutensei", ScheduleLibraryIndex.NormalizeTitle(" Mushoku Tensei Season 1 "));
        Assert.Equal("无职转生", ScheduleLibraryIndex.NormalizeTitle("无职转生 第1季"));
        Assert.Equal(string.Empty, ScheduleLibraryIndex.NormalizeTitle("!!!"));
        Assert.Empty(ScheduleLibraryIndex.Empty.Apply([]));
    }

    [Fact]
    public void LibraryIndexTreatsAmbiguousConfirmedMatchesAsUnresolved()
    {
        var a = LibraryShow("show-a", "甲番长标题", null, 2024, 1, 12, bangumiSubjectId: 500);
        var b = LibraryShow("show-b", "乙番长标题", null, 2024, 1, 12, bangumiSubjectId: 500);
        var c = LibraryShow("show-c", "丙番", null, 2024, 2, 24);
        var index = ScheduleLibraryIndex.Build(
            [a, b, c],
            [
                new LibrarySeasonBangumiLink("show-c", 600, 1, 0),
                new LibrarySeasonBangumiLink("show-c", 600, 2, 0),
                new LibrarySeasonBangumiLink("show-c", 700, 1, 0),
                new LibrarySeasonBangumiLink("show-c", 700, 1, 0),
            ]);
        Assert.Null(index.Resolve(new ScheduleEntry(
            500, "不匹配标题", null, 1, null, null, null, null, null, null, null, ScheduleStatus.None)));
        var ambiguousHint = index.Resolve(new ScheduleEntry(
            500, "甲番长标题", null, 1, null, null, null, null, null, null, null, ScheduleStatus.None));
        Assert.NotNull(ambiguousHint);
        Assert.Equal("show-a", ambiguousHint!.ShowId);
        Assert.False(ambiguousHint.Confirmed);
        Assert.Equal(ScheduleLibraryMatchSource.TitleHint, ambiguousHint.Source);
        Assert.Null(index.Resolve(new ScheduleEntry(
            600, "不匹配标题", null, 1, null, null, null, null, null, null, null, ScheduleStatus.None)));
        var duplicateSeason = index.Resolve(new ScheduleEntry(
            700, "不匹配标题", null, 1, null, null, null, null, null, null, null, ScheduleStatus.None));
        Assert.NotNull(duplicateSeason);
        Assert.Equal("show-c", duplicateSeason!.ShowId);
        Assert.Equal(1, duplicateSeason.SeasonNumber);

        var showPriority = LibraryShow("show-d", "丁番", null, 2024, 1, 12, bangumiSubjectId: 700);
        var priorityIndex = ScheduleLibraryIndex.Build(
            [showPriority, c],
            [new LibrarySeasonBangumiLink("show-c", 700, 1, 5)]);
        var preferred = priorityIndex.Resolve(new ScheduleEntry(
            700, "不匹配标题", null, 1, null, null, null, null, null, null, null, ScheduleStatus.None));
        Assert.NotNull(preferred);
        Assert.Equal("show-d", preferred!.ShowId);
        Assert.Equal(ScheduleLibraryMatchSource.BangumiSubject, preferred.Source);
        Assert.Null(preferred.SeasonNumber);

        var sameShowIndex = ScheduleLibraryIndex.Build(
            [a],
            [new LibrarySeasonBangumiLink("show-a", 500, 1, 2)]);
        var sameShow = sameShowIndex.Resolve(new ScheduleEntry(
            500, "不匹配标题", null, 1, null, null, null, null, null, null, null, ScheduleStatus.None));
        Assert.NotNull(sameShow);
        Assert.Equal(ScheduleLibraryMatchSource.BangumiSubject, sameShow!.Source);
    }

    [Fact]
    public void LibraryIndexTitleHintBoundaryAndSeasonSuffixNormalization()
    {
        var shortShow = LibraryShow("short", "ABC", null, 2024, 1, 12);
        var fourShow = LibraryShow("four", "ABCD", null, 2024, 1, 12);
        var chineseShow = LibraryShow("zh", "无职转生", null, 2024, 1, 12);
        var englishShow = LibraryShow("en", "Mushoku Tensei", null, 2024, 1, 12);
        var localSuffixShow = LibraryShow("local-suffix", "本地番剧 第1季", "Local Show Season 1", 2024, 1, 12);
        var index = ScheduleLibraryIndex.Build(
            [shortShow, fourShow, chineseShow, englishShow, localSuffixShow], []);
        Assert.Equal(3, ScheduleLibraryIndex.NormalizeTitle("ABC").Length);
        Assert.Equal(4, ScheduleLibraryIndex.NormalizeTitle("ABCD").Length);

        Assert.Null(index.Resolve(new ScheduleEntry(
            901, "ABC", null, 1, null, null, null, null, null, null, null, ScheduleStatus.None)));
        var fourHint = index.Resolve(new ScheduleEntry(
            902, "ABCD", null, 1, null, null, null, null, null, null, null, ScheduleStatus.None));
        Assert.NotNull(fourHint);
        Assert.Equal("four", fourHint!.ShowId);
        Assert.Equal(ScheduleLibraryMatchSource.TitleHint, fourHint.Source);
        Assert.False(fourHint.Confirmed);

        var chineseHint = index.Resolve(new ScheduleEntry(
            903, "无职转生 第1季", null, 1, null, null, null, null, null, null, null, ScheduleStatus.None));
        Assert.NotNull(chineseHint);
        Assert.Equal("zh", chineseHint!.ShowId);
        Assert.Equal(ScheduleLibraryMatchSource.TitleHint, chineseHint.Source);

        var englishHint = index.Resolve(new ScheduleEntry(
            904, "Mushoku Tensei Season 1", null, 1, null, null, null, null, null, null, null, ScheduleStatus.None));
        Assert.NotNull(englishHint);
        Assert.Equal("en", englishHint!.ShowId);
        Assert.Equal(ScheduleLibraryMatchSource.TitleHint, englishHint.Source);

        var localChineseHint = index.Resolve(new ScheduleEntry(
            905, "本地番剧", null, 1, null, null, null, null, null, null, null, ScheduleStatus.None));
        Assert.NotNull(localChineseHint);
        Assert.Equal("local-suffix", localChineseHint!.ShowId);
        Assert.Equal(ScheduleLibraryMatchSource.TitleHint, localChineseHint.Source);
        var localEnglishHint = index.Resolve(new ScheduleEntry(
            906, "Local Show", null, 1, null, null, null, null, null, null, null, ScheduleStatus.None));
        Assert.NotNull(localEnglishHint);
        Assert.Equal("local-suffix", localEnglishHint!.ShowId);
        Assert.Equal(ScheduleLibraryMatchSource.TitleHint, localEnglishHint.Source);
    }

    [Fact]
    public void LibraryIndexKeepsFirstSummaryAndSkipsDuplicateShowIds()
    {
        var first = LibraryShow("dup-show", "重复标题甲", "First Original", 2024, 1, 12, bangumiSubjectId: 1300);
        var duplicate = LibraryShow("dup-show", "重复标题乙", "Second Original", 2025, 2, 24, bangumiSubjectId: 1300);
        var index = ScheduleLibraryIndex.Build([first, duplicate], []);

        var confirmed = index.Resolve(new ScheduleEntry(
            1300, "不匹配标题", null, 1, null, null, null, null, null, null, null, ScheduleStatus.None));
        Assert.NotNull(confirmed);
        Assert.Equal("dup-show", confirmed!.ShowId);
        Assert.Equal("重复标题甲", confirmed.ShowTitle);
        Assert.Equal(2024, confirmed.Year);
        Assert.Equal(1, confirmed.SeasonCount);
        Assert.Equal(12, confirmed.EpisodeCount);
        Assert.Equal(ScheduleLibraryMatchSource.BangumiSubject, confirmed.Source);

        var firstHint = index.Resolve(new ScheduleEntry(
            999, "First Original", null, 1, null, null, null, null, null, null, null, ScheduleStatus.None));
        Assert.NotNull(firstHint);
        Assert.Equal("dup-show", firstHint!.ShowId);
        Assert.Equal("重复标题甲", firstHint.ShowTitle);
        Assert.False(firstHint.Confirmed);

        Assert.Null(index.Resolve(new ScheduleEntry(
            999, "重复标题乙", null, 1, null, null, null, null, null, null, null, ScheduleStatus.None)));
        Assert.Null(index.Resolve(new ScheduleEntry(
            999, "不匹配", "Second Original", 1, null, null, null, null, null, null, null, ScheduleStatus.None)));
    }

    [Fact]
    public void LibraryIndexDisabledSeasonBlocksShowLevelSubjectFallback()
    {
        var show = LibraryShow("show-a", "禁用测试番剧", null, 2024, 2, 24, bangumiSubjectId: 500);
        var entry = new ScheduleEntry(
            500, "不匹配标题", null, 1, null, null, null, null, null, null, null, ScheduleStatus.None);
        var enabled = ScheduleLibraryIndex.Build([show], []);
        Assert.NotNull(enabled.Resolve(entry));

        var disabledIds = new HashSet<string>(StringComparer.Ordinal) { "show-a" };
        var disabled = ScheduleLibraryIndex.Build([show], [], disabledIds);
        Assert.Null(disabled.Resolve(entry));

        var withSeasonLink = ScheduleLibraryIndex.Build(
            [show], [new LibrarySeasonBangumiLink("show-a", 600, 2, 1)], disabledIds);
        Assert.Null(withSeasonLink.Resolve(entry));
        var season = withSeasonLink.Resolve(entry with { SubjectId = 600, Title = "另一标题" });
        Assert.NotNull(season);
        Assert.Equal(ScheduleLibraryMatchSource.SeasonBangumi, season!.Source);
        Assert.Equal(2, season.SeasonNumber);
        // 禁用只阻断节目级 subject 回落，标题候选仍可提示（未确认）。
        var hint = withSeasonLink.Resolve(entry with { SubjectId = 999, Title = "禁用测试番剧" });
        Assert.NotNull(hint);
        Assert.Equal("show-a", hint!.ShowId);
        Assert.Equal(ScheduleLibraryMatchSource.TitleHint, hint.Source);
    }

    [Fact]
    public void LocalSeasonNoticeExplainsMissingSeasonAndMultiSeasonFallback()
    {
        var season1 = new LibrarySeasonRecord(
            Id: "s1", ShowId: "show-1", SeasonNumber: 1, Title: null, Year: 2024, ReleaseDate: null,
            SeasonPath: @"D:\root\show\S1", SeasonPosterPath: null, Bangumi: null, Episodes: []);
        var season3 = new LibrarySeasonRecord(
            Id: "s3", ShowId: "show-1", SeasonNumber: 3, Title: null, Year: 2024, ReleaseDate: null,
            SeasonPath: @"D:\root\show\S3", SeasonPosterPath: null, Bangumi: null, Episodes: []);
        var show = new LibraryShowRecord(
            Id: "show-1", LibraryId: "lib-1", SourceKind: "local", FolderName: "示例番剧", ShowPath: @"D:\root\show",
            Title: "示例番剧", OriginalTitle: null, Year: 2024, Plot: null, Rating: null, ReleaseDate: null,
            TmdbId: null, PosterPath: null, FanartPath: null, ClearlogoPath: null, Genres: [], Studios: [],
            Seasons: [season1, season3], ScannedAtMs: 1, BangumiSubjectId: null, PosterSource: null, PosterUrl: null,
            ScrapedAtMs: 0, MatchLocked: false);
        var missing = new ScheduleLibraryMatch(
            ShowId: "show-1", ShowTitle: "示例番剧", Year: 2024, SeasonCount: 2, EpisodeCount: 12,
            SeasonNumber: 2, BangumiOffset: 0, Source: ScheduleLibraryMatchSource.SeasonBangumi);

        Assert.Equal(
            "匹配的第 2 季不在本地库，当前显示第 1 季",
            ScheduleLibraryMatchText.LocalSeasonNotice(missing, show, season1));
        Assert.Equal(
            "匹配的第 2 季不在本地库，当前显示第 3 季",
            ScheduleLibraryMatchText.LocalSeasonNotice(missing, show, season3));
        Assert.Null(ScheduleLibraryMatchText.LocalSeasonNotice(missing with { SeasonNumber = 3 }, show, season3));

        var showLevel = missing with { SeasonNumber = null, Source = ScheduleLibraryMatchSource.BangumiSubject };
        Assert.Equal(
            "本地库包含多季，当前显示第 3 季",
            ScheduleLibraryMatchText.LocalSeasonNotice(showLevel, show, season3));
        Assert.Null(ScheduleLibraryMatchText.LocalSeasonNotice(
            showLevel with { Source = ScheduleLibraryMatchSource.TitleHint }, show, season3));
        Assert.Null(ScheduleLibraryMatchText.LocalSeasonNotice(showLevel, show, null));
        Assert.Null(ScheduleLibraryMatchText.LocalSeasonNotice(showLevel, null, season1));
        Assert.Null(ScheduleLibraryMatchText.LocalSeasonNotice(null, show, season1));
        Assert.Null(ScheduleLibraryMatchText.LocalSeasonNotice(showLevel, show with { Seasons = [season1] }, season1));
    }

    private static LibraryShowSummary LibraryShow(
        string id,
        string title,
        string? originalTitle,
        int? year,
        int seasonCount,
        int episodeCount,
        long? bangumiSubjectId = null) =>
        new(
            id,
            "lib-1",
            "local",
            title,
            originalTitle,
            year,
            null,
            null,
            [],
            seasonCount,
            episodeCount,
            1700000000000,
            bangumiSubjectId,
            0,
            false);
}
