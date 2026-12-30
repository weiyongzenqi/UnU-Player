using UnUPlayer.App.Player;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class MediaTechnicalInfoTests
{
    [Fact]
    public void FrameRateUsesElapsedTimeAndNeverBridgesLoadsOrCounterResets()
    {
        var sample = new VideoFrameSample(7, 3500, 160);
        Assert.Equal(24d, sample.FramesPerSecond(new VideoFrameSample(7, 1000, 100)));
        Assert.Equal(0d, sample.FramesPerSecond(new VideoFrameSample(7, 2200, 160)));
        Assert.Null(sample.FramesPerSecond(null));
        Assert.Null(sample.FramesPerSecond(new VideoFrameSample(6, 1000, 100)));
        Assert.Null(sample.FramesPerSecond(new VideoFrameSample(7, 1000, 200)));
        Assert.Null(sample.FramesPerSecond(sample));
    }

    [Fact]
    public void ReportsVideoAudioAndActualOutputSeparatelyFromSourceRate()
    {
        var info = MediaTechnicalInfo.Read(key => key switch
        {
            "video-format" => "h264",
            "width" => "1920",
            "height" => "1080",
            "hwdec-current" => "d3d11va",
            "hwdec" => "auto-safe",
            "video-params/rotate" => "90",
            "video-params/gamma" => "pq",
            "speed" => "1.25",
            "volume" => "65",
            "mute" => "no",
            "container-fps" => "30.000000",
            "frame-drop-count" => "0",
            "audio-codec-name" => "aac",
            "audio-params/samplerate" => "48000",
            "audio-params/channel-count" => "2",
            "video-bitrate" => "4000000",
            "audio-bitrate" => "128000",
            _ => throw new InvalidOperationException("读取了未授权的属性"),
        }, "gpu-next", new(1, 2000, 49), new VideoFrameSample(1, 1000, 25));
        Assert.Contains("1920 × 1080", info.Video);
        Assert.Contains("30 fps", info.Video);
        Assert.Contains("4 Mb/s", info.Video);
        Assert.Contains("90°", info.Video);
        Assert.Contains("HDR (PQ)", info.Video);
        Assert.Contains("窗口输出　SDR · 8 位", info.Rendering);
        Assert.Contains("auto-safe", info.Rendering);
        Assert.Contains($"{1.25:0.##}×", info.Rendering);
        Assert.Contains("65%", info.Rendering);
        Assert.Contains("gpu-next", info.Rendering);
        Assert.Contains("d3d11va", info.Rendering);
        Assert.Contains("24 fps", info.Rendering);
        Assert.Contains("丢帧　0", info.Rendering);
        Assert.Contains("aac", info.Audio);
        Assert.Contains("48000 Hz", info.Audio);
        Assert.Contains("128 kb/s", info.Audio);
    }

    [Fact]
    public void SilentVolumeAndMuteAreDistinct()
    {
        MediaTechnicalInfo Read(string mute) => MediaTechnicalInfo.Read(key => key switch
        {
            "volume" => "0.000000",
            "mute" => mute,
            _ => "",
        }, "gpu", new(1, 1000, 0), null);
        Assert.Contains("音量　0%", Read("no").Rendering);
        Assert.Contains("音量　静音", Read("yes").Rendering);
    }

    [Fact]
    public void UnknownOrUnsafePropertiesNeverLeakAsTechnicalText()
    {
        var info = MediaTechnicalInfo.Read(key => key switch
        {
            "width" => "NaN",
            "height" => "Infinity",
            "hwdec-current" => "no",
            "audio-codec-name" => "Authorization: Bearer secret",
            _ => "https://name:secret@media.invalid/example?token=secret",
        }, "gpu", new(1, 1000, 0), null);
        Assert.Contains("未知", info.Video);
        Assert.Contains("软件解码", info.Rendering);
        Assert.Contains("未知", info.Audio);
        Assert.DoesNotContain("secret", info.ToString());
        Assert.DoesNotContain("https", info.ToString());
    }
}
