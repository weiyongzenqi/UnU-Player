using System.Collections.Frozen;
using UnUPlayer.App.Danmaku;
using UnUPlayer.App.Data;
using UnUPlayer.App.Media;

namespace UnUPlayer.App.MediaServer;

/// <summary>
/// 只由通过会话校验的 DirectPlay 计划创建。源站文件不随播放地址变化，不能拿字幕地址、
/// 播放器的临时 URL 或手工构造的 PlayableMedia 发起带身份的哈希取样。
/// </summary>
internal sealed class MediaServerFileOrigin
{
    private readonly MediaServerVendor _vendor;
    private readonly string _connectionId;
    private readonly string _deviceId;
    private readonly string _serverId;
    private readonly string _userId;
    private readonly string _itemId;
    internal MediaServerHttpRequest Resource { get; }

    internal MediaServerFileOrigin(MediaServerSession session, string itemId, string url,
        IReadOnlyDictionary<string, string> headers)
    {
        _vendor = session.Vendor;
        _connectionId = session.ConnectionId!;
        _deviceId = session.Client.DeviceId;
        _serverId = session.ServerId;
        _userId = session.UserId;
        _itemId = itemId;
        Resource = new MediaServerHttpRequest("media-server.stream", MediaServerHttpMethod.Get, url,
            headers.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase)) { ApiBaseUrl = session.ApiBaseUrl };
    }

    internal bool MatchesKey(string? mediaKey) =>
        mediaKey == MediaServerHistoryKeys.MediaKey(_vendor, _serverId, _userId, _itemId) ||
        MediaServerHistoryKeys.Parse(mediaKey) is { ConnectionId: { } id } key &&
            id == _connectionId && key.ItemId == _itemId && key.SourceKind == _vendor.SourceKind();

    internal Task<PlayableMedia> PrepareAsync(PlayableMedia item, CancellationToken ct)
    {
        if (item.Url != Resource.Url || item.SourceKind != _vendor.SourceKind() || !MatchesKey(item.MediaKey))
            throw new MediaServerException("直放计划不属于当前媒体");
        return MediaServerHttpTransport.WithSharedAsync(transport =>
            transport.ReadFileAsync(Resource, MediaFileGet.Purpose.Playback, (result, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (result.Response is { } response && (int)response.StatusCode is not (200 or 206 or 416))
                    throw new MediaServerHttpException(Resource.Operation, (int)response.StatusCode);
                return Task.FromResult(item with
                {
                    Url = result.Url,
                    Headers = result.Anonymous ? null : Resource.Headers,
                    FollowRedirects = result.Anonymous,
                    ServerFile = new MediaServerPreparedFile(this, result.Url),
                });
            }, ct));
    }

    internal async Task<(long, string)?> ReadHashAsync(CancellationToken ct)
    {
        // 临时签名可能已经被播放器消耗。仅在原连接和认证均未变时从合成的直放 URL 重新取样。
        if (!IsCurrent()) return null;
        var hash = await MediaServerHttpTransport.WithSharedAsync(transport =>
            transport.ReadFileAsync(Resource, MediaFileGet.Purpose.Hash,
                (result, token) => RemoteDanmakuHash.ReadResponseAsync(result.Response!, token), ct))
            .ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return hash is not null && IsCurrent() ? hash : null;
    }

    internal bool IsCurrent()
    {
        var connection = SourcesStore.GetMediaServerConnection(_connectionId);
        if (connection is not { CredentialUnavailable: false } || connection.Vendor != _vendor ||
            connection.ServerId != _serverId || connection.UserId != _userId || connection.DeviceId != _deviceId ||
            !MediaServerUrlPolicy.BaseUrlsMatch(connection.BaseUrl, Resource.ApiBaseUrl, _vendor)) return false;
        return _vendor == MediaServerVendor.Emby
            ? Resource.Headers.GetValueOrDefault("X-Emby-Token") == connection.AccessToken
            : Resource.Headers.GetValueOrDefault("Authorization") ==
                MediaServerAuthentication.JellyfinTokenAuthorization(connection.AccessToken);
    }
}

internal sealed record MediaServerPreparedFile(MediaServerFileOrigin Origin, string PlaybackUrl)
{
    public override string ToString() => "媒体服务器直放文件（地址与凭据已隐藏）";
}
