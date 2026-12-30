using System.IO;
using UnUPlayer.App.Player;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class PlaybackOptionsTests
{
    [Fact]
    public void LocalReadAheadOnlyUsesDefaultsOnFixedDrives()
    {
        Assert.True(PlaybackOptions.CanReduceLocalReadAhead(new()));
        Assert.False(PlaybackOptions.CanReduceLocalReadAhead(new() { CacheSizeMiB = 128 }));
        Assert.False(PlaybackOptions.CanReduceLocalReadAhead(new() { CacheSecs = 30 }));
        Assert.False(PlaybackOptions.CanReduceLocalReadAhead(new() { ReduceLocalReadAhead = false }));
        Assert.True(PlaybackOptions.IsFixedLocalFile(@"D:\番剧\第一集.mkv", root =>
        {
            Assert.Equal(@"D:\", root);
            return DriveType.Fixed;
        }, path => path.EndsWith(".mkv") ? FileAttributes.Normal : FileAttributes.Directory));
        Assert.False(PlaybackOptions.IsFixedLocalFile(@"D:\挂载\1.mkv", _ => DriveType.Fixed, path =>
        {
            Assert.Equal(@"D:\挂载", path);
            return FileAttributes.Directory | FileAttributes.ReparsePoint;
        }));
        Assert.False(PlaybackOptions.IsFixedLocalFile(@"D:\外链.mkv", _ => DriveType.Fixed, _ => FileAttributes.ReparsePoint));
        Assert.False(PlaybackOptions.IsFixedLocalFile(@"D:\1.mkv", _ => DriveType.Fixed, _ => throw new IOException()));
        foreach (var path in new[] { @"\\nas\动漫\第一集.mkv", "https://server/x", "av://lavfi:x", "x.mkv", "X:x" })
            Assert.False(PlaybackOptions.IsFixedLocalFile(path, _ => throw new InvalidOperationException()));
        Assert.False(PlaybackOptions.IsFixedLocalFile(@"Z:\1.mkv", _ => DriveType.Network));
        Assert.False(PlaybackOptions.IsFixedLocalFile(@"F:\1.mkv", _ => DriveType.Removable));
        Assert.False(PlaybackOptions.IsFixedLocalFile(@"D:\1.mkv", _ => throw new IOException()));
    }

    [Fact]
    public void LocalBudgetIsFileScopedAndPreservesResume()
    {
        Assert.Null(PlaybackOptions.FileOptions(0, false));
        var file = PlaybackOptions.FileOptions(0, true);
        Assert.Equal("cache-secs=3,demuxer-max-bytes=8MiB,demuxer-max-back-bytes=2MiB", file);
        Assert.Equal("start=8.125," + file, PlaybackOptions.FileOptions(8.125, true));
        Assert.Equal("start=8.125", PlaybackOptions.FileOptions(8.125, false));
        Assert.Null(PlaybackOptions.FileOptions(double.NaN, false));
    }

    [Fact]
    public void PlaybackSettingsDefaultsAndInvalidValuesNormalizeDeterministically()
    {
        var defaults = new PlaybackSettings();
        defaults.Normalize();
        Assert.Equal("auto-safe", defaults.Hwdec);
        Assert.Equal(string.Empty, defaults.AudioOutput);
        Assert.Equal(string.Empty, defaults.AudioDevice);
        Assert.Equal(32, defaults.CacheSizeMiB);
        Assert.Equal(20, defaults.CacheSecs);

        var invalid = new PlaybackSettings
        {
            Hwdec = " BOGUS ",
            AudioOutput = "pulse",
            AudioDevice = "bad\u0001device",
            CacheSizeMiB = 0,
            CacheSecs = 999,
        };
        invalid.Normalize();
        Assert.Equal("auto-safe", invalid.Hwdec);
        Assert.Equal(string.Empty, invalid.AudioOutput);
        Assert.Equal(string.Empty, invalid.AudioDevice);
        Assert.Equal(16, invalid.CacheSizeMiB);
        Assert.Equal(120, invalid.CacheSecs);

        Assert.Equal("d3d11va-copy", PlaybackOptions.NormalizeHwdec(" D3D11VA-COPY "));
        Assert.Equal("no", PlaybackOptions.NormalizeHwdec("NO"));
        Assert.Equal("auto-safe", PlaybackOptions.NormalizeHwdec("auto"));
        Assert.Equal("auto-safe", PlaybackOptions.NormalizeHwdec(null));
        Assert.Equal("wasapi", PlaybackOptions.NormalizeAudioOutput(" WASAPI "));
        Assert.Equal(string.Empty, PlaybackOptions.NormalizeAudioOutput("auto"));
        Assert.Equal(string.Empty, PlaybackOptions.NormalizeAudioOutput("sdl"));
        Assert.Equal("auto", PlaybackOptions.AudioOutputTag(""));
        Assert.Equal("auto", PlaybackOptions.AudioOutputTag(null));
        Assert.Equal("wasapi", PlaybackOptions.AudioOutputTag("wasapi"));
        const string deviceName = "wasapi/{3.0.0.00000001}.{6C26BA7D-F0B2-4225-B422-8168C5261E45}";
        Assert.Equal(deviceName, PlaybackOptions.NormalizeAudioDevice(" " + deviceName + " "));
        Assert.Equal(string.Empty, PlaybackOptions.NormalizeAudioDevice(""));
        Assert.Equal(string.Empty, PlaybackOptions.NormalizeAudioDevice(null));
        Assert.Equal(string.Empty, PlaybackOptions.NormalizeAudioDevice("auto"));
        Assert.Equal(string.Empty, PlaybackOptions.NormalizeAudioDevice("AUTO"));
        Assert.Equal(string.Empty, PlaybackOptions.NormalizeAudioDevice(new string('x', 257)));
        Assert.Equal("auto", PlaybackOptions.AudioDeviceTag(""));
        Assert.Equal("auto", PlaybackOptions.AudioDeviceTag("auto"));
        Assert.Equal(deviceName, PlaybackOptions.AudioDeviceTag(deviceName));
        Assert.Equal(16, PlaybackOptions.NormalizeCacheSize(int.MinValue));
        Assert.Equal(512, PlaybackOptions.NormalizeCacheSize(int.MaxValue));
        Assert.Equal(10, PlaybackOptions.NormalizeCacheSecs(int.MinValue));
        Assert.Equal(120, PlaybackOptions.NormalizeCacheSecs(int.MaxValue));
        Assert.Equal(16, PlaybackOptions.NormalizeCacheSize(-5));
        Assert.Equal(32, PlaybackOptions.NormalizeCacheSize(48));
        Assert.Equal(128, PlaybackOptions.NormalizeCacheSize(100));
        Assert.Equal(256, PlaybackOptions.NormalizeCacheSize(200));
        Assert.Equal(512, PlaybackOptions.NormalizeCacheSize(9999));
        Assert.Equal(10, PlaybackOptions.NormalizeCacheSecs(5));
        Assert.Equal(20, PlaybackOptions.NormalizeCacheSecs(25));
        Assert.Equal(30, PlaybackOptions.NormalizeCacheSecs(45));
        Assert.Equal(120, PlaybackOptions.NormalizeCacheSecs(100));
        PlaybackOptions.SplitCacheBudget(16, out var forward16, out var back16);
        Assert.Equal(12, forward16);
        Assert.Equal(4, back16);
        PlaybackOptions.SplitCacheBudget(32, out var forward32, out var back32);
        Assert.Equal(24, forward32);
        Assert.Equal(8, back32);
        PlaybackOptions.SplitCacheBudget(512, out var forward512, out var back512);
        Assert.Equal(384, forward512);
        Assert.Equal(128, back512);
        Assert.Equal(512, forward512 + back512);
    }

    [Fact]
    public void BuildsMpvInitOptionsFromNormalizedPlaybackSettings()
    {
        var defaults = PlaybackOptions.BuildMpvInitOptions(new PlaybackSettings())
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        Assert.Equal("auto-safe", defaults["hwdec"]);
        Assert.DoesNotContain("ao", defaults.Keys);
        Assert.DoesNotContain("audio-device", defaults.Keys);
        Assert.Equal("yes", defaults["cache"]);
        Assert.Equal("24MiB", defaults["demuxer-max-bytes"]);
        Assert.Equal("8MiB", defaults["demuxer-max-back-bytes"]);
        Assert.Equal("yes", defaults["demuxer-seekable-cache"]);
        Assert.DoesNotContain("demuxer-seekable-cache-min", defaults.Keys);
        Assert.Equal("20", defaults["cache-secs"]);
        Assert.Equal("no", defaults["cache-on-disk"]);

        const string deviceName = "wasapi/{3.0.0.00000001}.{6C26BA7D-F0B2-4225-B422-8168C5261E45}";
        var custom = PlaybackOptions.BuildMpvInitOptions(new PlaybackSettings
        {
            Hwdec = "d3d11va",
            AudioOutput = "wasapi",
            AudioDevice = deviceName,
            CacheSizeMiB = 128,
            CacheSecs = 60,
        }).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        Assert.Equal("d3d11va", custom["hwdec"]);
        Assert.Equal("wasapi", custom["ao"]);
        Assert.Equal(deviceName, custom["audio-device"]);
        Assert.Equal("96MiB", custom["demuxer-max-bytes"]);
        Assert.Equal("32MiB", custom["demuxer-max-back-bytes"]);
        Assert.Equal("60", custom["cache-secs"]);
    }

    [Fact]
    public void FiltersAudioDevicesAndOptionsByBackendCompatibility()
    {
        const string wasapiDevice = "wasapi/{3.0.0.00000001}.{6C26BA7D-F0B2-4225-B422-8168C5261E45}";
        var devices = new[]
        {
            new AudioDeviceOption(wasapiDevice, "远程音频"),
            new AudioDeviceOption("openal", "Default (openal)"),
        };

        Assert.True(PlaybackOptions.IsAudioDeviceCompatible("", "openal"));
        Assert.True(PlaybackOptions.IsAudioDeviceCompatible("wasapi", wasapiDevice));
        Assert.False(PlaybackOptions.IsAudioDeviceCompatible("wasapi", "openal"));
        Assert.Equal(string.Empty, PlaybackOptions.NormalizeAudioDeviceForOutput("wasapi", "openal"));
        Assert.Equal(wasapiDevice, PlaybackOptions.NormalizeAudioDeviceForOutput("wasapi", wasapiDevice));
        Assert.Equal("openal", PlaybackOptions.NormalizeAudioDeviceForOutput("", "openal"));

        var filteredWasapi = PlaybackOptions.FilterAudioDevicesForOutput(devices, "wasapi");
        Assert.Single(filteredWasapi);
        Assert.Equal(wasapiDevice, filteredWasapi[0].Name);
        var filteredAuto = PlaybackOptions.FilterAudioDevicesForOutput(devices, "");
        Assert.Equal(2, filteredAuto.Count);

        var mismatchedSettings = new PlaybackSettings { AudioOutput = "wasapi", AudioDevice = "openal" };
        mismatchedSettings.Normalize();
        Assert.Equal("wasapi", mismatchedSettings.AudioOutput);
        Assert.Equal(string.Empty, mismatchedSettings.AudioDevice);

        var mismatchedOptions = PlaybackOptions.BuildMpvInitOptions(new PlaybackSettings
        {
            AudioOutput = "wasapi",
            AudioDevice = "openal",
        }).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        Assert.Equal("wasapi", mismatchedOptions["ao"]);
        Assert.DoesNotContain("audio-device", mismatchedOptions.Keys);

        var openalOptions = PlaybackOptions.BuildMpvInitOptions(new PlaybackSettings
        {
            AudioOutput = "",
            AudioDevice = "openal",
        }).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        Assert.DoesNotContain("ao", openalOptions.Keys);
        Assert.Equal("openal", openalOptions["audio-device"]);

        var wasapiOptions = PlaybackOptions.BuildMpvInitOptions(new PlaybackSettings
        {
            AudioOutput = "wasapi",
            AudioDevice = wasapiDevice,
        }).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        Assert.Equal("wasapi", wasapiOptions["ao"]);
        Assert.Equal(wasapiDevice, wasapiOptions["audio-device"]);
    }

    [Fact]
    public void PlaybackSettingsTolerateInvalidJsonTypesWithoutResettingAppSettings()
    {
        var root = TestFiles.CreateDirectory("settings-playback-tolerance-");
        try
        {
            File.WriteAllText(
                Path.Combine(root, "settings.json"),
                """{"version":1,"theme":{"presetId":"starry"},"playback":{"endBehavior":"pause","hwdec":{"bad":1},"audioOutput":123,"audioDevice":false,"cacheSizeMiB":"64","cacheSecs":null}}""");
            SettingsStore.LoadFrom(root);
            Assert.Equal("starry", SettingsStore.Current.Theme.PresetId);
            Assert.Equal(PlaybackEndBehaviors.Pause, SettingsStore.Current.Playback.EndBehavior);
            Assert.Equal("auto-safe", SettingsStore.Current.Playback.Hwdec);
            Assert.Equal(string.Empty, SettingsStore.Current.Playback.AudioOutput);
            Assert.Equal(string.Empty, SettingsStore.Current.Playback.AudioDevice);
            Assert.Equal(64, SettingsStore.Current.Playback.CacheSizeMiB);
            Assert.Equal(10, SettingsStore.Current.Playback.CacheSecs);

            File.WriteAllText(
                Path.Combine(root, "settings.json"),
                """{"version":1,"playback":{"endBehavior":null,"hwdec":"auto","audioOutput":null,"cacheSizeMiB":32.5,"cacheSecs":99999999999999999999}}""");
            SettingsStore.LoadFrom(root);
            Assert.Equal(PlaybackEndBehaviors.AutoNext, SettingsStore.Current.Playback.EndBehavior);
            Assert.Equal("auto-safe", SettingsStore.Current.Playback.Hwdec);
            Assert.Equal(string.Empty, SettingsStore.Current.Playback.AudioOutput);
            Assert.Equal(32, SettingsStore.Current.Playback.CacheSizeMiB);
            Assert.Equal(120, SettingsStore.Current.Playback.CacheSecs);

            File.WriteAllText(
                Path.Combine(root, "settings.json"),
                """{"version":1,"theme":{"presetId":"starry"},"playback":{"endBehavior":{"bad":1},"hwdec":[],"audioOutput":false,"audioDevice":[1],"cacheSizeMiB":{"bad":1},"cacheSecs":[1,2]}}""");
            SettingsStore.LoadFrom(root);
            Assert.Equal("starry", SettingsStore.Current.Theme.PresetId);
            Assert.Equal(PlaybackEndBehaviors.AutoNext, SettingsStore.Current.Playback.EndBehavior);
            Assert.Equal("auto-safe", SettingsStore.Current.Playback.Hwdec);
            Assert.Equal(string.Empty, SettingsStore.Current.Playback.AudioOutput);
            Assert.Equal(string.Empty, SettingsStore.Current.Playback.AudioDevice);
            Assert.Equal(16, SettingsStore.Current.Playback.CacheSizeMiB);
            Assert.Equal(10, SettingsStore.Current.Playback.CacheSecs);

            File.WriteAllText(
                Path.Combine(root, "settings.json"),
                """{"version":1,"playback":{"endBehavior":123,"cacheSizeMiB":24.4,"cacheSecs":45.4}}""");
            SettingsStore.LoadFrom(root);
            Assert.Equal(PlaybackEndBehaviors.AutoNext, SettingsStore.Current.Playback.EndBehavior);
            Assert.Equal(16, SettingsStore.Current.Playback.CacheSizeMiB);
            Assert.Equal(30, SettingsStore.Current.Playback.CacheSecs);

            File.WriteAllText(
                Path.Combine(root, "settings.json"),
                """{"version":1,"playback":{"endBehavior":true,"cacheSizeMiB":1e309,"cacheSecs":-1e309}}""");
            SettingsStore.LoadFrom(root);
            Assert.Equal(PlaybackEndBehaviors.AutoNext, SettingsStore.Current.Playback.EndBehavior);
            Assert.Equal(512, SettingsStore.Current.Playback.CacheSizeMiB);
            Assert.Equal(10, SettingsStore.Current.Playback.CacheSecs);
        }
        finally
        {
            SettingsStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void PlaybackSettingsLoadLegacyInvalidAndPersistRoundTrip()
    {
        const string deviceName = "wasapi/{3.0.0.00000001}.{6C26BA7D-F0B2-4225-B422-8168C5261E45}";
        var root = TestFiles.CreateDirectory("settings-playback-options-");
        try
        {
            File.WriteAllText(
                Path.Combine(root, "settings.json"),
                """{"version":1,"playback":{"endBehavior":"pause"}}""");
            SettingsStore.LoadFrom(root);
            Assert.Equal(PlaybackEndBehaviors.Pause, SettingsStore.Current.Playback.EndBehavior);
            Assert.Equal("auto-safe", SettingsStore.Current.Playback.Hwdec);
            Assert.Equal(string.Empty, SettingsStore.Current.Playback.AudioOutput);
            Assert.Equal(string.Empty, SettingsStore.Current.Playback.AudioDevice);
            Assert.Equal(32, SettingsStore.Current.Playback.CacheSizeMiB);
            Assert.Equal(20, SettingsStore.Current.Playback.CacheSecs);

            File.WriteAllText(
                Path.Combine(root, "settings.json"),
                """{"version":1,"playback":{"hwdec":"bad","audioOutput":"pulse","audioDevice":"bad\u0001device","cacheSizeMiB":9999,"cacheSecs":-1}}""");
            SettingsStore.LoadFrom(root);
            Assert.Equal("auto-safe", SettingsStore.Current.Playback.Hwdec);
            Assert.Equal(string.Empty, SettingsStore.Current.Playback.AudioOutput);
            Assert.Equal(string.Empty, SettingsStore.Current.Playback.AudioDevice);
            Assert.Equal(512, SettingsStore.Current.Playback.CacheSizeMiB);
            Assert.Equal(10, SettingsStore.Current.Playback.CacheSecs);

            SettingsStore.Current.Playback.Hwdec = "d3d11va-copy";
            SettingsStore.Current.Playback.AudioOutput = "wasapi";
            SettingsStore.Current.Playback.AudioDevice = deviceName;
            SettingsStore.Current.Playback.CacheSizeMiB = 128;
            SettingsStore.Current.Playback.CacheSecs = 60;
            SettingsStore.RequestSave();
            SettingsStore.SaveNow();
            SettingsStore.LoadFrom(root);
            Assert.Equal("d3d11va-copy", SettingsStore.Current.Playback.Hwdec);
            Assert.Equal("wasapi", SettingsStore.Current.Playback.AudioOutput);
            Assert.Equal(deviceName, SettingsStore.Current.Playback.AudioDevice);
            Assert.Equal(128, SettingsStore.Current.Playback.CacheSizeMiB);
            Assert.Equal(60, SettingsStore.Current.Playback.CacheSecs);
        }
        finally
        {
            SettingsStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }
}
