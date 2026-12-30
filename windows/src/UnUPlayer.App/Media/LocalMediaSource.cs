using System.Text;

namespace UnUPlayer.App.Media;

/// <summary>
/// Windows 本地媒体来源。根目录之外与根目录内部包含重解析点（符号链接/目录联接）的路径不参与浏览或删除，
/// 避免越出媒体库根目录以及递归形成环路；根目录本身由用户显式选择，允许其自身是重解析点。
/// 所有异步操作都在线程池执行，不阻塞 UI 线程。
/// </summary>
public sealed class LocalMediaSource : MediaSource
{
    internal const long MaxTextFileBytes = 8L * 1024 * 1024;

    public LocalMediaSource(string rootPath, string? displayName = null, bool strictListing = false)
    {
        RootPath = LocalPathUtil.Normalize(rootPath);
        _displayName = displayName?.Trim();
        _strictListing = strictListing;
    }

    public string RootPath { get; }

    private readonly string? _displayName;
    private readonly bool _strictListing;

    public MediaSourceKind Kind => MediaSourceKind.Local;

    public string DisplayName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_displayName)) return _displayName;
            var trimmed = RootPath.Length > 3
                ? RootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : RootPath;
            var name = Path.GetFileName(trimmed);
            return string.IsNullOrWhiteSpace(name) ? RootPath : name;
        }
    }

    public Task<IReadOnlyList<MediaEntry>> ListFolderAsync(string path, CancellationToken ct = default) =>
        Task.Run<IReadOnlyList<MediaEntry>>(() => ListDirectory(path, videosOnly: true, ct), ct);

    public Task<IReadOnlyList<MediaEntry>> ListFolderAllAsync(string path, CancellationToken ct = default) =>
        Task.Run<IReadOnlyList<MediaEntry>>(() => ListDirectory(path, videosOnly: false, ct), ct);

    public PlayableMedia CreateQueueItem(MediaEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.IsDirectory) throw new ArgumentException("队列条目必须是文件", nameof(entry));
        var safePath = SafeLexicalPath(entry.Path)
            ?? throw new ArgumentException("媒体文件不在当前本地目录内", nameof(entry));
        return new PlayableMedia(
            Url: safePath,
            Title: string.IsNullOrWhiteSpace(entry.Name) ? Path.GetFileName(safePath) : entry.Name,
            SourceKind: MediaSourceKind.Local,
            MediaKey: MediaKeys.Local(safePath),
            Headers: null,
            TmdbId: entry.TmdbId,
            SeasonNumber: entry.SeasonNumber,
            EpisodeNumber: entry.EpisodeNumber);
    }

    public Task<PlayableMedia> ResolvePlayMediaAsync(MediaEntry entry, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var safePath = SafeExistingPath(entry.Path)
                ?? throw new ArgumentException("媒体文件不在当前本地目录内", nameof(entry));
            if (!File.Exists(safePath))
            {
                throw new FileNotFoundException("媒体文件不存在", safePath);
            }
            return new PlayableMedia(
                Url: safePath,
                Title: string.IsNullOrWhiteSpace(entry.Name) ? Path.GetFileName(safePath) : entry.Name,
                SourceKind: MediaSourceKind.Local,
                MediaKey: MediaKeys.Local(safePath),
                Headers: null,
                TmdbId: entry.TmdbId,
                SeasonNumber: entry.SeasonNumber,
                EpisodeNumber: entry.EpisodeNumber);
        }, ct);

    public Task<bool> TestConnectionAsync(CancellationToken ct = default) =>
        Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!Directory.Exists(RootPath)) return false;
                using var enumerator = Directory.EnumerateFileSystemEntries(RootPath).GetEnumerator();
                enumerator.MoveNext();
                return true;
            }
            catch
            {
                return false;
            }
        }, ct);

    public Task<string?> ReadTextFileAsync(string path, CancellationToken ct = default) =>
        Task.Run<string?>(() =>
        {
            ct.ThrowIfCancellationRequested();
            var source = SafeExistingPath(path);
            if (source is null || !File.Exists(source)) return null;
            try
            {
                var info = new FileInfo(source);
                if (info.Length > MaxTextFileBytes) return null;
                using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
                return ReadTextLimited(input, MaxTextFileBytes, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }, ct);

    public Task<bool> DownloadToFileAsync(
        string path,
        string destinationPath,
        long maxBytes = long.MaxValue,
        CancellationToken ct = default) =>
        Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (maxBytes < 0 || string.IsNullOrWhiteSpace(destinationPath)) return false;
            var source = SafeExistingPath(path);
            if (source is null || !File.Exists(source)) return false;

            string destination;
            try
            {
                destination = Path.GetFullPath(destinationPath);
            }
            catch
            {
                return false;
            }
            var temp = $"{destination}.{Guid.NewGuid():N}.part";
            try
            {
                var info = new FileInfo(source);
                if (info.Length > maxBytes) return false;
                var directory = Path.GetDirectoryName(destination);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

                var exceeded = false;
                using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    exceeded = !CopyLimited(input, output, maxBytes, ct);
                }
                if (exceeded)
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
        }, ct);

    public Task<bool> DeleteFileAsync(string path, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var target = SafeExistingPath(path);
            if (target is null || target.Equals(RootPath, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            try
            {
                if (File.Exists(target))
                {
                    ClearReadOnlyAndDeleteFile(target);
                    return true;
                }
                if (Directory.Exists(target))
                {
                    DeleteDirectoryTree(target);
                    return true;
                }
                return false;
            }
            catch
            {
                return false;
            }
        }, ct);

    public void Dispose()
    {
        // 本地来源不持有持久资源。
    }

    internal static string? ReadTextLimited(Stream input, long maxBytes, CancellationToken ct)
    {
        if (maxBytes < 0) return null;
        using var bufferStream = new MemoryStream();
        var buffer = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var read = input.Read(buffer, 0, buffer.Length);
            if (read <= 0) break;
            if (read > maxBytes - total) return null;
            total += read;
            bufferStream.Write(buffer, 0, read);
        }
        var bytes = bufferStream.GetBuffer();
        var length = (int)bufferStream.Length;
        var offset = length >= 3 &&
                     bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? 3
            : 0;
        return Encoding.UTF8.GetString(bytes, offset, length - offset);
    }

    internal static bool CopyLimited(Stream input, Stream output, long maxBytes, CancellationToken ct,
        DownloadMeter? meter = null)
    {
        if (maxBytes < 0) return false;
        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var count = meter?.ReadSize(buffer.Length) ?? buffer.Length;
            if (count == 0) return input.CanSeek && input.Position == input.Length;
            var read = input.Read(buffer, 0, count);
            if (read <= 0) return true;
            meter?.Record(read);
            if (read > maxBytes - total) return false;
            total += read;
            output.Write(buffer, 0, read);
        }
    }

    // 浏览可跳过临时不可访问的条目。全量刮削依赖完整枚举来清理旧索引，不能把读取失败当成文件消失。
    internal FileAttributes? ReadListingAttributes(string child)
    {
        try
        {
            var attributes = File.GetAttributes(child);
            return (attributes & FileAttributes.ReparsePoint) == 0 ? attributes : null;
        }
        catch when (!_strictListing)
        {
            return null;
        }
    }

    private List<MediaEntry> ListDirectory(string path, bool videosOnly, CancellationToken ct)
    {
        var directory = SafeExistingPath(path);
        if (directory is null || !Directory.Exists(directory))
        {
            if (_strictListing) throw new DirectoryNotFoundException("扫描目录不存在、路径不安全或不可访问");
            var lexical = SafeLexicalPath(path);
            if (lexical is not null && !File.Exists(lexical) && !Directory.Exists(lexical))
            {
                throw new DirectoryNotFoundException("目录不存在或不可访问");
            }
            return [];
        }

        var result = new List<MediaEntry>();
        foreach (var child in Directory.EnumerateFileSystemEntries(directory))
        {
            ct.ThrowIfCancellationRequested();
            if (ReadListingAttributes(child) is not { } attributes) continue;
            var isDirectory = (attributes & FileAttributes.Directory) != 0;
            if (!isDirectory && !_strictListing && !File.Exists(child)) continue;
            if (!isDirectory && videosOnly && !VideoFileFilter.IsVideoFile(Path.GetFileName(child))) continue;
            var safeChild = SafeExistingPath(child);
            if (safeChild is null)
            {
                if (_strictListing) throw new IOException("扫描时无法确认目录项是否安全且可访问");
                continue;
            }
            var name = Path.GetFileName(safeChild);
            if (string.IsNullOrEmpty(name)) continue;

            long size = 0;
            long modified = 0;
            if (!isDirectory)
            {
                try { size = new FileInfo(safeChild).Length; } catch when (!_strictListing) { }
            }
            try
            {
                modified = new DateTimeOffset(File.GetLastWriteTimeUtc(safeChild)).ToUnixTimeMilliseconds();
            }
            catch when (!_strictListing)
            {
                // 修改时间读取失败时保持 0。
            }
            result.Add(new MediaEntry(name, safeChild, isDirectory, size, modified));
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

    private string? SafeLexicalPath(string? path)
    {
        string candidate;
        try
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                candidate = RootPath;
            }
            else
            {
                var raw = path.Trim();
                candidate = Path.IsPathRooted(raw)
                    ? Path.GetFullPath(raw)
                    : Path.GetFullPath(Path.Combine(RootPath, raw));
            }
        }
        catch
        {
            return null;
        }
        if (candidate.Length > 3)
        {
            candidate = candidate.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        return LocalPathUtil.IsWithinRoot(RootPath, candidate) ? candidate : null;
    }

    internal string? SafeExistingPath(string? path)
    {
        var candidate = SafeLexicalPath(path);
        if (candidate is null) return null;
        if (!File.Exists(candidate) && !Directory.Exists(candidate)) return null;
        if (ContainsReparsePoint(candidate)) return null;
        return candidate;
    }

    private bool ContainsReparsePoint(string candidate)
    {
        if (candidate.Equals(RootPath, StringComparison.OrdinalIgnoreCase)) return false;
        string relative;
        try
        {
            relative = Path.GetRelativePath(RootPath, candidate);
        }
        catch
        {
            return true;
        }
        if (relative == ".") return false;
        if (relative.Equals("..", StringComparison.Ordinal) ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal) ||
            Path.IsPathRooted(relative))
        {
            return true;
        }
        var current = RootPath;
        foreach (var segment in relative.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (IsReparsePoint(current)) return true;
        }
        return false;
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return (attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            // 属性不可读时按不安全处理，跳过该路径。
            return true;
        }
    }

    private static void ClearReadOnlyAndDeleteFile(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            }
        }
        catch
        {
            // 尽量清除只读属性，删除失败由调用方捕获。
        }
        File.Delete(path);
    }

    private static void DeleteDirectoryTree(string directory)
    {
        foreach (var child in Directory.EnumerateFileSystemEntries(directory))
        {
            if (IsReparsePoint(child))
            {
                if (Directory.Exists(child))
                {
                    Directory.Delete(child, recursive: false);
                }
                else
                {
                    File.Delete(child);
                }
                continue;
            }
            if (Directory.Exists(child))
            {
                DeleteDirectoryTree(child);
            }
            else
            {
                ClearReadOnlyAndDeleteFile(child);
            }
        }
        Directory.Delete(directory, recursive: false);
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
