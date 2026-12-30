using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace UnUPlayer.App.Services;

/// <summary>
/// 单实例与快速唤起通道。默认数据根沿用安装器约定的固定 AppMutex 与管道名；
/// 其他数据根（便携版 / --data-dir / UNU_DATA_DIR）按规范化数据根派生独立 Mutex 与管道，
/// 避免不同数据根互相转发导致文件与记录写入错误实例的数据根。
/// </summary>
public sealed class SingleInstanceManager : IDisposable
{
    // 与安装器 AppMutex 约定保持一致，用于升级/卸载时检测默认数据根实例是否仍在运行。
    public const string DefaultMutexName = "UnUPlayerDesktop_A720D50AE10E4C63BDE2B4D37D10E606";
    public const string DefaultPipeName = "UnU-Player.Activation." + AppPaths.AppId;
    private const string HandshakePrefix = "UNU-PID ";
    private const int MaxPayloadBytes = 1024 * 1024;

    private readonly string _mutexName;
    private readonly string _pipeName;
    private Mutex? _mutex;
    private bool _ownsMutex;
    private CancellationTokenSource? _serverCts;
    private Task? _serverTask;

    public SingleInstanceManager(string? dataRoot = null)
    {
        var root = dataRoot ?? AppPaths.DataRoot;
        _mutexName = MutexNameForDataRoot(root);
        _pipeName = PipeNameForDataRoot(root);
    }

    /// <summary>默认数据根保持固定名称以兼容安装器 AppMutex；其他数据根附加规范化路径哈希。</summary>
    public static string MutexNameForDataRoot(string dataRoot)
    {
        var normalized = NormalizeDataRoot(dataRoot);
        return IsDefaultDataRoot(normalized)
            ? DefaultMutexName
            : DefaultMutexName + "_" + ComputeScopeId(normalized);
    }

    public static string PipeNameForDataRoot(string dataRoot)
    {
        var normalized = NormalizeDataRoot(dataRoot);
        return IsDefaultDataRoot(normalized)
            ? DefaultPipeName
            : DefaultPipeName + "." + ComputeScopeId(normalized);
    }

    private static bool IsDefaultDataRoot(string normalized) =>
        normalized.Equals(NormalizeDataRoot(AppPaths.DefaultDataRoot), StringComparison.OrdinalIgnoreCase);

    private static string NormalizeDataRoot(string dataRoot)
    {
        var raw = string.IsNullOrWhiteSpace(dataRoot) ? AppPaths.DefaultDataRoot : dataRoot.Trim();
        var full = Path.GetFullPath(raw);
        return full.Length > 3 ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
    }

    private static string ComputeScopeId(string normalizedRoot)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedRoot.ToLowerInvariant()));
        return Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
    }

    public bool TryAcquirePrimary()
    {
        _mutex = new Mutex(initiallyOwned: true, _mutexName, out var createdNew);
        _ownsMutex = createdNew;
        if (!createdNew)
        {
            _mutex.Dispose();
            _mutex = null;
        }
        return createdNew;
    }

    public void StartServer(Action<string[]> onActivate)
    {
        if (!_ownsMutex) return;
        _serverCts = new CancellationTokenSource();
        _serverTask = Task.Run(() => ServerLoopAsync(_pipeName, onActivate, _serverCts.Token));
    }

    public bool SendActivation(string[] args, int timeoutMs = 2500)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        Exception? lastError = null;
        while (Environment.TickCount64 < deadline)
        {
            try
            {
                using var client = new NamedPipeClientStream(
                    ".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                client.Connect(80);
                using var reader = new StreamReader(client, Encoding.UTF8, false, 128, leaveOpen: true);
                var handshake = reader.ReadLine();
                if (handshake is not null && handshake.StartsWith(HandshakePrefix, StringComparison.Ordinal) &&
                    int.TryParse(handshake[HandshakePrefix.Length..], out var serverPid) && serverPid > 0)
                {
                    // 让当前前台实例把前台权限交给已驻留的首个实例，保证快速唤起时能置顶。
                    NativeMethods.AllowSetForegroundWindow((uint)serverPid);
                }

                var payload = string.Join('\0', args);
                var bytes = Encoding.UTF8.GetBytes(payload);
                if (bytes.Length > MaxPayloadBytes)
                {
                    AppLog.Warn("唤起参数超过长度上限，忽略转发");
                    return false;
                }
                client.Write(bytes, 0, bytes.Length);
                client.Flush();
                client.WaitForPipeDrain();
                return true;
            }
            catch (Exception ex)
            {
                lastError = ex;
                Thread.Sleep(30);
            }
        }
        AppLog.Warn($"无法连接首实例管道: {lastError?.Message}");
        return false;
    }

    private static async Task ServerLoopAsync(string pipeName, Action<string[]> onActivate, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                var handshake = Encoding.UTF8.GetBytes($"{HandshakePrefix}{Environment.ProcessId}\n");
                await server.WriteAsync(handshake, ct).ConfigureAwait(false);
                await server.FlushAsync(ct).ConfigureAwait(false);

                using var ms = new MemoryStream();
                var buffer = new byte[1024];
                while (true)
                {
                    var read = await server.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (read <= 0) break;
                    if (ms.Length + read > MaxPayloadBytes)
                    {
                        throw new InvalidDataException("唤起参数超过长度上限");
                    }
                    ms.Write(buffer, 0, read);
                }
                var payload = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                var args = payload.Length == 0 ? [] : payload.Split('\0');
                try
                {
                    onActivate(args);
                }
                catch (Exception ex)
                {
                    AppLog.Error("处理唤起参数失败", ex);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"单实例管道异常: {ex.Message}");
                try
                {
                    await Task.Delay(150, ct).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }
            }
        }
    }

    public void Dispose()
    {
        try
        {
            _serverCts?.Cancel();
        }
        catch
        {
            // ignore
        }
        _serverCts?.Dispose();
        if (_ownsMutex && _mutex is not null)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch
            {
                // ignore
            }
        }
        _mutex?.Dispose();
        _mutex = null;
        _ownsMutex = false;
    }
}
