using UnUPlayer.App.Data;
using UnUPlayer.App.Services;
using UnUPlayer.App.Smb;
using UnUPlayer.App.WebDav;

namespace UnUPlayer.App.Media;

public sealed record SiblingSubtitleCandidate(
    string Name,
    string Path,
    long Size,
    bool IsRemote);

public sealed record SiblingSubtitleMaterialized(
    string Path,
    bool IsTemporary,
    string Title,
    string? CompanionPath = null);

/// <summary>
/// 同目录字幕加载器（本地/WebDAV/SMB）：复用统一 MediaSource 与 SiblingSubtitleMatcher 规则列出自动候选或全部字幕，
/// 本地候选校验范围内且非重解析点后直接返回原文件；远程候选限量下载到数据根 temp/subtitles 下 sub-* 临时文件。
/// 所有目录/网络/磁盘操作在线程池执行，实例持有来源所有权并在 Dispose 时释放。
/// </summary>
public sealed class SiblingSubtitleLoader : IDisposable
{
    public const long MaxSubtitleBytes = 16L * 1024 * 1024;
    private readonly MediaSource _source;
    private readonly string _directory;
    private readonly string _videoTitle;
    private readonly string? _localRoot;
    private IReadOnlyList<MediaEntry>? _lastEntries;
    private int _disposed;

    private SiblingSubtitleLoader(
        MediaSource source,
        string directory,
        string videoTitle,
        string? localRoot)
    {
        _source = source;
        _directory = directory;
        _videoTitle = videoTitle;
        _localRoot = localRoot;
    }

    public bool IsRemote => _source.Kind != MediaSourceKind.Local;

    public static async Task<SiblingSubtitleLoader?> CreateAsync(
        PlayableMedia media,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(media);
        ct.ThrowIfCancellationRequested();
        if (media.SourceKind == MediaSourceKind.Local)
        {
            if (string.IsNullOrWhiteSpace(media.Url) ||
                media.Url.StartsWith("av://", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            // 本地球幕匹配始终以视频文件名（含扩展名）为基准，避免显示标题丢失扩展名导致失配。
            return CreateLocal(media.Url);
        }
        if (media.SourceKind == MediaSourceKind.WebDav)
        {
            if (media.MediaKey is not { Length: > 0 } mediaKey ||
                !MediaKeys.TryParseWebDav(mediaKey, out var connectionId, out var entryPath))
            {
                return null;
            }
            return await CreateWebDavAsync(connectionId, entryPath, media.Title, ct).ConfigureAwait(false);
        }
        if (media.SourceKind == MediaSourceKind.Smb)
        {
            if (media.MediaKey is not { Length: > 0 } mediaKey ||
                !MediaKeys.TryParseSmb(mediaKey, out var connectionId, out var entryPath))
            {
                return null;
            }
            return await CreateSmbAsync(connectionId, entryPath, media.Title, ct).ConfigureAwait(false);
        }
        return null;
    }

    public static SiblingSubtitleLoader? CreateLocal(string path, string? title = null)
    {
        if (string.IsNullOrWhiteSpace(path) ||
            path.StartsWith("av://", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        string full;
        try
        {
            full = LocalPathUtil.Normalize(path);
        }
        catch
        {
            return null;
        }
        if (!File.Exists(full)) return null;
        var directory = Path.GetDirectoryName(full);
        if (string.IsNullOrWhiteSpace(directory)) return null;
        var source = new LocalMediaSource(directory, "siblings");
        var fileName = Path.GetFileName(full);
        var videoTitle = string.IsNullOrWhiteSpace(title) ? fileName : title.Trim();
        if (videoTitle.Length == 0) videoTitle = fileName;
        return new SiblingSubtitleLoader(source, source.RootPath, videoTitle, source.RootPath);
    }

    public async Task<IReadOnlyList<SiblingSubtitleCandidate>> ListAutomaticCandidatesAsync(
        string? languagePreference,
        CancellationToken ct = default)
    {
        EnsureUsable();
        var entries = await _source.ListFolderAllAsync(_directory, ct).ConfigureAwait(false);
        _lastEntries = entries;
        return SiblingSubtitleMatcher
            .AutomaticCandidates(entries, _videoTitle, languagePreference)
            .Select(ToCandidate)
            .ToList();
    }

    public async Task<IReadOnlyList<SiblingSubtitleCandidate>> ListAllSubtitlesAsync(
        CancellationToken ct = default)
    {
        EnsureUsable();
        var entries = await _source.ListFolderAllAsync(_directory, ct).ConfigureAwait(false);
        _lastEntries = entries;
        return SiblingSubtitleMatcher
            .AllSubtitles(entries)
            .Select(ToCandidate)
            .ToList();
    }

    /// <summary>
    /// 物化候选为 mpv 可读取路径；本地返回原路径且 IsTemporary=false，
    /// 远程下载到 temp/subtitles/sub-* 且 IsTemporary=true（调用方负责按播放代次清理）。
    /// </summary>
    public async Task<SiblingSubtitleMaterialized?> MaterializeAsync(
        SiblingSubtitleCandidate candidate,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        EnsureUsable();
        ct.ThrowIfCancellationRequested();
        var displayName = SafeFileName(candidate.Name);
        if (displayName.Length == 0) return null;
        var extension = ExtensionOf(displayName);
        if (!IsSupportedSubtitleExtension(extension)) return null;

        if (_source.Kind == MediaSourceKind.Local)
        {
            return MaterializeLocal(candidate, displayName);
        }
        if (candidate.Size > MaxSubtitleBytes) return null;
        if (string.Equals(extension, ".idx", StringComparison.OrdinalIgnoreCase))
        {
            return await MaterializeRemoteVobSubAsync(candidate, displayName, ct).ConfigureAwait(false);
        }
        string destinationPath;
        try
        {
            var directory = AppPaths.EnsureSubtitleTempDir();
            destinationPath = Path.Combine(directory, $"sub-{Guid.NewGuid():N}{extension}");
            var downloaded = await DownloadTempAsync(candidate.Path, destinationPath, ct).ConfigureAwait(false);
            if (downloaded is null) return null;
            return new SiblingSubtitleMaterialized(downloaded, IsTemporary: true, TitleOf(displayName));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _source.Dispose();
    }

    private SiblingSubtitleCandidate ToCandidate(MediaEntry entry) =>
        new(entry.Name, entry.Path, entry.Size, IsRemote);

    private SiblingSubtitleMaterialized? MaterializeLocal(
        SiblingSubtitleCandidate candidate,
        string displayName)
    {
        if (_localRoot is null) return null;
        string full;
        try
        {
            full = Path.GetFullPath(candidate.Path);
        }
        catch
        {
            return null;
        }
        if (!LocalPathUtil.IsWithinRoot(_localRoot, full)) return null;
        if (!File.Exists(full)) return null;
        if (!string.Equals(Path.GetFileName(full), displayName, StringComparison.OrdinalIgnoreCase)) return null;
        var extension = ExtensionOf(displayName);
        if (!IsSupportedSubtitleExtension(extension)) return null;
        if (!TryValidateLocalSubtitleFile(full, out var length)) return null;
        if (length <= 0 || length > MaxSubtitleBytes) return null;
        if (string.Equals(extension, ".idx", StringComparison.OrdinalIgnoreCase))
        {
            // VobSub 的 .idx 必须配套同名 .sub；缺少或超限时拒绝，交由后续候选回退。
            var companion = Path.ChangeExtension(full, ".sub");
            if (companion is null || !TryValidateLocalSubtitleFile(companion, out var companionLength)) return null;
            if (companionLength <= 0 || companionLength > MaxSubtitleBytes) return null;
        }
        return new SiblingSubtitleMaterialized(full, IsTemporary: false, TitleOf(displayName));
    }

    private static bool TryValidateLocalSubtitleFile(string path, out long length)
    {
        length = 0;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return false;
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0) return false;
            length = info.Length;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task<SiblingSubtitleMaterialized?> MaterializeRemoteVobSubAsync(
        SiblingSubtitleCandidate candidate,
        string displayName,
        CancellationToken ct)
    {
        var entries = _lastEntries;
        if (entries is null)
        {
            try
            {
                entries = await _source.ListFolderAllAsync(_directory, ct).ConfigureAwait(false);
                _lastEntries = entries;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }
        var companionName = Path.GetFileNameWithoutExtension(displayName) + ".sub";
        var companion = entries.FirstOrDefault(entry =>
            !entry.IsDirectory && entry.Name.Equals(companionName, StringComparison.OrdinalIgnoreCase));
        if (companion is null || companion.Size > MaxSubtitleBytes) return null;
        string? firstPath = null;
        string? secondPath = null;
        try
        {
            var directory = AppPaths.EnsureSubtitleTempDir();
            var baseName = $"sub-{Guid.NewGuid():N}";
            var idxDestination = Path.Combine(directory, baseName + ".idx");
            var subDestination = Path.Combine(directory, baseName + ".sub");
            firstPath = await DownloadTempAsync(candidate.Path, idxDestination, ct).ConfigureAwait(false);
            if (firstPath is null) return null;
            secondPath = await DownloadTempAsync(companion.Path, subDestination, ct).ConfigureAwait(false);
            if (secondPath is null)
            {
                TryDelete(firstPath);
                return null;
            }
            return new SiblingSubtitleMaterialized(firstPath, IsTemporary: true, TitleOf(displayName), secondPath);
        }
        catch (OperationCanceledException)
        {
            if (firstPath is not null) TryDelete(firstPath);
            if (secondPath is not null) TryDelete(secondPath);
            throw;
        }
        catch
        {
            if (firstPath is not null) TryDelete(firstPath);
            if (secondPath is not null) TryDelete(secondPath);
            return null;
        }
    }

    private async Task<string?> DownloadTempAsync(string sourcePath, string destinationPath, CancellationToken ct)
    {
        try
        {
            var downloaded = await _source
                .DownloadToFileAsync(sourcePath, destinationPath, MaxSubtitleBytes, ct)
                .ConfigureAwait(false);
            if (!downloaded)
            {
                TryDelete(destinationPath);
                return null;
            }
            var info = new FileInfo(destinationPath);
            if (!info.Exists || info.Length <= 0 || info.Length > MaxSubtitleBytes)
            {
                TryDelete(destinationPath);
                return null;
            }
            return destinationPath;
        }
        catch (OperationCanceledException)
        {
            TryDelete(destinationPath);
            throw;
        }
        catch
        {
            TryDelete(destinationPath);
            return null;
        }
    }

    private static async Task<SiblingSubtitleLoader?> CreateWebDavAsync(
        string connectionId,
        string entryPath,
        string? mediaTitle,
        CancellationToken ct)
    {
        WebDavSource? source = null;
        try
        {
            var credentials = await Task.Run(
                () => SourcesStore.GetWebDavSourceCredentials(connectionId),
                ct).ConfigureAwait(false);
            if (credentials is null || credentials.CredentialUnavailable) return null;
            var record = credentials.Record;
            source = new WebDavSource(
                record.Id,
                record.DisplayName,
                record.Address,
                record.Username,
                credentials.Password,
                WebDavHttpTransport.Shared);
            var directory = ParentWebDavDirectory(entryPath);
            var title = DisplayTitle(mediaTitle, entryPath);
            return new SiblingSubtitleLoader(source, directory, title, localRoot: null);
        }
        catch (OperationCanceledException)
        {
            source?.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            source?.Dispose();
            AppLog.Warn($"创建 WebDAV 同目录字幕加载器失败: {ex.GetType().Name}");
            return null;
        }
    }

    private static async Task<SiblingSubtitleLoader?> CreateSmbAsync(
        string connectionId,
        string entryPath,
        string? mediaTitle,
        CancellationToken ct)
    {
        SmbMediaSource? source = null;
        try
        {
            var credentials = await Task.Run(
                () => SourcesStore.GetSmbSourceCredentials(connectionId),
                ct).ConfigureAwait(false);
            if (credentials is null || credentials.CredentialUnavailable) return null;
            var record = credentials.Record;
            source = new SmbMediaSource(
                record.Id,
                record.DisplayName,
                record.Address,
                record.Username,
                credentials.Password);
            var directory = SmbPathPolicy.GetParentMountPath(entryPath) ?? "/";
            var title = DisplayTitle(mediaTitle, entryPath);
            return new SiblingSubtitleLoader(source, directory, title, localRoot: null);
        }
        catch (OperationCanceledException)
        {
            source?.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            source?.Dispose();
            AppLog.Warn($"创建 SMB 同目录字幕加载器失败: {ex.GetType().Name}");
            return null;
        }
    }

    private static string ParentWebDavDirectory(string entryPath)
    {
        var trimmed = entryPath.TrimEnd('/');
        if (trimmed.Length == 0) return "/";
        var slash = trimmed.LastIndexOf('/');
        return slash <= 0 ? "/" : trimmed[..(slash + 1)];
    }

    private static string DisplayTitle(string? mediaTitle, string entryPath)
    {
        var trimmedTitle = (mediaTitle ?? string.Empty).Trim();
        if (trimmedTitle.Length > 0) return trimmedTitle;
        var slash = entryPath.LastIndexOf('/');
        return slash >= 0 && slash < entryPath.Length - 1 ? entryPath[(slash + 1)..] : entryPath;
    }

    private static string SafeFileName(string? value)
    {
        var raw = (value ?? string.Empty).Trim();
        if (raw.Length == 0 || raw is "." or "..") return string.Empty;
        if (raw.IndexOfAny(['/', '\\']) >= 0) return string.Empty;
        if (raw.Any(char.IsControl)) return string.Empty;
        return raw;
    }

    private static string ExtensionOf(string fileName)
    {
        var dot = fileName.LastIndexOf('.');
        return dot < 0 || dot == fileName.Length - 1 ? string.Empty : fileName[dot..];
    }

    private static bool IsSupportedSubtitleExtension(string extension) =>
        extension.Length > 1 &&
        SiblingSubtitleMatcher.Extensions.Any(item =>
            string.Equals(item, extension[1..], StringComparison.OrdinalIgnoreCase));

    private static string TitleOf(string fileName)
    {
        var dot = fileName.LastIndexOf('.');
        var title = dot > 0 ? fileName[..dot] : fileName;
        title = title.Trim();
        return title.Length == 0 ? fileName : title;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 清理失败由启动清理兜底。
        }
    }

    private void EnsureUsable()
    {
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(SiblingSubtitleLoader));
    }
}
