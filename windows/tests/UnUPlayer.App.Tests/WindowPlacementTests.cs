using System.Text.Json;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class WindowPlacementTests
{
    private static readonly WindowBounds Primary = new(0, 0, 1920, 1040);
    private static readonly WindowBounds[] SingleDisplay = [Primary];

    [Fact]
    public void FirstLaunchCentersDefaultSizeOnPrimaryWorkArea()
    {
        var bounds = WindowPlacementPolicy.Resolve(
            new WindowSettings(), 1280, 720, SingleDisplay, Primary, 320, 180);

        Assert.Equal(new WindowBounds(320, 160, 1280, 720), bounds);
    }

    [Fact]
    public void FirstLaunchClampsDefaultSizeToSmallWorkArea()
    {
        var small = new WindowBounds(0, 0, 1024, 728);
        var bounds = WindowPlacementPolicy.Resolve(
            new WindowSettings(), 1280, 820, [small], small, 480, 360);

        Assert.Equal(new WindowBounds(0, 0, 1024, 728), bounds);
    }

    [Fact]
    public void RestoresSavedPositionAndSizeInsideWorkArea()
    {
        var saved = new WindowSettings { X = 240, Y = 130, Width = 1100, Height = 700, HasPosition = true };

        var bounds = WindowPlacementPolicy.Resolve(
            saved, 1280, 720, SingleDisplay, Primary, 320, 180);

        Assert.Equal(new WindowBounds(240, 130, 1100, 700), bounds);
    }

    [Fact]
    public void ClampsOversizedAndOffscreenSavedWindowIntoWorkArea()
    {
        var saved = new WindowSettings { X = 1500, Y = 900, Width = 1200, Height = 1200, HasPosition = true };

        var bounds = WindowPlacementPolicy.Resolve(
            saved, 1280, 720, SingleDisplay, Primary, 320, 180);

        Assert.Equal(new WindowBounds(720, 0, 1200, 1040), bounds);
        Assert.True(bounds.X >= Primary.X);
        Assert.True(bounds.Y >= Primary.Y);
        Assert.True(bounds.X + bounds.Width <= Primary.X + Primary.Width);
        Assert.True(bounds.Y + bounds.Height <= Primary.Y + Primary.Height);
    }

    [Fact]
    public void RestoresMinimumSizeWhenSavedWindowIsTooSmall()
    {
        var saved = new WindowSettings { X = 100, Y = 80, Width = 120, Height = 90, HasPosition = true };

        var bounds = WindowPlacementPolicy.Resolve(
            saved, 1280, 720, SingleDisplay, Primary, 320, 180);

        Assert.Equal(new WindowBounds(100, 80, 320, 180), bounds);
    }

    [Fact]
    public void ChoosesDisplayWithLargestIntersectionForStraddlingWindow()
    {
        var right = new WindowBounds(1920, 0, 1920, 1040);
        var saved = new WindowSettings { X = 1800, Y = 100, Width = 800, Height = 600, HasPosition = true };

        var bounds = WindowPlacementPolicy.Resolve(
            saved, 1280, 720, [Primary, right], Primary, 320, 180);

        Assert.Equal(new WindowBounds(1920, 100, 800, 600), bounds);
    }

    [Fact]
    public void KeepsSecondaryDisplayPlacementWhenThatDisplayIsStillPresent()
    {
        var right = new WindowBounds(-2560, -200, 2560, 1440);
        var primary = new WindowBounds(0, 0, 1920, 1040);
        var saved = new WindowSettings { X = -2400, Y = 40, Width = 1200, Height = 800, HasPosition = true };

        var bounds = WindowPlacementPolicy.Resolve(
            saved, 1280, 720, [primary, right], primary, 320, 180);

        Assert.Equal(new WindowBounds(-2400, 40, 1200, 800), bounds);
    }

    [Fact]
    public void MovesDisconnectedDisplayWindowBackToPrimary()
    {
        var saved = new WindowSettings { X = -4000, Y = 500, Width = 1000, Height = 700, HasPosition = true };

        var bounds = WindowPlacementPolicy.Resolve(
            saved, 1280, 720, SingleDisplay, Primary, 320, 180);

        Assert.Equal(new WindowBounds(0, 340, 1000, 700), bounds);
    }

    [Fact]
    public void ClampsSavedWindowLargerThanWorkAreaToEntireWorkArea()
    {
        var saved = new WindowSettings { X = 100, Y = 100, Width = 5000, Height = 4000, HasPosition = true };

        var bounds = WindowPlacementPolicy.Resolve(
            saved, 1280, 720, SingleDisplay, Primary, 320, 180);

        Assert.Equal(Primary, bounds);
    }

    [Fact]
    public void SettingsRoundTripPreservesBothWindowsAndMaximizedState()
    {
        var settings = new AppSettings
        {
            Window = new WindowSettings
            {
                X = -1800, Y = 70, Width = 1100, Height = 760, HasPosition = true, Maximized = true,
            },
            PlayerWindow = new WindowSettings
            {
                X = 310, Y = 140, Width = 1440, Height = 900, HasPosition = true, Maximized = false,
            },
        };
        settings.Normalize();
        var json = JsonSerializer.Serialize(settings, SettingsJsonContext.Default.AppSettings);
        var restored = JsonSerializer.Deserialize(json, SettingsJsonContext.Default.AppSettings)!;
        restored.Normalize();

        Assert.Equal(settings.Window.X, restored.Window.X);
        Assert.Equal(settings.Window.Y, restored.Window.Y);
        Assert.Equal(settings.Window.Width, restored.Window.Width);
        Assert.Equal(settings.Window.Height, restored.Window.Height);
        Assert.True(restored.Window.HasPosition);
        Assert.True(restored.Window.Maximized);
        Assert.Equal(settings.PlayerWindow.X, restored.PlayerWindow.X);
        Assert.Equal(settings.PlayerWindow.Y, restored.PlayerWindow.Y);
        Assert.Equal(settings.PlayerWindow.Width, restored.PlayerWindow.Width);
        Assert.Equal(settings.PlayerWindow.Height, restored.PlayerWindow.Height);
        Assert.True(restored.PlayerWindow.HasPosition);
        Assert.False(restored.PlayerWindow.Maximized);
    }

    [Fact]
    public void OlderSettingsWithoutPlayerWindowUsePlayerDefaultSize()
    {
        const string json = """{"version":1,"window":{"x":10,"y":20,"width":1000,"height":700,"hasPosition":true}}""";
        var restored = JsonSerializer.Deserialize(json, SettingsJsonContext.Default.AppSettings)!;
        restored.Normalize();

        Assert.Equal(1000, restored.Window.Width);
        Assert.True(restored.Window.HasPosition);
        Assert.False(restored.Window.Maximized);
        Assert.Equal(1280, restored.PlayerWindow.Width);
        Assert.Equal(720, restored.PlayerWindow.Height);
        Assert.False(restored.PlayerWindow.HasPosition);
    }

    [Fact]
    public void NormalizeClampsCorruptWindowValues()
    {
        var settings = new AppSettings
        {
            Window = new WindowSettings
            {
                X = int.MaxValue, Y = int.MinValue, Width = -1, Height = 2_000_000, HasPosition = true,
            },
        };
        settings.Normalize();

        Assert.Equal(1_000_000, settings.Window.X);
        Assert.Equal(-1_000_000, settings.Window.Y);
        Assert.Equal(0, settings.Window.Width);
        Assert.Equal(1_000_000, settings.Window.Height);

        var bounds = WindowPlacementPolicy.Resolve(
            settings.Window, 1280, 820, SingleDisplay, Primary, 480, 360);
        Assert.Equal(new WindowBounds(640, 0, 1280, 1040), bounds);
    }

    [Fact]
    public void StateKeepsNormalBoundsAcrossMaximizeAndRestore()
    {
        var settings = new WindowSettings();
        var state = new WindowPlacementState(settings, new WindowBounds(100, 80, 1000, 700));

        Assert.True(settings.HasPosition);
        Assert.False(settings.Maximized);

        state.ObserveMaximized();
        Assert.True(settings.Maximized);
        Assert.Equal(100, settings.X);
        Assert.Equal(80, settings.Y);
        Assert.Equal(1000, settings.Width);
        Assert.Equal(700, settings.Height);

        state.ObserveRestored(new WindowBounds(120, 90, 1100, 720));
        Assert.False(settings.Maximized);
        Assert.Equal(120, settings.X);
        Assert.Equal(90, settings.Y);
        Assert.Equal(1100, settings.Width);
        Assert.Equal(720, settings.Height);
    }

    [Fact]
    public void StateRestoresStartupMaximizeAndIgnoresEarlyRestoredEvents()
    {
        var settings = new WindowSettings
        {
            X = 50, Y = 60, Width = 900, Height = 640, HasPosition = true, Maximized = true,
        };
        var state = new WindowPlacementState(settings, new WindowBounds(50, 60, 900, 640));

        Assert.True(state.StartupMaximized);
        state.ObserveRestored(new WindowBounds(0, 0, 800, 600));
        Assert.Equal(900, settings.Width);
        Assert.True(settings.Maximized);

        state.CompleteStartupMaximize(true);
        Assert.False(state.StartupMaximized);
        Assert.True(settings.Maximized);
        Assert.Equal(50, settings.X);
        Assert.Equal(60, settings.Y);
    }

    [Fact]
    public void StateClearsStartupMaximizeWhenRestoreFails()
    {
        var settings = new WindowSettings
        {
            X = 50, Y = 60, Width = 900, Height = 640, HasPosition = true, Maximized = true,
        };
        var state = new WindowPlacementState(settings, new WindowBounds(50, 60, 900, 640));

        state.CompleteStartupMaximize(false);
        Assert.False(state.StartupMaximized);
        Assert.False(settings.Maximized);
        Assert.Equal(50, settings.X);
        Assert.Equal(60, settings.Y);
    }

    [Fact]
    public void StateCaptureKeepsLastNormalBoundsWhenMaximized()
    {
        var settings = new WindowSettings();
        var state = new WindowPlacementState(settings, new WindowBounds(100, 80, 1000, 700));

        state.ObserveMaximized();
        state.SyncSettings();
        Assert.True(settings.Maximized);
        Assert.Equal(new WindowBounds(100, 80, 1000, 700),
            new WindowBounds(settings.X, settings.Y, settings.Width, settings.Height));

        state.ObserveRestored(new WindowBounds(100, 80, 1000, 700));
        Assert.False(settings.Maximized);
    }
}
