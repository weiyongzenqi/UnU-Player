using System.IO;
using UnUPlayer.App.Library;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class EpisodeThumbnailPolicyTests
{
    [Fact]
    public void NormalizesModeAndPositionBounds()
    {
        Assert.Equal("percent", EpisodeThumbnailPolicy.NormalizeMode(null));
        Assert.Equal("percent", EpisodeThumbnailPolicy.NormalizeMode("bogus"));
        Assert.Equal("percent", EpisodeThumbnailPolicy.NormalizeMode(" PERCENT "));
        Assert.Equal("seconds", EpisodeThumbnailPolicy.NormalizeMode(" Seconds "));
        Assert.Equal(EpisodeThumbnailPositionMode.Percent, EpisodeThumbnailPolicy.ParseMode("percent"));
        Assert.Equal(EpisodeThumbnailPositionMode.Seconds, EpisodeThumbnailPolicy.ParseMode("SECONDS"));
        Assert.Equal("percent", EpisodeThumbnailPolicy.ModeTag(EpisodeThumbnailPositionMode.Percent));
        Assert.Equal("seconds", EpisodeThumbnailPolicy.ModeTag(EpisodeThumbnailPositionMode.Seconds));
        Assert.Equal(0, EpisodeThumbnailPolicy.NormalizePercent(int.MinValue));
        Assert.Equal(50, EpisodeThumbnailPolicy.NormalizePercent(999));
        Assert.Equal(1, EpisodeThumbnailPolicy.NormalizeSeconds(int.MinValue));
        Assert.Equal(3600, EpisodeThumbnailPolicy.NormalizeSeconds(999999));
    }

    [Fact]
    public void ResolvesThumbnailPositionFromDuration()
    {
        Assert.Equal(120, EpisodeThumbnailPolicy.ResolveSeconds(1200, "percent", 10, 30));
        Assert.Equal(0, EpisodeThumbnailPolicy.ResolveSeconds(1200, "percent", 0, 30));
        Assert.Equal(600, EpisodeThumbnailPolicy.ResolveSeconds(1200, "percent", 50, 30));
        Assert.Equal(600, EpisodeThumbnailPolicy.ResolveSeconds(1200, "percent", 999, 30));
        Assert.Equal(0, EpisodeThumbnailPolicy.ResolveSeconds(0, "percent", 10, 30));
        Assert.Equal(0, EpisodeThumbnailPolicy.ResolveSeconds(double.NaN, "percent", 10, 30));
        Assert.Equal(0, EpisodeThumbnailPolicy.ResolveSeconds(double.PositiveInfinity, "percent", 10, 30));

        Assert.Equal(30, EpisodeThumbnailPolicy.ResolveSeconds(1200, "seconds", 10, 30));
        Assert.Equal(2, EpisodeThumbnailPolicy.ResolveSeconds(20, "seconds", 10, 30));
        Assert.Equal(3, EpisodeThumbnailPolicy.ResolveSeconds(30, "seconds", 10, 30));
        Assert.Equal(0, EpisodeThumbnailPolicy.ResolveSeconds(0, "seconds", 10, 30));
        Assert.Equal(5, EpisodeThumbnailPolicy.ResolveSeconds(100, "seconds", 10, 5));
        Assert.Equal(3600, EpisodeThumbnailPolicy.ResolveSeconds(7200, "seconds", 10, 999999));
        Assert.Equal(1, EpisodeThumbnailPolicy.ResolveSeconds(7200, "seconds", 10, int.MinValue));
    }

    [Fact]
    public void BuildsStableCacheFileNamesAndPaths()
    {
        var file1 = EpisodeThumbnailPolicy.BuildCacheFileName(@"D:\Media\Show\E01.mkv", 12345, "percent", 10, 30);
        var file2 = EpisodeThumbnailPolicy.BuildCacheFileName("d:/media/show/e01.MKV", 12345, " PERCENT ", 10, 99);
        var otherSize = EpisodeThumbnailPolicy.BuildCacheFileName(@"D:\Media\Show\E01.mkv", 12346, "percent", 10, 30);
        var otherPath = EpisodeThumbnailPolicy.BuildCacheFileName(@"D:\Media\Show\E02.mkv", 12345, "percent", 10, 30);
        var otherPercent = EpisodeThumbnailPolicy.BuildCacheFileName(@"D:\Media\Show\E01.mkv", 12345, "percent", 30, 30);
        var secondsA = EpisodeThumbnailPolicy.BuildCacheFileName(@"D:\Media\Show\E01.mkv", 12345, "seconds", 10, 30);
        var secondsB = EpisodeThumbnailPolicy.BuildCacheFileName(@"D:\Media\Show\E01.mkv", 12345, " SECONDS ", 40, 30);

        Assert.Matches("^ep_[0-9a-f]{32}\\.jpg$", file1);
        Assert.Equal(file1, file2);
        Assert.NotEqual(file1, otherSize);
        Assert.NotEqual(file1, otherPath);
        Assert.NotEqual(file1, otherPercent);
        Assert.NotEqual(file1, secondsA);
        Assert.Equal(secondsA, secondsB);

        var dataRoot = Path.Combine(Path.GetTempPath(), "unu-thumb-test");
        var path = EpisodeThumbnailPolicy.BuildCachePath(dataRoot, @"D:\Media\Show\E01.mkv", 12345, "percent", 10, 30);
        Assert.Equal(Path.Combine(Path.GetFullPath(dataRoot), "cache", "library", "posters", file1), path);
        Assert.Throws<ArgumentException>(() => EpisodeThumbnailPolicy.BuildCachePath(" ", @"D:\a.mp4", 1, "percent", 10, 30));
        Assert.Throws<ArgumentException>(() => EpisodeThumbnailPolicy.BuildCachePath("bad\u0001root", @"D:\a.mp4", 1, "percent", 10, 30));
    }

    [Fact]
    public void PlanSkipsStoredThumbnailsAndReportsUnavailableVideos()
    {
        Assert.Equal(EpisodeThumbnailPlan.SkipExisting, EpisodeThumbnailPolicy.Plan(true, true, false));
        Assert.Equal(EpisodeThumbnailPlan.SkipExisting, EpisodeThumbnailPolicy.Plan(true, false, false));
        Assert.Equal(EpisodeThumbnailPlan.SkipExisting, EpisodeThumbnailPolicy.Plan(false, true, true));
        Assert.Equal(EpisodeThumbnailPlan.SkipUnavailable, EpisodeThumbnailPolicy.Plan(false, false, false));
        Assert.Equal(EpisodeThumbnailPlan.SkipExisting, EpisodeThumbnailPolicy.Plan(false, false, true));
        Assert.Equal(EpisodeThumbnailPlan.Generate, EpisodeThumbnailPolicy.Plan(false, true, false));
    }

    [Fact]
    public void LibrarySettingsNormalizeThumbnailFieldsAndTolerateInvalidJson()
    {
        var defaults = new LibrarySettings();
        defaults.Normalize();
        Assert.True(defaults.ShowEpisodeThumbnails);
        Assert.False(defaults.AutoGenerateEpisodeThumbnails);
        Assert.Equal("percent", defaults.EpisodeThumbnailPositionMode);
        Assert.Equal(10, defaults.EpisodeThumbnailPercent);
        Assert.Equal(30, defaults.EpisodeThumbnailSeconds);

        var settings = new LibrarySettings
        {
            ShowEpisodeThumbnails = false,
            AutoGenerateEpisodeThumbnails = true,
            EpisodeThumbnailPositionMode = " SECONDS ",
            EpisodeThumbnailPercent = 999,
            EpisodeThumbnailSeconds = -5,
        };
        settings.Normalize();
        Assert.False(settings.ShowEpisodeThumbnails);
        Assert.True(settings.AutoGenerateEpisodeThumbnails);
        Assert.Equal("seconds", settings.EpisodeThumbnailPositionMode);
        Assert.Equal(50, settings.EpisodeThumbnailPercent);
        Assert.Equal(1, settings.EpisodeThumbnailSeconds);

        var invalidMode = new LibrarySettings { EpisodeThumbnailPositionMode = "bogus" };
        invalidMode.Normalize();
        Assert.Equal("percent", invalidMode.EpisodeThumbnailPositionMode);

        var root = TestFiles.CreateDirectory("thumb-settings-");
        try
        {
            File.WriteAllText(
                Path.Combine(root, "settings.json"),
                """{"version":1,"library":{"recognizeAnime":false,"showEpisodeThumbnails":false,"autoGenerateEpisodeThumbnails":true,"episodeThumbnailPositionMode":{"bad":1},"episodeThumbnailPercent":"25","episodeThumbnailSeconds":99999}}""");
            SettingsStore.LoadFrom(root);
            Assert.False(SettingsStore.Current.Library.RecognizeAnime);
            Assert.False(SettingsStore.Current.Library.ShowEpisodeThumbnails);
            Assert.True(SettingsStore.Current.Library.AutoGenerateEpisodeThumbnails);
            Assert.Equal("percent", SettingsStore.Current.Library.EpisodeThumbnailPositionMode);
            Assert.Equal(25, SettingsStore.Current.Library.EpisodeThumbnailPercent);
            Assert.Equal(3600, SettingsStore.Current.Library.EpisodeThumbnailSeconds);
        }
        finally
        {
            // LoadFrom 会替换整个进程的设置，不可让关闭集照的样本影响下一轮 WebDAV 扫描。
            SettingsStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }
}
