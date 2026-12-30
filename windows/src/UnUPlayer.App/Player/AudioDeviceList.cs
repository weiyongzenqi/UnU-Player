using System.Text;
using System.Text.Json;

namespace UnUPlayer.App.Player;

/// <summary>mpv audio-device-list 中的可选音频输出设备。</summary>
public sealed record AudioDeviceOption(string Name, string Description)
{
    public string DisplayLabel => Description.Length > 0 ? Description : Name;
}

/// <summary>音频设备下拉框的视图模型：按当前音频后端过滤后的设备、选中项与状态文案。</summary>
public sealed record AudioDeviceComboModel(
    IReadOnlyList<AudioDeviceOption> Devices,
    string SelectedTag,
    string? SavedFallbackDevice,
    bool SavedDeviceMismatch,
    string StatusText);

/// <summary>解析 mpv audio-device-list 的 JSON 文本，去掉 auto 项并清理非法/重复设备名。</summary>
public static class AudioDeviceListParser
{
    private const int MaxDevices = 64;
    private const int MaxNameLength = 256;
    private const int MaxDescriptionLength = 200;

    public static List<AudioDeviceOption> Parse(string? json) =>
        TryParse(json, out var devices) ? devices : new List<AudioDeviceOption>();

    /// <summary>严格解析设备列表；空串、非法 JSON 或非数组根返回 false，空数组返回 true。</summary>
    public static bool TryParse(string? json, out List<AudioDeviceOption> devices)
    {
        devices = new List<AudioDeviceOption>();
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (devices.Count >= MaxDevices) break;
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (!item.TryGetProperty("name", out var nameElement) ||
                    nameElement.ValueKind != JsonValueKind.String)
                {
                    continue;
                }
                var name = nameElement.GetString() ?? string.Empty;
                if (name.Length == 0 || name.Length > MaxNameLength ||
                    string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) ||
                    name.Equals("auto", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (!seen.Add(name)) continue;
                var description = item.TryGetProperty("description", out var descElement) &&
                                  descElement.ValueKind == JsonValueKind.String
                    ? Sanitize(descElement.GetString(), MaxDescriptionLength)
                    : string.Empty;
                devices.Add(new AudioDeviceOption(name, description.Length > 0 ? description : name));
            }
            return true;
        }
        catch (JsonException)
        {
            devices = new List<AudioDeviceOption>();
            return false;
        }
    }

    private static string Sanitize(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (!char.IsControl(ch)) builder.Append(ch);
        }
        var text = builder.ToString().Trim();
        if (text.Length <= maxLength) return text;
        var cut = maxLength;
        if (char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut].TrimEnd();
    }
}

/// <summary>音频设备下拉框与状态提示的纯逻辑视图策略，区分探测失败、无匹配设备与已保存设备回落。</summary>
public static class AudioDeviceSelectionPolicy
{
    public const string AutoTag = "auto";

    public static AudioDeviceComboModel Build(
        IReadOnlyList<AudioDeviceOption> probedDevices,
        bool probeSucceeded,
        string? audioOutput,
        string? savedDevice,
        bool probeInProgress = false,
        bool previousDeviceMismatch = false)
    {
        var output = PlaybackOptions.NormalizeAudioOutput(audioOutput);
        var rawSaved = PlaybackOptions.NormalizeAudioDevice(savedDevice);
        var compatibleSaved = PlaybackOptions.NormalizeAudioDeviceForOutput(output, rawSaved);
        var savedDeviceMismatch = rawSaved.Length > 0 && compatibleSaved.Length == 0;
        IReadOnlyList<AudioDeviceOption> devices = probeSucceeded
            ? PlaybackOptions.FilterAudioDevicesForOutput(probedDevices, output)
            : Array.Empty<AudioDeviceOption>();
        var savedFound = compatibleSaved.Length == 0 ||
                         devices.Any(device => string.Equals(device.Name, compatibleSaved, StringComparison.Ordinal));
        var savedFallback = compatibleSaved.Length > 0 && !savedFound ? compatibleSaved : null;
        var selectedTag = compatibleSaved.Length > 0 ? compatibleSaved : AutoTag;
        string statusText;
        if (probeInProgress)
        {
            statusText = savedDeviceMismatch
                ? "正在枚举音频输出设备…原音频设备与当前音频后端不匹配，已切回自动选择。"
                : "正在枚举音频输出设备…";
        }
        else if (savedDeviceMismatch)
        {
            statusText = "已保存的音频设备与当前音频后端不匹配，已切回自动选择。";
        }
        else if (!probeSucceeded)
        {
            statusText = compatibleSaved.Length > 0
                ? "枚举音频输出设备失败，保留已保存设备。"
                : "枚举音频输出设备失败，仅使用自动选择。";
        }
        else if (devices.Count == 0)
        {
            statusText = output.Length == 0
                ? (compatibleSaved.Length > 0
                    ? "未检测到额外音频输出设备，保留已保存设备。"
                    : "未检测到额外音频输出设备，仅使用自动选择。")
                : (compatibleSaved.Length > 0
                    ? "当前音频后端下未检测到可用音频设备，保留已保存设备。"
                    : "当前音频后端下未检测到可用音频设备，仅使用自动选择。");
        }
        else
        {
            var baseStatus = output.Length == 0
                ? $"已检测到 {devices.Count} 个音频输出设备。"
                : $"当前音频后端下已检测到 {devices.Count} 个匹配音频设备。";
            statusText = savedFallback is not null
                ? baseStatus + "已保存设备当前未检测到，保留已保存设备。"
                : baseStatus;
        }
        if (previousDeviceMismatch)
        {
            statusText += "原音频设备与当前音频后端不匹配，已切回自动选择。";
        }
        return new AudioDeviceComboModel(devices, selectedTag, savedFallback, savedDeviceMismatch, statusText);
    }
}
