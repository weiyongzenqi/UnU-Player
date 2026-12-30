using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Channels;

namespace UnUPlayer.App.Services;

/// <summary>应用日志级别：与 Android 程序日志级别语义一致，error/warn/info/debug/trace，默认 info。</summary>
public static class AppLogLevels
{
    public const string Error = "error";
    public const string Warn = "warn";
    public const string Info = "info";
    public const string Debug = "debug";
    public const string Trace = "trace";

    private static readonly string[] Values = [Error, Warn, Info, Debug, Trace];

    public static string Normalize(string? value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        foreach (var candidate in Values)
        {
            if (trimmed.Equals(candidate, StringComparison.OrdinalIgnoreCase)) return candidate;
        }
        return Info;
    }

    /// <summary>某条日志的严重度（越大越严重），用于按配置级别过滤。</summary>
    internal static int EntryRank(string level) => level switch
    {
        "TRACE" => 0,
        "DEBUG" => 1,
        "INFO" => 2,
        "WARN" => 3,
        _ => 4,
    };

    /// <summary>配置级别对应的最低写盘严重度：仅输出不低于该级别的日志。</summary>
    internal static int MinimumRank(string? value) => Normalize(value) switch
    {
        Error => 4,
        Warn => 3,
        Debug => 1,
        Trace => 0,
        _ => 2,
    };

    public static string Label(string? value) => Normalize(value) switch
    {
        Error => "仅错误",
        Warn => "警告及以上",
        Debug => "调试",
        Trace => "追踪（最详细）",
        _ => "信息（推荐）",
    };
}

/// <summary>mpv 内核日志级别：与 Android logLevel 对齐，额外支持 v(详细)。</summary>
public static class MpvLogLevels
{
    public const string Error = "error";
    public const string Warn = "warn";
    public const string Info = "info";
    public const string Verbose = "v";
    public const string Debug = "debug";
    public const string Trace = "trace";

    private static readonly string[] Values = [Error, Warn, Info, Verbose, Debug, Trace];

    public static string Normalize(string? value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        foreach (var candidate in Values)
        {
            if (trimmed.Equals(candidate, StringComparison.OrdinalIgnoreCase)) return candidate;
        }
        return Info;
    }

    public static string Label(string? value) => Normalize(value) switch
    {
        Error => "仅错误",
        Warn => "警告及以上",
        Verbose => "详细",
        Debug => "调试",
        Trace => "追踪（最详细）",
        _ => "信息（推荐）",
    };
}

/// <summary>
/// 应用统一日志入口。默认不落盘，命令行 --log/--smoke 或设置页启用日志时写应用自有数据目录；
/// 有界队列 + 单后台写线程批量落盘，调用线程（含 UI 线程）不做文件 I/O；持久化前统一脱敏。
/// </summary>
public static class AppLog
{
    private const int MaxQueueEntries = 4096;
    private const int MaxBatchEntries = 256;
    private const long MaxLogBytes = 4 * 1024 * 1024;
    private const int ShutdownTimeoutMs = 3000;
    private const int MaxWriteAttempts = 3;
    private const int WriteRetryDelayMs = 150;

    private static readonly object InitGate = new();
    private static Channel<LogEntry>? _channel;
    private static Task? _writerTask;
    private static volatile bool _enabled;
    private static volatile bool _forcedByCommandLine;
    private static int _minimumRank = 2;
    private static long _droppedCount;
    private static long _writeFailureCount;

    private readonly record struct LogEntry(DateTime Timestamp, string Level, string Message);

    public static void Initialize()
    {
        lock (InitGate)
        {
            _forcedByCommandLine = AppPaths.Options.EnableLogs || AppPaths.Options.Smoke;
            _minimumRank = 2;
            if (_forcedByCommandLine) _enabled = true;
            if (!_enabled || _channel is not null) return;
            StartWriterLocked();
        }
    }

    /// <summary>应用持久化设置中的日志开关与级别；命令行 --log/--smoke 强制启用优先于设置开关。</summary>
    public static void ApplySettings(bool enabled, string? level)
    {
        SetLevel(level);
        SetEnabled(enabled);
    }

    /// <summary>运行时启停日志写入；命令行强制启用时不能通过设置页关闭。</summary>
    public static void SetEnabled(bool enabled)
    {
        lock (InitGate)
        {
            if (enabled || _forcedByCommandLine)
            {
                _enabled = true;
                if (_channel is null) StartWriterLocked();
            }
            else
            {
                _enabled = false;
            }
        }
    }

    public static void SetLevel(string? level) =>
        Volatile.Write(ref _minimumRank, AppLogLevels.MinimumRank(level));

    public static bool IsEnabled => _enabled;

    /// <summary>是否由命令行 --log/--smoke 强制开启，界面应如实提示且不允许关闭。</summary>
    public static bool IsForcedByCommandLine => _forcedByCommandLine;

    public static void Trace(string message) => Write("TRACE", message);
    public static void Debug(string message) => Write("DEBUG", message);
    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message}: {ex}");

    private static void StartWriterLocked()
    {
        Interlocked.Exchange(ref _droppedCount, 0);
        Interlocked.Exchange(ref _writeFailureCount, 0);
        var channel = Channel.CreateBounded<LogEntry>(new BoundedChannelOptions(MaxQueueEntries)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
        _channel = channel;
        var logDir = AppPaths.LogsDir;
        _writerTask = Task.Run(() => WriterLoopAsync(channel.Reader, logDir));
    }

    /// <summary>完成队列并等待后台写线程有界收尾（应用于退出前等待落盘）。</summary>
    public static async Task ShutdownAsync(int timeoutMs = ShutdownTimeoutMs)
    {
        Channel<LogEntry>? channel;
        Task? writerTask;
        lock (InitGate)
        {
            _enabled = false;
            _forcedByCommandLine = false;
            channel = _channel;
            _channel = null;
            writerTask = _writerTask;
            _writerTask = null;
        }
        if (channel is null) return;
        channel.Writer.TryComplete();
        if (writerTask is null) return;
        try
        {
            await Task.WhenAny(writerTask, Task.Delay(timeoutMs)).ConfigureAwait(false);
        }
        catch
        {
            // 日志收尾失败不影响退出流程
        }
    }

    private static void Write(string level, string message)
    {
        System.Diagnostics.Debug.WriteLine($"[{level}] {message}");
        if (!_enabled) return;
        if (AppLogLevels.EntryRank(level) < Volatile.Read(ref _minimumRank)) return;
        var channel = Volatile.Read(ref _channel);
        if (channel is null) return;
        if (!channel.Writer.TryWrite(new LogEntry(DateTime.Now, level, message)))
        {
            Interlocked.Increment(ref _droppedCount);
        }
    }

    private static async Task WriterLoopAsync(ChannelReader<LogEntry> reader, string logDir)
    {
        FileStream? stream = null;
        StreamWriter? writer = null;
        var batch = new List<LogEntry>(MaxBatchEntries);
        try
        {
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                batch.Clear();
                while (batch.Count < MaxBatchEntries && reader.TryRead(out var entry))
                {
                    batch.Add(entry);
                }
                if (batch.Count == 0) continue;

                // 打开/轮转失败可在未写任何日志前有界重试；一旦开始写入后失败则不再整批重试，避免重复行。
                var opened = false;
                for (var attempt = 0; attempt < MaxWriteAttempts; attempt++)
                {
                    try
                    {
                        if (writer is null)
                        {
                            (stream, writer) = OpenLogWriter(logDir);
                        }
                        else if (stream is not null && stream.Length >= MaxLogBytes)
                        {
                            await writer.FlushAsync().ConfigureAwait(false);
                            CloseWriter(ref stream, ref writer);
                            RotateLogFile(logDir);
                            (stream, writer) = OpenLogWriter(logDir);
                        }
                        opened = true;
                        break;
                    }
                    catch
                    {
                        Interlocked.Increment(ref _writeFailureCount);
                        CloseWriter(ref stream, ref writer);
                        if (attempt + 1 < MaxWriteAttempts)
                        {
                            try
                            {
                                await Task.Delay(WriteRetryDelayMs * (attempt + 1)).ConfigureAwait(false);
                            }
                            catch
                            {
                                break;
                            }
                        }
                    }
                }
                if (!opened)
                {
                    Interlocked.Add(ref _droppedCount, batch.Count);
                    continue;
                }

                // 先在快照中保留失败/丢弃计数，仅在含恢复告警的整批 flush 成功后才扣减，
                // 这样写入或告警刷盘失败时计数不会提前丢失。
                var activeWriter = writer;
                if (activeWriter is null)
                {
                    Interlocked.Add(ref _droppedCount, batch.Count);
                    continue;
                }
                var failures = Interlocked.Read(ref _writeFailureCount);
                var dropped = Interlocked.Read(ref _droppedCount);
                try
                {
                    foreach (var entry in batch)
                    {
                        activeWriter.WriteLine(FormatEntry(entry));
                    }
                    if (failures > 0)
                    {
                        activeWriter.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [WARN] 日志写入曾失败 {failures} 次，已恢复");
                    }
                    if (dropped > 0)
                    {
                        activeWriter.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [WARN] 日志队列溢出或写入失败丢弃 {dropped} 条");
                    }
                    await activeWriter.FlushAsync().ConfigureAwait(false);
                    if (failures > 0) Interlocked.Add(ref _writeFailureCount, -failures);
                    if (dropped > 0) Interlocked.Add(ref _droppedCount, -dropped);
                }
                catch
                {
                    Interlocked.Increment(ref _writeFailureCount);
                    Interlocked.Add(ref _droppedCount, batch.Count);
                    CloseWriter(ref stream, ref writer);
                }
            }
        }
        catch
        {
            // 日志写线程异常时静默退出，不影响主流程
        }
        finally
        {
            try
            {
                if (writer is not null)
                {
                    await writer.FlushAsync().ConfigureAwait(false);
                }
            }
            catch
            {
                // 忽略收尾异常
            }
            CloseWriter(ref stream, ref writer);
            // 若关闭时仍有未落盘的失败/丢弃计数，尝试重新打开日志补写一条最终告警（有界、失败忽略）。
            try
            {
                var failures = Interlocked.Read(ref _writeFailureCount);
                var dropped = Interlocked.Read(ref _droppedCount);
                if (failures > 0 || dropped > 0)
                {
                    (stream, writer) = OpenLogWriter(logDir);
                    if (failures > 0)
                    {
                        writer.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [WARN] 日志写入曾失败 {failures} 次（关闭前补记）");
                    }
                    if (dropped > 0)
                    {
                        writer.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [WARN] 日志队列溢出或写入失败丢弃 {dropped} 条");
                    }
                    await writer.FlushAsync().ConfigureAwait(false);
                    if (failures > 0) Interlocked.Add(ref _writeFailureCount, -failures);
                    if (dropped > 0) Interlocked.Add(ref _droppedCount, -dropped);
                }
            }
            catch
            {
                // 日志目录最终仍不可写时无法再补救，避免阻塞退出。
            }
            CloseWriter(ref stream, ref writer);
        }
    }

    private static void CloseWriter(ref FileStream? stream, ref StreamWriter? writer)
    {
        try { writer?.Dispose(); } catch { }
        try { stream?.Dispose(); } catch { }
        writer = null;
        stream = null;
    }

    private static (FileStream Stream, StreamWriter Writer) OpenLogWriter(string logDir)
    {
        Directory.CreateDirectory(logDir);
        var path = Path.Combine(logDir, "app.log");
        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        try
        {
            if (stream.Length >= MaxLogBytes)
            {
                stream.Dispose();
                RotateLogFile(logDir);
                stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            }
            var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = false };
            return (stream, writer);
        }
        catch
        {
            try { stream.Dispose(); } catch { }
            throw;
        }
    }

    private static void RotateLogFile(string logDir)
    {
        try
        {
            var path = Path.Combine(logDir, "app.log");
            if (File.Exists(path)) File.Move(path, path + ".1", overwrite: true);
        }
        catch
        {
            // 轮转失败继续写当前文件
        }
    }

    private static string FormatEntry(LogEntry entry) =>
        $"{entry.Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{entry.Level}] {LogRedactor.Redact(entry.Message)}";
}
