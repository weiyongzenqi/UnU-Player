using UnUPlayer.App.Media;
using UnUPlayer.App.Danmaku;

namespace UnUPlayer.App.WebDav;

/// <summary>
/// WebDAV 媒体来源适配器：把 WebDavClient 接到统一 MediaSource 接口。
/// WebDavHttpTransport 由调用方共享注入，Dispose 为 no-op，不关闭共享传输。
/// </summary>
public sealed class WebDavSource : MediaSource, IMeteredDownloadSource
{
    private readonly string _connectionId;
    private readonly WebDavClient _client;

    public WebDavSource(
        string connectionId,
        string displayName,
        string baseUrl,
        string username,
        string password,
        WebDavHttpTransport transport,
        TimeSpan? fallbackRequestInterval = null)
    {
        if (string.IsNullOrWhiteSpace(connectionId)) throw new ArgumentException("连接 Id 不能为空", nameof(connectionId));
        ArgumentNullException.ThrowIfNull(transport);
        _connectionId = connectionId;
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? baseUrl : displayName.Trim();
        _client = new WebDavClient(transport, baseUrl, username, password, fallbackRequestInterval);
    }

    public MediaSourceKind Kind => MediaSourceKind.WebDav;

    public string DisplayName { get; }

    /// <summary>队列只保留连接身份，不保留浏览时的客户端、传输或密码。</summary>
    internal (string ConnectionId, string BaseUrl, string Username) QueueIdentity =>
        (_connectionId, _client.BaseUrl, _client.Username);

    public string ResolvePlayUrl(string path) => _client.ResolvePlayUrl(path);

    public Task<IReadOnlyList<MediaEntry>> ListFolderAsync(string path, CancellationToken ct = default) =>
        _client.ListDirectoryAsync(path, ct);

    public Task<IReadOnlyList<MediaEntry>> ListFolderAllAsync(string path, CancellationToken ct = default) =>
        _client.ListDirectoryAllAsync(path, ct);

    internal Task<IReadOnlyList<MediaEntry>> ListForScanAsync(string path, CancellationToken ct) =>
        _client.ListForScanAsync(path, ct);

    public PlayableMedia CreateQueueItem(MediaEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.IsDirectory) throw new ArgumentException("队列条目必须是文件", nameof(entry));
        if (!MediaKeys.TryCreateWebDav(_connectionId, entry.Path, out var mediaKey))
        {
            throw new ArgumentException("WebDAV 路径无法生成稳定媒体键", nameof(entry));
        }
        var playable = new PlayableMedia(
            Url: _client.ResolvePlayUrl(entry.Path),
            Title: string.IsNullOrWhiteSpace(entry.Name) ? entry.Path : entry.Name,
            SourceKind: MediaSourceKind.WebDav,
            MediaKey: mediaKey,
            Headers: null,
            TmdbId: entry.TmdbId,
            SeasonNumber: entry.SeasonNumber,
            EpisodeNumber: entry.EpisodeNumber);
        return playable;
    }

    public Task<PlayableMedia> ResolvePlayMediaAsync(MediaEntry entry, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var url = _client.ResolvePlayUrl(entry.Path);
        var playable = new PlayableMedia(
            Url: url,
            Title: string.IsNullOrWhiteSpace(entry.Name) ? entry.Path : entry.Name,
            SourceKind: MediaSourceKind.WebDav,
            MediaKey: MediaKeys.TryCreateWebDav(_connectionId, entry.Path, out var mediaKey) ? mediaKey : null,
            Headers: _client.PlayHeaders(),
            TmdbId: entry.TmdbId,
            SeasonNumber: entry.SeasonNumber,
            EpisodeNumber: entry.EpisodeNumber)
        {
            RemoteHashIdentity = RemoteDanmakuHash.Identity(
                _connectionId, _client.BaseUrl, _client.Username, entry.Path, url),
        };
        return Task.FromResult(playable);
    }

    /// <summary>交给 mpv 前解析播放重定向：同源保留 Basic 并禁止后续自动跳转，跨源移除认证头并允许受限跳转。</summary>
    public async Task<PlayableMedia> ResolvePreparedPlayMediaAsync(MediaEntry entry, CancellationToken ct = default)
    {
        var stable = await ResolvePlayMediaAsync(entry, ct).ConfigureAwait(false);
        var request = await _client.ResolvePlaybackRequestAsync(entry.Path, ct).ConfigureAwait(false);
        return stable with
        {
            Url = request.Url,
            Headers = request.Headers,
            FollowRedirects = request.FollowRedirects,
            RemoteHashIdentity = RemoteDanmakuHash.Identity(
                _connectionId, _client.BaseUrl, _client.Username, entry.Path, request.Url),
        };
    }

    public Task<bool> TestConnectionAsync(CancellationToken ct = default) =>
        _client.TestConnectionAsync(ct);

    public Task<string?> ReadTextFileAsync(string path, CancellationToken ct = default) =>
        _client.ReadTextFileAsync(path, ct);

    public Task<bool> DownloadToFileAsync(
        string path,
        string destinationPath,
        long maxBytes = long.MaxValue,
        CancellationToken ct = default) =>
        _client.DownloadToFileAsync(path, destinationPath, maxBytes, ct);

    Task<bool> IMeteredDownloadSource.DownloadMeteredAsync(
        string path, string destinationPath, long maxBytes, DownloadMeter meter, CancellationToken ct) =>
        _client.DownloadToFileAsync(path, destinationPath, maxBytes, ct, meter);

    public Task<bool> DeleteFileAsync(string path, CancellationToken ct = default) =>
        _client.DeleteFileAsync(path, ct);

    public void Dispose()
    {
        // 共享 WebDavHttpTransport 不归本实例所有。
    }
}
