using UnUPlayer.App.MediaServer;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class MediaServerServiceTests
{
    private static MediaServerClientIdentity TestClient() => new("UnU Player", "0.2.5", "客厅", "device-1");

    [Fact]
    public async Task ConnectionServiceConnectsVerifiesSessionsAndRemovesBestEffort()
    {
        var store = new FakeConnectionStore();
        var api = new ServiceApi();
        var client = TestClient();
        var service = new MediaServerConnectionService(store, () => client, _ => api, () => "conn-1");
        api.AuthenticateSession = new MediaServerSession(
            MediaServerVendor.Jellyfin,
            "https://media.example.test/jellyfin",
            "jf-server",
            "10.11",
            "jf-user",
            "alice",
            "jf-secret",
            client);
        var summary = await service.ConnectAsync(
            MediaServerVendor.Jellyfin,
            " 家庭服 ",
            "https://media.example.test/jellyfin/",
            "alice",
            "password",
            allowCleartext: false);
        Assert.Equal("conn-1", summary.Id);
        Assert.Equal("家庭服", summary.Name);
        Assert.Equal("jf-server", summary.ServerId);
        Assert.Contains("jf-secret", store.Items.Single().AccessToken);
        Assert.DoesNotContain("jf-secret", summary.ToString());
        Assert.DoesNotContain("jf-secret", store.Items.Single().ToString());

        api.PublicInfo = new MediaServerPublicInfo(
            MediaServerVendor.Jellyfin,
            "jf-server",
            "家庭服",
            "10.12",
            "Jellyfin Server",
            "https://media.example.test/jellyfin");
        var session = await service.CreateSessionAsync("conn-1");
        Assert.Equal("jf-secret", session.AccessToken);
        Assert.Equal("conn-1", session.ConnectionId);
        Assert.Equal("10.12", session.ServerVersion);

        api.PublicInfo = api.PublicInfo! with { ServerId = "other" };
        await Assert.ThrowsAsync<MediaServerException>(() => service.CreateSessionAsync("conn-1"));
        api.PublicInfo = api.PublicInfo! with { ServerId = "jf-server", ApiBaseUrl = "https://media.example.test/other" };
        await Assert.ThrowsAsync<MediaServerException>(() => service.CreateSessionAsync("conn-1"));
        api.PublicInfo = api.PublicInfo! with { ApiBaseUrl = "https://media.example.test/jellyfin" };
        store.Items[0] = store.Items[0] with { DeviceId = "different-device" };
        await Assert.ThrowsAsync<MediaServerException>(() => service.CreateSessionAsync("conn-1"));
        store.Items[0] = store.Items[0] with { DeviceId = client.DeviceId };

        api.PreparePlan = new MediaServerPlaybackPlan(
            MediaServerVendor.Jellyfin,
            "conn-1",
            "jf-server",
            "jf-user",
            "item-1",
            "source-1",
            "play-1",
            MediaServerPlayMethod.DirectPlay,
            "https://media.example.test/jellyfin/Videos/item-1/stream.mkv",
            new Dictionary<string, string>(),
            [],
            null,
            0);
        var plan = await service.PreparePlaybackAsync("conn-1", new MediaServerPlaybackRequest("item-1"));
        Assert.Equal("conn-1", api.LastPrepareSession!.ConnectionId);
        Assert.Equal("source-1", plan.MediaSourceId);

        api.LogoutError = new MediaServerException("network down");
        var remaining = await service.RemoveAsync("conn-1");
        Assert.Empty(remaining);
        Assert.Empty(store.Items);

        // 存储失败时必须 best-effort 注销并重新抛出。
        var failingStore = new FakeConnectionStore { ThrowOnAdd = new IOException("db busy") };
        var failingApi = new ServiceApi
        {
            AuthenticateSession = new MediaServerSession(
                MediaServerVendor.Emby,
                "https://media.example.test/emby",
                "srv",
                null,
                "user",
                "bob",
                "emby-secret",
                client),
        };
        var failingService = new MediaServerConnectionService(failingStore, () => client, _ => failingApi, () => "conn-2");
        await Assert.ThrowsAsync<IOException>(() => failingService.ConnectAsync(
            MediaServerVendor.Emby,
            "Emby",
            "https://media.example.test",
            "bob",
            "pw"));
        Assert.Equal(1, failingApi.LogoutCalls);

        failingStore.ThrowOnAdd = null;
        failingApi.AuthenticateSession = failingApi.AuthenticateSession! with
        {
            ApiBaseUrl = "http://media.example.test/emby",
        };
        await Assert.ThrowsAsync<ArgumentException>(() => failingService.ConnectAsync(
            MediaServerVendor.Emby,
            "Emby",
            "http://media.example.test",
            "bob",
            "pw",
            allowCleartext: false));
    }

    [Fact]
    public void ClientIdentityPersistsGeneratedDeviceId()
    {
        var root = TestFiles.CreateDirectory("ms-identity-");
        try
        {
            SettingsStore.LoadFrom(root);
            var first = MediaServerClientIdentityProvider.GetOrCreate();
            var second = MediaServerClientIdentityProvider.GetOrCreate();
            Assert.Equal(first.DeviceId, second.DeviceId);
            Assert.True(Guid.TryParse(first.DeviceId, out _));
            Assert.Equal("UnU Player", first.ClientName);
            Assert.Equal("Windows", first.DeviceName);
            Assert.False(string.IsNullOrWhiteSpace(first.ClientVersion));
            SettingsStore.SaveNow();
            SettingsStore.LoadFrom(root);
            Assert.Equal(first.DeviceId, SettingsStore.Current.General.MediaServerDeviceId);
        }
        finally
        {
            SettingsStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void BaseUrlsMatchHandlesSubPathsAndOrigins()
    {
        Assert.True(MediaServerUrlPolicy.BaseUrlsMatch(
            "https://media.example.test/reverse",
            "https://media.example.test/reverse/emby",
            MediaServerVendor.Emby));
        Assert.False(MediaServerUrlPolicy.BaseUrlsMatch(
            "https://media.example.test/other/emby",
            "https://media.example.test/reverse/emby",
            MediaServerVendor.Emby));
        Assert.False(MediaServerUrlPolicy.BaseUrlsMatch(
            "https://media.example.test/reverse",
            "http://media.example.test/reverse",
            MediaServerVendor.Jellyfin));
    }

    private sealed class FakeConnectionStore : IMediaServerConnectionStore
    {
        public List<MediaServerConnection> Items { get; } = [];
        public Exception? ThrowOnAdd { get; set; }

        public IReadOnlyList<MediaServerConnection> LoadAll() => Items.Select(item => item with { }).ToList();

        public void Add(MediaServerConnection connection, bool allowCleartext)
        {
            if (ThrowOnAdd is not null) throw ThrowOnAdd;
            Items.Add(connection);
        }

        public void Update(MediaServerConnection connection, bool allowCleartext)
        {
            var index = Items.FindIndex(item => item.Id == connection.Id);
            if (index < 0) throw new InvalidOperationException("missing");
            Items[index] = connection;
        }

        public void Remove(string id) => Items.RemoveAll(item => item.Id == id);
    }

    private sealed class ServiceApi : MediaServerApi
    {
        public MediaServerSession? AuthenticateSession { get; set; }
        public MediaServerPublicInfo? PublicInfo { get; set; }
        public MediaServerPlaybackPlan? PreparePlan { get; set; }
        public MediaServerSession? LastPrepareSession { get; private set; }
        public Exception? LogoutError { get; set; }
        public int LogoutCalls { get; private set; }

        public MediaServerVendor Vendor =>
            AuthenticateSession?.Vendor ?? PublicInfo?.Vendor ?? MediaServerVendor.Jellyfin;

        public Task<MediaServerPublicInfo> GetPublicInfoAsync(
            string baseUrl,
            bool allowCleartext = false,
            CancellationToken ct = default)
        {
            if (PublicInfo is null) throw new InvalidOperationException("public info not configured");
            return Task.FromResult(PublicInfo);
        }

        public Task<MediaServerSession> AuthenticateAsync(
            string baseUrl,
            string username,
            string password,
            MediaServerClientIdentity client,
            bool allowCleartext = false,
            CancellationToken ct = default)
        {
            if (AuthenticateSession is null) throw new InvalidOperationException("auth session not configured");
            return Task.FromResult(AuthenticateSession);
        }

        public Task<MediaServerPlaybackPlan> PreparePlaybackAsync(
            MediaServerSession session,
            MediaServerPlaybackRequest request,
            CancellationToken ct = default)
        {
            LastPrepareSession = session;
            if (PreparePlan is null) throw new InvalidOperationException("plan not configured");
            return Task.FromResult(PreparePlan);
        }

        public Task LogoutAsync(MediaServerSession session, CancellationToken ct = default)
        {
            LogoutCalls++;
            if (LogoutError is not null) throw LogoutError;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<MediaServerLibrary>> ListLibrariesAsync(MediaServerSession session, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<MediaServerPage<MediaServerItem>> ListItemsAsync(MediaServerSession session, MediaServerItemsQuery query, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<MediaServerItemDetail> GetItemDetailAsync(MediaServerSession session, string itemId, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<MediaServerPlaybackInfo> GetPlaybackInfoAsync(MediaServerSession session, MediaServerPlaybackRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public MediaServerImageRequest ImageRequest(MediaServerSession session, string itemId, MediaServerImageType imageType = MediaServerImageType.Primary, int? imageIndex = null, string? imageTag = null, int? maxWidth = null, int? maxHeight = null) =>
            throw new NotSupportedException();
        public Task ReportPlaybackStartedAsync(MediaServerSession session, MediaServerPlaybackState state, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task ReportPlaybackProgressAsync(MediaServerSession session, MediaServerPlaybackState state, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task ReportPlaybackStoppedAsync(MediaServerSession session, MediaServerPlaybackState state, bool failed, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
