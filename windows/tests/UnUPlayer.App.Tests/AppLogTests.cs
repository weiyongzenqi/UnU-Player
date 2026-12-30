using System.IO;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class AppLogTests
{
    [Theory]
    [InlineData("error", 4)]
    [InlineData("warn", 3)]
    [InlineData("info", 2)]
    [InlineData("debug", 1)]
    [InlineData("trace", 0)]
    [InlineData("invalid", 2)]
    [InlineData("", 2)]
    public void LevelNormalizationAndMinimumRankFollowConfiguredSeverity(string input, int expectedRank)
    {
        var normalized = AppLogLevels.Normalize(input);
        Assert.Equal(expectedRank, AppLogLevels.MinimumRank(normalized));
        Assert.Equal(normalized, AppLogLevels.Normalize(normalized.ToUpperInvariant()));
    }

    [Theory]
    [InlineData("error", "error")]
    [InlineData("warn", "warn")]
    [InlineData("info", "info")]
    [InlineData("v", "v")]
    [InlineData("DEBUG", "debug")]
    [InlineData("trace", "trace")]
    [InlineData("invalid", "info")]
    [InlineData("", "info")]
    public void MpvLogLevelsNormalizeAndroidCompatibleValues(string input, string expected) =>
        Assert.Equal(expected, MpvLogLevels.Normalize(input));

    [Fact]
    public async Task RuntimeToggleStartsWriterAndFiltersMessagesByLevel()
    {
        var root = TestFiles.CreateDirectory("app-log-");
        var (options, dataRoot, isPortable) = AppPathsState.Capture();
        try
        {
            AppPaths.RestoreState(new LaunchOptions(), root, false);
            await AppLog.ShutdownAsync();
            AppLog.Initialize();
            Assert.False(AppLog.IsEnabled);
            AppLog.Info("disabled-message");
            await AppLog.ShutdownAsync();
            Assert.False(File.Exists(Path.Combine(root, "logs", "app.log")));

            AppLog.Initialize();
            AppLog.ApplySettings(true, AppLogLevels.Warn);
            Assert.True(AppLog.IsEnabled);
            AppLog.Trace("trace-filtered");
            AppLog.Debug("debug-filtered");
            AppLog.Info("info-filtered");
            AppLog.Warn("warn-kept");
            AppLog.Error("error-kept");
            await AppLog.ShutdownAsync();

            var logPath = Path.Combine(root, "logs", "app.log");
            var first = File.ReadAllText(logPath);
            Assert.Contains("warn-kept", first);
            Assert.Contains("error-kept", first);
            Assert.DoesNotContain("trace-filtered", first);
            Assert.DoesNotContain("debug-filtered", first);
            Assert.DoesNotContain("info-filtered", first);

            AppLog.Initialize();
            AppLog.ApplySettings(true, AppLogLevels.Debug);
            AppLog.Debug("debug-kept");
            AppLog.Info("info-kept");
            AppLog.Trace("trace-filtered-again");
            AppLog.SetEnabled(false);
            AppLog.Info("after-disable-filtered");
            await AppLog.ShutdownAsync();

            var second = File.ReadAllText(logPath);
            Assert.Contains("debug-kept", second);
            Assert.Contains("info-kept", second);
            Assert.DoesNotContain("trace-filtered-again", second);
            Assert.DoesNotContain("after-disable-filtered", second);
        }
        finally
        {
            await AppLog.ShutdownAsync();
            AppPathsState.Restore(options, dataRoot, isPortable);
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void LogSettingsRoundTripAndNormalizeInvalidLevel()
    {
        var root = TestFiles.CreateDirectory("app-log-settings-");
        try
        {
            SettingsStore.ResetForTests();
            SettingsStore.LoadFrom(root);
            Assert.False(SettingsStore.Current.General.EnableLogs);
            Assert.Equal(AppLogLevels.Info, SettingsStore.Current.General.LogLevel);

            SettingsStore.Current.General.EnableLogs = true;
            SettingsStore.Current.General.LogLevel = "DEBUG";
            SettingsStore.RequestSave();
            SettingsStore.SaveNow();
            SettingsStore.LoadFrom(root);
            Assert.True(SettingsStore.Current.General.EnableLogs);
            Assert.Equal(AppLogLevels.Debug, SettingsStore.Current.General.LogLevel);

            SettingsStore.Current.General.LogLevel = "unknown";
            SettingsStore.RequestSave();
            SettingsStore.SaveNow();
            SettingsStore.LoadFrom(root);
            Assert.Equal(AppLogLevels.Info, SettingsStore.Current.General.LogLevel);
        }
        finally
        {
            SettingsStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }
}

internal static class AppPathsState
{
    public static (LaunchOptions Options, string DataRoot, bool IsPortable) Capture() =>
        (AppPaths.Options, AppPaths.DataRoot, AppPaths.IsPortable);

    public static void Restore(LaunchOptions options, string dataRoot, bool isPortable) =>
        AppPaths.RestoreState(options, dataRoot, isPortable);
}
