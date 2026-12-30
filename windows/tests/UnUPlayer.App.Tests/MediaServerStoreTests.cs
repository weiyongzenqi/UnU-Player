using Microsoft.Data.Sqlite;
using UnUPlayer.App.Data;
using UnUPlayer.App.Media;
using UnUPlayer.App.MediaServer;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class MediaServerStoreTests
{
    private static MediaServerConnection Connection(string id, string baseUrl = "https://media.example.test/jellyfin") => new(
        id,
        MediaServerVendor.Jellyfin,
        "家庭服",
        baseUrl,
        "jf-server",
        "10.11",
        "jf-user",
        "alice",
        "jf-secret-token",
        "device-1");

    [Fact]
    public void MediaServerConnectionsPersistWithProtectedTokenAndCascadeDelete()
    {
        var root = TestFiles.CreateDirectory("ms-store-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var store = new SourcesStoreMediaServerConnectionStore();
            var connection = Connection("conn-1");
            store.Add(connection, allowCleartext: false);

            var loaded = store.LoadAll();
            var item = Assert.Single(loaded);
            Assert.Equal("conn-1", item.Id);
            Assert.Equal(MediaServerVendor.Jellyfin, item.Vendor);
            Assert.Equal("jf-secret-token", item.AccessToken);
            Assert.False(item.CredentialUnavailable);
            Assert.Equal("jf-server", item.ServerId);
            Assert.Equal("10.11", item.ServerVersion);
            Assert.Equal("jf-user", item.UserId);
            Assert.Equal("device-1", item.DeviceId);
            Assert.Equal(MediaSourceKind.Jellyfin, Assert.Single(SourcesStore.ListSources()).Kind);

            var dbPath = Path.Combine(root, "library.db");
            using (var db = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                db.Open();
                using var secret = db.CreateCommand();
                secret.CommandText = "SELECT secret_protected FROM media_sources WHERE id = 'conn-1';";
                var protectedValue = Convert.ToString(secret.ExecuteScalar())!;
                Assert.True(SecretVault.IsProtected(protectedValue));
                Assert.DoesNotContain("jf-secret-token", protectedValue);
            }

            Assert.Throws<ArgumentException>(() => store.Add(connection, allowCleartext: false));
            Assert.Throws<ArgumentException>(() => store.Add(Connection("http-conn", "http://media.example.test/jellyfin"), allowCleartext: false));
            Assert.Throws<ArgumentException>(() => store.Add(
                Connection("too-long", "https://media.example.test/" + new string('a', 5000)),
                allowCleartext: false));

            var updated = connection with { Name = "改名", ServerVersion = "10.12", AccessToken = "new-token" };
            store.Update(updated, allowCleartext: false);
            var afterUpdate = Assert.Single(store.LoadAll());
            Assert.Equal("改名", afterUpdate.Name);
            Assert.Equal("10.12", afterUpdate.ServerVersion);
            Assert.Equal("new-token", afterUpdate.AccessToken);

            store.Remove("conn-1");
            Assert.Empty(store.LoadAll());
            Assert.Empty(SourcesStore.ListSources());
            using (var db = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                db.Open();
                using var count = db.CreateCommand();
                count.CommandText = "SELECT COUNT(*) FROM media_server_connections;";
                Assert.Equal(0L, Convert.ToInt64(count.ExecuteScalar()));
            }
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void CorruptMediaServerSecretIsMarkedUnavailableAndOldSchemaMigrates()
    {
        var root = TestFiles.CreateDirectory("ms-store-corrupt-");
        try
        {
            var dbPath = Path.Combine(root, "library.db");
            using (var db = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = """
                    CREATE TABLE media_sources (
                        id TEXT PRIMARY KEY NOT NULL,
                        kind TEXT NOT NULL,
                        display_name TEXT NOT NULL,
                        address TEXT NOT NULL,
                        address_key TEXT NOT NULL,
                        username TEXT NOT NULL DEFAULT '',
                        secret_protected TEXT NOT NULL DEFAULT '',
                        created_at INTEGER NOT NULL,
                        last_used_at INTEGER NOT NULL DEFAULT 0
                    );
                    CREATE UNIQUE INDEX ux_media_sources_kind_address_key ON media_sources(kind, address_key);
                    PRAGMA user_version = 1;
                    """;
                command.ExecuteNonQuery();
            }
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            // 首次访问触发旧库升级到当前 schema，旧库可继续读取。
            var store = new SourcesStoreMediaServerConnectionStore();
            var connection = Connection("conn-corrupt");
            store.Add(connection, allowCleartext: false);
            using (var db = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                db.Open();
                using var corrupt = db.CreateCommand();
                corrupt.CommandText = "UPDATE media_sources SET secret_protected = 'invalid-cipher' WHERE id = 'conn-corrupt';";
                corrupt.ExecuteNonQuery();
                using var version = db.CreateCommand();
                version.CommandText = "PRAGMA user_version;";
                Assert.Equal(12L, Convert.ToInt64(version.ExecuteScalar()));
            }
            var loaded = Assert.Single(store.LoadAll());
            Assert.True(loaded.CredentialUnavailable);
            Assert.Equal(string.Empty, loaded.AccessToken);
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }
}
