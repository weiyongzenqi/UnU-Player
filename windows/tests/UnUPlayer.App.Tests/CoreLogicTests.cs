using UnUPlayer.App.Library;
using UnUPlayer.App.Player;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class CoreLogicTests
{
    [Fact]
    public void StarryIsDefaultPresetWithExpectedTokens()
    {
        var preset = ThemePresets.Find(ThemePresets.DefaultId);
        Assert.Equal("starry", preset.Id);
        Assert.Equal("dark", preset.Mode);
        Assert.Equal("#0B0D12", preset.Background);
        Assert.Equal("#6E8BFF", preset.Accent);
        Assert.Equal("#56D6FF", preset.Accent2);
        Assert.Equal("mica", preset.Material);
        Assert.Equal(12, preset.Radius);
    }

    [Fact]
    public void AllPresetsNormalizeCleanly()
    {
        Assert.Equal(6, ThemePresets.All.Count);
        foreach (var preset in ThemePresets.All)
        {
            var settings = preset.ToSettings();
            settings.Normalize();
            Assert.Equal(preset.Id, settings.PresetId);
            Assert.Equal(preset.Mode, settings.Mode);
            Assert.Equal(preset.Background, settings.Background);
            Assert.Equal(preset.Accent, settings.Accent);
            Assert.Equal(preset.Accent2, settings.Accent2);
        }
    }

    [Fact]
    public void ThemeNormalizeRejectsInvalidValues()
    {
        var settings = new ThemeSettings
        {
            Mode = "neon",
            Material = "wood",
            Density = "huge",
            Background = "bad",
            Accent = "#12",
            Glass = 999,
            Radius = -4,
        };
        settings.Normalize();
        Assert.Equal("dark", settings.Mode);
        Assert.Equal("mica", settings.Material);
        Assert.Equal("standard", settings.Density);
        Assert.Equal("#0B0D12", settings.Background);
        Assert.Equal("#6E8BFF", settings.Accent);
        Assert.Equal(100, settings.Glass);
        Assert.Equal(0, settings.Radius);
    }

    [Fact]
    public void SubtitleSettingsNormalizePreferencesAndPatterns()
    {
        var defaults = new SubtitleSettings();
        defaults.Normalize();
        Assert.True(defaults.AutoLoadSibling);
        Assert.Equal("sc", defaults.LanguagePreference);
        Assert.Equal(PlayerTrackPattern.DefaultSubtitlePattern, defaults.DefaultSubtitleTrackPattern);
        Assert.Equal(PlayerTrackPattern.DefaultAudioPattern, defaults.DefaultAudioTrackPattern);

        var custom = new SubtitleSettings
        {
            LanguagePreference = "bad",
            DefaultSubtitleTrackPattern = null!,
            DefaultAudioTrackPattern = "  ",
        };
        custom.Normalize();
        Assert.Equal("sc", custom.LanguagePreference);
        Assert.Equal(PlayerTrackPattern.DefaultSubtitlePattern, custom.DefaultSubtitleTrackPattern);
        Assert.Equal(string.Empty, custom.DefaultAudioTrackPattern);

        var disabled = new SubtitleSettings
        {
            AutoLoadSibling = false,
            LanguagePreference = "tc",
            DefaultSubtitleTrackPattern = "  ",
        };
        disabled.Normalize();
        Assert.False(disabled.AutoLoadSibling);
        Assert.Equal("tc", disabled.LanguagePreference);
        Assert.Equal(string.Empty, disabled.DefaultSubtitleTrackPattern);

        var longPattern = new string('x', PlayerTrackPattern.MaxPatternLength + 50);
        var truncated = new SubtitleSettings { DefaultAudioTrackPattern = longPattern };
        truncated.Normalize();
        Assert.Equal(PlayerTrackPattern.MaxPatternLength, truncated.DefaultAudioTrackPattern.Length);
        Assert.Equal(longPattern[..PlayerTrackPattern.MaxPatternLength], truncated.DefaultAudioTrackPattern);
    }

    [Fact]
    public void ColorParsingAndBlendAreDeterministic()
    {
        var color = ThemePresets.ParseColor("#6E8BFF");
        Assert.Equal(0x6E, color.R);
        Assert.Equal(0x8B, color.G);
        Assert.Equal(0xFF, color.B);
        Assert.Equal(255, color.A);
        var blended = ThemePresets.Blend(ThemePresets.ParseColor("#000000"), ThemePresets.ParseColor("#FFFFFF"), 0.5);
        Assert.Equal(127, blended.R);
    }

    [Fact]
    public void LaunchArgsSeparateFilesAndOptions()
    {
        using var scope = new AppPathsScope();
        AppPaths.Initialize(["--data-dir", "D:/dev-data", "--log", "--smoke", "--smoke-ms", "2500", "D:/video/a.mp4"]);
        Assert.True(AppPaths.Options.EnableLogs);
        Assert.True(AppPaths.Options.Smoke);
        Assert.Equal(2500, AppPaths.Options.SmokeMs);
        Assert.Equal(Path.GetFullPath("D:/dev-data"), AppPaths.DataRoot);
        Assert.Single(AppPaths.Options.Files);
        Assert.Equal("D:/video/a.mp4", AppPaths.Options.Files[0]);
    }

    [Fact]
    public void LaunchArgsParseMpvDiagnostics()
    {
        using var scope = new AppPathsScope();
        AppPaths.Initialize([
            "--data-dir", "D:/dev-data-diag",
            "--mpv-log", "--present-nowait", "--renderer", "gpu",
            "--mpv-opt", "hwdec-threads=2", "--mpv-opt=cscale=bilinear", "D:/video/a.mkv",
        ]);
        Assert.True(AppPaths.Options.MpvLog);
        Assert.True(AppPaths.Options.EnableLogs);
        Assert.True(AppPaths.Options.PresentNoWait);
        Assert.Equal(Path.GetFullPath("D:/dev-data-diag"), AppPaths.DataRoot);
        Assert.Equal("gpu", AppPaths.Options.Renderer);
        Assert.Equal(["hwdec-threads=2", "cscale=bilinear"], AppPaths.Options.MpvOptions);
        Assert.Single(AppPaths.Options.Files);
        Assert.Equal("D:/video/a.mkv", AppPaths.Options.Files[0]);
    }

    [Fact]
    public void EmbeddedMpvShaderCacheSeedsExist()
    {
        var assembly = typeof(AppPaths).Assembly;
        var seeds = assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith("UnUPlayer.App.Assets.MpvShaderCache.shader_", StringComparison.Ordinal))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
        Assert.Equal(7, seeds.Count);
        foreach (var name in seeds)
        {
            using var stream = assembly.GetManifestResourceStream(name);
            Assert.NotNull(stream);
            Assert.True(stream!.Length > 0, $"种子资源为空: {name}");
        }
    }

    [Fact]
    public void EnsureMpvCacheDirCopiesSeedsIdempotently()
    {
        using var scope = new AppPathsScope();
        var root = TestFiles.CreateDirectory("shader-");
        try
        {
            AppPaths.Initialize(["--data-dir", root]);
            var cacheDir = AppPaths.EnsureMpvCacheDir();
            var seeded = Directory.GetFiles(cacheDir)
                .Select(Path.GetFileName)
                .Where(name => name is not null && name.StartsWith("shader_", StringComparison.Ordinal))
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToList();
            Assert.Equal(7, seeded.Count);
            Assert.DoesNotContain(seeded, name => name!.EndsWith(".part", StringComparison.Ordinal));
            foreach (var name in seeded)
            {
                Assert.True(new FileInfo(Path.Combine(cacheDir, name!)).Length > 0, $"缓存种子为空: {name}");
            }

            var again = AppPaths.EnsureMpvCacheDir();
            Assert.Equal(cacheDir, again);
            Assert.Equal(7, Directory.GetFiles(again)
                .Count(path => Path.GetFileName(path).StartsWith("shader_", StringComparison.Ordinal)));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void SettingsStoreWritesLatestSnapshotAtomically()
    {
        var root = CreateTestDataDir("settings-");
        try
        {
            SettingsStore.LoadFrom(root);
            SettingsStore.Current.Theme.PresetId = "custom";
            SettingsStore.Current.Theme.Nav = "top";
            SettingsStore.Current.Theme.Font = "editorial";
            SettingsStore.Current.Theme.Motion = "expressive";
            SettingsStore.Current.Theme.Player = "glass";
            SettingsStore.RequestSave();
            SettingsStore.SaveNow();

            var path = Path.Combine(root, "settings.json");
            Assert.True(File.Exists(path));
            Assert.False(File.Exists(path + ".tmp"));

            SettingsStore.LoadFrom(root);
            Assert.Equal("custom", SettingsStore.Current.Theme.PresetId);
            Assert.Equal("top", SettingsStore.Current.Theme.Nav);
            Assert.Equal("editorial", SettingsStore.Current.Theme.Font);
            Assert.Equal("expressive", SettingsStore.Current.Theme.Motion);
            Assert.Equal("glass", SettingsStore.Current.Theme.Player);
            Assert.False(SettingsStore.Current.DisclaimerAccepted);

            SettingsStore.Current.DisclaimerAccepted = true;
            SettingsStore.RequestSave();
            SettingsStore.SaveNow();
            SettingsStore.LoadFrom(root);
            Assert.True(SettingsStore.Current.DisclaimerAccepted);
            Assert.False(SettingsStore.Current.Network.AllowTlsInsecure);

            SettingsStore.Current.Network.AllowTlsInsecure = true;
            Assert.Equal(LibraryScrapeTrigger.Lazy, SettingsStore.Current.Library.ScrapeTriggerMode);
            SettingsStore.Current.Library.ScrapeTriggerMode = LibraryScrapeTrigger.ScanAll;
            SettingsStore.Current.Library.ScrapeConcurrency = 3;
            SettingsStore.Current.Library.ScrapeUniqueAutoApply = false;
            SettingsStore.Current.Library.WalAutoCheckpoint = false;
            SettingsStore.Current.Library.RecognizeAnime = false;
            SettingsStore.RequestSave();
            SettingsStore.SaveNow();
            SettingsStore.LoadFrom(root);
            Assert.True(SettingsStore.Current.Network.AllowTlsInsecure);
            Assert.False(SettingsStore.Current.Library.RecognizeAnime);
            Assert.Equal(LibraryScrapeTrigger.ScanAll, SettingsStore.Current.Library.ScrapeTriggerMode);
            Assert.True(SettingsStore.Current.Library.ScrapeAnchorsAfterScan);
            Assert.Equal(3, SettingsStore.Current.Library.ScrapeConcurrency);
            Assert.False(SettingsStore.Current.Library.ScrapeUniqueAutoApply);
            Assert.False(SettingsStore.Current.Library.WalAutoCheckpoint);
        }
        finally
        {
            SettingsStore.ResetForTests();
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
            catch
            {
                // 清理失败不影响断言结果。
            }
        }
    }

    [Fact]
    public void PlaybackEndBehaviorSettingsNormalizeAndPersist()
    {
        var defaults = new PlaybackSettings();
        defaults.Normalize();
        Assert.Equal(PlaybackEndBehaviors.AutoNext, defaults.EndBehavior);
        Assert.True(PlaybackEndBehaviors.IsAutoNext(defaults.EndBehavior));
        Assert.Equal("自动下一集", PlaybackEndBehaviors.Label(defaults.EndBehavior));
        Assert.Equal(PlaybackEndBehaviors.Pause, PlaybackEndBehaviors.Normalize(" PAUSE "));
        Assert.False(PlaybackEndBehaviors.IsAutoNext("pause"));
        Assert.Equal("播完暂停", PlaybackEndBehaviors.Label("pause"));
        Assert.Equal(PlaybackEndBehaviors.AutoNext, PlaybackEndBehaviors.Normalize("bogus"));
        Assert.Equal(PlaybackEndBehaviors.AutoNext, PlaybackEndBehaviors.Normalize(null));

        var root = CreateTestDataDir("settings-playback-");
        try
        {
            SettingsStore.LoadFrom(root);
            Assert.Equal(PlaybackEndBehaviors.AutoNext, SettingsStore.Current.Playback.EndBehavior);
            SettingsStore.Current.Playback.EndBehavior = PlaybackEndBehaviors.Pause;
            SettingsStore.RequestSave();
            SettingsStore.SaveNow();
            SettingsStore.LoadFrom(root);
            Assert.Equal(PlaybackEndBehaviors.Pause, SettingsStore.Current.Playback.EndBehavior);

            File.WriteAllText(
                Path.Combine(root, "settings.json"),
                """{"version":1,"theme":{"presetId":"starry"}}""");
            SettingsStore.LoadFrom(root);
            Assert.Equal(PlaybackEndBehaviors.AutoNext, SettingsStore.Current.Playback.EndBehavior);

            SettingsStore.Current.Playback.EndBehavior = "invalid";
            SettingsStore.RequestSave();
            SettingsStore.SaveNow();
            SettingsStore.LoadFrom(root);
            Assert.Equal(PlaybackEndBehaviors.AutoNext, SettingsStore.Current.Playback.EndBehavior);
        }
        finally
        {
            SettingsStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void SettingsStoreTreatsLegacySettingsWithoutDisclaimerAsUnaccepted()
    {
        var root = TestFiles.CreateDirectory("settings-legacy-");
        try
        {
            File.WriteAllText(
                Path.Combine(root, "settings.json"),
                """{"version":1,"theme":{"presetId":"starry","nav":"top"}}""");
            SettingsStore.LoadFrom(root);
            Assert.False(SettingsStore.Current.DisclaimerAccepted);
            Assert.Equal("starry", SettingsStore.Current.Theme.PresetId);
            Assert.Equal("top", SettingsStore.Current.Theme.Nav);
            Assert.NotNull(SettingsStore.Current.Network);
            Assert.False(SettingsStore.Current.Network.AllowTlsInsecure);
            Assert.NotNull(SettingsStore.Current.Library);
            Assert.True(SettingsStore.Current.Library.RecognizeAnime);
        }
        finally
        {
            SettingsStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    private static string CreateTestDataDir(string prefix) => TestFiles.CreateDirectory(prefix);

    private sealed class AppPathsScope : IDisposable
    {
        private readonly LaunchOptions _options = AppPaths.Options;
        private readonly string _dataRoot = AppPaths.DataRoot;
        private readonly bool _isPortable = AppPaths.IsPortable;
        private readonly string? _envDataDir = Environment.GetEnvironmentVariable("UNU_DATA_DIR");

        public AppPathsScope()
        {
            Environment.SetEnvironmentVariable("UNU_DATA_DIR", null);
        }

        public void Dispose()
        {
            AppPaths.RestoreState(_options, _dataRoot, _isPortable);
            Environment.SetEnvironmentVariable("UNU_DATA_DIR", _envDataDir);
        }
    }

    [Fact]
    public void PortableFlagAndArgumentSelectExeRelativeDataRoot()
    {
        using var scope = new AppPathsScope();
        var appDir = CreateTestDataDir("portable-");
        var explicitDir = Path.Combine(appDir, "explicit-data");
        try
        {
            File.WriteAllText(Path.Combine(appDir, "portable.flag"), string.Empty);
            AppPaths.Initialize([], appDir);
            Assert.True(AppPaths.IsPortable);
            Assert.Equal(Path.Combine(appDir, "data"), AppPaths.DataRoot);

            AppPaths.Initialize(["--portable"], appDir);
            Assert.True(AppPaths.IsPortable);
            Assert.Equal(Path.Combine(appDir, "data"), AppPaths.DataRoot);

            AppPaths.Initialize(["--data-dir", explicitDir], appDir);
            Assert.False(AppPaths.IsPortable);
            Assert.Equal(Path.GetFullPath(explicitDir), AppPaths.DataRoot);

            AppPaths.Initialize(["--portable", "--data-dir", explicitDir], appDir);
            Assert.False(AppPaths.IsPortable);
            Assert.Equal(Path.GetFullPath(explicitDir), AppPaths.DataRoot);

            File.Delete(Path.Combine(appDir, "portable.flag"));
            AppPaths.Initialize([], appDir);
            Assert.False(AppPaths.IsPortable);
            Assert.Equal(AppPaths.DefaultDataRoot, AppPaths.DataRoot);
        }
        finally
        {
            try
            {
                if (Directory.Exists(appDir)) Directory.Delete(appDir, recursive: true);
            }
            catch
            {
                // 清理失败不影响断言结果。
            }
        }
    }

    [Fact]
    public void DataDirPrecedencePrefersArgumentThenEnvironmentThenPortable()
    {
        using var scope = new AppPathsScope();
        var appDir = CreateTestDataDir("precedence-");
        try
        {
            File.WriteAllText(Path.Combine(appDir, "portable.flag"), string.Empty);
            var envDir = Path.Combine(appDir, "env-data");
            var argDir = Path.Combine(appDir, "arg-data");
            Environment.SetEnvironmentVariable("UNU_DATA_DIR", envDir);
            AppPaths.Initialize([], appDir);
            Assert.False(AppPaths.IsPortable);
            Assert.Equal(Path.GetFullPath(envDir), AppPaths.DataRoot);

            AppPaths.Initialize(["--data-dir", argDir], appDir);
            Assert.False(AppPaths.IsPortable);
            Assert.Equal(Path.GetFullPath(argDir), AppPaths.DataRoot);

            Environment.SetEnvironmentVariable("UNU_DATA_DIR", null);
            AppPaths.Initialize([], appDir);
            Assert.True(AppPaths.IsPortable);
            Assert.Equal(Path.Combine(appDir, "data"), AppPaths.DataRoot);
        }
        finally
        {
            Environment.SetEnvironmentVariable("UNU_DATA_DIR", null);
            try
            {
                if (Directory.Exists(appDir)) Directory.Delete(appDir, recursive: true);
            }
            catch
            {
                // 清理失败不影响断言结果。
            }
        }
    }

    [Fact]
    public async Task AppLogWritesRedactedMessagesAndDrainsOnShutdown()
    {
        using var scope = new AppPathsScope();
        var root = CreateTestDataDir("log-");
        try
        {
            AppPaths.Initialize(["--data-dir", root, "--log"], root);
            AppLog.Initialize();
            Assert.True(AppLog.IsEnabled);
            AppLog.Info("unit-log-marker token=abc123 password: hunter2 Authorization: Bearer tok123");
            AppLog.Warn("url https://example.com/path/42?api_key=zzz#frag userinfo https://user:pass@example.com/path unu-sec:v2:ABCDEF");
            await AppLog.ShutdownAsync();
            Assert.False(AppLog.IsEnabled);

            var logText = File.ReadAllText(Path.Combine(root, "logs", "app.log"));
            Assert.Contains("unit-log-marker", logText);
            Assert.DoesNotContain("abc123", logText);
            Assert.DoesNotContain("hunter2", logText);
            Assert.DoesNotContain("tok123", logText);
            Assert.DoesNotContain("pass@", logText);
            Assert.DoesNotContain("zzz", logText);
            Assert.DoesNotContain("ABCDEF", logText);
            Assert.Contains("<redacted>", logText);
            Assert.Contains("https://example.com/path/42?<redacted>", logText);
            Assert.Contains("https://<redacted>@example.com/path", logText);
            Assert.Contains("unu-sec:v2:<redacted>", logText);
        }
        finally
        {
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
            catch
            {
                // 清理失败不影响断言结果。
            }
        }
    }

    [Fact]
    public async Task AppLogRecoversAfterTransientOpenFailure()
    {
        using var scope = new AppPathsScope();
        var root = CreateTestDataDir("log-retry-");
        var blockingLogsPath = Path.Combine(root, "logs");
        try
        {
            // 先以同名文件占用 logs 目录，迫使后台写线程打开失败并耗尽有界重试。
            File.WriteAllText(blockingLogsPath, "block");
            AppPaths.Initialize(["--data-dir", root, "--log"], root);
            AppLog.Initialize();
            AppLog.Info("before-recovery");
            await Task.Delay(1200);
            File.Delete(blockingLogsPath);
            AppLog.Info("after-recovery");
            await AppLog.ShutdownAsync(5000);

            var logText = File.ReadAllText(Path.Combine(root, "logs", "app.log"));
            Assert.Contains("after-recovery", logText);
            Assert.Contains("日志写入曾失败", logText);
            Assert.Contains("日志队列溢出或写入失败丢弃 1 条", logText);
            Assert.DoesNotContain("before-recovery", logText);
        }
        finally
        {
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
            catch
            {
                // 清理失败不影响断言结果。
            }
        }
    }

    [Fact]
    public async Task AppLogWritesFinalDegradedWarningOnShutdown()
    {
        using var scope = new AppPathsScope();
        var root = CreateTestDataDir("log-final-");
        var blockingLogsPath = Path.Combine(root, "logs");
        try
        {
            File.WriteAllText(blockingLogsPath, "block");
            AppPaths.Initialize(["--data-dir", root, "--log"], root);
            AppLog.Initialize();
            AppLog.Info("lost-before-shutdown");
            await Task.Delay(1200);
            File.Delete(blockingLogsPath);
            await AppLog.ShutdownAsync(5000);

            var logText = File.ReadAllText(Path.Combine(root, "logs", "app.log"));
            Assert.Contains("日志写入曾失败 3 次（关闭前补记）", logText);
            Assert.Contains("日志队列溢出或写入失败丢弃 1 条", logText);
            Assert.DoesNotContain("lost-before-shutdown", logText);
        }
        finally
        {
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
            catch
            {
                // 清理失败不影响断言结果。
            }
        }
    }

    [Fact]
    public void DefaultPlayerCoversAllDesignVideoExtensions()
    {
        Assert.Equal(18, DefaultPlayerService.VideoExtensions.Length);
        Assert.Contains(".mp4", DefaultPlayerService.VideoExtensions);
        Assert.Contains(".mkv", DefaultPlayerService.VideoExtensions);
        Assert.Contains(".rmvb", DefaultPlayerService.VideoExtensions);
        Assert.Equal(DefaultPlayerService.VideoExtensions.Length, DefaultPlayerService.VideoExtensions.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }
}
