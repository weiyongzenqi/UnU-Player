using System.Diagnostics;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Player;

/// <summary>仅在冒烟诊断时由渲染线程累计墙钟耗时。退出时一次写入，避免逐帧日志影响调度。</summary>
internal sealed class RenderLoopMeter
{
    private readonly long _start = Stopwatch.GetTimestamp();
    private long _waitTicks, _videoTicks, _presentTicks;
    private int _display, _wake, _timeout;

    internal void RecordWait(long start, int result, bool displayClock)
    {
        _waitTicks += Stopwatch.GetTimestamp() - start;
        if (result == WaitHandle.WaitTimeout) _timeout++;
        else if (displayClock && result == 1) _display++;
        else if (result > 0) _wake++;
    }

    internal void RecordVideo(long start) => _videoTicks += Stopwatch.GetTimestamp() - start;

    internal void RecordPresent(long start, long end) => _presentTicks += end - start;

    internal void Report()
    {
        static double Ms(long ticks) => 1000d * ticks / Stopwatch.Frequency;
        AppLog.Info($"渲染循环唤醒 显示={_display} 更新={_wake} 超时={_timeout}，" +
            $"总计={Ms(Stopwatch.GetTimestamp() - _start):0}ms 等待={Ms(_waitTicks):0}ms " +
            $"视频={Ms(_videoTicks):0}ms 呈现={Ms(_presentTicks):0}ms");
    }
}
