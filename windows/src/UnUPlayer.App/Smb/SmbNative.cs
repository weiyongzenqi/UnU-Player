using System.Runtime.InteropServices;

namespace UnUPlayer.App.Smb;

/// <summary>
/// Windows 网络提供程序 SMB 临时连接 P/Invoke。
/// 只允许 CONNECT_TEMPORARY，确保 WNetAddConnection2W 不把凭据或映射写入注册表；
/// 不指定本地驱动器号，mpv 直接读取 UNC 路径。
/// </summary>
internal static class SmbNative
{
    internal const int NoError = 0;
    internal const int ResourceTypeDisk = 1;
    internal const int ConnectTemporary = 0x00000004;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct NetResource
    {
        public int Scope;
        public int Type;
        public int DisplayType;
        public int Usage;
        [MarshalAs(UnmanagedType.LPWStr)] public string? LocalName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? RemoteName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Comment;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Provider;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, EntryPoint = "WNetAddConnection2W")]
    internal static extern int WNetAddConnection2W(
        ref NetResource netResource,
        string? password,
        string? username,
        int flags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, EntryPoint = "WNetCancelConnection2W")]
    internal static extern int WNetCancelConnection2W(string name, int flags, [MarshalAs(UnmanagedType.Bool)] bool force);
}
