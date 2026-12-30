namespace UnUPlayer.App.MediaServer;

public interface MediaServerApi
{
    MediaServerVendor Vendor { get; }

    Task<MediaServerPublicInfo> GetPublicInfoAsync(string baseUrl, bool allowCleartext = false, CancellationToken ct = default);

    Task<MediaServerSession> AuthenticateAsync(
        string baseUrl,
        string username,
        string password,
        MediaServerClientIdentity client,
        bool allowCleartext = false,
        CancellationToken ct = default);

    Task<IReadOnlyList<MediaServerLibrary>> ListLibrariesAsync(MediaServerSession session, CancellationToken ct = default);

    Task<MediaServerPage<MediaServerItem>> ListItemsAsync(
        MediaServerSession session,
        MediaServerItemsQuery query,
        CancellationToken ct = default);

    Task<MediaServerItemDetail> GetItemDetailAsync(MediaServerSession session, string itemId, CancellationToken ct = default);

    Task<MediaServerPlaybackInfo> GetPlaybackInfoAsync(
        MediaServerSession session,
        MediaServerPlaybackRequest request,
        CancellationToken ct = default);

    Task<MediaServerPlaybackPlan> PreparePlaybackAsync(
        MediaServerSession session,
        MediaServerPlaybackRequest request,
        CancellationToken ct = default);

    MediaServerImageRequest ImageRequest(
        MediaServerSession session,
        string itemId,
        MediaServerImageType imageType = MediaServerImageType.Primary,
        int? imageIndex = null,
        string? imageTag = null,
        int? maxWidth = null,
        int? maxHeight = null);

    Task ReportPlaybackStartedAsync(MediaServerSession session, MediaServerPlaybackState state, CancellationToken ct = default);

    Task ReportPlaybackProgressAsync(MediaServerSession session, MediaServerPlaybackState state, CancellationToken ct = default);

    Task ReportPlaybackStoppedAsync(
        MediaServerSession session,
        MediaServerPlaybackState state,
        bool failed,
        CancellationToken ct = default);

    Task LogoutAsync(MediaServerSession session, CancellationToken ct = default);
}

public static class MediaServerApiFactory
{
    public static MediaServerApi Create(MediaServerVendor vendor, IMediaServerTransport? transport = null) => vendor switch
    {
        MediaServerVendor.Jellyfin => new JellyfinApiAdapter(transport ?? MediaServerHttpTransport.Shared),
        MediaServerVendor.Emby => new EmbyApiAdapter(transport ?? MediaServerHttpTransport.Shared),
        _ => throw new ArgumentOutOfRangeException(nameof(vendor)),
    };
}

internal static class MediaServerApiHelpers
{
    public static MediaServerPage<T> CreatePage<T>(
        string operation,
        IReadOnlyList<T> items,
        MediaServerItemsQuery query,
        int? responseStartIndex,
        int? totalRecordCount,
        int returnedItemCount)
    {
        var startIndex = responseStartIndex ?? query.StartIndex;
        var limit = query.Limit;
        // 游标使用原始数组槽数（含空值），但不能接受错页或溢出后不再前进的游标。
        if (items is null ||
            startIndex != query.StartIndex ||
            startIndex < 0 ||
            limit is < 1 or > MediaServerItemsQuery.MaxPageSize ||
            returnedItemCount < items.Count ||
            returnedItemCount > int.MaxValue - startIndex ||
            returnedItemCount > limit ||
            totalRecordCount is < 0)
        {
            throw new MediaServerProtocolException(operation);
        }
        return new MediaServerPage<T>(items, startIndex, limit, totalRecordCount, returnedItemCount);
    }

    public static void RequireSessionVendor(MediaServerSession session, MediaServerVendor vendor)
    {
        if (session.Vendor != vendor) throw new ArgumentException("媒体服务器会话类型不匹配", nameof(session));
        session.Validate();
    }

    public static void RequireSuccessfulResponse(MediaServerHttpRequest request, MediaServerHttpResponse response)
    {
        if (response.StatusCode is < 200 or > 299)
        {
            throw new MediaServerHttpException(request.Operation, response.StatusCode);
        }
    }

    public static string Required(this string? value, string operation) =>
        !string.IsNullOrWhiteSpace(value) ? value : throw new MediaServerProtocolException(operation);
}
