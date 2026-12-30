using UnUPlayer.App.Schedule;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class ScheduleBroadcastTests
{
    private static ScheduleEntry Entry(long id) =>
        new(id, $"节目 {id}", null, 7, null, null, null, null, null, null, null, ScheduleStatus.Watching);

    [Fact]
    public void MatchesByBangumiOnlyAndMovesAcrossWeekWithoutLosingMarks()
    {
        var data = """
            [
              {"broadcast":"R/2026-07-05T16:30:00.000Z/P7D","sites":[{"site":"tmdb","id":"1"},{"site":"bangumi","id":"2"}]},
              {"broadcast":"2026-07-06T01:45:00+09:00","sites":[{"site":"bangumi","id":3}]},
              {"broadcast":"2026-07-06T01:45:00","sites":[{"site":"bangumi","id":4}]},
              {"broadcast":"2026-07-05T12:10Z","sites":[{"site":"bangumi","id":5}]},
              {"broadcast":"2026-07-05T16:30:00Z","sites":[{"site":"other","id":6}]}
            ]
            """u8.ToArray();
        var times = ScheduleBroadcastTimes.Parse(data, default);
        Assert.Equal(3, times.Count);
        var zone = TimeZoneInfo.CreateCustomTimeZone("UTC+8", TimeSpan.FromHours(8), "东八区", "东八区");
        ScheduleEntry[] entries = [Entry(1), Entry(2), Entry(3), Entry(4), Entry(5)];
        var updated = ScheduleBroadcastTimes.Apply(entries, times, zone);
        Assert.Equal(new long[] { 2, 3, 1, 4, 5 }, updated.Select(e => e.SubjectId));
        Assert.Equal(1, updated[0].Weekday);
        Assert.Equal("00:30", updated[0].BroadcastLabel);
        Assert.Equal("00:45", updated[1].BroadcastLabel);
        Assert.Equal("20:10", updated[4].BroadcastLabel);
        Assert.Contains("当地时间 00:30 放送", ScheduleDetailState.BuildMetaLine(updated[0], null));
        Assert.Same(entries[0], updated[2]);
        Assert.Null(updated[3].BroadcastAt);
        Assert.All(updated, entry => Assert.Equal(ScheduleStatus.Watching, entry.Status));
        Assert.Same(updated, ScheduleBroadcastTimes.Apply(updated, times, zone));
        Assert.Equal(entries.Select(e => e.SubjectId),
            ScheduleBroadcastTimes.Apply(entries, times, zone, keepOrder: true).Select(e => e.SubjectId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("2026-07-05")]
    [InlineData("2026-07-05T12:10:00")]
    [InlineData("xyz")]
    [InlineData("R/2026-07-05T24:10:00Z/P7D")]
    [InlineData("R/2026-02-31T23:10:00Z/P7D")]
    public void InvalidTimeKeepsOriginalCalendarDay(string? source) =>
        Assert.False(ScheduleBroadcastTimes.TryReadInstant(source, out _));

    [Fact]
    public void InterruptedBroadcastResumesOriginalCalendarAndDoesNotExtendFreshness()
    {
        const string raw = """[{"weekday":{"id":1},"items":[{"id":42,"name":"夜航"}]}]""";
        var dir = TestFiles.CreateDirectory("schedule-times-resume-");
        try
        {
            var saved = new DateTimeOffset(2026, 7, 5, 16, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
            var when = DateTimeOffset.FromUnixTimeMilliseconds(saved).AddMinutes(30);
            // 模拟切页保存了主日历，随后在新进程中只请求附加时刻。
            Assert.True(ScheduleCacheStore.WriteCalendar(dir, raw, [Entry(42)], 1, saved, broadcastPending: true));
            var interrupted = ScheduleCacheStore.ReadCalendar(dir);
            Assert.NotNull(interrupted);
            Assert.Equal(raw, interrupted.Value.PendingCalendar);
            Assert.Equal(saved, interrupted.Value.SavedAtMs);
            Assert.Null(Assert.Single(interrupted.Value.Entries).BroadcastAt);
            Assert.True(ScheduleCacheStore.WriteCalendar(dir, interrupted.Value.PendingCalendar!,
                [Entry(42) with { BroadcastAt = when }], 3, interrupted.Value.SavedAtMs));
            Assert.False(ScheduleCacheStore.WriteCalendar(dir, raw, [Entry(42)], 2, saved, broadcastPending: true));
            var restored = ScheduleCacheStore.ReadCalendar(dir);
            Assert.NotNull(restored);
            Assert.Null(restored.Value.PendingCalendar);
            Assert.Equal(when, Assert.Single(restored.Value.Entries).BroadcastAt);
            Assert.Equal(saved, restored.Value.SavedAtMs);
            Assert.False(ScheduleCacheStore.IsFresh(restored.Value.SavedAtMs, saved + ScheduleCacheStore.FreshForMs));

            const string next = """[{"weekday":{"id":1},"items":[{"id":43,"name":"新日历"}]}]""";
            Assert.True(ScheduleCacheStore.WriteCalendar(dir, next, [Entry(43)], 5, saved + 1000));
            Assert.False(ScheduleCacheStore.WriteCalendar(dir, raw, [Entry(42) with { BroadcastAt = when }], 4, saved));
            Assert.Equal(next, ScheduleCacheStore.TryRead(dir).Json);
        }
        finally { TestFiles.TryDeleteDirectory(dir); }
    }

    [Fact]
    public void CachedCalendarNormalizesTimeToLocalAndPreservesPreviousWriteProtection()
    {
        const string raw = """[{"weekday":{"id":1},"items":[{"id":42,"name":"夜航"}]}]""";
        var dir = TestFiles.CreateDirectory("schedule-times-");
        try
        {
            var when = new DateTimeOffset(2026, 7, 6, 1, 30, 0, TimeSpan.FromHours(9));
            Assert.True(ScheduleCacheStore.WriteCalendar(dir, raw, [Entry(42) with { BroadcastAt = when }], 2));
            Assert.False(ScheduleCacheStore.WriteCalendar(dir, raw, [Entry(42)], 1));
            var snapshot = ScheduleCacheStore.ReadCalendar(dir);
            Assert.NotNull(snapshot);
            var entry = Assert.Single(snapshot.Value.Entries);
            Assert.True(entry.BroadcastAt?.EqualsExact(when.ToLocalTime()));
            Assert.Equal(ScheduleTime.CurrentWeekday(when.ToLocalTime()), entry.Weekday);
            Assert.Equal("夜航", entry.Title);
            Assert.True(ScheduleCacheStore.WriteCalendar(dir, raw, [Entry(42)], 3));
            Assert.Equal(raw, ScheduleCacheStore.TryRead(dir).Json);
        }
        finally { TestFiles.TryDeleteDirectory(dir); }
    }

    [Fact]
    public void SmallDayCorrectionsKeepExistingContainersAndRejectAmbiguousChanges()
    {
        ScheduleEntry[] current = [Entry(1), Entry(2), Entry(3), Entry(4), Entry(5)];
        ScheduleEntry[] next = [Entry(2), Entry(6), Entry(4), Entry(7)];
        var edits = ScheduleCardDelta.Plan(current, next)!;
        var copy = current.ToList();
        foreach (var index in edits.Removals) copy.RemoveAt(index);
        foreach (var index in edits.Insertions) copy.Insert(index, next[index]);
        Assert.Equal(next.AsEnumerable(), copy);
        Assert.Same(current[1], copy[0]);
        Assert.Null(ScheduleCardDelta.Plan(current, [Entry(2), Entry(1)]));
        Assert.Null(ScheduleCardDelta.Plan(current, [Entry(1) with { PosterUrl = "other" }]));
        Assert.Null(ScheduleCardDelta.Plan(current, [Entry(1), Entry(1)]));
        Assert.Null(ScheduleCardDelta.Plan(current, [Entry(6)]));
        Assert.Null(ScheduleCardDelta.Plan(current, Enumerable.Range(1, 35).Select(i => Entry(i)).ToArray()));
    }
}
