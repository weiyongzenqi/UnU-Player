using UnUPlayer.App.Services;

namespace UnUPlayer.App.Player;

/// <summary>音频设备探测结果；Succeeded 区分探测失败与成功但无额外设备。</summary>
public sealed record AudioDeviceProbeResult(bool Succeeded, IReadOnlyList<AudioDeviceOption> Devices)
{
    public static AudioDeviceProbeResult Failure { get; } =
        new(false, Array.Empty<AudioDeviceOption>());
}

/// <summary>
/// 通过独立轻量 libmpv 实例读取 audio-device-list 供设置页选择音频输出设备；
/// 关闭配置文件读取与终端，使用空视频输出，不创建渲染上下文，完成后立即销毁实例。
/// 同步方法由调用方在后台线程执行。
/// </summary>
public static class AudioDeviceProbe
{
    public static AudioDeviceProbeResult Enumerate()
    {
        var mpv = IntPtr.Zero;
        try
        {
            mpv = MpvNative.mpv_create();
            if (mpv == IntPtr.Zero)
            {
                AppLog.Warn("枚举音频设备失败: mpv_create 返回空");
                return AudioDeviceProbeResult.Failure;
            }
            MpvNative.mpv_set_option_string(mpv, "config", "no");
            MpvNative.mpv_set_option_string(mpv, "terminal", "no");
            MpvNative.mpv_set_option_string(mpv, "vo", "null");
            MpvNative.mpv_set_option_string(mpv, "ao", "wasapi");
            MpvNative.mpv_set_option_string(mpv, "idle", "yes");
            MpvNative.mpv_set_option_string(mpv, "audio-display", "no");
            MpvNative.mpv_set_option_string(mpv, "gpu-shader-cache", "no");
            MpvNative.mpv_set_option_string(mpv, "ytdl", "no");
            var init = MpvNative.mpv_initialize(mpv);
            if (init < 0)
            {
                AppLog.Warn($"枚举音频设备失败: mpv_initialize {MpvNative.ErrorString(init)}");
                return AudioDeviceProbeResult.Failure;
            }
            if (!MpvNative.TryGetPropertyString(mpv, "audio-device-list", out var json))
            {
                AppLog.Warn("枚举音频设备失败: 读取 audio-device-list 属性失败");
                return AudioDeviceProbeResult.Failure;
            }
            if (!AudioDeviceListParser.TryParse(json, out var devices))
            {
                AppLog.Warn("枚举音频设备失败: audio-device-list 不是有效 JSON 数组");
                return AudioDeviceProbeResult.Failure;
            }
            return new AudioDeviceProbeResult(true, devices);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"枚举音频设备异常: {ex.GetType().Name}");
            return AudioDeviceProbeResult.Failure;
        }
        finally
        {
            if (mpv != IntPtr.Zero)
            {
                try
                {
                    MpvNative.mpv_terminate_destroy(mpv);
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"释放音频枚举实例异常: {ex.GetType().Name}");
                }
            }
        }
    }
}
