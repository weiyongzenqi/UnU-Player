using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace UnUPlayer.App.Services;

/// <summary>枚举 Windows 系统字体 family 名（GDI EnumFontFamiliesEx），供设置页系统字体选择。</summary>
public static unsafe class SubtitleSystemFonts
{
    private const byte DefaultCharset = 1;

    public static IReadOnlyList<string> EnumerateSystemFontFamilies()
    {
        var hdc = GetDC(IntPtr.Zero);
        if (hdc == IntPtr.Zero) return [];
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var handle = GCHandle.Alloc(names);
        try
        {
            var logFont = new LogFontW { CharacterSet = DefaultCharset };
            EnumFontFamiliesEx(hdc, &logFont, &EnumFontCallback, GCHandle.ToIntPtr(handle), 0);
        }
        finally
        {
            handle.Free();
            ReleaseDC(IntPtr.Zero, hdc);
        }
        return names
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int EnumFontCallback(LogFontW* lpelfe, IntPtr lpntme, uint fontType, IntPtr lParam)
    {
        try
        {
            if (lpelfe is null || lParam == IntPtr.Zero) return 1;
            if (GCHandle.FromIntPtr(lParam).Target is not HashSet<string> names) return 1;
            var span = new ReadOnlySpan<char>(lpelfe->FaceName, 32);
            var terminator = span.IndexOf('\0');
            if (terminator >= 0) span = span[..terminator];
            var name = new string(span).Trim();
            if (name.Length == 0 || name.StartsWith('@')) return 1;
            for (var i = 0; i < name.Length; i++)
            {
                if (char.IsControl(name[i])) return 1;
            }
            names.Add(name);
        }
        catch
        {
            // 字体枚举回调异常不影响系统字体列表加载。
        }
        return 1;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private unsafe struct LogFontW
    {
        public int Height;
        public int Width;
        public int Escapement;
        public int Orientation;
        public int Weight;
        public byte Italic;
        public byte Underline;
        public byte StrikeOut;
        public byte CharacterSet;
        public byte OutPrecision;
        public byte ClipPrecision;
        public byte Quality;
        public byte PitchAndFamily;
        public fixed char FaceName[32];
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDc);

    [DllImport("gdi32.dll", EntryPoint = "EnumFontFamiliesExW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
    private static extern int EnumFontFamiliesEx(
        IntPtr hdc,
        LogFontW* lpLogfont,
        delegate* unmanaged[Stdcall]<LogFontW*, IntPtr, uint, IntPtr, int> callback,
        IntPtr lParam,
        uint flags);
}
