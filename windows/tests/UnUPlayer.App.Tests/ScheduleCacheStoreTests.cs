using System.Text;
using UnUPlayer.App.Schedule;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class ScheduleCacheStoreTests
{
    [Fact]
    public void InterruptedPreviewNeedsLibraryLookupEvenWhenCalendarIsFresh()
    {
        const long saved = 10_000;
        Assert.True(MainWindow.CanReuseScheduleOnResume(true, false, saved, saved + 1));
        Assert.False(MainWindow.CanReuseScheduleOnResume(true, true, saved, saved + 1));
        Assert.False(MainWindow.CanReuseScheduleOnResume(false, false, saved, saved + 1));
        Assert.False(MainWindow.CanReuseScheduleOnResume(true, false, saved, saved + ScheduleCacheStore.FreshForMs));
    }

    [Fact]
    public void ReturningFromSubscriptionsResumesInterruptedCalendarOnlyOnce()
    {
        const long saved = 10_000;
        bool ShouldResume(string view, bool hasQuarter = false, bool recognizeAnime = true,
            bool loading = false, bool canceled = true, bool loaded = true) =>
            MainWindow.ShouldResumeCalendar(view, hasQuarter, recognizeAnime, loading,
                MainWindow.CanReuseScheduleOnResume(loaded, canceled, saved, saved + 1));

        Assert.False(ShouldResume("anirss"));
        Assert.False(ShouldResume("week", hasQuarter: true));
        Assert.False(ShouldResume("week", recognizeAnime: false));
        Assert.True(ShouldResume("week", loaded: false));
        Assert.True(ShouldResume("week"));
        Assert.False(ShouldResume("week", loading: true));
        Assert.False(ShouldResume("week", canceled: false));
    }

    [Fact]
    public void CalendarPreviewRejectsInvalidDataAndRefreshesAtOneHour()
    {
        var root = TestFiles.CreateDirectory("schedule-preview-");
        try
        {
            Assert.Null(ScheduleCacheStore.ReadCalendar(root));
            foreach (var invalid in new[] { "broken", "{}", "[]", "[{}]" })
            {
                Assert.True(ScheduleCacheStore.TryWrite(root, invalid));
                Assert.Null(ScheduleCacheStore.ReadCalendar(root));
            }
            Assert.True(ScheduleCacheStore.TryWrite(root,
                """[{"weekday":{"id":1},"items":[{"id":42,"name":"首屏"}]}]"""));
            var preview = ScheduleCacheStore.ReadCalendar(root);
            Assert.NotNull(preview);
            var (entries, saved) = preview.Value;
            Assert.Equal(42, Assert.Single(entries).SubjectId);
            Assert.True(ScheduleCacheStore.IsFresh(saved, saved + 3_599_999));
            Assert.False(ScheduleCacheStore.IsFresh(saved, saved + 3_600_000));
            Assert.False(ScheduleCacheStore.IsFresh(saved, saved - 1));
            Assert.False(ScheduleCacheStore.IsFresh(0, saved));
        }
        finally { TestFiles.TryDeleteDirectory(root); }
    }

    [Fact]
    public void WritesReadsAndOverwritesSnapshotWithoutLeavingPartFiles()
    {
        var root = TestFiles.CreateDirectory("schedule-cache-");
        try
        {
            var cacheDir = Path.Combine(root, "cache", "schedule");
            Assert.False(ScheduleCacheStore.TryRead(cacheDir).Loaded);

            Assert.True(ScheduleCacheStore.TryWrite(cacheDir, """{"weekday":{"1":[]}}"""));
            var first = ScheduleCacheStore.TryRead(cacheDir);
            Assert.True(first.Loaded);
            Assert.Equal("""{"weekday":{"1":[]}}""", first.Json);
            Assert.True(first.SavedAtMs > 0);
            Assert.Empty(Directory.GetFiles(cacheDir, "*.part"));

            Assert.True(ScheduleCacheStore.TryWrite(cacheDir, """{"weekday":{"2":["updated"]}}"""));
            var second = ScheduleCacheStore.TryRead(cacheDir);
            Assert.True(second.Loaded);
            Assert.Equal("""{"weekday":{"2":["updated"]}}""", second.Json);
            Assert.Empty(Directory.GetFiles(cacheDir, "*.part"));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void RejectsInvalidInputsAndOversizeOrEmptyCacheFiles()
    {
        var root = TestFiles.CreateDirectory("schedule-cache-invalid-");
        try
        {
            var cacheDir = Path.Combine(root, "cache", "schedule");
            var absentDir = Path.Combine(root, "never-created");
            Assert.False(ScheduleCacheStore.TryWrite("", "{}"));
            Assert.False(ScheduleCacheStore.TryWrite(cacheDir, ""));
            Assert.False(ScheduleCacheStore.TryWrite(cacheDir, " \r\n "));
            Assert.False(ScheduleCacheStore.TryWrite(cacheDir, new string('x', ScheduleCacheStore.MaxCacheBytes + 1)));
            Assert.False(ScheduleCacheStore.TryWrite(absentDir, new string('x', ScheduleCacheStore.MaxCacheBytes + 1)));
            Assert.False(Directory.Exists(absentDir));
            Assert.False(ScheduleCacheStore.TryRead("").Loaded);

            Assert.True(ScheduleCacheStore.TryWrite(cacheDir, "{}"));
            var file = ScheduleCacheStore.GetCacheFilePath(cacheDir);
            File.WriteAllBytes(file, []);
            Assert.False(ScheduleCacheStore.TryRead(cacheDir).Loaded);
            File.WriteAllBytes(file, [0x20, 0x0A, 0x09]);
            Assert.False(ScheduleCacheStore.TryRead(cacheDir).Loaded);
            File.WriteAllBytes(file, new byte[ScheduleCacheStore.MaxCacheBytes + 1]);
            Assert.False(ScheduleCacheStore.TryRead(cacheDir).Loaded);
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void HandlesBomWhitespaceAndExactByteLimit()
    {
        var root = TestFiles.CreateDirectory("schedule-cache-boundary-");
        try
        {
            var cacheDir = Path.Combine(root, "cache", "schedule");
            Assert.True(ScheduleCacheStore.TryWrite(cacheDir, "{}"));
            var file = ScheduleCacheStore.GetCacheFilePath(cacheDir);

            var bomJson = Encoding.UTF8.GetPreamble()
                .Concat(Encoding.UTF8.GetBytes("  {\"bom\":true}  "))
                .ToArray();
            File.WriteAllBytes(file, bomJson);
            var bomRead = ScheduleCacheStore.TryRead(cacheDir);
            Assert.True(bomRead.Loaded);
            Assert.Equal("""{"bom":true}""", bomRead.Json);

            File.WriteAllBytes(file, [0xEF, 0xBB, 0xBF, 0x20, 0x0A]);
            Assert.False(ScheduleCacheStore.TryRead(cacheDir).Loaded);

            var exact = "\"" + new string('a', ScheduleCacheStore.MaxCacheBytes - 2) + "\"";
            Assert.True(ScheduleCacheStore.TryWrite(cacheDir, exact));
            var exactRead = ScheduleCacheStore.TryRead(cacheDir);
            Assert.True(exactRead.Loaded);
            Assert.Equal(ScheduleCacheStore.MaxCacheBytes, exactRead.Json!.Length);
            Assert.Equal(ScheduleCacheStore.MaxCacheBytes, new FileInfo(file).Length);

            Assert.False(ScheduleCacheStore.TryWrite(cacheDir, exact + " "));
            Assert.Equal(exact, ScheduleCacheStore.TryRead(cacheDir).Json);
            var multiByte = new string('汉', ScheduleCacheStore.MaxCacheBytes / 3 + 1);
            Assert.False(ScheduleCacheStore.TryWrite(cacheDir, multiByte));
            Assert.Equal(exact, ScheduleCacheStore.TryRead(cacheDir).Json);
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void CleansUpTempFileWhenAtomicReplaceFails()
    {
        var root = TestFiles.CreateDirectory("schedule-cache-fail-");
        try
        {
            var cacheDir = Path.Combine(root, "cache", "schedule");
            Directory.CreateDirectory(cacheDir);
            Directory.CreateDirectory(Path.Combine(cacheDir, "calendar.json"));

            Assert.False(ScheduleCacheStore.TryWrite(cacheDir, """{"v":1}"""));
            Assert.Empty(Directory.GetFiles(cacheDir, "*.part"));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void RejectsOlderDuplicateNegativeOrderAndIsolatesCacheDirectories()
    {
        var root = TestFiles.CreateDirectory("schedule-cache-order-");
        try
        {
            var cacheDir = Path.Combine(root, "cache", "schedule");
            var otherCacheDir = Path.Combine(root, "other-cache", "schedule");
            Assert.False(ScheduleCacheStore.TryWrite(cacheDir, """{"v":0}""", writeOrder: -1));
            Assert.True(ScheduleCacheStore.TryWrite(cacheDir, """{"v":2}""", writeOrder: 1002));
            Assert.False(ScheduleCacheStore.TryWrite(cacheDir, """{"v":1}""", writeOrder: 1001));
            Assert.False(ScheduleCacheStore.TryWrite(cacheDir, """{"v":2b}""", writeOrder: 1002));
            Assert.Equal("""{"v":2}""", ScheduleCacheStore.TryRead(cacheDir).Json);

            Assert.True(ScheduleCacheStore.TryWrite(cacheDir, """{"v":3}""", writeOrder: 1003));
            Assert.Equal("""{"v":3}""", ScheduleCacheStore.TryRead(cacheDir).Json);
            Assert.True(ScheduleCacheStore.TryWrite(otherCacheDir, """{"other":1}""", writeOrder: 1));
            Assert.Equal("""{"other":1}""", ScheduleCacheStore.TryRead(otherCacheDir).Json);
            Assert.Equal("""{"v":3}""", ScheduleCacheStore.TryRead(cacheDir).Json);
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }
}
