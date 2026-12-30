using System.Globalization;

namespace UnUPlayer.App.Player;

/// <summary>分别统计新视频帧和实际合成的弹幕帧，暂停重绘不计入新视频帧。</summary>
internal readonly record struct VideoFrameSample(long Generation, long TicksMs, long Frames, long OverlayFrames = 0)
{
    internal double? OverlayFramesPerSecond(VideoFrameSample? previous) =>
        previous is { } start && start.Generation == Generation &&
        TicksMs > start.TicksMs && OverlayFrames >= start.OverlayFrames
            ? (OverlayFrames - start.OverlayFrames) * 1000d / (TicksMs - start.TicksMs)
            : null;

    internal double? FramesPerSecond(VideoFrameSample? previous) =>
        previous is { } start && start.Generation == Generation &&
        TicksMs > start.TicksMs && Frames >= start.Frames
            ? (Frames - start.Frames) * 1000d / (TicksMs - start.TicksMs)
            : null;
}

internal sealed record MediaTechnicalInfo(VideoFrameSample Sample, string Video, string Rendering, string Audio)
{
    private const string Unknown = "未知";

    // 仅读取固定的技术属性，不读取文件名、地址、标签、设备名或网络选项。
    internal static MediaTechnicalInfo Read(Func<string, string> get, string renderer,
        VideoFrameSample sample, VideoFrameSample? previous)
    {
        static string Identifier(string value) =>
            value.Length is > 0 and <= 48 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '+')
                ? value : Unknown;

        double? Positive(string key) =>
            double.TryParse(get(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            && double.IsFinite(value) && value > 0 ? value : null;

        string Bitrate(string key) => Positive(key) is double bits
            ? bits >= 1_000_000 ? $"{bits / 1_000_000:0.##} Mb/s" : $"{bits / 1000:0.#} kb/s"
            : Unknown;

        var size = Positive("width") is double w && Positive("height") is double h ? $"{w:0} × {h:0}" : Unknown;
        var sourceRate = Positive("container-fps") is double rate ? $"{rate:0.###} fps" : Unknown;
        var hwdec = Identifier(get("hwdec-current"));
        var decoder = hwdec == "no" ? "软件解码" : hwdec;
        var requested = Identifier(get("hwdec"));
        var rotation = get("video-params/rotate") switch
        {
            "0" => "0°", "90" => "90°", "180" => "180°", "270" => "270°", _ => Unknown,
        };
        // 此处是源视频传递函数，不能据此推断显示设备已启用 HDR 直通。
        var transfer = Identifier(get("video-params/gamma")) switch
        {
            "pq" or "st2084" => "HDR (PQ)",
            "hlg" => "HDR (HLG)",
            var value => value,
        };
        var speed = Positive("speed") is double rateValue ? $"{rateValue:0.##}×" : Unknown;
        var volume = double.TryParse(get("volume"), NumberStyles.Float, CultureInfo.InvariantCulture,
            out var level) && double.IsFinite(level) && level >= 0 ? $"{level:0.#}%" : Unknown;
        if (get("mute") == "yes") volume = "静音";
        var outputRate = size != Unknown && sample.FramesPerSecond(previous) is double fps ? $"{fps:0.#} fps" : Unknown;
        var overlayRate = sample.OverlayFramesPerSecond(previous) is double overlay
            ? $"{overlay:0.#} fps" : Unknown;
        var drops = long.TryParse(get("frame-drop-count"), NumberStyles.None, CultureInfo.InvariantCulture,
            out var count) ? count.ToString() : Unknown;
        var sampleRate = Positive("audio-params/samplerate") is double hz ? $"{hz:0} Hz" : Unknown;
        var channels = Positive("audio-params/channel-count") is double n ? $"{n:0}" : Unknown;
        return new(sample,
            $"编码　{Identifier(get("video-format"))}\n分辨率　{size}\n源帧率　{sourceRate}\n视频码率　{Bitrate("video-bitrate")}\n旋转　{rotation}\n传递函数　{transfer}",
            $"解码　{decoder}\n请求解码　{requested}\n渲染　D3D11 · {Identifier(renderer)}\n窗口输出　SDR · 8 位\n视频呈现　{outputRate}\n弹幕合成　{overlayRate}\n丢帧　{drops}\n速度　{speed}\n音量　{volume}",
            $"编码　{Identifier(get("audio-codec-name"))}\n采样率　{sampleRate}\n声道数　{channels}\n音频码率　{Bitrate("audio-bitrate")}");
    }
}

public sealed partial class PlayerSession
{
    internal void RequestTechnicalInfo(VideoFrameSample? previous, bool overlayOnly, CancellationToken token,
        Action<MediaTechnicalInfo?> complete)
    {
        var generation = LoadGeneration;
        QueueCommand(mpv =>
        {
            if (token.IsCancellationRequested) return;
            MediaTechnicalInfo? info = null;
            if (generation > 0 && generation == LoadGeneration && generation == _lastStartFileGeneration &&
                !HasPendingLoad && _activeEntryId != 0)
            {
                var sample = new VideoFrameSample(generation, Environment.TickCount64, DirectVideoFrames + CompositedVideoFrames, DanmakuOverlayFrames);
                // 单独显示浮层时只取已有计数，跳过详细媒体属性查询。
                info = overlayOnly ? new MediaTechnicalInfo(sample, "", "", "") :
                    MediaTechnicalInfo.Read(key => MpvNative.GetPropertyString(mpv, key), ActiveRenderer, sample, previous);
            }
            if (!token.IsCancellationRequested)
                RaiseOnUi(() => complete(generation == LoadGeneration ? info : null));
        });
    }
}
