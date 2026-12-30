using System.Reflection;
using UnUPlayer.App.MediaServer;

namespace UnUPlayer.App.Services;

/// <summary>Windows 媒体服务器客户端身份：设备 ID 持久化在设置中，版本取应用程序集信息版本。</summary>
public static class MediaServerClientIdentityProvider
{
    private static readonly object Gate = new();
    private static readonly Lazy<string> CachedClientVersion = new(
        ResolveClientVersionCore,
        LazyThreadSafetyMode.ExecutionAndPublication);

    public static MediaServerClientIdentity GetOrCreate()
    {
        lock (Gate)
        {
            var general = SettingsStore.Current.General;
            var deviceId = general.MediaServerDeviceId?.Trim();
            if (string.IsNullOrEmpty(deviceId) || !Guid.TryParse(deviceId, out _))
            {
                deviceId = Guid.NewGuid().ToString("D");
                general.MediaServerDeviceId = deviceId;
                SettingsStore.RequestSave();
            }
            return new MediaServerClientIdentity(
                ClientName: "UnU Player",
                ClientVersion: ResolveClientVersion(),
                DeviceName: "Windows",
                DeviceId: deviceId);
        }
    }

    public static string ResolveClientVersion() => CachedClientVersion.Value;

    private static string ResolveClientVersionCore()
    {
        try
        {
            var assembly = typeof(MediaServerClientIdentityProvider).Assembly;
            var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(informational)) return informational.Trim();
            var version = assembly.GetName().Version;
            if (version is not null) return $"{version.Major}.{version.Minor}.{version.Build}";
        }
        catch
        {
            // 回退到固定版本。
        }
        return "0.0.0";
    }
}
