using System.Runtime.InteropServices;

namespace UnUPlayer.App.Services;

/// <summary>系统托盘图标：挂在主窗口子类上，左键单击/双击唤起主窗口，右键菜单显示/退出。</summary>
public sealed class SystemTrayIcon : IDisposable
{
    private const uint TrayIconId = 0x55;
    private const uint ShowCommand = 1;
    private const uint ExitCommand = 2;

    private readonly IntPtr _hwnd;
    private readonly Action _onShow;
    private readonly Action _onExit;
    private readonly NativeMethods.SUBCLASSPROC _subclassProc;
    private readonly IntPtr _hIcon;
    private readonly bool _ownsIcon;
    private bool _added;
    private bool _disposed;

    public SystemTrayIcon(IntPtr hwnd, Action onShow, Action onExit, string? iconPath = null)
    {
        _hwnd = hwnd;
        _onShow = onShow;
        _onExit = onExit;
        _subclassProc = WndProc;
        _hIcon = LoadTrayIcon(iconPath, out _ownsIcon);

        if (!NativeMethods.SetWindowSubclass(_hwnd, _subclassProc, (UIntPtr)TrayIconId, IntPtr.Zero))
        {
            AppLog.Warn($"SetWindowSubclass 失败: {Marshal.GetLastWin32Error()}");
        }

        var data = CreateData();
        _added = NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_ADD, ref data);
        if (!_added)
        {
            AppLog.Warn($"Shell_NotifyIcon 添加失败: {Marshal.GetLastWin32Error()}");
        }
    }

    private static IntPtr LoadTrayIcon(string? iconPath, out bool ownsIcon)
    {
        ownsIcon = false;
        if (!string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath))
        {
            var cx = Math.Max(16, NativeMethods.GetSystemMetrics(NativeMethods.SM_CXSMICON));
            var cy = Math.Max(16, NativeMethods.GetSystemMetrics(NativeMethods.SM_CYSMICON));
            var icon = NativeMethods.LoadImageW(IntPtr.Zero, iconPath, NativeMethods.IMAGE_ICON, cx, cy,
                NativeMethods.LR_LOADFROMFILE);
            if (icon != IntPtr.Zero)
            {
                ownsIcon = true;
                return icon;
            }
            AppLog.Warn($"加载托盘图标失败: {Marshal.GetLastWin32Error()}");
        }
        return NativeMethods.LoadIconW(IntPtr.Zero, (IntPtr)NativeMethods.IDI_APPLICATION);
    }

    private NativeMethods.NOTIFYICONDATAW CreateData()
    {
        var data = new NativeMethods.NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = TrayIconId,
            uFlags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP,
            uCallbackMessage = NativeMethods.WmTrayIcon,
            hIcon = _hIcon,
            szTip = "UnU-Player · 后台驻留",
            szInfo = string.Empty,
            szInfoTitle = string.Empty,
        };
        return data;
    }

    private IntPtr WndProc(
        IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData)
    {
        if (uMsg == NativeMethods.WmTrayIcon)
        {
            var mouseMessage = (int)(lParam.ToInt64() & 0xFFFF);
            if (mouseMessage is NativeMethods.WM_LBUTTONUP or NativeMethods.WM_LBUTTONDBLCLK)
            {
                _onShow();
                return IntPtr.Zero;
            }
            if (mouseMessage == NativeMethods.WM_RBUTTONUP)
            {
                ShowMenu();
                return IntPtr.Zero;
            }
        }
        return NativeMethods.DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private void ShowMenu()
    {
        var menu = NativeMethods.CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING, (UIntPtr)ShowCommand, "显示 UnU-Player");
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING, (UIntPtr)ExitCommand, "退出");
            NativeMethods.GetCursorPos(out var pt);
            NativeMethods.SetForegroundWindow(_hwnd);
            var cmd = NativeMethods.TrackPopupMenuEx(
                menu,
                NativeMethods.TPM_RETURNCMD | NativeMethods.TPM_RIGHTBUTTON | NativeMethods.TPM_NONOTIFY,
                pt.X, pt.Y, _hwnd, IntPtr.Zero);
            if (cmd == ShowCommand) _onShow();
            else if (cmd == ExitCommand) _onExit();
        }
        finally
        {
            NativeMethods.DestroyMenu(menu);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_added)
        {
            var data = CreateData();
            NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_DELETE, ref data);
            _added = false;
        }
        NativeMethods.RemoveWindowSubclass(_hwnd, _subclassProc, (UIntPtr)TrayIconId);
        if (_ownsIcon && _hIcon != IntPtr.Zero) NativeMethods.DestroyIcon(_hIcon);
    }
}
