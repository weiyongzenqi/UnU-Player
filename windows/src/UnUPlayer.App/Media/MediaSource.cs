namespace UnUPlayer.App.Media;

/// <summary>媒体来源抽象：本地/WebDAV/SMB/Jellyfin/Emby 等统一列目录并解析可播放媒体。</summary>
public interface MediaSource : IDisposable
{
    MediaSourceKind Kind { get; }
    string DisplayName { get; }

    Task<IReadOnlyList<MediaEntry>> ListFolderAsync(string path, CancellationToken ct = default);
    Task<IReadOnlyList<MediaEntry>> ListFolderAllAsync(string path, CancellationToken ct = default);
    Task<PlayableMedia> ResolvePlayMediaAsync(MediaEntry entry, CancellationToken ct = default);
    /// <summary>构建仅用于内存播放队列的轻量条目：不探测文件存在性、不发起网络请求、不携带认证头；切换时再准备。</summary>
    PlayableMedia CreateQueueItem(MediaEntry entry);
    Task<bool> TestConnectionAsync(CancellationToken ct = default);
    Task<string?> ReadTextFileAsync(string path, CancellationToken ct = default);
    Task<bool> DownloadToFileAsync(string path, string destinationPath, long maxBytes = long.MaxValue, CancellationToken ct = default);
    Task<bool> DeleteFileAsync(string path, CancellationToken ct = default);
}

/// <summary>单次传输独占的读取额度。在写盘前记账，来源清理临时文件后仍能结算失败传输。</summary>
internal sealed class DownloadMeter(long allowance)
{
    internal long Received { get; private set; }
    internal int ReadSize(int bufferLength) => (int)Math.Min(allowance - Received, bufferLength);
    internal void Record(int bytes)
    {
        if (bytes < 0 || bytes > allowance - Received) throw new IOException("读取超过传输额度");
        Received += bytes;
    }
}

internal interface IMeteredDownloadSource
{
    Task<bool> DownloadMeteredAsync(string path, string destinationPath, long maxBytes,
        DownloadMeter meter, CancellationToken ct);
}
