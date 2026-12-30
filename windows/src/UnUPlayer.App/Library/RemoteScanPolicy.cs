using System.Diagnostics;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Library;

/// <summary>每个远程库启动时取一次设置快照。目录、元数据和未命中缓存的图片共用请求间隔。</summary>
internal sealed class RemoteScanPolicy
{
    internal int Concurrency { get; }
    internal int MaxDepth { get; }
    internal TimeSpan Timeout { get; init; }
    private readonly int _intervalMs;
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private readonly SemaphoreSlim _slots;
    private long? _lastStart;

    internal RemoteScanPolicy(LibrarySettings settings)
    {
        Concurrency = Math.Clamp(settings.ScanConcurrency, 1, 8);
        MaxDepth = Math.Clamp(settings.ScanDepth, 1, 32);
        Timeout = TimeSpan.FromSeconds(Math.Clamp(settings.ScanTimeoutSeconds, 60, 1800));
        _intervalMs = Math.Clamp(settings.ScanRequestIntervalMs, 0, 2000);
        _slots = new(Concurrency, Concurrency);
    }

    // 海报读取与后续目录、单集元数据可以交叠，三者共用用户设定的总并发上限。
    internal async ValueTask<Slot> BeginRequestAsync(CancellationToken ct)
    {
        await _slots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await BeforeRequestAsync(ct).ConfigureAwait(false);
            return new Slot(_slots);
        }
        catch
        {
            _slots.Release();
            throw;
        }
    }

    internal readonly struct Slot(SemaphoreSlim slots) : IDisposable
    {
        public void Dispose() => slots?.Release();
    }

    // 只串行安排起点，不持有网络读取锁。取消的等待者不占后续请求的配额。
    private async ValueTask BeforeRequestAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_intervalMs == 0) return;
        await _startGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_lastStart is { } previous)
            {
                double remaining;
                while ((remaining = _intervalMs - Stopwatch.GetElapsedTime(previous).TotalMilliseconds) > 0)
                    await Task.Delay((int)Math.Ceiling(remaining), ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            _lastStart = Stopwatch.GetTimestamp();
        }
        finally { _startGate.Release(); }
    }
}
