using UnUPlayer.App.Media;
using UnUPlayer.App.MediaServer;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Danmaku;

/// <summary>本地文件指纹：文件大小与前 16MiB MD5，供手动匹配缓存与自动匹配哈希共用，避免重复读盘。</summary>
public sealed record DanmakuFileFingerprint(long FileSize, string FileHash);

/// <summary>播放器触发弹幕加载所需媒体信息；LocalFilePath 仅本地可读文件才提供。</summary>
public sealed record DanmakuPlaybackSource(
    string FileName,
    string UrlOrPath,
    string? LocalFilePath = null,
    long? TmdbId = null,
    long? SeasonNumber = null,
    long? EpisodeNumber = null,
    string? SeriesName = null,
    string? MediaKey = null)
{
    internal string? RemoteHashIdentity { get; init; }
    internal MediaServerFileOrigin? ServerOrigin { get; init; }
    public override string ToString() => "弹幕播放来源（地址与标识已隐藏）";
}

/// <summary>
/// 播放器弹幕自动加载编排：按当前设置快照创建客户端与缓存，本地文件提供 16MiB MD5 哈希与文件大小，
/// 远程文件仅在匹配顺序到达哈希时按登记连接取样；网络、缓存与哈希失败不抛出（取消与凭据解密异常向上传播）。
/// </summary>
public sealed class DanmakuPlaybackLoader
{
    private readonly string _cacheDir;
    private readonly Func<DanmakuSettings, DandanplayClient?> _clientFactory;

    public DanmakuPlaybackLoader(
        string cacheDir,
        Func<DanmakuSettings, DandanplayClient?>? clientFactory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDir);
        _cacheDir = cacheDir;
        _clientFactory = clientFactory ?? (settings => DanmakuAccess.CreateClient(settings));
    }

    public static bool ShouldAutoLoad(DanmakuSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings.Enabled && DanmakuAccess.IsConfigured(settings);
    }

    // 仅自动加载持有启动快照。显式选集和更新弹幕使用自己的请求，不受显示开关影响。
    internal static bool ShouldCancelAutoLoad(DanmakuSettings? started, DanmakuSettings current,
        DanmakuPlaybackSource? source) =>
        started is not null && (!current.Enabled ||
            (source?.RemoteHashIdentity is not null && started.AllowRemoteHash && !current.AllowRemoteHash) ||
            (source?.ServerOrigin is not null && started.AllowMediaServerHash && !current.AllowMediaServerHash) ||
            (started.MatchPriority != current.MatchPriority &&
                started.ToMatchConfig().MatchOrder.Except(current.ToMatchConfig().MatchOrder).Any()));

    /// <summary>手动匹配初始关键词：媒体服务器番名优先，其次清洗后的文件名/标题。</summary>
    public static string ResolveManualSearchKeyword(DanmakuPlaybackSource? source)
    {
        if (source is null) return string.Empty;
        var series = (source.SeriesName ?? string.Empty).Trim();
        if (series.Length > 0) return series;
        var cleaned = DanmakuMatcher.CleanSearchKeyword(source.FileName);
        return cleaned.Length > 0 ? cleaned : (source.FileName ?? string.Empty).Trim();
    }

    /// <summary>从播放器媒体模型提取弹幕请求信息；媒体服务器优先显式文件名与结构化提示，不把合成 stream 路径当文件名。</summary>
    public static DanmakuPlaybackSource CreatePlaybackSource(PlayableMedia playable)
    {
        ArgumentNullException.ThrowIfNull(playable);
        var url = playable.Url ?? string.Empty;
        var explicitName = (playable.DanmakuFileName ?? string.Empty).Trim();
        var hint = playable.DanmakuHint;
        string fileName;
        string? localPath = null;
        if (explicitName.Length > 0)
        {
            fileName = explicitName;
            if (playable.SourceKind == MediaSourceKind.Local &&
                !url.StartsWith("av://", StringComparison.OrdinalIgnoreCase))
            {
                localPath = url;
            }
        }
        else if (playable.SourceKind == MediaSourceKind.Local)
        {
            localPath = url.StartsWith("av://", StringComparison.OrdinalIgnoreCase) ? null : url;
            try
            {
                fileName = Path.GetFileName(url);
            }
            catch
            {
                fileName = string.Empty;
            }
        }
        else if (playable.SourceKind == MediaSourceKind.Jellyfin || playable.SourceKind == MediaSourceKind.Emby)
        {
            fileName = MediaServerPlayableFactory.BuildDanmakuFileName(playable.Title, hint) ?? string.Empty;
        }
        else if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.AbsolutePath))
        {
            try
            {
                fileName = Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
            }
            catch
            {
                fileName = string.Empty;
            }
        }
        else
        {
            try
            {
                fileName = Path.GetFileName(url);
            }
            catch
            {
                fileName = string.Empty;
            }
        }
        if (string.IsNullOrWhiteSpace(fileName)) fileName = (playable.Title ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(fileName)) fileName = (hint?.SeriesName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(fileName)) fileName = playable.MediaKey ?? string.Empty;
        var seriesName = string.IsNullOrWhiteSpace(hint?.SeriesName) ? null : hint!.SeriesName!.Trim();
        var tmdbId = playable.TmdbId ?? hint?.TmdbId;
        var seasonNumber = playable.SeasonNumber ?? hint?.SeasonNumber;
        var episodeNumber = playable.EpisodeNumber ?? hint?.EpisodeNumber;
        var path = string.Empty;
        var remote = playable.SourceKind is MediaSourceKind.WebDav or MediaSourceKind.Smb &&
            playable.RemoteHashIdentity is not null &&
            RemoteDanmakuHash.TryGetPath(playable.MediaKey, out var kind, out _, out path) &&
            kind == playable.SourceKind;
        if (remote)
        {
            // 播放 URL 可能是临时重定向地址，文件名只从原挂载路径提取。
            var original = playable.SourceKind == MediaSourceKind.WebDav ? Uri.UnescapeDataString(path) : path;
            fileName = Path.GetFileName(original);
        }
        var serverOrigin = playable.ServerFile is { } prepared && prepared.PlaybackUrl == url &&
            prepared.Origin.MatchesKey(playable.MediaKey) ? prepared.Origin : null;
        return new DanmakuPlaybackSource(
            fileName,
            serverOrigin is null ? url : fileName,
            localPath,
            tmdbId,
            seasonNumber,
            episodeNumber,
            seriesName,
            playable.MediaKey)
        {
            RemoteHashIdentity = remote ? playable.RemoteHashIdentity : null,
            ServerOrigin = serverOrigin,
        };
    }

    // 文件选择器也能打开共享。未登记的网络路径不能借用本地指纹，亦不能使用登记来源的授权。
    private static bool HasDriveRoot(string path) =>
        Path.IsPathFullyQualified(path) && Path.GetPathRoot(path) is { Length: 3 } && char.IsAsciiLetter(path[0]);

    internal static bool IsLocalDrive(DriveType type) =>
        type is DriveType.Fixed or DriveType.Removable or DriveType.CDRom or DriveType.Ram;

    private static Task<DanmakuFileFingerprint?> LocalFingerprintAsync(
        string path, DanmakuFileFingerprint? known, CancellationToken ct) =>
        Task.Run<DanmakuFileFingerprint?>(async () =>
        {
            try
            {
                // 盘符可能映射到网络。检查盘符和逐级重解析点时也不可占用 UI 线程。
                var full = Path.GetFullPath(path);
                var root = Path.GetPathRoot(full)!;
                if (!IsLocalDrive(new DriveInfo(root).DriveType)) return null;
                var current = root;
                foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar))
                {
                    ct.ThrowIfCancellationRequested();
                    current = Path.Combine(current, part);
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return null;
                }
                ct.ThrowIfCancellationRequested();
                if (known is not null) return known;
                var size = new FileInfo(full).Length;
                if (size <= 0) return null;
                var hash = await DanmakuFileHash.ComputeAsync(full, ct).ConfigureAwait(false);
                return new DanmakuFileFingerprint(size, hash);
            }
            catch (OperationCanceledException) { throw; }
            catch { return null; }
        }, ct);

    /// <summary>
    /// 解析手动匹配缓存键并顺带产出本地文件指纹：本地文件用 16MiB MD5（重命名仍可命中），
    /// 远程媒体用稳定 MediaKey，URL 回退键做 SHA-256 避免持久化明文链接；取消向上传播，哈希失败静默回退。
    /// </summary>
    public static async Task<(string? Key, DanmakuFileFingerprint? Fingerprint)> ResolveManualMatchKeyAsync(
        DanmakuPlaybackSource source,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ct.ThrowIfCancellationRequested();
        var localPath = (source.LocalFilePath ?? string.Empty).Trim();
        if (HasDriveRoot(localPath))
        {
            var fingerprint = await LocalFingerprintAsync(localPath, null, ct).ConfigureAwait(false);
            if (fingerprint is not null) return ("file:" + fingerprint.FileHash, fingerprint);
        }
        var mediaKey = (source.MediaKey ?? string.Empty).Trim();
        if (mediaKey.Length > 0) return ("media:" + mediaKey, null);
        var url = (source.UrlOrPath ?? string.Empty).Trim();
        if (url.Length > 0)
        {
            // URL 可能带查询参数/token，缓存键仅保存其哈希，避免明文持久化到缓存文件。
            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(url));
            return ("url:" + Convert.ToHexString(hash).ToLowerInvariant(), null);
        }
        return (null, null);
    }

    public static DanmakuRequest BuildRequest(
        DanmakuPlaybackSource source,
        DanmakuSettings settings,
        DanmakuFileFingerprint? knownFingerprint = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(settings);
        var fileName = (source.FileName ?? string.Empty).Trim();
        if (fileName.Length == 0) fileName = Path.GetFileName(source.UrlOrPath ?? string.Empty);
        var urlOrPath = (source.UrlOrPath ?? string.Empty).Trim();
        var config = settings.ToMatchConfig();
        Func<CancellationToken, Task<(long FileSize, string FileHash)?>>? hashProvider = null;
        var localPath = (source.LocalFilePath ?? string.Empty).Trim();
        if (HasDriveRoot(localPath))
        {
            hashProvider = async ct =>
            {
                var value = await LocalFingerprintAsync(localPath, knownFingerprint, ct).ConfigureAwait(false);
                return value is null ? null : (value.FileSize, value.FileHash);
            };
        }
        else if (source.ServerOrigin is { } origin && origin.MatchesKey(source.MediaKey))
        {
            if (settings.AllowMediaServerHash && config.MatchOrder.Contains(DanmakuMatchMethod.Hash))
                hashProvider = ct => RemoteDanmakuHash.ComputeAsync(source, ct);
        }
        else if (source.RemoteHashIdentity is not null && RemoteDanmakuHash.TryGetPath(
                     source.MediaKey, out var remoteKind, out _, out var remotePath))
        {
            if (settings.AllowRemoteHash && config.MatchOrder.Contains(DanmakuMatchMethod.Hash))
                hashProvider = ct => RemoteDanmakuHash.ComputeAsync(source, ct);
            urlOrPath = remoteKind == MediaSourceKind.WebDav ? Uri.UnescapeDataString(remotePath) : remotePath;
        }
        var season = source.SeasonNumber is > 0 and <= 999 ? (int)source.SeasonNumber.Value : (int?)null;
        var episode = source.EpisodeNumber is > 0 and <= 99_999 ? (int)source.EpisodeNumber.Value : (int?)null;
        var tmdb = source.TmdbId is > 0 ? source.TmdbId : null;
        return new DanmakuRequest(
            fileName,
            urlOrPath,
            config,
            HashProvider: hashProvider,
            DatabaseTmdbId: tmdb,
            SeasonHint: season,
            EpisodeHint: episode);
    }

    public async Task<DanmakuLoadResult> LoadAsync(
        DanmakuSettings settings,
        DanmakuPlaybackSource source,
        CancellationToken ct = default,
        DanmakuFileFingerprint? knownFingerprint = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(source);
        ct.ThrowIfCancellationRequested();
        if (!ShouldAutoLoad(settings)) return new DanmakuLoadResult(null, [], false);
        var snapshot = settings.Clone();
        snapshot.Normalize();
        using var client = _clientFactory(snapshot);
        if (client is null) return new DanmakuLoadResult(null, [], false);
        var service = new DanmakuService(client, new DanmakuCache(_cacheDir));
        var request = BuildRequest(source, snapshot, knownFingerprint);
        return await service.LoadAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>按手动选择的弹弹play 剧集 id 拉取弹幕并复用缓存。</summary>
    public async Task<DanmakuLoadResult> LoadManualAsync(
        DanmakuSettings settings,
        long episodeId,
        CancellationToken ct = default,
        bool refresh = false)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (episodeId <= 0) throw new ArgumentOutOfRangeException(nameof(episodeId));
        ct.ThrowIfCancellationRequested();
        if (!DanmakuAccess.IsConfigured(settings)) return new DanmakuLoadResult(null, [], false);
        var snapshot = settings.Clone();
        snapshot.Normalize();
        using var client = _clientFactory(snapshot);
        if (client is null) return new DanmakuLoadResult(null, [], false);
        var service = new DanmakuService(client, new DanmakuCache(_cacheDir));
        var request = new DanmakuRequest(
            FileName: string.Empty,
            UrlOrPath: string.Empty,
            Config: snapshot.ToMatchConfig(),
            ManualEpisodeId: episodeId,
            RefreshComments: refresh);
        return await service.LoadAsync(request, ct).ConfigureAwait(false);
    }
}
