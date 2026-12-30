using System.Runtime.InteropServices;

namespace UnUPlayer.App.Player;

internal static unsafe class MpvNative
{
    public const string Dll = "libmpv-2.dll";

    // mpv_format
    public const int MPV_FORMAT_NONE = 0;
    public const int MPV_FORMAT_STRING = 1;
    public const int MPV_FORMAT_FLAG = 3;
    public const int MPV_FORMAT_INT64 = 4;
    public const int MPV_FORMAT_DOUBLE = 5;

    // mpv_event_id
    public const int MPV_EVENT_NONE = 0;
    public const int MPV_EVENT_SHUTDOWN = 1;
    public const int MPV_EVENT_START_FILE = 6;
    public const int MPV_EVENT_END_FILE = 7;
    public const int MPV_EVENT_FILE_LOADED = 8;
    public const int MPV_EVENT_VIDEO_RECONFIG = 17;
    public const int MPV_EVENT_AUDIO_RECONFIG = 18;
    public const int MPV_EVENT_SEEK = 20;
    public const int MPV_EVENT_PLAYBACK_RESTART = 21;
    public const int MPV_EVENT_PROPERTY_CHANGE = 22;

    // mpv_render_param_type
    public const int MPV_RENDER_PARAM_INVALID = 0;
    public const int MPV_RENDER_PARAM_API_TYPE = 1;
    public const int MPV_RENDER_PARAM_ADVANCED_CONTROL = 10;
    public const int MPV_RENDER_PARAM_D3D11_INIT_PARAMS = 21;
    public const int MPV_RENDER_PARAM_D3D11_FBO = 22;
    public const int MPV_RENDER_PARAM_RENDERER = 23;

    public const ulong MPV_RENDER_UPDATE_FRAME = 1;

    public const int MPV_END_FILE_REASON_EOF = 0;
    public const int MPV_END_FILE_REASON_STOP = 2;
    public const int MPV_END_FILE_REASON_QUIT = 3;
    public const int MPV_END_FILE_REASON_ERROR = 4;
    public const int MPV_END_FILE_REASON_REDIRECT = 5;

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvRenderParam
    {
        public int Type;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvD3D11InitParams
    {
        public IntPtr Device;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvD3D11Fbo
    {
        public IntPtr Texture;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvEvent
    {
        public int EventId;
        public int Error;
        public ulong ReplyUserData;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvEventProperty
    {
        public IntPtr Name;
        public int Format;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvEventEndFile
    {
        public int Reason;
        public int Error;
        public long PlaylistEntryId;
        public long PlaylistInsertId;
        public int PlaylistInsertNumEntries;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void MpvRenderUpdateFn(IntPtr ctx);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void MpvWakeupFn(IntPtr ctx);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern IntPtr mpv_create();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int mpv_initialize(IntPtr ctx);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern void mpv_terminate_destroy(IntPtr ctx);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int mpv_set_option_string(
        IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int mpv_set_property_string(
        IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern IntPtr mpv_get_property_string(
        IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern void mpv_free(IntPtr data);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int mpv_command(IntPtr ctx, IntPtr[] args);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int mpv_command_string(
        IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string command);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern void mpv_set_wakeup_callback(IntPtr ctx, MpvWakeupFn callback, IntPtr callbackCtx);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int mpv_observe_property(
        IntPtr ctx, ulong replyUserData, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern IntPtr mpv_wait_event(IntPtr ctx, double timeout);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern IntPtr mpv_error_string(int error);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int mpv_render_context_create(out IntPtr res, IntPtr mpv, MpvRenderParam[] parameters);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern void mpv_render_context_set_update_callback(
        IntPtr ctx, MpvRenderUpdateFn callback, IntPtr callbackCtx);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern ulong mpv_render_context_update(IntPtr ctx);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int mpv_render_context_render(IntPtr ctx, MpvRenderParam* parameters);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern void mpv_render_context_report_swap(IntPtr ctx);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern void mpv_render_context_free(IntPtr ctx);

    public static int CreateRenderContext(
        out IntPtr renderContext,
        IntPtr mpv,
        IntPtr d3d11Device,
        string rendererName)
    {
        renderContext = IntPtr.Zero;
        var apiTypePtr = Marshal.StringToCoTaskMemUTF8("d3d11");
        var rendererPtr = Marshal.StringToCoTaskMemUTF8(rendererName);
        var advanced = 1;
        var advancedPtr = Marshal.AllocHGlobal(sizeof(int));
        Marshal.WriteInt32(advancedPtr, advanced);
        var initParams = new MpvD3D11InitParams { Device = d3d11Device };
        var initParamsPtr = Marshal.AllocHGlobal(Marshal.SizeOf<MpvD3D11InitParams>());
        Marshal.StructureToPtr(initParams, initParamsPtr, false);
        try
        {
            var parameters = new[]
            {
                new MpvRenderParam { Type = MPV_RENDER_PARAM_API_TYPE, Data = apiTypePtr },
                new MpvRenderParam { Type = MPV_RENDER_PARAM_D3D11_INIT_PARAMS, Data = initParamsPtr },
                new MpvRenderParam { Type = MPV_RENDER_PARAM_RENDERER, Data = rendererPtr },
                new MpvRenderParam { Type = MPV_RENDER_PARAM_ADVANCED_CONTROL, Data = advancedPtr },
                new MpvRenderParam { Type = MPV_RENDER_PARAM_INVALID, Data = IntPtr.Zero },
            };
            return mpv_render_context_create(out renderContext, mpv, parameters);
        }
        finally
        {
            Marshal.FreeCoTaskMem(apiTypePtr);
            Marshal.FreeCoTaskMem(rendererPtr);
            Marshal.FreeHGlobal(advancedPtr);
            Marshal.FreeHGlobal(initParamsPtr);
        }
    }

    public static int Command(IntPtr mpv, params string[] args)
    {
        var ptrs = new IntPtr[args.Length + 1];
        var allocated = new IntPtr[args.Length];
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                allocated[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
                ptrs[i] = allocated[i];
            }
            ptrs[args.Length] = IntPtr.Zero;
            return mpv_command(mpv, ptrs);
        }
        finally
        {
            foreach (var ptr in allocated)
            {
                if (ptr != IntPtr.Zero) Marshal.FreeCoTaskMem(ptr);
            }
        }
    }

    public static string GetPropertyString(IntPtr mpv, string name) =>
        TryGetPropertyString(mpv, name, out var value) ? value : string.Empty;

    /// <summary>读取字符串属性；读取失败与真实空字符串可区分。</summary>
    public static bool TryGetPropertyString(IntPtr mpv, string name, out string value)
    {
        var ptr = mpv_get_property_string(mpv, name);
        if (ptr == IntPtr.Zero)
        {
            value = string.Empty;
            return false;
        }
        try
        {
            value = Marshal.PtrToStringUTF8(ptr) ?? string.Empty;
            return true;
        }
        finally
        {
            mpv_free(ptr);
        }
    }

    public static string ErrorString(int error)
    {
        var ptr = mpv_error_string(error);
        return ptr == IntPtr.Zero ? $"error {error}" : Marshal.PtrToStringUTF8(ptr) ?? $"error {error}";
    }
}
