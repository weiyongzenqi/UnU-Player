using System.Text.Json.Serialization.Metadata;

using System.Globalization;

namespace UnUPlayer.App.MediaServer;

/// <summary>Emby 独立 API 适配器：独立 DTO、匿名探测、登录、目录库/条目/详情与 DirectPlay 计划。</summary>
public sealed class EmbyApiAdapter : MediaServerApi
{
    private const string ProductName = "Emby";
    private const string BrowseFields = "Overview,PrimaryImageAspectRatio";
    private readonly IMediaServerTransport _transport;

    public EmbyApiAdapter(IMediaServerTransport? transport = null)
    {
        _transport = transport ?? MediaServerHttpTransport.Shared;
    }

    public MediaServerVendor Vendor => MediaServerVendor.Emby;

    public async Task<MediaServerPublicInfo> GetPublicInfoAsync(
        string baseUrl,
        bool allowCleartext = false,
        CancellationToken ct = default)
    {
        var apiBaseUrl = MediaServerUrlPolicy.RequireApiBaseUrl(baseUrl, Vendor, allowCleartext);
        var request = new MediaServerHttpRequest(
            "emby.public-info",
            MediaServerHttpMethod.Get,
            MediaServerUrlPolicy.BuildUrl(apiBaseUrl, ["System", "Info", "Public"]),
            JsonHeaders());
        var dto = await ExecuteAndDecodeAsync(request, MediaServerJsonContext.Default.EmbyPublicInfoDto, ct).ConfigureAwait(false);
        var productName = string.IsNullOrWhiteSpace(dto.ProductName) ? null : dto.ProductName.Trim();
        if (productName is not null &&
            !productName.StartsWith(ProductName, StringComparison.OrdinalIgnoreCase))
        {
            throw new MediaServerProtocolException(request.Operation);
        }
        return new MediaServerPublicInfo(
            Vendor,
            dto.Id.Required(request.Operation),
            string.IsNullOrWhiteSpace(dto.ServerName) ? "Emby" : dto.ServerName,
            dto.Version ?? string.Empty,
            productName,
            apiBaseUrl);
    }

    public async Task<MediaServerSession> AuthenticateAsync(
        string baseUrl,
        string username,
        string password,
        MediaServerClientIdentity client,
        bool allowCleartext = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(username)) throw new ArgumentException("用户名不能为空", nameof(username));
        client.Validate();
        var publicInfo = await GetPublicInfoAsync(baseUrl, allowCleartext, ct).ConfigureAwait(false);
        var request = new MediaServerHttpRequest(
            "emby.authenticate",
            MediaServerHttpMethod.Post,
            MediaServerUrlPolicy.BuildUrl(publicInfo.ApiBaseUrl, ["Users", "AuthenticateByName"]),
            WithHeader(JsonHeaders(), "X-Emby-Authorization", MediaServerAuthentication.EmbyAuthorization(client)),
            MediaServerJson.Serialize(new EmbyAuthenticateRequestDto { Username = username.Trim(), Pw = password }, MediaServerJsonContext.Default.EmbyAuthenticateRequestDto));
        var dto = await ExecuteAndDecodeAsync(request, MediaServerJsonContext.Default.EmbyAuthenticationResultDto, ct).ConfigureAwait(false);
        var responseServerId = string.IsNullOrWhiteSpace(dto.ServerId) ? null : dto.ServerId;
        if (responseServerId is not null &&
            !string.Equals(responseServerId, publicInfo.ServerId, StringComparison.Ordinal))
        {
            throw new MediaServerProtocolException(request.Operation);
        }
        var userId = string.IsNullOrWhiteSpace(dto.User?.Id)
            ? throw new MediaServerProtocolException(request.Operation)
            : dto.User!.Id!;
        return new MediaServerSession(
            Vendor,
            publicInfo.ApiBaseUrl,
            publicInfo.ServerId,
            publicInfo.Version,
            userId,
            string.IsNullOrWhiteSpace(dto.User?.Name) ? username.Trim() : dto.User!.Name!,
            dto.AccessToken.Required(request.Operation),
            client);
    }

    public async Task<IReadOnlyList<MediaServerLibrary>> ListLibrariesAsync(
        MediaServerSession session,
        CancellationToken ct = default)
    {
        MediaServerApiHelpers.RequireSessionVendor(session, Vendor);
        var request = new MediaServerHttpRequest(
            "emby.list-libraries",
            MediaServerHttpMethod.Get,
            MediaServerUrlPolicy.BuildUrl(
                session.ApiBaseUrl,
                ["Users", session.UserId, "Views"],
                new Dictionary<string, string?>
                {
                    ["IncludeExternalContent"] = "false",
                }),
            SessionHeaders(session));
        var dto = await ExecuteAndDecodeAsync(request, MediaServerJsonContext.Default.EmbyItemsResultDto, ct).ConfigureAwait(false);
        return (dto.Items ?? [])
            .OfType<EmbyItemDto>()
            .Where(item => !string.IsNullOrWhiteSpace(item.Id) && !item.Id!.Any(char.IsControl))
            .Select(item => new MediaServerLibrary(
                item.Id!,
                string.IsNullOrWhiteSpace(item.Name) ? item.Id! : item.Name!,
                item.CollectionType,
                GetPrimaryImageTag(item)))
            .ToList();
    }

    public async Task<MediaServerPage<MediaServerItem>> ListItemsAsync(
        MediaServerSession session,
        MediaServerItemsQuery query,
        CancellationToken ct = default)
    {
        MediaServerApiHelpers.RequireSessionVendor(session, Vendor);
        query.Validate();
        var request = new MediaServerHttpRequest(
            "emby.list-items",
            MediaServerHttpMethod.Get,
            MediaServerUrlPolicy.BuildUrl(
                session.ApiBaseUrl,
                ["Users", session.UserId, "Items"],
                ItemQuery(query)),
            SessionHeaders(session));
        var dto = await ExecuteAndDecodeAsync(request, MediaServerJsonContext.Default.EmbyItemsResultDto, ct).ConfigureAwait(false);
        var rawItems = dto.Items ?? [];
        var items = rawItems.OfType<EmbyItemDto>().Select(MapItem).OfType<MediaServerItem>().ToList();
        return MediaServerApiHelpers.CreatePage(
            "emby.list-items",
            items,
            query,
            dto.StartIndex,
            dto.TotalRecordCount,
            rawItems.Count);
    }

    public async Task<MediaServerItemDetail> GetItemDetailAsync(
        MediaServerSession session,
        string itemId,
        CancellationToken ct = default)
    {
        MediaServerApiHelpers.RequireSessionVendor(session, Vendor);
        if (string.IsNullOrWhiteSpace(itemId)) throw new ArgumentException("媒体 item ID 不能为空", nameof(itemId));
        if (itemId.Any(char.IsControl)) throw new ArgumentException("媒体 item ID 包含非法字符", nameof(itemId));
        var request = new MediaServerHttpRequest(
            "emby.item-detail",
            MediaServerHttpMethod.Get,
            MediaServerUrlPolicy.BuildUrl(session.ApiBaseUrl, ["Users", session.UserId, "Items", itemId]),
            SessionHeaders(session));
        var dto = await ExecuteAndDecodeAsync(request, MediaServerJsonContext.Default.EmbyItemDto, ct).ConfigureAwait(false);
        var id = dto.Id.Required(request.Operation);
        return MapDetail(id, dto);
    }

    public async Task<MediaServerPlaybackInfo> GetPlaybackInfoAsync(
        MediaServerSession session,
        MediaServerPlaybackRequest request,
        CancellationToken ct = default)
    {
        MediaServerApiHelpers.RequireSessionVendor(session, Vendor);
        request.Validate();
        var wireRequest = new EmbyPlaybackRequestDto
        {
            UserId = session.UserId,
            MediaSourceId = request.MediaSourceId,
            StartTimeTicks = MediaServerConversions.MillisecondsToTicks(request.StartPositionMs),
            AudioStreamIndex = request.AudioStreamIndex,
            SubtitleStreamIndex = request.SubtitleStreamIndex,
            MaxStreamingBitrate = request.MaxStreamingBitrate,
        };
        var httpRequest = new MediaServerHttpRequest(
            "emby.playback-info",
            MediaServerHttpMethod.Post,
            MediaServerUrlPolicy.BuildUrl(session.ApiBaseUrl, ["Items", request.ItemId, "PlaybackInfo"]),
            SessionHeaders(session),
            MediaServerJson.Serialize(wireRequest, MediaServerJsonContext.Default.EmbyPlaybackRequestDto));
        var dto = await ExecuteAndDecodeAsync(httpRequest, MediaServerJsonContext.Default.EmbyPlaybackInfoDto, ct).ConfigureAwait(false);
        return new MediaServerPlaybackInfo(
            dto.PlaySessionId,
            dto.ErrorCode,
            (dto.MediaSources ?? []).OfType<EmbyMediaSourceDto>()
                .Select(source => MapMediaSource(source, session.AccessToken))
                .OfType<MediaServerMediaSource>()
                .ToList());
    }

    public async Task<MediaServerPlaybackPlan> PreparePlaybackAsync(
        MediaServerSession session,
        MediaServerPlaybackRequest request,
        CancellationToken ct = default)
    {
        var info = await GetPlaybackInfoAsync(session, request, ct).ConfigureAwait(false);
        return MediaServerResources.BuildDirectPlayPlan(session, request, info, AuthenticationHeaders(session));
    }

    public MediaServerImageRequest ImageRequest(
        MediaServerSession session,
        string itemId,
        MediaServerImageType imageType = MediaServerImageType.Primary,
        int? imageIndex = null,
        string? imageTag = null,
        int? maxWidth = null,
        int? maxHeight = null)
    {
        MediaServerApiHelpers.RequireSessionVendor(session, Vendor);
        return MediaServerResources.BuildImageRequest(
            session,
            itemId,
            imageType,
            imageIndex,
            imageTag,
            maxWidth,
            maxHeight,
            AuthenticationHeaders(session));
    }

    public Task ReportPlaybackStartedAsync(
        MediaServerSession session,
        MediaServerPlaybackState state,
        CancellationToken ct = default) =>
        ExecuteWithoutResponseAsync(
            session,
            "emby.playing",
            ["Sessions", "Playing"],
            MediaServerJson.Serialize(ToProgressDto(state), MediaServerJsonContext.Default.EmbyPlaybackProgressDto),
            ct);

    public Task ReportPlaybackProgressAsync(
        MediaServerSession session,
        MediaServerPlaybackState state,
        CancellationToken ct = default) =>
        ExecuteWithoutResponseAsync(
            session,
            "emby.progress",
            ["Sessions", "Playing", "Progress"],
            MediaServerJson.Serialize(ToProgressDto(state), MediaServerJsonContext.Default.EmbyPlaybackProgressDto),
            ct);

    public Task ReportPlaybackStoppedAsync(
        MediaServerSession session,
        MediaServerPlaybackState state,
        bool failed,
        CancellationToken ct = default)
    {
        state.Validate();
        return ExecuteWithoutResponseAsync(
            session,
            "emby.stopped",
            ["Sessions", "Playing", "Stopped"],
            MediaServerJson.Serialize(
                new EmbyPlaybackStoppedDto
                {
                    ItemId = state.ItemId,
                    MediaSourceId = state.MediaSourceId,
                    PlaySessionId = state.PlaySessionId,
                    PositionTicks = MediaServerConversions.MillisecondsToTicks(state.PositionMs),
                    Failed = failed,
                },
                MediaServerJsonContext.Default.EmbyPlaybackStoppedDto),
            ct);
    }

    public Task LogoutAsync(MediaServerSession session, CancellationToken ct = default) =>
        ExecuteWithoutResponseAsync(session, "emby.logout", ["Sessions", "Logout"], null, ct);

    private async Task ExecuteWithoutResponseAsync(
        MediaServerSession session,
        string operation,
        IReadOnlyList<string> pathSegments,
        string? body,
        CancellationToken ct)
    {
        MediaServerApiHelpers.RequireSessionVendor(session, Vendor);
        var request = new MediaServerHttpRequest(
            operation,
            MediaServerHttpMethod.Post,
            MediaServerUrlPolicy.BuildUrl(session.ApiBaseUrl, pathSegments),
            SessionHeaders(session),
            body);
        var response = await _transport.ExecuteAsync(request, ct).ConfigureAwait(false);
        MediaServerApiHelpers.RequireSuccessfulResponse(request, response);
    }

    private async Task<T> ExecuteAndDecodeAsync<T>(
        MediaServerHttpRequest request,
        JsonTypeInfo<T> typeInfo,
        CancellationToken ct)
    {
        var response = await _transport.ExecuteAsync(request, ct).ConfigureAwait(false);
        MediaServerApiHelpers.RequireSuccessfulResponse(request, response);
        return MediaServerJson.Deserialize(response.Body, request.Operation, typeInfo);
    }

    private static Dictionary<string, string> JsonHeaders() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["Accept"] = "application/json",
        ["Content-Type"] = "application/json",
    };

    private static Dictionary<string, string> WithHeader(
        Dictionary<string, string> headers,
        string name,
        string value)
    {
        headers[name] = value;
        return headers;
    }

    private static Dictionary<string, string> AuthenticationHeaders(MediaServerSession session) =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["X-Emby-Token"] = session.AccessToken,
        };

    private static Dictionary<string, string> SessionHeaders(MediaServerSession session)
    {
        var headers = JsonHeaders();
        foreach (var (name, value) in AuthenticationHeaders(session)) headers[name] = value;
        return headers;
    }

    private static Dictionary<string, string?> ItemQuery(MediaServerItemsQuery query)
    {
        var types = query.IncludeItemTypes?
            .Select(kind => kind.WireName())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToList();
        return new Dictionary<string, string?>
        {
            ["ParentId"] = query.ParentId,
            ["StartIndex"] = query.StartIndex.ToString(CultureInfo.InvariantCulture),
            ["Limit"] = query.Limit.ToString(CultureInfo.InvariantCulture),
            ["Recursive"] = query.Recursive ? "true" : "false",
            ["IncludeItemTypes"] = types is { Count: > 0 } ? string.Join(',', types) : null,
            ["SearchTerm"] = string.IsNullOrWhiteSpace(query.SearchTerm) ? null : query.SearchTerm.Trim(),
            ["Fields"] = BrowseFields,
            ["EnableUserData"] = "true",
            ["EnableImages"] = "true",
            ["ImageTypeLimit"] = "1",
        };
    }

    private static MediaServerItem? MapItem(EmbyItemDto item)
    {
        if (string.IsNullOrWhiteSpace(item.Id) || item.Id!.Any(char.IsControl)) return null;
        var id = item.Id!;
        return new MediaServerItem(
            id,
            string.IsNullOrWhiteSpace(item.Name) ? id : item.Name!,
            MediaServerConversions.ItemKindFromWire(item.Type, item.IsFolder),
            item.IsFolder,
            item.MediaType,
            item.Container,
            MediaServerConversions.TicksToMilliseconds(item.RunTimeTicks),
            item.Overview,
            item.ProductionYear,
            item.SeriesName,
            item.IndexNumber,
            item.ParentIndexNumber,
            GetPrimaryImageTag(item),
            item.UserData is null
                ? null
                : new MediaServerUserData(
                    MediaServerConversions.TicksToMilliseconds(item.UserData.PlaybackPositionTicks) ?? 0,
                    item.UserData.Played,
                    item.UserData.PlayedPercentage))
        {
            SeriesId = item.SeriesId,
            SeasonId = item.SeasonId,
        };
    }

    private static MediaServerItemDetail MapDetail(string id, EmbyItemDto dto) => new(
        id,
        MediaServerConversions.ItemKindFromWire(dto.Type, dto.IsFolder),
        MapProviderIds(dto.ProviderIds),
        string.IsNullOrWhiteSpace(dto.SeriesId) ? null : dto.SeriesId,
        string.IsNullOrWhiteSpace(dto.SeasonId) ? null : dto.SeasonId,
        dto.SeriesName,
        dto.IndexNumber,
        dto.ParentIndexNumber);

    private static string? GetPrimaryImageTag(EmbyItemDto item) =>
        item.ImageTags is not null && item.ImageTags.TryGetValue("Primary", out var tag) &&
        !string.IsNullOrWhiteSpace(tag)
            ? tag
            : null;

    private static IReadOnlyDictionary<string, string> MapProviderIds(Dictionary<string, string>? source) =>
        MapSafeDictionary(source);

    private static IReadOnlyDictionary<string, string> MapSafeDictionary(Dictionary<string, string>? source) =>
        source is null
            ? new Dictionary<string, string>()
            : source
                .Where(pair => !string.IsNullOrWhiteSpace(pair.Key) && pair.Value is not null)
                .ToDictionary(pair => pair.Key, pair => pair.Value);

    private static MediaServerMediaSource? MapMediaSource(EmbyMediaSourceDto source, string accessToken)
    {
        if (string.IsNullOrWhiteSpace(source.Id)) return null;
        return new MediaServerMediaSource(
            source.Id!,
            source.Name,
            source.Container,
            MediaServerConversions.TicksToMilliseconds(source.RunTimeTicks),
            source.SupportsDirectPlay,
            source.SupportsDirectStream,
            source.SupportsTranscoding,
            MediaServerUrlPolicy.CredentialFreeUrlOrNull(source.DirectStreamUrl, accessToken),
            MediaServerUrlPolicy.CredentialFreeUrlOrNull(source.TranscodingUrl, accessToken),
            MapSafeDictionary(source.RequiredHttpHeaders),
            source.DefaultAudioStreamIndex,
            source.DefaultSubtitleStreamIndex,
            (source.MediaStreams ?? []).OfType<EmbyMediaStreamDto>()
                .Where(stream => stream.Index >= 0)
                .Select(stream => new MediaServerMediaStream(
                    stream.Index,
                    stream.Type,
                    stream.Codec,
                    stream.Language,
                    stream.DisplayTitle,
                    stream.IsExternal,
                    stream.DeliveryMethod,
                    MediaServerUrlPolicy.CredentialFreeUrlOrNull(stream.DeliveryUrl, accessToken),
                    stream.SupportsExternalStream))
                .ToList());
    }

    private static EmbyPlaybackProgressDto ToProgressDto(MediaServerPlaybackState state)
    {
        state.Validate();
        return new EmbyPlaybackProgressDto
        {
            ItemId = state.ItemId,
            MediaSourceId = state.MediaSourceId,
            PlaySessionId = state.PlaySessionId,
            PositionTicks = MediaServerConversions.MillisecondsToTicks(state.PositionMs),
            AudioStreamIndex = state.AudioStreamIndex,
            SubtitleStreamIndex = state.SubtitleStreamIndex,
            PlayMethod = state.PlayMethod.WireName(),
            IsPaused = state.IsPaused,
            IsMuted = state.IsMuted,
            CanSeek = state.CanSeek,
        };
    }
}
