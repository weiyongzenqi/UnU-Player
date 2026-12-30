using System.Runtime.InteropServices;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Player;

/// <summary>
/// 读取 libmpv 的节点型属性（track-list / chapter-list / metadata 等）。
/// mpv_get_property_string 不保证复杂属性可解析，必须用 MPV_FORMAT_NODE 取节点树再释放。
/// 仅在事件线程调用（与其它普通 mpv API 同线程）。
/// </summary>
internal static class MpvNodeReader
{
    private const string Dll = "libmpv-2.dll";
    private const int FormatNone = 0;
    private const int FormatString = 1;
    private const int FormatFlag = 3;
    private const int FormatInt64 = 4;
    private const int FormatDouble = 5;
    private const int FormatNode = 6;
    private const int FormatNodeArray = 7;
    private const int FormatNodeMap = 8;

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct MpvNode
    {
        [FieldOffset(0)] public IntPtr Pointer;
        [FieldOffset(0)] public int Flag;
        [FieldOffset(0)] public long Int64;
        [FieldOffset(0)] public double Double;
        [FieldOffset(8)] public int Format;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MpvNodeList
    {
        public int Num;
        public IntPtr Values;
        public IntPtr Keys;
    }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int mpv_get_property(
        IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format, out MpvNode data);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void mpv_free_node_contents(ref MpvNode node);

    /// <summary>
    /// 读取节点属性并转换为托管对象树: string/bool/long/double/List&lt;object?&gt;/Dictionary&lt;string, object?&gt;。
    /// 读取失败返回 null。
    /// </summary>
    public static object? GetProperty(IntPtr mpv, string name)
    {
        if (mpv == IntPtr.Zero) return null;
        var result = mpv_get_property(mpv, name, FormatNode, out var node);
        if (result < 0) return null;
        try
        {
            return ConvertNode(ref node);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"读取 mpv 属性节点失败 {name}: {ex.Message}");
            return null;
        }
        finally
        {
            mpv_free_node_contents(ref node);
        }
    }

    private static object? ConvertNode(ref MpvNode node)
    {
        switch (node.Format)
        {
            case FormatNone:
                return null;
            case FormatString:
                return node.Pointer == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(node.Pointer);
            case FormatFlag:
                return node.Flag != 0;
            case FormatInt64:
                return node.Int64;
            case FormatDouble:
                return node.Double;
            case FormatNode:
                if (node.Pointer == IntPtr.Zero) return null;
                {
                    var inner = Marshal.PtrToStructure<MpvNode>(node.Pointer);
                    return ConvertNode(ref inner);
                }
            case FormatNodeArray:
                return ConvertArray(node.Pointer);
            case FormatNodeMap:
                return ConvertMap(node.Pointer);
            default:
                return null;
        }
    }

    private static List<object?> ConvertArray(IntPtr listPtr)
    {
        var items = new List<object?>();
        if (listPtr == IntPtr.Zero) return items;
        var list = Marshal.PtrToStructure<MpvNodeList>(listPtr);
        var nodeSize = Marshal.SizeOf<MpvNode>();
        for (var i = 0; i < list.Num; i++)
        {
            var child = Marshal.PtrToStructure<MpvNode>(IntPtr.Add(list.Values, i * nodeSize));
            items.Add(ConvertNode(ref child));
        }
        return items;
    }

    private static Dictionary<string, object?> ConvertMap(IntPtr listPtr)
    {
        var map = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (listPtr == IntPtr.Zero) return map;
        var list = Marshal.PtrToStructure<MpvNodeList>(listPtr);
        var nodeSize = Marshal.SizeOf<MpvNode>();
        for (var i = 0; i < list.Num; i++)
        {
            var keyPtr = Marshal.ReadIntPtr(list.Keys, i * IntPtr.Size);
            var key = keyPtr == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUTF8(keyPtr) ?? string.Empty;
            var child = Marshal.PtrToStructure<MpvNode>(IntPtr.Add(list.Values, i * nodeSize));
            map[key] = ConvertNode(ref child);
        }
        return map;
    }
}
