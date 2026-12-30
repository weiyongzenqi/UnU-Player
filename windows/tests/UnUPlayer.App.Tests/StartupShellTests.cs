using System.Text.Json;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public class StartupShellTests
{
    [Fact]
    public void LiveCalendarDoesNotParticipateInPackageSmokeOrMediaPlayback()
    {
        var options = new LaunchOptions { Smoke = true, SmokeSchedule = true, ExplicitSmoke = true };
        Assert.False(options.DiagnosticScheduleEnabled);
        options.ExplicitDataDir = true;
        Assert.True(options.DiagnosticScheduleEnabled);
        Assert.False(options.ShouldDeferShell(false));
        options.SmokePackage = true;
        Assert.False(options.DiagnosticScheduleEnabled);
        options.SmokePackage = false;
        options.Files.Add("例.mkv");
        Assert.False(options.DiagnosticScheduleEnabled);
    }

    [Fact]
    public void LiveMatchIsAnExplicitIsolatedDiagnostic()
    {
        var options = new LaunchOptions { Smoke = true, ExplicitSmoke = true, ExplicitDataDir = true };
        options.Files.Add(@"D:\测试片.mkv");
        Assert.False(options.DiagnosticMatchEnabled);
        options.SmokeMatch = true;
        Assert.True(options.DiagnosticMatchEnabled);
        options.SmokePackage = true;
        Assert.False(options.DiagnosticMatchEnabled);
        options.SmokePackage = false;
        options.Files[0] = @"\\nas\影视\测试片.mkv";
        Assert.False(options.DiagnosticMatchEnabled);
        options.Files[0] = @"D:\测试片.mkv";
        options.ExplicitDataDir = false;
        Assert.False(options.DiagnosticMatchEnabled);
    }

    [Fact]
    public void DirectPlayOnlyDefersShellAfterConsent()
    {
        var launch = new LaunchOptions();
        Assert.False(launch.ShouldDeferShell(true));
        launch.Files.Add("例.mp4");
        Assert.False(launch.ShouldDeferShell(false));
        Assert.True(launch.ShouldDeferShell(true));
        launch.Smoke = true;
        Assert.True(launch.ShouldDeferShell(false));
        launch.SmokeLibrary = true;
        Assert.False(launch.ShouldDeferShell(true));
    }

    [Theory]
    [InlineData("recent", "recent")]
    [InlineData("schedule", "schedule")]
    [InlineData("library", "library")]
    [InlineData("settings", "sources")]
    [InlineData("bad", "sources")]
    public void HomePageAndSeasonPosterSurviveSnapshot(string name, string expected)
    {
        var settings = new AppSettings();
        settings.General.StartupPage = name;
        settings.General.BrowserSort = "size_desc";
        settings.Library.PreferSeasonPoster = false;
        var type = SettingsJsonContext.Default.AppSettings;
        var saved = JsonSerializer.Deserialize(JsonSerializer.Serialize(settings, type), type)!;
        saved.Normalize();
        Assert.Equal(expected, saved.General.StartupPage);
        Assert.Equal("size_desc", saved.General.BrowserSort);
        Assert.False(saved.Library.PreferSeasonPoster);
    }
}
