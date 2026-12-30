namespace UnUPlayer.App.MediaServer;

public sealed record MediaServerConnection(
    string Id,
    MediaServerVendor Vendor,
    string Name,
    string BaseUrl,
    string ServerId,
    string? ServerVersion,
    string UserId,
    string Username,
    string AccessToken,
    string DeviceId,
    bool CredentialUnavailable = false)
{
    public override string ToString() =>
        $"MediaServerConnection(Id={Id}, Vendor={Vendor}, Name={Name}, BaseUrl=<redacted>, ServerId={ServerId}, " +
        $"ServerVersion={ServerVersion}, UserId={UserId}, Username={Username}, AccessToken=<redacted>, " +
        $"DeviceId={DeviceId}, CredentialUnavailable={CredentialUnavailable})";

    public MediaServerConnectionSummary ToSummary() => new(
        Id, Vendor, Name, BaseUrl, ServerId, ServerVersion, UserId, Username, CredentialUnavailable);
}

public sealed record MediaServerConnectionSummary(
    string Id,
    MediaServerVendor Vendor,
    string Name,
    string BaseUrl,
    string ServerId,
    string? ServerVersion,
    string UserId,
    string Username,
    bool CredentialUnavailable = false)
{
    public override string ToString() =>
        $"MediaServerConnectionSummary(Id={Id}, Vendor={Vendor}, Name={Name}, BaseUrl=<redacted>, ServerId={ServerId}, " +
        $"ServerVersion={ServerVersion}, UserId={UserId}, Username={Username}, CredentialUnavailable={CredentialUnavailable})";
}

/// <summary>媒体服务器连接持久化抽象；实现负责 token 的平台密文保护与规范化校验。</summary>
public interface IMediaServerConnectionStore
{
    IReadOnlyList<MediaServerConnection> LoadAll();
    void Add(MediaServerConnection connection, bool allowCleartext);
    void Update(MediaServerConnection connection, bool allowCleartext);
    void Remove(string id);
}

/// <summary>
/// 媒体服务器连接服务：登录/删除（删除前 best-effort logout）/匿名探测复核后创建会话/生成播放计划。
/// 不直接保存明文 token 到日志或字符串输出。
/// </summary>
public sealed class MediaServerConnectionService
{
    public const int DefaultRemoveLogoutTimeoutMs = 5000;
    private readonly IMediaServerConnectionStore _store;
    private readonly Func<MediaServerClientIdentity> _clientIdentityProvider;
    private readonly Func<MediaServerVendor, MediaServerApi> _apiFactory;
    private readonly Func<string> _connectionIdFactory;
    private readonly int _removeLogoutTimeoutMs;

    public MediaServerConnectionService(
        IMediaServerConnectionStore store,
        Func<MediaServerClientIdentity> clientIdentityProvider,
        Func<MediaServerVendor, MediaServerApi>? apiFactory = null,
        Func<string>? connectionIdFactory = null,
        int removeLogoutTimeoutMs = DefaultRemoveLogoutTimeoutMs)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _clientIdentityProvider = clientIdentityProvider ?? throw new ArgumentNullException(nameof(clientIdentityProvider));
        _apiFactory = apiFactory ?? (vendor => MediaServerApiFactory.Create(vendor));
        _connectionIdFactory = connectionIdFactory ?? (() => Guid.NewGuid().ToString("N"));
        if (removeLogoutTimeoutMs <= 0) throw new ArgumentOutOfRangeException(nameof(removeLogoutTimeoutMs));
        _removeLogoutTimeoutMs = removeLogoutTimeoutMs;
    }

    public Task<IReadOnlyList<MediaServerConnectionSummary>> ListConnectionsAsync(CancellationToken ct = default) =>
        Task.Run<IReadOnlyList<MediaServerConnectionSummary>>(
            () => _store.LoadAll().Select(c => c.ToSummary()).ToList(),
            ct);

    public async Task<MediaServerConnectionSummary> ConnectAsync(
        MediaServerVendor vendor,
        string name,
        string baseUrl,
        string username,
        string password,
        bool allowCleartext = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("连接名称不能为空", nameof(name));
        if (string.IsNullOrWhiteSpace(username)) throw new ArgumentException("用户名不能为空", nameof(username));
        var client = _clientIdentityProvider();
        client.Validate();
        var api = _apiFactory(vendor);
        if (api.Vendor != vendor) throw new InvalidOperationException("媒体服务器 API 类型不匹配");
        var session = await api.AuthenticateAsync(baseUrl, username, password, client, allowCleartext, ct).ConfigureAwait(false);
        if (session.Vendor != vendor) throw new InvalidOperationException("媒体服务器会话类型不匹配");
        try
        {
            session.Validate();
            var connection = ValidateForMutation(new MediaServerConnection(
                _connectionIdFactory(),
                vendor,
                name.Trim(),
                session.ApiBaseUrl,
                session.ServerId,
                session.ServerVersion,
                session.UserId,
                session.Username,
                session.AccessToken,
                client.DeviceId), allowCleartext);
            await Task.Run(() => _store.Add(connection, allowCleartext), ct).ConfigureAwait(false);
            return connection.ToSummary();
        }
        catch (OperationCanceledException)
        {
            await TryLogoutAsync(api, session, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await TryLogoutAsync(api, session, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<IReadOnlyList<MediaServerConnectionSummary>> RemoveAsync(
        string connectionId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(connectionId)) throw new ArgumentException("连接 ID 不能为空", nameof(connectionId));
        var connection = await Task.Run(
            () => _store.LoadAll().FirstOrDefault(c => c.Id == connectionId),
            ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        // 先删除本地记录：若本地删除失败，服务器会话与 token 仍保持可用，避免连接残留但凭据已失效。
        await Task.Run(() => _store.Remove(connectionId), ct).ConfigureAwait(false);
        if (connection is not null && !connection.CredentialUnavailable)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_removeLogoutTimeoutMs);
            try
            {
                var api = _apiFactory(connection.Vendor);
                var client = _clientIdentityProvider();
                var publicInfo = await api.GetPublicInfoAsync(
                    connection.BaseUrl,
                    IsHttp(connection.BaseUrl),
                    timeout.Token).ConfigureAwait(false);
                if (publicInfo.Vendor == connection.Vendor &&
                    string.Equals(publicInfo.ServerId, connection.ServerId, StringComparison.Ordinal) &&
                    MediaServerUrlPolicy.BaseUrlsMatch(publicInfo.ApiBaseUrl, connection.BaseUrl, connection.Vendor) &&
                    string.Equals(client.DeviceId, connection.DeviceId, StringComparison.Ordinal))
                {
                    var session = CreateSessionFrom(connection, publicInfo, client);
                    await api.LogoutAsync(session, timeout.Token).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // best-effort：超时、网络不可达或凭据解密失败不阻断删除；服务器会话由服务端过期回收。
            }
        }
        ct.ThrowIfCancellationRequested();
        return await ListConnectionsAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 从 library.db 读取当前连接记录并匿名探测复核服务器身份后创建会话。
    /// 本应用不保存密码，不会自动重新登录；401 刷新只能读取到存储中被外部更新后的新 token。
    /// </summary>
    public async Task<MediaServerSession> CreateSessionAsync(string connectionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(connectionId)) throw new ArgumentException("连接 ID 不能为空", nameof(connectionId));
        var connection = await Task.Run(
            () => _store.LoadAll().FirstOrDefault(c => c.Id == connectionId),
            ct).ConfigureAwait(false) ?? throw new MediaServerException("找不到媒体服务器连接");
        if (connection.CredentialUnavailable) throw new MediaServerException("媒体服务器凭据已失效");
        var client = _clientIdentityProvider();
        var api = _apiFactory(connection.Vendor);
        var publicInfo = await api.GetPublicInfoAsync(
            connection.BaseUrl,
            IsHttp(connection.BaseUrl),
            ct).ConfigureAwait(false);
        if (publicInfo.Vendor != connection.Vendor) throw new MediaServerException("媒体服务器类型与保存记录不匹配");
        if (!string.Equals(publicInfo.ServerId, connection.ServerId, StringComparison.Ordinal))
        {
            throw new MediaServerException("媒体服务器身份与保存记录不匹配");
        }
        if (!string.Equals(client.DeviceId, connection.DeviceId, StringComparison.Ordinal))
        {
            throw new MediaServerException("媒体服务器设备身份与保存记录不匹配");
        }
        if (!MediaServerUrlPolicy.BaseUrlsMatch(connection.BaseUrl, publicInfo.ApiBaseUrl, connection.Vendor))
        {
            throw new MediaServerException("媒体服务器地址与保存记录不匹配");
        }
        return new MediaServerSession(
            connection.Vendor,
            connection.BaseUrl,
            connection.ServerId,
            publicInfo.Version,
            connection.UserId,
            connection.Username,
            connection.AccessToken,
            client,
            connection.Id);
    }

    public async Task<MediaServerPlaybackPlan> PreparePlaybackAsync(
        string connectionId,
        MediaServerPlaybackRequest request,
        CancellationToken ct = default)
    {
        request.Validate();
        var session = await CreateSessionAsync(connectionId, ct).ConfigureAwait(false);
        var api = _apiFactory(session.Vendor);
        return await api.PreparePlaybackAsync(session, request, ct).ConfigureAwait(false);
    }

    private async Task TryLogoutAsync(MediaServerApi api, MediaServerSession session, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_removeLogoutTimeoutMs);
            await api.LogoutAsync(session, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 删除/保存失败后的清理注销为 best-effort。
        }
    }

    private static MediaServerConnection ValidateForMutation(MediaServerConnection connection, bool allowCleartext)
    {
        if (string.IsNullOrWhiteSpace(connection.Id)) throw new ArgumentException("连接 ID 不能为空");
        if (string.IsNullOrWhiteSpace(connection.Name)) throw new ArgumentException("连接名称不能为空");
        if (string.IsNullOrWhiteSpace(connection.ServerId)) throw new ArgumentException("服务器 ID 不能为空");
        if (string.IsNullOrWhiteSpace(connection.UserId)) throw new ArgumentException("用户 ID 不能为空");
        if (string.IsNullOrWhiteSpace(connection.Username)) throw new ArgumentException("用户名不能为空");
        if (string.IsNullOrWhiteSpace(connection.DeviceId)) throw new ArgumentException("设备 ID 不能为空");
        if (string.IsNullOrWhiteSpace(connection.AccessToken)) throw new ArgumentException("媒体服务器 token 不能为空");
        if (connection.AccessToken.Length > 8192 ||
            connection.AccessToken.Any(c => char.IsControl(c) || c == ','))
        {
            throw new ArgumentException("媒体服务器 token 包含非法字符");
        }
        var validation = MediaServerUrlPolicy.ValidateBaseUrl(connection.BaseUrl, connection.Vendor);
        if (!validation.IsValid)
        {
            throw new ArgumentException(validation.ErrorMessage ?? "媒体服务器地址无效", nameof(connection));
        }
        if (validation.RequiresCleartextConfirmation && !allowCleartext)
        {
            throw new ArgumentException("HTTP 媒体服务器必须经过用户明确授权", nameof(allowCleartext));
        }
        return connection with
        {
            Id = connection.Id.Trim(),
            Name = connection.Name.Trim(),
            BaseUrl = validation.NormalizedApiBaseUrl!,
            ServerId = connection.ServerId.Trim(),
            ServerVersion = string.IsNullOrWhiteSpace(connection.ServerVersion) ? null : connection.ServerVersion.Trim(),
            UserId = connection.UserId.Trim(),
            Username = connection.Username.Trim(),
            DeviceId = connection.DeviceId.Trim(),
            CredentialUnavailable = false,
        };
    }

    private static MediaServerSession CreateSessionFrom(
        MediaServerConnection connection,
        MediaServerPublicInfo publicInfo,
        MediaServerClientIdentity client) => new(
        connection.Vendor,
        connection.BaseUrl,
        connection.ServerId,
        publicInfo.Version,
        connection.UserId,
        connection.Username,
        connection.AccessToken,
        client,
        connection.Id);

    private static bool IsHttp(string baseUrl) =>
        baseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
}
