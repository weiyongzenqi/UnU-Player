using System.Text;
using UnUPlayer.App.Media;
using UnUPlayer.App.Danmaku;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Smb;

/// <summary>
/// Windows 原生 SMB 来源：经 WNetAddConnection2W 临时凭据连接后，用 UNC 路径浏览并以 UNC 交给 mpv 直接播放。
/// 挂载内路径使用 / 开头的相对路径（根为 /），与 MediaKeys 的 smb:&lt;id&gt;:/path 约定一致。
/// 所有文件/网络访问都在线程池执行，不阻塞 UI 线程；不删除服务器端文件。
/// </summary>
public sealed class SmbMediaSource : MediaSource, IMeteredDownloadSource
{
    private const long MaxTextFileBytes = 8L * 1024 * 1024;
    private const int MaxConnectConcurrency = 1;
    private readonly string _connectionId;
    private readonly string _shareRoot;
    private readonly string _displayName;
    private readonly string _username;
    private string _password;
    private readonly SemaphoreSlim _connectGate = new(MaxConnectConcurrency, MaxConnectConcurrency);
    private readonly object _stateGate = new();
    private SmbConnectionManager.SmbConnectionLease? _lease;
    private int _disposed;

    public SmbMediaSource(
        string connectionId,
        string displayName,
        string shareRoot,
        string username,
        string password)
    {
        if (string.IsNullOrWhiteSpace(connectionId))
        {
            throw new ArgumentException("连接 Id 不能为空", nameof(connectionId));
        }
        var rootValidation = SmbPathPolicy.ValidateShareRoot(shareRoot);
        if (!rootValidation.IsValid)
        {
            throw new ArgumentException(rootValidation.ErrorMessage ?? "共享地址无效", nameof(shareRoot));
        }
        var usernameError = SmbPathPolicy.ValidateUsername(username, out var normalizedUsername);
        if (usernameError is not null)
        {
            throw new ArgumentException(usernameError, nameof(username));
        }
        var passwordError = SmbPathPolicy.ValidatePassword(password, out var normalizedPassword);
        if (passwordError is not null)
        {
            throw new ArgumentException(passwordError, nameof(password));
        }
        _connectionId = connectionId;
        _shareRoot = rootValidation.NormalizedRoot!;
        _displayName = string.IsNullOrWhiteSpace(displayName) ? _shareRoot : displayName.Trim();
        _username = normalizedUsername;
        _password = normalizedPassword;
    }

    public MediaSourceKind Kind => MediaSourceKind.Smb;

    public string DisplayName => _displayName;

    public string ShareRoot => _shareRoot;

    public async Task<IReadOnlyList<MediaEntry>> ListFolderAsync(string path, CancellationToken ct = default)
    {
        var mountPath = SmbPathPolicy.NormalizeMountPathOrThrow(path);
        ct.ThrowIfCancellationRequested();
        await EnsureConnectedAsync(ct).ConfigureAwait(false);
        return await Task.Run(() => ListDirectory(mountPath, videosOnly: true, ct), ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<MediaEntry>> ListFolderAllAsync(string path, CancellationToken ct = default)
    {
        var mountPath = SmbPathPolicy.NormalizeMountPathOrThrow(path);
        ct.ThrowIfCancellationRequested();
        await EnsureConnectedAsync(ct).ConfigureAwait(false);
        return await Task.Run(() => ListDirectory(mountPath, videosOnly: false, ct), ct).ConfigureAwait(false);
    }

    internal async Task<IReadOnlyList<MediaEntry>> ListForScanAsync(string path, int remaining, CancellationToken ct)
    {
        var mountPath = SmbPathPolicy.NormalizeMountPathOrThrow(path);
        ct.ThrowIfCancellationRequested();
        await EnsureConnectedAsync(ct).ConfigureAwait(false);
        return await Task.Run(() => ListDirectory(mountPath, false, ct, remaining), ct).ConfigureAwait(false);
    }

    public PlayableMedia CreateQueueItem(MediaEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.IsDirectory) throw new ArgumentException("队列条目必须是文件", nameof(entry));
        var mountPath = SmbPathPolicy.NormalizeMountPathOrThrow(entry.Path);
        if (mountPath == "/") throw new ArgumentException("媒体文件不在当前共享路径内", nameof(entry));
        var uncPath = SmbPathPolicy.ResolveUncPathOrThrow(_shareRoot, mountPath);
        return new PlayableMedia(
            Url: uncPath,
            Title: string.IsNullOrWhiteSpace(entry.Name) ? Path.GetFileName(uncPath) : entry.Name,
            SourceKind: MediaSourceKind.Smb,
            MediaKey: MediaKeys.Smb(_connectionId, mountPath),
            Headers: null,
            TmdbId: entry.TmdbId,
            SeasonNumber: entry.SeasonNumber,
            EpisodeNumber: entry.EpisodeNumber);
    }

    /// <summary>
    /// 校验队列中的 SMB 文件并返回可播放快照：不重新建立连接、不依赖来源实例是否已释放
    /// （临时连接由 SmbConnectionManager 按进程保持），只在后台校验共享路径与文件存在性。
    /// </summary>
    public async Task<PlayableMedia> PrepareQueuedItemAsync(PlayableMedia item, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.SourceKind != MediaSourceKind.Smb)
        {
            throw new ArgumentException("队列条目不是 SMB 媒体", nameof(item));
        }
        if (!MediaKeys.TryParseSmb(item.MediaKey, out var connectionId, out var mountPath) ||
            !string.Equals(connectionId, _connectionId, StringComparison.Ordinal))
        {
            throw new ArgumentException("SMB 队列条目的媒体键无效", nameof(item));
        }
        var normalizedMountPath = SmbPathPolicy.NormalizeMountPathOrThrow(mountPath);
        if (normalizedMountPath == "/")
        {
            throw new ArgumentException("媒体文件不在当前共享路径内", nameof(item));
        }
        var uncPath = SmbPathPolicy.ResolveUncPathOrThrow(_shareRoot, normalizedMountPath);
        if (string.IsNullOrWhiteSpace(item.Url) ||
            !string.Equals(item.Url, uncPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("SMB 队列条目地址与共享路径不一致", nameof(item));
        }
        ct.ThrowIfCancellationRequested();
        await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(uncPath))
            {
                throw new FileNotFoundException("媒体文件不存在", uncPath);
            }
        }, ct).ConfigureAwait(false);
        return item with
        {
            Url = uncPath,
            RemoteHashIdentity = RemoteDanmakuHash.Identity(_connectionId, _shareRoot, _username, normalizedMountPath),
        };
    }

    public async Task<PlayableMedia> ResolvePlayMediaAsync(MediaEntry entry, CancellationToken ct = default)
    {
        var mountPath = SmbPathPolicy.NormalizeMountPathOrThrow(entry.Path);
        if (mountPath == "/" || entry.IsDirectory)
        {
            throw new ArgumentException("媒体文件不在当前共享路径内", nameof(entry));
        }
        var uncPath = SmbPathPolicy.ResolveUncPathOrThrow(_shareRoot, mountPath);
        ct.ThrowIfCancellationRequested();
        await EnsureConnectedAsync(ct).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(uncPath))
            {
                throw new FileNotFoundException("媒体文件不存在", uncPath);
            }
            return new PlayableMedia(
                Url: uncPath,
                Title: string.IsNullOrWhiteSpace(entry.Name) ? Path.GetFileName(uncPath) : entry.Name,
                SourceKind: MediaSourceKind.Smb,
                MediaKey: MediaKeys.Smb(_connectionId, mountPath),
                Headers: null,
                TmdbId: entry.TmdbId,
                SeasonNumber: entry.SeasonNumber,
                EpisodeNumber: entry.EpisodeNumber)
            {
                RemoteHashIdentity = RemoteDanmakuHash.Identity(_connectionId, _shareRoot, _username, mountPath),
            };
        }, ct).ConfigureAwait(false);
    }

    public async Task<bool> TestConnectionAsync(CancellationToken ct = default) =>
        (await TestConnectionWithErrorAsync(ct).ConfigureAwait(false)).Success;

    /// <summary>测试临时连接与共享根可枚举性，失败时返回可展示的中文原因。</summary>
    public async Task<(bool Success, string? ErrorMessage)> TestConnectionWithErrorAsync(CancellationToken ct = default)
    {
        try
        {
            await EnsureConnectedAsync(ct).ConfigureAwait(false);
            var ok = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var enumerator = Directory.EnumerateFileSystemEntries(_shareRoot).GetEnumerator();
                    enumerator.MoveNext();
                    return true;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    return false;
                }
            }, ct).ConfigureAwait(false);
            return ok
                ? (true, null)
                : (false, "无法访问共享目录，请检查网络、共享名与访问权限");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SmbException ex)
        {
            return (false, ex.Message);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"SMB 连接测试失败: {ex.GetType().Name}");
            return (false, "无法访问共享目录，请检查网络、共享名与访问权限");
        }
    }

    public async Task<string?> ReadTextFileAsync(string path, CancellationToken ct = default)
    {
        if (!SmbPathPolicy.TryNormalizeMountPath(path, out var mountPath) || mountPath == "/") return null;
        if (!SmbPathPolicy.TryResolveUncPath(_shareRoot, mountPath, out var uncPath)) return null;
        ct.ThrowIfCancellationRequested();
        try
        {
            await EnsureConnectedAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
        return await Task.Run<string?>(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(uncPath)) return null;
            try
            {
                var info = new FileInfo(uncPath);
                if (info.Length > MaxTextFileBytes) return null;
                using var input = new FileStream(uncPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                return LocalMediaSource.ReadTextLimited(input, MaxTextFileBytes, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }, ct).ConfigureAwait(false);
    }

    public Task<bool> DownloadToFileAsync(
        string path,
        string destinationPath,
        long maxBytes = long.MaxValue,
        CancellationToken ct = default) =>
        DownloadToFileAsync(path, destinationPath, maxBytes, ct, null);

    Task<bool> IMeteredDownloadSource.DownloadMeteredAsync(
        string path, string destinationPath, long maxBytes, DownloadMeter meter, CancellationToken ct) =>
        DownloadToFileAsync(path, destinationPath, maxBytes, ct, meter);

    private async Task<bool> DownloadToFileAsync(
        string path, string destinationPath, long maxBytes, CancellationToken ct, DownloadMeter? meter)
    {
        if (maxBytes < 0 || string.IsNullOrWhiteSpace(destinationPath)) return false;
        if (!SmbPathPolicy.TryNormalizeMountPath(path, out var mountPath) || mountPath == "/") return false;
        if (!SmbPathPolicy.TryResolveUncPath(_shareRoot, mountPath, out var uncPath)) return false;
        string destination;
        try
        {
            destination = Path.GetFullPath(destinationPath);
        }
        catch
        {
            return false;
        }
        ct.ThrowIfCancellationRequested();
        try
        {
            await EnsureConnectedAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var temp = $"{destination}.{Guid.NewGuid():N}.part";
            try
            {
                if (!File.Exists(uncPath)) return false;
                var info = new FileInfo(uncPath);
                if (info.Length > maxBytes) return false;
                var directory = Path.GetDirectoryName(destination);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                bool completed;
                using (var input = new FileStream(uncPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    completed = LocalMediaSource.CopyLimited(input, output, maxBytes, ct, meter);
                }
                if (!completed)
                {
                    TryDeleteFile(temp);
                    return false;
                }
                File.Move(temp, destination, overwrite: true);
                return true;
            }
            catch (OperationCanceledException)
            {
                TryDeleteFile(temp);
                throw;
            }
            catch
            {
                TryDeleteFile(temp);
                return false;
            }
        }, ct).ConfigureAwait(false);
    }

    public Task<bool> DeleteFileAsync(string path, CancellationToken ct = default) =>
        Task.FromResult(false);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        SmbConnectionManager.SmbConnectionLease? lease;
        lock (_stateGate)
        {
            _password = string.Empty;
            lease = _lease;
            _lease = null;
        }
        lease?.Dispose();
    }

    private async Task EnsureConnectedAsync(CancellationToken ct)
    {
        lock (_stateGate)
        {
            if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(SmbMediaSource));
            if (_lease is not null) return;
        }
        await _connectGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string password;
            lock (_stateGate)
            {
                if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(SmbMediaSource));
                if (_lease is not null) return;
                // 密码与 disposed 在同一临界区快照，避免 Dispose 清空密码后仍以空密码建立连接。
                password = _password;
            }
            var lease = await SmbConnectionManager
                .AcquireAsync(_shareRoot, _username, password, ct)
                .ConfigureAwait(false);
            lock (_stateGate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    // Dispose 与连接建立并发时，新租约必须在此释放，避免引用计数泄漏或连接无人回收。
                    lease.Dispose();
                    throw new ObjectDisposedException(nameof(SmbMediaSource));
                }
                _lease = lease;
            }
        }
        finally
        {
            _connectGate.Release();
        }
    }

    // 手工输入的子目录没有走过逐级浏览。建立连接后，从共享根依次检查每一级，
    // 任意上级不可确认时都不能先探测或枚举下一级，避免跟随共享内的目录联接。
    internal static string ResolveScanDirectory(string shareRoot, string mountPath,
        Func<string, FileAttributes> readAttributes, CancellationToken ct)
    {
        var root = SmbPathPolicy.ResolveUncPathOrThrow(shareRoot, "/");
        var directory = SmbPathPolicy.ResolveUncPathOrThrow(root, mountPath);
        var end = root.Length;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var attributes = readAttributes(directory[..end]);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new InvalidDataException("共享扫描路径必须为普通目录，不能包含目录联接或符号链接");
            if (end == directory.Length) return directory;
            end = directory.IndexOf('\\', end + 1);
            if (end < 0) end = directory.Length;
        }
    }

    private List<MediaEntry> ListDirectory(string mountPath, bool videosOnly, CancellationToken ct,
        int? scanLimit = null)
    {
        var uncDirectory = scanLimit is null
            ? SmbPathPolicy.ResolveUncPathOrThrow(_shareRoot, mountPath)
            : ResolveScanDirectory(_shareRoot, mountPath, File.GetAttributes, ct);
        if (scanLimit is null && !Directory.Exists(uncDirectory))
        {
            throw new DirectoryNotFoundException("共享目录不存在或不可访问");
        }
        var result = new List<MediaEntry>();
        try
        {
            foreach (var child in Directory.EnumerateFileSystemEntries(uncDirectory))
            {
                ct.ThrowIfCancellationRequested();
                // 仅扫描使用严格枚举，途中失去权限或断线时不能把半份列表当成文件删除。
                if (scanLimit is int limit && result.Count >= limit)
                    throw new InvalidDataException("共享目录超过扫描上限");
                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(child);
                }
                catch when (scanLimit is null)
                {
                    continue;
                }
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                if (!isDirectory && scanLimit is null && !File.Exists(child)) continue;
                var name = Path.GetFileName(child);
                if (string.IsNullOrEmpty(name)) continue;
                if (!isDirectory && videosOnly && !VideoFileFilter.IsVideoFile(name)) continue;
                if (!SmbPathPolicy.TryCombineMountPath(mountPath, name, out var childMountPath))
                {
                    if (scanLimit is not null) throw new InvalidDataException("共享子项路径无效");
                    continue;
                }

                long size = 0;
                long modified = 0;
                if (!isDirectory)
                {
                    try { size = new FileInfo(child).Length; } catch when (scanLimit is null) { }
                }
                try
                {
                    modified = new DateTimeOffset(File.GetLastWriteTimeUtc(child)).ToUnixTimeMilliseconds();
                }
                catch
                {
                    // 修改时间读取失败时保持 0。
                }
                result.Add(new MediaEntry(name, childMountPath, isDirectory, size, modified));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (DirectoryNotFoundException ex)
        {
            throw new DirectoryNotFoundException("共享目录不存在或不可访问", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SmbException("无法读取共享目录，请检查网络与共享权限", 0, ex);
        }

        result.Sort(static (left, right) =>
        {
            var directoryOrder = right.IsDirectory.CompareTo(left.IsDirectory);
            return directoryOrder != 0
                ? directoryOrder
                : StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
        });
        return result;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 清理部分文件失败不影响结果。
        }
    }
}
