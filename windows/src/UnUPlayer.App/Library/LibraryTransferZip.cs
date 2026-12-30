using System.IO.Compression;
using System.Text;

namespace UnUPlayer.App.Library;

/// <summary>导出包条目与大小上限（与 Android <c>LibraryImporter</c>/<c>LibraryZip</c> 保持一致）。</summary>
internal static class LibraryTransferLimits
{
    internal const long MaxImportFileBytes = 512L * 1024 * 1024;
    internal const long MaxManifestBytes = 64L * 1024;
    internal const long MaxDataBytes = 64L * 1024 * 1024;
    internal const long MaxImageBytes = 32L * 1024 * 1024;
    internal const long MaxTotalImageBytes = 512L * 1024 * 1024;
    internal const int MaxZipEntries = 200_000;
    internal const int MaxImportedImages = 100_000;
    internal const int MaxImportedShows = 100_000;
    internal const int MaxImportedEpisodes = 1_000_000;
}

/// <summary>导出包 zip 写入：同目录 .part 临时文件写完后再原子替换目标文件。</summary>
internal sealed class LibraryTransferZipWriter : IDisposable
{
    private readonly string _destination;
    private readonly string _temp;
    private readonly FileStream _stream;
    private readonly ZipArchive _archive;
    private long _totalImageBytes;
    private bool _completed;

    internal LibraryTransferZipWriter(string destinationPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        _destination = Path.GetFullPath(destinationPath);
        var directory = Path.GetDirectoryName(_destination)
            ?? throw new ArgumentException("导出文件路径无效", nameof(destinationPath));
        Directory.CreateDirectory(directory);
        _temp = Path.Combine(directory, $"{Path.GetFileName(_destination)}.{Guid.NewGuid():N}.part");
        _stream = new FileStream(_temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        try
        {
            _archive = new ZipArchive(_stream, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8);
        }
        catch
        {
            _stream.Dispose();
            TryDelete(_temp);
            throw;
        }
    }

    internal void PutText(string entryName, string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entryName);
        var entry = _archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var output = entry.Open();
        var bytes = Encoding.UTF8.GetBytes(text);
        output.Write(bytes, 0, bytes.Length);
    }

    /// <summary>流式复制本地图片；条目总字节与单图字节均有上限。</summary>
    internal void PutFile(string entryName, string sourcePath, long maxEntryBytes = LibraryTransferLimits.MaxImageBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entryName);
        if (!File.Exists(sourcePath)) return;
        var sourceInfo = new FileInfo(sourcePath);
        if (sourceInfo.Length <= 0 || sourceInfo.Length > maxEntryBytes)
            throw new InvalidDataException($"图片超过单张上限: {Path.GetFileName(sourcePath)}");
        if (_totalImageBytes + sourceInfo.Length > LibraryTransferLimits.MaxTotalImageBytes)
            throw new InvalidDataException("导出包图片总量超过上限");
        var entry = _archive.CreateEntry(entryName, CompressionLevel.NoCompression);
        using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var output = entry.Open();
        var buffer = new byte[64 * 1024];
        long copied = 0;
        while (true)
        {
            var read = input.Read(buffer, 0, buffer.Length);
            if (read <= 0) break;
            copied += read;
            if (copied > maxEntryBytes) throw new InvalidDataException($"图片超过单张上限: {Path.GetFileName(sourcePath)}");
            output.Write(buffer, 0, read);
        }
        _totalImageBytes += copied;
        if (_totalImageBytes > LibraryTransferLimits.MaxTotalImageBytes)
            throw new InvalidDataException("导出包图片总量超过上限");
    }

    /// <summary>收尾并原子发布；未调用本方法直接 Dispose 会删除临时文件。</summary>
    internal void Complete()
    {
        if (_completed) return;
        _archive.Dispose();
        _stream.Flush(flushToDisk: true);
        _stream.Dispose();
        try
        {
            File.Move(_temp, _destination, overwrite: true);
            _completed = true;
        }
        catch
        {
            TryDelete(_temp);
            throw;
        }
    }

    public void Dispose()
    {
        if (_completed) return;
        try { _archive.Dispose(); } catch { /* 忽略收尾异常 */ }
        try { _stream.Dispose(); } catch { /* 忽略收尾异常 */ }
        TryDelete(_temp);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch { /* 剩余临时文件不阻断导出失败反馈 */ }
    }
}

/// <summary>校验后的导入包内容（仅有 manifest 与结构化数据；图片在还原阶段按条目读取）。</summary>
internal sealed record LibraryTransferPayload(
    LibraryExportManifest Manifest,
    LibraryExportData Data,
    long ImportedFileBytes);

/// <summary>导入包读取与边界校验；所有失败均不影响目标数据。</summary>
internal static class LibraryTransferZipReader
{
    internal static LibraryTransferPayload ReadPayload(string zipPath, CancellationToken ct = default)
    {
        var info = new FileInfo(zipPath);
        if (!info.Exists) throw new InvalidDataException("导入文件不存在");
        if (info.Length <= 0) throw new InvalidDataException("导入文件为空");
        if (info.Length > LibraryTransferLimits.MaxImportFileBytes)
            throw new InvalidDataException("导入文件超过大小上限");
        using var stream = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false, Encoding.UTF8);
        var entries = archive.Entries;
        if (entries.Count > LibraryTransferLimits.MaxZipEntries)
            throw new InvalidDataException("导入包条目数量超过上限");
        string? manifestText = null;
        string? dataText = null;
        var imageEntries = 0;
        long imageBytes = 0;
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            var name = entry.FullName;
            switch (name)
            {
                case "manifest.json":
                    if (manifestText is not null) throw new InvalidDataException("导入包包含重复 manifest");
                    manifestText = ReadEntryText(entry, LibraryTransferLimits.MaxManifestBytes);
                    break;
                case "data/library.json":
                    if (dataText is not null) throw new InvalidDataException("导入包包含重复媒体库数据");
                    dataText = ReadEntryText(entry, LibraryTransferLimits.MaxDataBytes);
                    break;
                case "data/":
                    SkipEntry(entry, LibraryTransferLimits.MaxManifestBytes);
                    break;
                default:
                    if (!name.StartsWith(LibraryTransferImageNaming.ImagesPrefix, StringComparison.Ordinal))
                        throw new InvalidDataException($"导入包包含不支持的条目: {name}");
                    if (!name.EndsWith('/'))
                    {
                        if (++imageEntries > LibraryTransferLimits.MaxImportedImages)
                            throw new InvalidDataException("导入包图片数量超过上限");
                    }
                    imageBytes += SkipEntry(entry, LibraryTransferLimits.MaxImageBytes);
                    if (imageBytes > LibraryTransferLimits.MaxTotalImageBytes)
                        throw new InvalidDataException("导入包图片总量超过上限");
                    break;
            }
        }
        if (manifestText is null) throw new InvalidDataException("导入包缺少 manifest.json");
        var manifest = LibraryTransferCodec.DecodeManifest(manifestText)
            ?? throw new InvalidDataException("导入包格式不支持");
        if (manifest.FormatVersion < 1 || manifest.FormatVersion > LibraryExportManifest.CurrentFormatVersion)
            throw new InvalidDataException("导入包格式版本不支持");
        if (dataText is null) throw new InvalidDataException("导入包缺少 data/library.json");
        var data = LibraryTransferCodec.DecodeData(dataText)
            ?? throw new InvalidDataException("导入包数据无法解析");
        if (data.Connection is null) throw new InvalidDataException("导入包缺少连接信息");
        if (data.Library is null) throw new InvalidDataException("导入包缺少媒体库配置");
        if (data.Connection.Password is not null)
            throw new InvalidDataException("导入包包含未加密连接密码，请在来源设备重新导出");
        if (data.Shows is null || data.Shows.Count > LibraryTransferLimits.MaxImportedShows)
            throw new InvalidDataException("导入包番剧数量超过上限");
        long episodeCount = 0;
        foreach (var show in data.Shows)
        {
            ct.ThrowIfCancellationRequested();
            if (show is null || show.Seasons is null) throw new InvalidDataException("导入包番剧数据不完整");
            foreach (var season in show.Seasons)
            {
                if (season?.Episodes is null) throw new InvalidDataException("导入包季度数据不完整");
                episodeCount += season.Episodes.Count;
                if (episodeCount > LibraryTransferLimits.MaxImportedEpisodes)
                    throw new InvalidDataException("导入包剧集数量超过上限");
            }
        }
        return new LibraryTransferPayload(manifest, data, info.Length);
    }

    /// <summary>打开包逐条枚举 images/ 图片（只读校验后由调用方读取或跳过）。</summary>
    internal static List<LibraryTransferImageEntry> ListImageEntries(string zipPath, CancellationToken ct = default)
    {
        using var stream = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false, Encoding.UTF8);
        var result = new List<LibraryTransferImageEntry>();
        var count = 0;
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var name = entry.FullName;
            if (!name.StartsWith(LibraryTransferImageNaming.ImagesPrefix, StringComparison.Ordinal)) continue;
            if (name.EndsWith('/'))
            {
                SkipEntry(entry, LibraryTransferLimits.MaxImageBytes);
                continue;
            }
            if (++count > LibraryTransferLimits.MaxImportedImages)
                throw new InvalidDataException("导入包图片数量超过上限");
            if (entry.Length > LibraryTransferLimits.MaxImageBytes)
                throw new InvalidDataException("导入包图片超过单张上限");
            total += entry.Length;
            if (total > LibraryTransferLimits.MaxTotalImageBytes)
                throw new InvalidDataException("导入包图片总量超过上限");
            result.Add(new LibraryTransferImageEntry(name, entry.Length));
        }
        return result;
    }

    /// <summary>逐条打开图片条目并读取受限字节；读取完成前不允许超限。</summary>
    internal static byte[] ReadImageBytes(string zipPath, string entryName, CancellationToken ct = default)
    {
        using var stream = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false, Encoding.UTF8);
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (!string.Equals(entry.FullName, entryName, StringComparison.Ordinal)) continue;
            return ReadEntryBytes(entry, LibraryTransferLimits.MaxImageBytes);
        }
        throw new InvalidDataException("导入包图片条目不存在");
    }

    private static string ReadEntryText(ZipArchiveEntry entry, long maxBytes)
    {
        var bytes = ReadEntryBytes(entry, maxBytes);
        return Encoding.UTF8.GetString(bytes);
    }

    private static byte[] ReadEntryBytes(ZipArchiveEntry entry, long maxBytes)
    {
        if (entry.Length > maxBytes)
            throw new InvalidDataException("导入包条目超过读取上限");
        using var input = entry.Open();
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        long total = 0;
        while (true)
        {
            var read = input.Read(buffer, 0, buffer.Length);
            if (read <= 0) break;
            total += read;
            if (total > maxBytes) throw new InvalidDataException("导入包条目超过读取上限");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private static long SkipEntry(ZipArchiveEntry entry, long maxBytes)
    {
        if (entry.Length > maxBytes) throw new InvalidDataException("导入包条目超过读取上限");
        using var input = entry.Open();
        var buffer = new byte[16 * 1024];
        long total = 0;
        while (true)
        {
            var read = input.Read(buffer, 0, buffer.Length);
            if (read <= 0) break;
            total += read;
            if (total > maxBytes) throw new InvalidDataException("导入包条目超过读取上限");
        }
        return total;
    }
}

internal sealed record LibraryTransferImageEntry(string EntryName, long Length);
