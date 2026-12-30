using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class RecentHistoryPageTests
{
    [Fact]
    public void GroupingKeepsExternalFilesAndOnlyUsesConfirmedShowKeysBeforePaging()
    {
        static PlaybackHistoryEntry Local(int number, string? key) => new()
        {
            Path = $@"D:\anime\show\{number}.mkv", Title = "同名", UpdatedAtMs = number, ShowOverrideKey = key,
        };
        var files = Enumerable.Range(1, 21).Select(i => Local(i, "tmdb:42")).ToList();
        files.AddRange([Local(22, null), Local(23, null), Local(24, "tmdb:0"), Local(25, "tmdb:0"),
            Local(26, @"show:lib:D:\anime\show"), Local(27, @"show:lib:D:\anime\show"),
            Local(28, @"show:lib:D:\anime\other"), Local(29, @"show:lib:D:\anime\other")]);
        Assert.Equal(files, RecentHistoryPage.Rows(files, false).Select(row => row.Latest));
        var groups = RecentHistoryPage.Rows(files, true);
        Assert.Equal(8, groups.Count);
        Assert.Equal(1, RecentHistoryPage.For(groups.Count, 0).PageCount);
        Assert.Same(files[20], groups[^1].Latest);
        Assert.Equal(21, groups[^1].RecordCount);
        Assert.Equal(2, groups[2].RecordCount);
        Assert.Equal(29, groups.Sum(row => row.RecordCount));
    }

    [Fact]
    public void RemoteGroupKeysSurviveReloadAndRemovingLatestOnlyRevealsOnePreviousEntry()
    {
        var root = TestFiles.CreateDirectory("recent-shows-");
        try
        {
            PlaybackHistoryStore.LoadFrom(root);
            PlaybackHistoryStore.RecordWebDav("webdav:a:/show/1.mkv", "第一集", 12, 100, "tmdb:42");
            PlaybackHistoryStore.RecordWebDav("webdav:a:/show/2.mkv", "第二集", 24, 100, "tmdb:42");
            PlaybackHistoryStore.RecordWebDav("webdav:a:/show/2.mkv", "第二集", 36, 100);
            PlaybackHistoryStore.RecordWebDav("webdav:b:/show/1.mkv", "第一集", 17, 100, "tmdb:42");
            PlaybackHistoryStore.RecordSmb("smb:a:/show/1.mkv", "第一集", 18, 100, "tmdb:42");
            PlaybackHistoryStore.RecordSmb("smb:a:/show/2.mkv", "第二集", 19, 100, "show:a:/show");
            PlaybackHistoryStore.RecordSmb("smb:a:/show/3.mkv", "第三集", 20, 100, "show:b:/show");
            PlaybackHistoryStore.SaveNow();
            PlaybackHistoryStore.LoadFrom(root);
            var groups = RecentHistoryPage.Rows(PlaybackHistoryStore.Snapshot(), true);
            Assert.Equal(5, groups.Count);
            Assert.Equal("show:a:/show", PlaybackHistoryStore.Find("smb:a:/show/2.mkv")!.ShowOverrideKey);
            Assert.Null(PlaybackHistoryStore.Find("smb:a:/show/3.mkv")!.ShowOverrideKey);
            var merged = Assert.Single(groups, row => row.RecordCount == 2);
            Assert.Equal("webdav:a:/show/2.mkv", merged.Latest.Path);
            PlaybackHistoryStore.Remove(merged.Latest.Path);
            Assert.Equal(12, PlaybackHistoryStore.Find("webdav:a:/show/1.mkv")!.Position);
            Assert.Equal(5, PlaybackHistoryStore.Snapshot().Count);
        }
        finally
        {
            PlaybackHistoryStore.SaveNow();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    [InlineData(61)]
    [InlineData(299)]
    [InlineData(300)]
    public void AllRetainedEntriesAreReachableExactlyOnce(int total)
    {
        var pages = RecentHistoryPage.For(total, 0).PageCount;
        var indices = Enumerable.Range(0, pages).SelectMany(index =>
        {
            var page = RecentHistoryPage.For(total, index);
            return Enumerable.Range(page.Offset, page.Count);
        });
        Assert.Equal(Enumerable.Range(0, total), indices);
    }

    [Fact]
    public void SearchChoosesLatestMatchingEpisodeAndOnlyCountsMatchesInEachShow()
    {
        static PlaybackHistoryEntry Episode(int number, string title) => new()
        {
            Path = $@"D:\anime\secret\{number}.mkv", Title = title,
            ShowOverrideKey = "tmdb:42", UpdatedAtMs = number,
        };
        PlaybackHistoryEntry[] files =
        [
            Episode(3, "最新一集"), Episode(1, "  星空 SP01  "), Episode(2, "星空 sp02"),
        ];
        var group = Assert.Single(RecentHistoryPage.Rows(files, true, "  空 Sp  "));
        Assert.Same(files[2], group.Latest);
        Assert.Equal(2, group.RecordCount);
        Assert.Empty(RecentHistoryPage.Rows(files, true, "secret"));
        Assert.Equal(files, RecentHistoryPage.Rows(files, false, " \t ").Select(row => row.Latest));
    }

    [Fact]
    public void SearchFiltersEntireSnapshotBeforePagingAndPreservesRecordOrder()
    {
        var entries = Enumerable.Range(1, 42)
            .Select(i => new PlaybackHistoryEntry { Title = i % 2 == 0 ? $"番剧 {i}" : "短片" }).ToList();
        var matches = RecentHistoryPage.Rows(entries, false, "番剧");
        var last = RecentHistoryPage.For(matches.Count, 1);
        Assert.Equal(new RecentHistoryPage(1, 2, 20, 1), last);
        Assert.Same(entries[41], matches[last.Offset].Latest);
        Assert.Empty(RecentHistoryPage.Rows(entries, false, "未找到"));
    }

    [Fact]
    public void RemovingOnlyEntryOnLastPageClampsToPreviousPage()
    {
        var last = RecentHistoryPage.For(61, 3);
        Assert.Equal(1, last.Count);
        Assert.Equal(new RecentHistoryPage(2, 3, 40, 20), RecentHistoryPage.For(60, last.Index));
        Assert.Equal(default, RecentHistoryPage.For(0, last.Index));
    }

    [Fact]
    public void ProgressIsBoundedAndUnknownDurationDoesNotSuggestCompletion()
    {
        Assert.Equal(25d, RecentHistoryPage.ProgressPercent(60, 240));
        Assert.Equal(0d, RecentHistoryPage.ProgressPercent(-1, 240));
        Assert.Equal(100d, RecentHistoryPage.ProgressPercent(241, 240));
        Assert.Null(RecentHistoryPage.ProgressPercent(60, 0));
        Assert.Null(RecentHistoryPage.ProgressPercent(double.NaN, 240));
        Assert.Null(RecentHistoryPage.ProgressPercent(60, double.PositiveInfinity));
    }

    [Fact]
    public void LastPlayedUsesLocalTimeAndOmitsInvalidTimestamps()
    {
        var instant = new DateTimeOffset(2026, 12, 23, 10, 45, 0, TimeSpan.Zero);
        Assert.Equal(instant.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
            RecentHistoryPage.LastPlayed(instant.ToUnixTimeMilliseconds()));
        Assert.Empty(RecentHistoryPage.LastPlayed(0));
        Assert.Empty(RecentHistoryPage.LastPlayed(long.MaxValue));
    }
}
