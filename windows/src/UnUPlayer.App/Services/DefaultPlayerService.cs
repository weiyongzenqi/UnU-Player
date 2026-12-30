using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace UnUPlayer.App.Services;

/// <summary>
/// 默认播放器注册：仅在用户显式操作时写 HKCU 应用自有键，不触碰 UserChoice/HKLM；
/// 取消注册与卸载清理只删除本应用创建的键/值。
/// </summary>
public static class DefaultPlayerService
{
    public const string AppName = "UnU-Player";
    public const string ProgId = "UnU-Player.Video";
    private const string CapabilitiesSubKey = @"Software\UnU-Player\Capabilities";
    private const string AppSubKey = @"Software\UnU-Player";
    private const string RegisteredApplicationsPath = @"Software\RegisteredApplications";
    private const string ProgIdPath = @"Software\Classes\UnU-Player.Video";
    private const string AppRegistrationPath = @"Software\Classes\Applications\UnU-Player.exe";

    public static readonly string[] VideoExtensions =
    [
        ".mp4", ".mkv", ".webm", ".avi", ".mov", ".flv", ".m4v", ".mpg", ".mpeg",
        ".m2ts", ".ts", ".mts", ".vob", ".ogv", ".3gp", ".wmv", ".rm", ".rmvb",
    ];

    private static string ExePath => Environment.ProcessPath ?? string.Empty;

    public static bool IsRegistered()
    {
        try
        {
            using var registered = Registry.CurrentUser.OpenSubKey(RegisteredApplicationsPath);
            if (registered?.GetValue(AppName) is not string value) return false;
            using var caps = Registry.CurrentUser.OpenSubKey(CapabilitiesSubKey);
            return caps is not null && value.Contains("UnU-Player", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static (int Ours, int Total) CountDefaultAssociations()
    {
        var total = 0;
        var ours = 0;
        foreach (var ext in VideoExtensions)
        {
            total++;
            var progId = AssocQueryString(20 /* ASSOCSTR_PROGID */, ext);
            if (string.Equals(progId, ProgId, StringComparison.OrdinalIgnoreCase))
            {
                ours++;
                continue;
            }
            var exe = AssocQueryString(2 /* ASSOCSTR_EXECUTABLE */, ext);
            if (!string.IsNullOrEmpty(exe) && !string.IsNullOrEmpty(ExePath) &&
                string.Equals(Path.GetFullPath(exe.Trim('"')), Path.GetFullPath(ExePath), StringComparison.OrdinalIgnoreCase))
            {
                ours++;
            }
        }
        return (ours, total);
    }

    public static string GetStatusText() => GetStatus().Text;

    public static (string Text, bool Registered) GetStatus()
    {
        var registered = IsRegistered();
        var (ours, total) = CountDefaultAssociations();
        var text = ours >= total ? $"已是系统默认视频播放器（{ours}/{total}）"
            : ours > 0 ? $"已注册；当前有 {ours}/{total} 个视频扩展名默认由 UnU-Player 打开"
            : registered ? "已注册为候选播放器；请在 Windows 默认应用设置中选择 UnU-Player"
            : "未注册（点击注册后需在 Windows 默认应用设置中确认）";
        return (text, registered);
    }

    public static bool Register(out string error)
    {
        error = string.Empty;
        var exe = ExePath;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
        {
            error = "无法确定当前程序路径";
            return false;
        }
        var command = $"\"{exe}\" \"%1\"";
        var icon = $"\"{exe}\",0";
        try
        {
            using (var caps = Registry.CurrentUser.CreateSubKey(CapabilitiesSubKey, writable: true))
            {
                caps.SetValue("ApplicationName", AppName, RegistryValueKind.String);
                caps.SetValue("ApplicationDescription", "UnU-Player 动画媒体库播放器", RegistryValueKind.String);
                caps.SetValue("ApplicationIcon", icon, RegistryValueKind.String);
                using var fa = caps.CreateSubKey("FileAssociations", writable: true);
                foreach (var ext in VideoExtensions)
                {
                    fa.SetValue(ext, ProgId, RegistryValueKind.String);
                }
            }

            using (var registered = Registry.CurrentUser.CreateSubKey(RegisteredApplicationsPath, writable: true))
            {
                registered.SetValue(AppName, CapabilitiesSubKey, RegistryValueKind.String);
            }

            using (var prog = Registry.CurrentUser.CreateSubKey(ProgIdPath, writable: true))
            {
                prog.SetValue(string.Empty, "UnU-Player 视频文件", RegistryValueKind.String);
                prog.SetValue("FriendlyTypeName", "UnU-Player 视频文件", RegistryValueKind.String);
                using (var iconKey = prog.CreateSubKey("DefaultIcon", writable: true))
                {
                    iconKey.SetValue(string.Empty, icon, RegistryValueKind.String);
                }
                using (var cmd = prog.CreateSubKey(@"shell\open\command", writable: true))
                {
                    cmd.SetValue(string.Empty, command, RegistryValueKind.String);
                }
            }

            using (var app = Registry.CurrentUser.CreateSubKey(AppRegistrationPath, writable: true))
            {
                app.SetValue("FriendlyAppName", AppName, RegistryValueKind.String);
                using (var cmd = app.CreateSubKey(@"shell\open\command", writable: true))
                {
                    cmd.SetValue(string.Empty, command, RegistryValueKind.String);
                }
                using (var supported = app.CreateSubKey("SupportedTypes", writable: true))
                {
                    foreach (var ext in VideoExtensions)
                    {
                        supported.SetValue(ext, string.Empty, RegistryValueKind.String);
                    }
                }
            }

            // 仅添加本应用具名值，不写 (Default)，不触碰 UserChoice。
            foreach (var ext in VideoExtensions)
            {
                var extKeyPath = $@"Software\Classes\{ext}";
                using var extKey = Registry.CurrentUser.CreateSubKey(extKeyPath, writable: true);
                using var openWith = extKey.CreateSubKey("OpenWithProgids", writable: true);
                openWith.SetValue(ProgId, string.Empty, RegistryValueKind.String);
            }

            AppLog.Info($"默认播放器注册完成: {exe}");
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            AppLog.Error("默认播放器注册失败", ex);
            return false;
        }
    }

    public static bool Unregister(out string error)
    {
        error = string.Empty;
        try
        {
            using (var registered = Registry.CurrentUser.OpenSubKey(RegisteredApplicationsPath, writable: true))
            {
                registered?.DeleteValue(AppName, throwOnMissingValue: false);
            }

            TryDeleteTree(ProgIdPath);
            TryDeleteTree(AppRegistrationPath);
            TryDeleteTree(CapabilitiesSubKey);
            TryDeleteEmptyKey(AppSubKey);

            foreach (var ext in VideoExtensions)
            {
                var extKeyPath = $@"Software\Classes\{ext}";
                var extensionKeyBecameEmpty = false;
                using (var extKey = Registry.CurrentUser.OpenSubKey(extKeyPath, writable: true))
                {
                    if (extKey is null) continue;
                    using (var openWith = extKey.OpenSubKey("OpenWithProgids", writable: true))
                    {
                        openWith?.DeleteValue(ProgId, throwOnMissingValue: false);
                    }
                    TryDeleteEmptySubKey(extKey, "OpenWithProgids");
                    extensionKeyBecameEmpty = IsKeyEmpty(extKey);
                }
                if (extensionKeyBecameEmpty)
                {
                    TryDeleteEmptyKey(extKeyPath);
                }
            }

            AppLog.Info("默认播放器注册已取消");
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            AppLog.Error("取消默认播放器注册失败", ex);
            return false;
        }
    }

    public static bool OpenDefaultAppsSettings(out string error)
    {
        error = string.Empty;
        try
        {
            var osBuild = Environment.OSVersion.Version.Build;
            var uri = osBuild >= 22000
                ? $"ms-settings:defaultapps?registeredAppUser={Uri.EscapeDataString(AppName)}"
                : "ms-settings:defaultapps";
            Process.Start(new ProcessStartInfo
            {
                FileName = uri,
                UseShellExecute = true,
            });
            AppLog.Info($"打开系统默认应用设置: {uri}");
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            AppLog.Error("打开系统默认应用设置失败", ex);
            return false;
        }
    }

    private static string? AssocQueryString(int assocStr, string extension)
    {
        try
        {
            var buffer = new StringBuilder(1024);
            var length = (uint)buffer.Capacity;
            var hr = AssocQueryStringW(0, assocStr, extension, null, buffer, ref length);
            return hr == 0 ? buffer.ToString() : null;
        }
        catch
        {
            return null;
        }
    }

    private static void TryDeleteTree(string subKeyPath)
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(subKeyPath, throwOnMissingSubKey: false);
        }
        catch
        {
            // ignore missing/inaccessible
        }
    }

    private static void TryDeleteEmptyKey(string subKeyPath)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKeyPath, writable: true);
            if (key is not null && IsKeyEmpty(key))
            {
                key.Dispose();
                Registry.CurrentUser.DeleteSubKey(subKeyPath, throwOnMissingSubKey: false);
            }
        }
        catch
        {
            // ignore
        }
    }

    private static void TryDeleteEmptySubKey(RegistryKey parent, string subKeyName)
    {
        try
        {
            using var sub = parent.OpenSubKey(subKeyName, writable: true);
            if (sub is not null && IsKeyEmpty(sub))
            {
                sub.Dispose();
                parent.DeleteSubKey(subKeyName, throwOnMissingSubKey: false);
            }
        }
        catch
        {
            // ignore
        }
    }

    private static bool IsKeyEmpty(RegistryKey key)
    {
        try
        {
            return key.ValueCount == 0 && key.SubKeyCount == 0;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int AssocQueryStringW(
        uint flags,
        int str,
        string pszAssoc,
        string? pszExtra,
        StringBuilder pszOut,
        ref uint pcchOut);
}
