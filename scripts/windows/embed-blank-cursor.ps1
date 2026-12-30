[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$Exe,
    [Parameter(Mandatory = $true)]
    [string]$Cursor,
    [int]$ResourceId = 1000
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $Exe -PathType Leaf)) {
    throw "未找到入口可执行文件: $Exe"
}
if (-not (Test-Path -LiteralPath $Cursor -PathType Leaf)) {
    throw "未找到透明光标文件: $Cursor"
}
if ($ResourceId -lt 1 -or $ResourceId -gt 65535) {
    throw "光标资源 ID 超出范围: $ResourceId"
}

# Win32Resource 与 ApplicationIcon 不能同时交给 C# 编译器，因此在 apphost 生成后
# 用 UpdateResource 向入口 exe 写入 RT_CURSOR 与 RT_GROUP_CURSOR（语言中性）。
Add-Type @"
using System;
using System.IO;
using System.Runtime.InteropServices;

public static class BlankCursorResourceUpdater
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr BeginUpdateResourceW(string fileName, bool deleteExistingResources);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UpdateResourceW(
        IntPtr hUpdate, IntPtr lpType, IntPtr lpName, ushort wLanguage, byte[] lpData, uint cbData);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EndUpdateResourceW(IntPtr hUpdate, bool discard);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryExW(string fileName, IntPtr hFile, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr hModule);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindResourceW(IntPtr hModule, IntPtr lpName, IntPtr lpType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LoadResource(IntPtr hModule, IntPtr hResInfo);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SizeofResource(IntPtr hModule, IntPtr hResInfo);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LockResource(IntPtr hResData);

    private const uint LoadLibraryAsDataFile = 0x00000002;

    private sealed class Payload
    {
        public byte[] Image = Array.Empty<byte>();
        public byte[] Group = Array.Empty<byte>();
    }

    public static void Inject(string exePath, string cursorPath, ushort resourceId)
    {
        var payload = ReadPayload(cursorPath, resourceId);
        // 增量构建重复执行时，资源已完整匹配就跳过写盘，避免占用中的 exe 被重写失败。
        if (IsInjected(exePath, payload, resourceId)) return;

        var handle = BeginUpdateResourceW(exePath, false);
        if (handle == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            throw new InvalidOperationException(error == 32
                ? "入口 exe 正在运行或被占用，请先退出程序后再构建: " + error
                : "打开入口 exe 资源失败: " + error);
        }
        try
        {
            if (!UpdateResourceW(handle, (IntPtr)1, (IntPtr)resourceId, 0,
                    payload.Image, (uint)payload.Image.Length))
            {
                throw new InvalidOperationException(
                    "写入 RT_CURSOR 失败: " + Marshal.GetLastWin32Error());
            }
            if (!UpdateResourceW(handle, (IntPtr)12, (IntPtr)resourceId, 0,
                    payload.Group, (uint)payload.Group.Length))
            {
                throw new InvalidOperationException(
                    "写入 RT_GROUP_CURSOR 失败: " + Marshal.GetLastWin32Error());
            }
        }
        catch
        {
            EndUpdateResourceW(handle, true);
            throw;
        }
        if (!EndUpdateResourceW(handle, false)) throw new InvalidOperationException(
            "提交入口 exe 资源失败: " + Marshal.GetLastWin32Error());
    }

    private static bool IsInjected(string exePath, Payload payload, ushort resourceId)
    {
        var module = LoadLibraryExW(exePath, IntPtr.Zero, LoadLibraryAsDataFile);
        if (module == IntPtr.Zero) return false;
        try
        {
            return ResourceEquals(module, (IntPtr)1, resourceId, payload.Image) &&
                ResourceEquals(module, (IntPtr)12, resourceId, payload.Group);
        }
        finally
        {
            FreeLibrary(module);
        }
    }

    private static bool ResourceEquals(IntPtr module, IntPtr type, ushort resourceId, byte[] expected)
    {
        var info = FindResourceW(module, (IntPtr)resourceId, type);
        if (info == IntPtr.Zero) return false;
        var size = SizeofResource(module, info);
        if (size == 0 || size != (uint)expected.Length) return false;
        var handle = LoadResource(module, info);
        if (handle == IntPtr.Zero) return false;
        var data = LockResource(handle);
        if (data == IntPtr.Zero) return false;
        var buffer = new byte[expected.Length];
        Marshal.Copy(data, buffer, 0, buffer.Length);
        for (var i = 0; i < buffer.Length; i++)
        {
            if (buffer[i] != expected[i]) return false;
        }
        return true;
    }

    private static Payload ReadPayload(string cursorPath, ushort resourceId)
    {
        var file = File.ReadAllBytes(cursorPath);
        if (file.Length < 40 ||
            BitConverter.ToUInt16(file, 0) != 0 ||
            BitConverter.ToUInt16(file, 2) != 2 ||
            BitConverter.ToUInt16(file, 4) != 1)
        {
            throw new InvalidOperationException("透明光标文件不是单图像 CUR 格式。");
        }
        var bytesInRes = BitConverter.ToInt32(file, 14);
        var imageOffset = BitConverter.ToInt32(file, 18);
        if (bytesInRes <= 40 || imageOffset < 22 || imageOffset + bytesInRes > file.Length)
        {
            throw new InvalidOperationException("透明光标文件尺寸字段无效。");
        }

        var dib = new byte[bytesInRes];
        Array.Copy(file, imageOffset, dib, 0, bytesInRes);
        var dibWidth = BitConverter.ToInt32(dib, 4);
        var dibHeight = BitConverter.ToInt32(dib, 8);
        if (dibWidth <= 0 || dibHeight <= 0 || (dibHeight & 1) != 0)
        {
            throw new InvalidOperationException("透明光标 DIB 尺寸字段无效。");
        }
        // PE 的 RT_CURSOR 数据以热点坐标开头，随后才是 DIB 像素与掩码。
        var image = new byte[4 + bytesInRes];
        Array.Copy(file, 10, image, 0, 4);
        Array.Copy(dib, 0, image, 4, bytesInRes);

        // RT_GROUP_CURSOR 目录项记录逻辑宽高，DIB 高度包含 XOR 与 AND 两份掩码。
        var group = new byte[20];
        Array.Copy(file, 0, group, 0, 6);
        CopyWord(group, 6, (ushort)dibWidth);
        CopyWord(group, 8, (ushort)(dibHeight / 2));
        CopyWord(group, 10, BitConverter.ToUInt16(dib, 12));
        CopyWord(group, 12, BitConverter.ToUInt16(dib, 14));
        Array.Copy(BitConverter.GetBytes(image.Length), 0, group, 14, 4);
        CopyWord(group, 18, resourceId);
        return new Payload { Image = image, Group = group };
    }

    private static void CopyWord(byte[] target, int offset, ushort value)
    {
        target[offset] = (byte)value;
        target[offset + 1] = (byte)(value >> 8);
    }
}
"@

$exePath = (Resolve-Path -LiteralPath $Exe).Path
$cursorPath = (Resolve-Path -LiteralPath $Cursor).Path
[BlankCursorResourceUpdater]::Inject($exePath, $cursorPath, [uint16]$ResourceId)
