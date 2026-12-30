using System.Text.Json;
using UnUPlayer.App.Player;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class AudioDeviceListTests
{
    [Fact]
    public void ParsesDevicesSkipsAutoAndDeduplicates()
    {
        var json = """
            [
              {"name":"auto","description":"Autoselect device"},
              {"name":"wasapi/{3.0.0.00000001}.{6C26BA7D-F0B2-4225-B422-8168C5261E45}","description":" 远程音频 "},
              {"name":"openal","description":"Default (openal)"},
              {"name":"openal","description":"Duplicate"},
              {"name":"","description":"Empty"},
              {"name":"bad\u0001name","description":"Control"},
              "not-an-object"
            ]
            """;

        var devices = AudioDeviceListParser.Parse(json);

        Assert.Equal(2, devices.Count);
        Assert.Equal(
            "wasapi/{3.0.0.00000001}.{6C26BA7D-F0B2-4225-B422-8168C5261E45}",
            devices[0].Name);
        Assert.Equal("远程音频", devices[0].Description);
        Assert.Equal("远程音频", devices[0].DisplayLabel);
        Assert.Equal("openal", devices[1].Name);
        Assert.Equal("Default (openal)", devices[1].DisplayLabel);
    }

    [Fact]
    public void HandlesMalformedJsonAndDescriptionFallback()
    {
        Assert.Empty(AudioDeviceListParser.Parse(null));
        Assert.Empty(AudioDeviceListParser.Parse(""));
        Assert.Empty(AudioDeviceListParser.Parse("not json"));
        Assert.Empty(AudioDeviceListParser.Parse("{\"name\":\"only-object\"}"));
        Assert.Empty(AudioDeviceListParser.Parse("[1, true, null]"));

        var devices = AudioDeviceListParser.Parse(
            """[{"name":"device-a"},{"name":"device-b","description":123},{"name":"AUTO"}]""");
        Assert.Equal(2, devices.Count);
        Assert.Equal("device-a", devices[0].DisplayLabel);
        Assert.Equal("device-b", devices[1].DisplayLabel);

        var longDesc = "\t" + new string('说', 210) + "\n";
        var payload = JsonSerializer.Serialize(new[]
        {
            new Dictionary<string, string> { ["name"] = "device-valid", ["description"] = longDesc },
            new Dictionary<string, string> { ["name"] = new string('x', 257), ["description"] = "too long" },
        });
        var truncated = AudioDeviceListParser.Parse(payload);
        Assert.Single(truncated);
        Assert.Equal("device-valid", truncated[0].Name);
        Assert.Equal(200, truncated[0].Description.Length);

        var emoji = char.ConvertFromUtf32(0x1F600);
        var surrogatePayload = JsonSerializer.Serialize(new[]
        {
            new Dictionary<string, string>
            {
                ["name"] = "device-emoji",
                ["description"] = new string('a', 199) + emoji,
            },
        });
        var surrogateParsed = AudioDeviceListParser.Parse(surrogatePayload);
        Assert.Single(surrogateParsed);
        Assert.Equal(new string('a', 199), surrogateParsed[0].Description);
    }

    [Fact]
    public void TryParseDistinguishesInvalidJsonFromEmptyArray()
    {
        Assert.False(AudioDeviceListParser.TryParse(null, out _));
        Assert.False(AudioDeviceListParser.TryParse("not json", out _));
        Assert.False(AudioDeviceListParser.TryParse("{\"name\":\"object\"}", out _));
        Assert.True(AudioDeviceListParser.TryParse("[]", out var empty));
        Assert.Empty(empty);
        Assert.True(AudioDeviceListParser.TryParse(
            """[{"name":"openal","description":"Default (openal)"}]""",
            out var devices));
        Assert.Single(devices);
        Assert.Equal("openal", devices[0].Name);
    }

    [Fact]
    public void SelectionPolicyFiltersByBackendAndDistinguishesFailure()
    {
        const string wasapiDevice = "wasapi/{3.0.0.00000001}.{6C26BA7D-F0B2-4225-B422-8168C5261E45}";
        var wasapi = new AudioDeviceOption(wasapiDevice, "远程音频");
        var openal = new AudioDeviceOption("openal", "Default (openal)");
        var devices = new[] { wasapi, openal };

        var auto = AudioDeviceSelectionPolicy.Build(devices, true, "", "");
        Assert.Equal(2, auto.Devices.Count);
        Assert.Equal("auto", auto.SelectedTag);
        Assert.Null(auto.SavedFallbackDevice);
        Assert.False(auto.SavedDeviceMismatch);
        Assert.Contains("2", auto.StatusText);

        var filtered = AudioDeviceSelectionPolicy.Build(devices, true, "wasapi", "");
        Assert.Single(filtered.Devices);
        Assert.Equal(wasapiDevice, filtered.Devices[0].Name);
        Assert.Equal("auto", filtered.SelectedTag);
        Assert.Contains("1", filtered.StatusText);

        var savedMatched = AudioDeviceSelectionPolicy.Build(devices, true, "wasapi", wasapiDevice);
        Assert.Equal(wasapiDevice, savedMatched.SelectedTag);
        Assert.Null(savedMatched.SavedFallbackDevice);
        Assert.False(savedMatched.SavedDeviceMismatch);

        var savedFallback = AudioDeviceSelectionPolicy.Build(devices, true, "", "wasapi/missing");
        Assert.Equal("wasapi/missing", savedFallback.SavedFallbackDevice);
        Assert.Equal("wasapi/missing", savedFallback.SelectedTag);
        Assert.Contains("保留已保存设备", savedFallback.StatusText);

        var failed = AudioDeviceSelectionPolicy.Build(devices, false, "", wasapiDevice);
        Assert.Empty(failed.Devices);
        Assert.Equal(wasapiDevice, failed.SavedFallbackDevice);
        Assert.Equal(wasapiDevice, failed.SelectedTag);
        Assert.Contains("失败", failed.StatusText);
        Assert.Contains("保留已保存设备", failed.StatusText);

        var empty = AudioDeviceSelectionPolicy.Build(Array.Empty<AudioDeviceOption>(), true, "", "");
        Assert.Empty(empty.Devices);
        Assert.Equal("auto", empty.SelectedTag);
        Assert.Contains("仅使用自动选择", empty.StatusText);
        Assert.DoesNotContain("失败", empty.StatusText);
        Assert.NotEqual(failed.StatusText, empty.StatusText);

        var emptyForBackend = AudioDeviceSelectionPolicy.Build(new[] { openal }, true, "wasapi", "");
        Assert.Empty(emptyForBackend.Devices);
        Assert.Contains("当前音频后端下未检测到可用音频设备", emptyForBackend.StatusText);

        var mismatch = AudioDeviceSelectionPolicy.Build(devices, true, "wasapi", "openal");
        Assert.True(mismatch.SavedDeviceMismatch);
        Assert.Equal("auto", mismatch.SelectedTag);
        Assert.Null(mismatch.SavedFallbackDevice);
        Assert.Contains("不匹配", mismatch.StatusText);
    }

    [Fact]
    public void SelectionPolicyKeepsEnumeratingStatusDuringProbe()
    {
        const string wasapiDevice = "wasapi/{3.0.0.00000001}.{6C26BA7D-F0B2-4225-B422-8168C5261E45}";
        var devices = new[] { new AudioDeviceOption(wasapiDevice, "远程音频") };

        var pending = AudioDeviceSelectionPolicy.Build(
            Array.Empty<AudioDeviceOption>(),
            probeSucceeded: false,
            "wasapi",
            "",
            probeInProgress: true);
        Assert.Contains("正在枚举音频输出设备", pending.StatusText);
        Assert.DoesNotContain("失败", pending.StatusText);
        Assert.Equal("auto", pending.SelectedTag);

        var reprobe = AudioDeviceSelectionPolicy.Build(
            devices,
            probeSucceeded: true,
            "wasapi",
            wasapiDevice,
            probeInProgress: true);
        Assert.Contains("正在枚举音频输出设备", reprobe.StatusText);
        Assert.Equal(wasapiDevice, reprobe.SelectedTag);
        Assert.Single(reprobe.Devices);

        var pendingMismatch = AudioDeviceSelectionPolicy.Build(
            devices,
            probeSucceeded: true,
            "wasapi",
            "openal",
            probeInProgress: true);
        Assert.Contains("正在枚举音频输出设备", pendingMismatch.StatusText);
        Assert.Contains("不匹配", pendingMismatch.StatusText);
        Assert.True(pendingMismatch.SavedDeviceMismatch);

        var resetPending = AudioDeviceSelectionPolicy.Build(
            devices,
            probeSucceeded: true,
            "wasapi",
            "",
            probeInProgress: true,
            previousDeviceMismatch: true);
        Assert.Contains("正在枚举音频输出设备", resetPending.StatusText);
        Assert.Contains("原音频设备与当前音频后端不匹配", resetPending.StatusText);
        Assert.Equal("auto", resetPending.SelectedTag);

        var resetCompleted = AudioDeviceSelectionPolicy.Build(
            devices,
            probeSucceeded: true,
            "wasapi",
            "",
            probeInProgress: false,
            previousDeviceMismatch: true);
        Assert.Contains("1 个匹配音频设备", resetCompleted.StatusText);
        Assert.Contains("原音频设备与当前音频后端不匹配", resetCompleted.StatusText);
    }

    [Fact]
    public void ProbeReturnsUsableDeviceEntriesWithoutAuto()
    {
        var result = AudioDeviceProbe.Enumerate();
        Assert.True(result.Succeeded, "audio-device-list 应可读取并解析");
        var devices = result.Devices;
        Assert.DoesNotContain(devices, device => device.Name.Equals("auto", StringComparison.OrdinalIgnoreCase));
        Assert.All(devices, device =>
        {
            Assert.False(string.IsNullOrWhiteSpace(device.Name));
            Assert.False(string.IsNullOrWhiteSpace(device.Description));
            Assert.DoesNotContain(device.Name, char.IsControl);
        });
    }
}
