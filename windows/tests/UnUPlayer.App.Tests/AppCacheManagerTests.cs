using System.Diagnostics;
using System.IO;
using System.Text.Json;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class AppCacheManagerTests
{
    [Fact]
    public void SelectedCleanupValidatesAllIdsBeforeDeletingAndPreservesOtherAreas()
    {
        var root = TestFiles.CreateDirectory("cache-selection-");
        try
        {
            string Write(string relative)
            {
                var path = Path.Combine(root, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, [1, 2, 3]);
                return path;
            }
            var selected = new[] { Write("cache/schedule/calendar.json"), Write("cache/danmaku/comments.json") };
            var keep = new[]
            {
                Write("cache/library/posters/bangumi-1.jpg"), Write("cache/mpv/shader_1"),
                Write("cache/media-server-images/key.img"), Write("cache/schedule/nested/keep.json"),
                Write("library.db"), Write("playback-history.json"), Write("settings.json"),
                Write("manual-match-cache.json"), Write("fonts/font.ttf"),
            };
            Assert.All(AppCacheManager.Inspect(root).Areas, area => Assert.True(area.Available));
            Assert.Equal(0, AppCacheManager.ClearSelected(root, []).RemovedFiles);
            Assert.Throws<ArgumentException>(() => AppCacheManager.ClearSelected(root, ["schedule", "../"]));
            Assert.All(selected, path => Assert.True(File.Exists(path)));
            var result = AppCacheManager.ClearSelected(root, ["schedule", "danmaku", "schedule"]);
            Assert.Equal(new AppCacheClearResult(6, 2, 0, 0), result);
            Assert.All(selected, path => Assert.False(File.Exists(path)));
            Assert.All(keep, path => Assert.True(File.Exists(path)));
            Assert.Equal(9, AppCacheManager.Inspect(root).TotalBytes);
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Theory]
    [InlineData("{}", 256)]
    [InlineData("{\"library\":{\"posterCacheMiB\":50}}", 50)]
    [InlineData("{\"library\":{\"posterCacheMiB\":2000}}", 2000)]
    [InlineData("{\"library\":{\"posterCacheMiB\":49}}", 256)]
    [InlineData("{\"library\":{\"posterCacheMiB\":2001}}", 256)]
    [InlineData("{\"library\":{\"posterCacheMiB\":\"invalid\"}}", 256)]
    public void PosterBudgetSurvivesSettingsRoundTrip(string json, int expected)
    {
        var schema = SettingsJsonContext.Default.AppSettings;
        var settings = JsonSerializer.Deserialize(json, schema)!;
        settings.Normalize();
        Assert.Equal(expected, settings.Library.PosterCacheMiB);
        var restored = JsonSerializer.Deserialize(JsonSerializer.Serialize(settings, schema), schema)!;
        Assert.Equal(expected, restored.Library.PosterCacheMiB);
    }

    [Fact]
    public void InspectAndClearOnlyTouchKnownTopLevelCacheFiles()
    {
        var root = TestFiles.CreateDirectory("app-cache-known-");
        try
        {
            File.WriteAllBytes(Path.Combine(root, "settings.json"), new byte[3]);
            Directory.CreateDirectory(Path.Combine(root, "library"));
            File.WriteAllText(Path.Combine(root, "library", "library.db"), "db");
            Directory.CreateDirectory(Path.Combine(root, "fonts"));
            File.WriteAllBytes(Path.Combine(root, "fonts", "font.ttf"), new byte[5]);

            var cache = Path.Combine(root, "cache");
            Directory.CreateDirectory(cache);
            var unknownCacheFile = Path.Combine(cache, "unknown.bin");
            var nestedCacheFile = Path.Combine(cache, "mpv", "nested", "keep.bin");
            File.WriteAllBytes(unknownCacheFile, new byte[7]);
            var cases = new (string Relative, int Size)[]
            {
                ("library/posters/bangumi-1.jpg", 10),
                ("media-server-images/key.img", 20),
                ("danmaku/hash.json", 30),
                ("schedule/calendar.json", 40),
                ("mpv/shader_1", 50),
            };
            foreach (var (relative, size) in cases)
            {
                var path = Path.Combine(cache, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, new byte[size]);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(nestedCacheFile)!);
            File.WriteAllBytes(nestedCacheFile, new byte[11]);

            var usage = AppCacheManager.Inspect(root);
            Assert.Equal(150, usage.TotalBytes);
            Assert.Equal(5, usage.TotalFiles);
            Assert.Equal(5, usage.Areas.Count);
            Assert.All(usage.Areas, area => Assert.True(area.Available));
            Assert.Equal(10, usage.Areas.Single(area => area.Id == "posters").Bytes);
            Assert.Equal(20, usage.Areas.Single(area => area.Id == "media-server-images").Bytes);
            Assert.Equal(30, usage.Areas.Single(area => area.Id == "danmaku").Bytes);
            Assert.Equal(40, usage.Areas.Single(area => area.Id == "schedule").Bytes);
            Assert.Equal(50, usage.Areas.Single(area => area.Id == "mpv").Bytes);

            var result = AppCacheManager.ClearAll(root);
            Assert.Equal(150, result.RemovedBytes);
            Assert.Equal(5, result.RemovedFiles);
            Assert.Equal(0, result.FailedFiles);
            Assert.Equal(0, result.SkippedEntries);

            foreach (var (relative, _) in cases)
            {
                Assert.False(File.Exists(Path.Combine(cache, relative.Replace('/', Path.DirectorySeparatorChar))));
            }
            Assert.True(File.Exists(Path.Combine(root, "settings.json")));
            Assert.True(File.Exists(Path.Combine(root, "library", "library.db")));
            Assert.True(File.Exists(Path.Combine(root, "fonts", "font.ttf")));
            Assert.True(File.Exists(unknownCacheFile));
            Assert.True(File.Exists(nestedCacheFile));

            var after = AppCacheManager.Inspect(root);
            Assert.Equal(0, after.TotalBytes);
            Assert.Equal(0, after.TotalFiles);
            Assert.All(after.Areas, area => Assert.Equal(0, area.Bytes));
            var second = AppCacheManager.ClearAll(root);
            Assert.Equal(0, second.RemovedBytes);
            Assert.Equal(0, second.RemovedFiles);
            Assert.Equal(0, second.FailedFiles);
            Assert.True(File.Exists(nestedCacheFile));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void ClearCountsFailedFilesAndRetriesAfterRelease()
    {
        var root = TestFiles.CreateDirectory("app-cache-locked-");
        try
        {
            var danmaku = Path.Combine(root, "cache", "danmaku");
            Directory.CreateDirectory(danmaku);
            var locked = Path.Combine(danmaku, "locked.json");
            var free = Path.Combine(danmaku, "free.json");
            File.WriteAllBytes(locked, new byte[5]);
            File.WriteAllBytes(free, new byte[7]);

            using (var stream = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var result = AppCacheManager.ClearAll(root);
                Assert.Equal(7, result.RemovedBytes);
                Assert.Equal(1, result.RemovedFiles);
                Assert.Equal(1, result.FailedFiles);
                Assert.True(File.Exists(locked));
                Assert.False(File.Exists(free));
            }

            var retry = AppCacheManager.ClearAll(root);
            Assert.Equal(5, retry.RemovedBytes);
            Assert.Equal(1, retry.RemovedFiles);
            Assert.Equal(0, retry.FailedFiles);
            Assert.False(File.Exists(locked));
            Assert.Equal(0, AppCacheManager.Inspect(root).TotalBytes);
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void InspectAndClearSkipCacheDirectoryJunctions()
    {
        var root = TestFiles.CreateDirectory("app-cache-junction-");
        var external = TestFiles.CreateDirectory("app-cache-external-");
        var linkPath = Path.Combine(root, "cache", "library");
        try
        {
            var externalPosters = Path.Combine(external, "posters");
            Directory.CreateDirectory(externalPosters);
            var outsideFile = Path.Combine(externalPosters, "outside.jpg");
            File.WriteAllBytes(outsideFile, new byte[13]);

            Directory.CreateDirectory(Path.Combine(root, "cache"));
            CreateJunction(linkPath, external);

            var danmaku = Path.Combine(root, "cache", "danmaku");
            Directory.CreateDirectory(danmaku);
            var danmakuFile = Path.Combine(danmaku, "a.json");
            File.WriteAllBytes(danmakuFile, new byte[4]);

            var usage = AppCacheManager.Inspect(root);
            var posters = usage.Areas.Single(area => area.Id == "posters");
            Assert.False(posters.Available);
            Assert.Equal(0, posters.Bytes);
            Assert.Equal(0, posters.Files);
            Assert.Equal(4, usage.TotalBytes);
            Assert.Equal(1, usage.TotalFiles);

            Assert.Equal(new AppCacheClearResult(0, 0, 0, 1), AppCacheManager.ClearSelected(root, ["posters"]));
            Assert.True(File.Exists(danmakuFile));
            Assert.True(File.Exists(outsideFile));

            var result = AppCacheManager.ClearAll(root);
            Assert.Equal(4, result.RemovedBytes);
            Assert.Equal(1, result.RemovedFiles);
            Assert.Equal(0, result.FailedFiles);
            Assert.Equal(1, result.SkippedEntries);
            Assert.False(File.Exists(danmakuFile));
            Assert.True(File.Exists(outsideFile));
        }
        finally
        {
            TryDeleteJunction(linkPath);
            TestFiles.TryDeleteDirectory(root);
            TestFiles.TryDeleteDirectory(external);
        }
    }

    [Fact]
    public void InspectAndClearSkipCacheRootJunction()
    {
        var root = TestFiles.CreateDirectory("app-cache-root-junction-");
        var external = TestFiles.CreateDirectory("app-cache-root-external-");
        var cacheLink = Path.Combine(root, "cache");
        try
        {
            var externalDanmaku = Path.Combine(external, "danmaku");
            var externalMpv = Path.Combine(external, "mpv");
            Directory.CreateDirectory(externalDanmaku);
            Directory.CreateDirectory(externalMpv);
            var outsideDanmaku = Path.Combine(externalDanmaku, "outside.json");
            var outsideMpv = Path.Combine(externalMpv, "outside.bin");
            File.WriteAllBytes(outsideDanmaku, new byte[8]);
            File.WriteAllBytes(outsideMpv, new byte[6]);
            CreateJunction(cacheLink, external);

            var usage = AppCacheManager.Inspect(root);
            Assert.All(usage.Areas, area => Assert.False(area.Available));
            Assert.Equal(0, usage.TotalBytes);
            Assert.Equal(0, usage.TotalFiles);

            var result = AppCacheManager.ClearAll(root);
            Assert.Equal(0, result.RemovedBytes);
            Assert.Equal(0, result.RemovedFiles);
            Assert.Equal(0, result.FailedFiles);
            Assert.Equal(1, result.SkippedEntries);
            Assert.True(File.Exists(outsideDanmaku));
            Assert.True(File.Exists(outsideMpv));
        }
        finally
        {
            TryDeleteJunction(cacheLink);
            TestFiles.TryDeleteDirectory(root);
            TestFiles.TryDeleteDirectory(external);
        }
    }

    [Fact]
    public void InspectAndClearSkipLeafDirectoryAndFileReparsePoints()
    {
        var root = TestFiles.CreateDirectory("app-cache-leaf-junction-");
        var external = TestFiles.CreateDirectory("app-cache-leaf-external-");
        var postersLink = Path.Combine(root, "cache", "library", "posters");
        string? fileLink = null;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "cache", "library"));
            var outsidePoster = Path.Combine(external, "outside.jpg");
            File.WriteAllBytes(outsidePoster, new byte[9]);
            CreateJunction(postersLink, external);

            var mpv = Path.Combine(root, "cache", "mpv");
            Directory.CreateDirectory(mpv);
            var regular = Path.Combine(mpv, "regular.bin");
            File.WriteAllBytes(regular, new byte[6]);
            var target = Path.Combine(root, "target-outside.bin");
            File.WriteAllBytes(target, new byte[9]);
            fileLink = Path.Combine(mpv, "link.bin");
            CreateFileSymbolicLink(fileLink, target);

            var usage = AppCacheManager.Inspect(root);
            var posters = usage.Areas.Single(area => area.Id == "posters");
            Assert.False(posters.Available);
            Assert.Equal(0, posters.Bytes);
            Assert.Equal(0, posters.Files);
            var mpvUsage = usage.Areas.Single(area => area.Id == "mpv");
            Assert.True(mpvUsage.Available);
            Assert.Equal(6, mpvUsage.Bytes);
            Assert.Equal(1, mpvUsage.Files);
            Assert.Equal(6, usage.TotalBytes);
            Assert.Equal(1, usage.TotalFiles);

            var result = AppCacheManager.ClearAll(root);
            Assert.Equal(6, result.RemovedBytes);
            Assert.Equal(1, result.RemovedFiles);
            Assert.Equal(0, result.FailedFiles);
            Assert.Equal(2, result.SkippedEntries);
            Assert.False(File.Exists(regular));
            Assert.True(File.Exists(fileLink));
            Assert.True(File.Exists(target));
            Assert.True(File.Exists(outsidePoster));
        }
        finally
        {
            if (fileLink is not null) TestFiles.TryDeleteFile(fileLink);
            TryDeleteJunction(postersLink);
            TestFiles.TryDeleteDirectory(root);
            TestFiles.TryDeleteDirectory(external);
        }
    }

    [Fact]
    public void RejectsInvalidDataRoot()
    {
        Assert.Throws<ArgumentException>(() => AppCacheManager.Inspect(""));
        Assert.Throws<ArgumentException>(() => AppCacheManager.Inspect("   "));
        Assert.Throws<ArgumentException>(() => AppCacheManager.Inspect("bad\0root"));
        Assert.Throws<ArgumentException>(() => AppCacheManager.ClearAll("bad\nroot"));
    }

    [Fact]
    public void FormatsByteSizesForSummary()
    {
        Assert.Equal("0 B", AppCacheManager.FormatBytes(0));
        Assert.Equal("0 B", AppCacheManager.FormatBytes(-1));
        Assert.Equal("1023 B", AppCacheManager.FormatBytes(1023));
        Assert.Equal("1.0 KiB", AppCacheManager.FormatBytes(1024));
        Assert.Equal("1.5 KiB", AppCacheManager.FormatBytes(1536));
        Assert.Equal("1.0 MiB", AppCacheManager.FormatBytes(1024L * 1024));
        Assert.Equal("1.5 MiB", AppCacheManager.FormatBytes(1024L * 1024 + 512L * 1024));
        Assert.Equal("1.0 GiB", AppCacheManager.FormatBytes(1024L * 1024 * 1024));
        Assert.Equal("1.0 MiB", AppCacheManager.FormatBytes(1024L * 1024 - 1));
        Assert.Equal("3.0 TiB", AppCacheManager.FormatBytes(3L * 1024 * 1024 * 1024 * 1024));
    }

    private static void CreateJunction(string linkPath, string targetPath) =>
        CreateLink(linkPath, targetPath, directory: true);

    private static void CreateFileSymbolicLink(string linkPath, string targetPath) =>
        CreateLink(linkPath, targetPath, directory: false);

    private static void CreateLink(string linkPath, string targetPath, bool directory)
    {
        var startInfo = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add("mklink");
        if (directory) startInfo.ArgumentList.Add("/J");
        startInfo.ArgumentList.Add(linkPath);
        startInfo.ArgumentList.Add(targetPath);
        using var process = Process.Start(startInfo);
        Assert.NotNull(process);
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(5000), "创建链接超时");
        Assert.True(process.ExitCode == 0, $"创建链接失败: {stderr}{stdout}");
    }

    private static void TryDeleteJunction(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: false);
        }
        catch
        {
            // 清理失败不影响断言结果。
        }
    }
}
