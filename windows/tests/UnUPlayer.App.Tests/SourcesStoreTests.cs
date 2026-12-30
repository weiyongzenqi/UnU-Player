using Microsoft.Data.Sqlite;
using UnUPlayer.App.Data;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class SourcesStoreTests
{
    [Fact]
    public void LocalSourcesPersistAcrossStoreReconfigure()
    {
        var root = TestFiles.CreateDirectory("sources-db-");
        var folderA = Path.Combine(root, "Anime A");
        var folderB = Path.Combine(root, "Anime B");
        try
        {
            Directory.CreateDirectory(folderA);
            Directory.CreateDirectory(folderB);
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);

            var (a, addedA) = SourcesStore.AddLocalFolder(folderA);
            Assert.True(addedA);
            Assert.Equal(MediaSourceKind.Local, a.Kind);
            Assert.Equal(LocalPathUtil.Normalize(folderA), a.Address);
            Assert.Equal("Anime A", a.DisplayName);
            Assert.False(string.IsNullOrEmpty(a.Id));

            var (duplicate, addedDuplicate) = SourcesStore.AddLocalFolder(folderA + Path.DirectorySeparatorChar);
            Assert.False(addedDuplicate);
            Assert.Equal(a.Id, duplicate.Id);
            Assert.Single(SourcesStore.ListSources());

            var (b, addedB) = SourcesStore.AddLocalFolder(folderB);
            Assert.True(addedB);
            Assert.Equal(2, SourcesStore.ListSources().Count);

            Assert.True(SourcesStore.TouchSource(a.Id));
            Assert.False(SourcesStore.TouchSource("missing-id"));
            Assert.Equal(a.Id, SourcesStore.GetSource(a.Id)?.Id);
            Assert.Null(SourcesStore.GetSource("missing-id"));
            Assert.True(SourcesStore.ListSources().Single(item => item.Id == a.Id).LastUsedAt > 0);

            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var reloaded = SourcesStore.ListSources();
            Assert.Equal(2, reloaded.Count);
            Assert.Equal(a.Id, reloaded[0].Id);
            Assert.Equal(b.Id, reloaded[1].Id);
            Assert.True(File.Exists(Path.Combine(root, "library.db")));

            Assert.True(SourcesStore.RemoveSource(a.Id));
            Assert.False(SourcesStore.RemoveSource(a.Id));
            Assert.False(SourcesStore.RemoveSource(" "));
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            Assert.Equal([b.Id], SourcesStore.ListSources().Select(item => item.Id));
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void AddLocalFolderRejectsInvalidPathsAndConfigureRejectsBlankRoot()
    {
        var root = TestFiles.CreateDirectory("sources-invalid-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            Assert.Throws<ArgumentException>(() => SourcesStore.AddLocalFolder(" "));
            Assert.Throws<ArgumentException>(() => SourcesStore.AddLocalFolder(Path.Combine(root, "missing")));
            Assert.Throws<ArgumentException>(() => SourcesStore.Configure("  "));
            Assert.Empty(SourcesStore.ListSources());
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void LocalSourcesDeduplicatePathsCaseInsensitivelyAndPersistSchemaMetadata()
    {
        var root = TestFiles.CreateDirectory("sources-meta-");
        var folder = Path.Combine(root, "Anime");
        try
        {
            Directory.CreateDirectory(folder);
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var (first, addedFirst) = SourcesStore.AddLocalFolder(folder);
            Assert.True(addedFirst);

            var (second, addedSecond) = SourcesStore.AddLocalFolder(folder.ToUpperInvariant());
            Assert.False(addedSecond);
            Assert.Equal(first.Id, second.Id);
            Assert.Single(SourcesStore.ListSources());
            Assert.Equal(1L, SourcesStore.ReadSynchronousSettingForTests());

            var dbPath = Path.Combine(root, "library.db");
            using (var connection = new SqliteConnection($"Data Source={dbPath};Mode=ReadWrite;Pooling=False"))
            {
                connection.Open();
                using (var version = connection.CreateCommand())
                {
                    version.CommandText = "PRAGMA user_version;";
                    Assert.Equal(12L, Convert.ToInt64(version.ExecuteScalar()));
                }
                using (var journal = connection.CreateCommand())
                {
                    journal.CommandText = "PRAGMA journal_mode;";
                    Assert.Equal("wal", Convert.ToString(journal.ExecuteScalar())?.ToLowerInvariant());
                }
                using (var insert = connection.CreateCommand())
                {
                    insert.CommandText = """
                        INSERT INTO media_sources (id, kind, display_name, address, address_key, created_at)
                        VALUES ('unknown-1', 'unknown', '未知', 'https://example.invalid', 'key', 1);
                        """;
                    insert.ExecuteNonQuery();
                }
            }

            Assert.Single(SourcesStore.ListSources());
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void WebDavSourcesPersistEncryptedCredentialsAndNormalizeFields()
    {
        var root = TestFiles.CreateDirectory("sources-webdav-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var password = " p@ss:word ";

            var (record, added) = SourcesStore.AddWebDavSource(
                "  My Server  ",
                "  https://example.invalid/动漫/  ",
                " user ",
                password);
            Assert.True(added);
            Assert.Equal(MediaSourceKind.WebDav, record.Kind);
            Assert.Equal("My Server", record.DisplayName);
            Assert.Equal("https://example.invalid/%E5%8A%A8%E6%BC%AB", record.Address);
            Assert.Equal("user", record.Username);
            Assert.StartsWith(SecretVault.ProtectedPrefix, record.SecretProtected);
            Assert.DoesNotContain(password, record.SecretProtected);
            Assert.DoesNotContain(password, record.ToString());
            Assert.DoesNotContain(record.SecretProtected, record.ToString());

            var credentials = SourcesStore.GetWebDavSourceCredentials(record.Id);
            Assert.NotNull(credentials);
            Assert.Equal(password, credentials!.Password);
            Assert.False(credentials.CredentialUnavailable);
            Assert.DoesNotContain(password, credentials.ToString());
            Assert.DoesNotContain(record.SecretProtected, credentials.ToString());

            var (duplicate, addedDuplicate) = SourcesStore.AddWebDavSource(
                "重复名称",
                "https://EXAMPLE.invalid/%e5%8a%a8%e6%bc%ab",
                "user",
                "another");
            Assert.False(addedDuplicate);
            Assert.Equal(record.Id, duplicate.Id);
            Assert.Equal("My Server", duplicate.DisplayName);
            Assert.Equal(password, SourcesStore.GetWebDavSourceCredentials(record.Id)?.Password);

            var (otherUser, addedOtherUser) = SourcesStore.AddWebDavSource(
                "另一个用户",
                "https://example.invalid/动漫",
                "user2",
                "");
            Assert.True(addedOtherUser);
            Assert.Equal(string.Empty, otherUser.SecretProtected);
            var anonymous = SourcesStore.GetWebDavSourceCredentials(otherUser.Id);
            Assert.NotNull(anonymous);
            Assert.Equal(string.Empty, anonymous!.Password);
            Assert.False(anonymous.CredentialUnavailable);
            Assert.Equal(2, SourcesStore.ListSources().Count);

            var local = SourcesStore.AddLocalFolder(root);
            Assert.Null(SourcesStore.GetWebDavSourceCredentials(local.Record.Id));
            Assert.Null(SourcesStore.GetWebDavSourceCredentials("missing"));

            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var reloaded = SourcesStore.GetWebDavSourceCredentials(record.Id);
            Assert.NotNull(reloaded);
            Assert.Equal(password, reloaded!.Password);
            Assert.Equal(2, SourcesStore.ListSources().Count(item => item.Kind == MediaSourceKind.WebDav));
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void WebDavSourcesRequireCleartextConfirmationAndValidateBaseUrl()
    {
        var root = TestFiles.CreateDirectory("sources-webdav-clear-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var cleartextError = Assert.Throws<ArgumentException>(() =>
                SourcesStore.AddWebDavSource("HTTP", "http://192.168.1.2:8080/dav", "u", "p"));
            Assert.Contains("明确确认", cleartextError.Message);

            var (httpRecord, added) = SourcesStore.AddWebDavSource(
                "HTTP",
                "http://192.168.1.2:8080/dav/",
                "u",
                "p",
                allowCleartext: true);
            Assert.True(added);
            Assert.Equal("http://192.168.1.2:8080/dav", httpRecord.Address);

            Assert.Throws<ArgumentException>(() => SourcesStore.AddWebDavSource(" ", "https://example.invalid", "", ""));
            Assert.Throws<ArgumentException>(() => SourcesStore.AddWebDavSource("A", "ftp://example.invalid", "", ""));
            Assert.Throws<ArgumentException>(() => SourcesStore.AddWebDavSource("A", "https://user:pw@example.invalid", "", ""));
            Assert.Throws<ArgumentException>(() => SourcesStore.AddWebDavSource("A", "https://example.invalid/dav?x=1", "", ""));
            Assert.Throws<ArgumentException>(() => SourcesStore.AddWebDavSource("A", "https://example.invalid/a/../b", "", ""));
            Assert.Throws<ArgumentNullException>(() => SourcesStore.AddWebDavSource("A", "https://example.invalid", "", null!));

            var (httpsRecord, _) = SourcesStore.AddWebDavSource(
                "HTTPS", "https://example.invalid/dav", "u", "p");
            var updateCleartextError = Assert.Throws<ArgumentException>(() =>
                SourcesStore.UpdateWebDavSource(
                    httpsRecord.Id,
                    "HTTP",
                    "http://example.invalid/dav",
                    "u",
                    WebDavSecretChange.KeepExisting));
            Assert.Contains("明确确认", updateCleartextError.Message);
            var updated = SourcesStore.UpdateWebDavSource(
                httpsRecord.Id,
                "HTTP",
                "http://example.invalid/dav",
                "u",
                WebDavSecretChange.KeepExisting,
                allowCleartext: true);
            Assert.NotNull(updated);
            Assert.Equal("http://example.invalid/dav", updated!.Address);
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void WebDavSourceUpdatePreservesCipherReusesOrRecoversCredentials()
    {
        var root = TestFiles.CreateDirectory("sources-webdav-update-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var (a, added) = SourcesStore.AddWebDavSource(
                "A", "https://example.invalid/dav", "user", "secret");
            Assert.True(added);
            var originalCipher = a.SecretProtected;

            var unchanged = SourcesStore.UpdateWebDavSource(
                a.Id, "A2", "https://example.invalid/dav/", "user", WebDavSecretChange.KeepExisting);
            Assert.NotNull(unchanged);
            Assert.Equal(a.Id, unchanged!.Id);
            Assert.Equal("A2", unchanged.DisplayName);
            Assert.Equal(originalCipher, unchanged.SecretProtected);

            var changed = SourcesStore.UpdateWebDavSource(
                a.Id, "A2", "https://example.invalid/dav2", "user", WebDavSecretChange.Replace, "new-secret");
            Assert.NotNull(changed);
            Assert.NotEqual(originalCipher, changed!.SecretProtected);
            Assert.StartsWith(SecretVault.ProtectedPrefix, changed.SecretProtected);
            Assert.Equal("https://example.invalid/dav2", SourcesStore.GetSource(a.Id)?.Address);
            Assert.Equal("new-secret", SourcesStore.GetWebDavSourceCredentials(a.Id)?.Password);

            var sameReplace = SourcesStore.UpdateWebDavSource(
                a.Id, "A2", "https://example.invalid/dav2", "user", WebDavSecretChange.Replace, "new-secret");
            Assert.NotNull(sameReplace);
            Assert.Equal(changed.SecretProtected, sameReplace!.SecretProtected);
            Assert.Equal("new-secret", SourcesStore.GetWebDavSourceCredentials(a.Id)?.Password);
            Assert.Throws<ArgumentException>(() =>
                SourcesStore.UpdateWebDavSource(
                    a.Id, "A2", "https://example.invalid/dav2", "user", WebDavSecretChange.KeepExisting, "unused"));
            Assert.Throws<ArgumentException>(() =>
                SourcesStore.UpdateWebDavSource(
                    a.Id, "A2", "https://example.invalid/dav2", "user", WebDavSecretChange.Clear, "unused"));

            var (b, _) = SourcesStore.AddWebDavSource(
                "B", "https://example.invalid/dav2", "other", "bpass");
            Assert.Throws<ArgumentException>(() =>
                SourcesStore.UpdateWebDavSource(
                    b.Id, "B", "https://example.invalid/dav2", "other", WebDavSecretChange.Replace));
            var beforeConflict = SourcesStore.GetSource(b.Id);
            var conflict = Assert.Throws<InvalidOperationException>(() =>
                SourcesStore.UpdateWebDavSource(
                    b.Id, "B-changed", "https://example.invalid/dav2", "user", WebDavSecretChange.KeepExisting));
            Assert.Contains("已存在", conflict.Message);
            Assert.Equal(beforeConflict, SourcesStore.GetSource(b.Id));
            Assert.Null(SourcesStore.UpdateWebDavSource(
                "missing-id", "X", "https://example.invalid/dav3", "", WebDavSecretChange.KeepExisting));
            var local = SourcesStore.AddLocalFolder(root);
            Assert.Null(SourcesStore.UpdateWebDavSource(
                local.Record.Id, "X", "https://example.invalid/dav3", "", WebDavSecretChange.KeepExisting));

            var dbPath = Path.Combine(root, "library.db");
            using (var connection = new SqliteConnection($"Data Source={dbPath};Mode=ReadWrite;Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE media_sources SET secret_protected = @secret WHERE id = @id;";
                command.Parameters.AddWithValue("@secret", SecretVault.ProtectedPrefix + "AAAA");
                command.Parameters.AddWithValue("@id", b.Id);
                Assert.Equal(1, command.ExecuteNonQuery());
            }

            var unavailable = SourcesStore.GetWebDavSourceCredentials(b.Id);
            Assert.NotNull(unavailable);
            Assert.True(unavailable!.CredentialUnavailable);
            Assert.Equal(string.Empty, unavailable.Password);

            var corruptError = Assert.Throws<SecretProtectionException>(() =>
                SourcesStore.UpdateWebDavSource(
                    b.Id, "B", "https://example.invalid/dav2", "other", WebDavSecretChange.KeepExisting));
            Assert.Contains("重新输入", corruptError.Message);

            var recovered = SourcesStore.UpdateWebDavSource(
                b.Id,
                "B",
                "https://example.invalid/dav2",
                "other",
                WebDavSecretChange.Replace,
                "recovered-pass");
            Assert.NotNull(recovered);
            var recoveredCredentials = SourcesStore.GetWebDavSourceCredentials(b.Id);
            Assert.NotNull(recoveredCredentials);
            Assert.False(recoveredCredentials!.CredentialUnavailable);
            Assert.Equal("recovered-pass", recoveredCredentials.Password);

            var cleared = SourcesStore.UpdateWebDavSource(
                b.Id, "B", "https://example.invalid/dav2", "other", WebDavSecretChange.Clear);
            Assert.NotNull(cleared);
            Assert.Equal(string.Empty, cleared!.SecretProtected);
            var clearedCredentials = SourcesStore.GetWebDavSourceCredentials(b.Id);
            Assert.NotNull(clearedCredentials);
            Assert.Equal(string.Empty, clearedCredentials!.Password);
            Assert.False(clearedCredentials.CredentialUnavailable);
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void WebDavSecretCopyAcrossRowsFailsAndDuplicateAddRequiresRepair()
    {
        var root = TestFiles.CreateDirectory("sources-webdav-purpose-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var (a, _) = SourcesStore.AddWebDavSource(
                "A", "https://example.invalid/a", "user", "alpha-secret");
            var (b, _) = SourcesStore.AddWebDavSource(
                "B", "https://example.invalid/b", "user", "beta-secret");
            Assert.NotEqual(a.SecretProtected, b.SecretProtected);

            var dbPath = Path.Combine(root, "library.db");
            using (var connection = new SqliteConnection($"Data Source={dbPath};Mode=ReadWrite;Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE media_sources SET secret_protected = @secret WHERE id = @id;";
                command.Parameters.AddWithValue("@secret", a.SecretProtected);
                command.Parameters.AddWithValue("@id", b.Id);
                Assert.Equal(1, command.ExecuteNonQuery());
            }

            var copied = SourcesStore.GetWebDavSourceCredentials(b.Id);
            Assert.NotNull(copied);
            Assert.True(copied!.CredentialUnavailable);
            Assert.Equal(string.Empty, copied.Password);
            Assert.Equal("alpha-secret", SourcesStore.GetWebDavSourceCredentials(a.Id)?.Password);

            var duplicateAdd = Assert.Throws<SecretProtectionException>(() =>
                SourcesStore.AddWebDavSource("B", "https://example.invalid/b", "user", "new-secret"));
            Assert.Contains("失效", duplicateAdd.Message);
            Assert.True(SourcesStore.GetWebDavSourceCredentials(b.Id)!.CredentialUnavailable);

            var keepError = Assert.Throws<SecretProtectionException>(() =>
                SourcesStore.UpdateWebDavSource(
                    b.Id,
                    "B",
                    "https://example.invalid/b",
                    "user",
                    WebDavSecretChange.KeepExisting));
            Assert.Contains("重新输入", keepError.Message);

            var replaced = SourcesStore.UpdateWebDavSource(
                b.Id,
                "B",
                "https://example.invalid/b",
                "user",
                WebDavSecretChange.Replace,
                "gamma-secret");
            Assert.NotNull(replaced);
            var repaired = SourcesStore.GetWebDavSourceCredentials(b.Id);
            Assert.NotNull(repaired);
            Assert.False(repaired!.CredentialUnavailable);
            Assert.Equal("gamma-secret", repaired.Password);
            Assert.Equal("alpha-secret", SourcesStore.GetWebDavSourceCredentials(a.Id)?.Password);
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void WebDavAddressKeyUsesCanonicalEndpointAndValidatesInputBounds()
    {
        var root = TestFiles.CreateDirectory("sources-webdav-keys-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            Assert.Throws<ArgumentException>(() =>
                SourcesStore.AddWebDavSource("HTTP", "HTTP://example.invalid/dav", "u", "p"));
            var (upperHttp, addedUpperHttp) = SourcesStore.AddWebDavSource(
                "HTTP", "HtTp://example.invalid/dav", "u", "p", allowCleartext: true);
            Assert.True(addedUpperHttp);
            Assert.Equal("http://example.invalid/dav", upperHttp.Address);

            var (lowerPath, _) = SourcesStore.AddWebDavSource(
                "Lower", "https://example.invalid/dav", "u", "p");
            var (upperPath, addedUpperPath) = SourcesStore.AddWebDavSource(
                "UpperPath", "https://example.invalid/Dav", "u", "p");
            Assert.True(addedUpperPath);
            Assert.NotEqual(lowerPath.Id, upperPath.Id);

            var (defaultPort, addedDefaultPort) = SourcesStore.AddWebDavSource(
                "DefaultPort", "HTTPS://EXAMPLE.invalid:443/dav", "u", "p");
            Assert.False(addedDefaultPort);
            Assert.Equal(lowerPath.Id, defaultPort.Id);
            Assert.Equal("https://example.invalid/dav", defaultPort.Address);

            var specialName = "O'Reilly; DROP TABLE media_sources; --";
            var specialUser = "u'--:;";
            var specialPassword = "p\"'\n中文";
            var (special, addedSpecial) = SourcesStore.AddWebDavSource(
                specialName, "https://example.invalid/special", specialUser, specialPassword);
            Assert.True(addedSpecial);
            Assert.Equal(specialName, special.DisplayName);
            Assert.Equal(specialUser, special.Username);
            Assert.Equal(specialPassword, SourcesStore.GetWebDavSourceCredentials(special.Id)?.Password);
            Assert.Contains(special.Id, SourcesStore.ListSources().Select(item => item.Id));
            var specialReloaded = SourcesStore.GetSource(special.Id);
            Assert.NotNull(specialReloaded);
            Assert.Equal(specialName, specialReloaded!.DisplayName);
            Assert.Equal(specialUser, specialReloaded.Username);

            var boundary = SourcesStore.AddWebDavSource(
                new string('x', 200),
                "https://example.invalid/boundary",
                new string('u', 256),
                new string('p', 4096));
            Assert.True(boundary.Added);
            Assert.Equal(new string('p', 4096), SourcesStore.GetWebDavSourceCredentials(boundary.Record.Id)?.Password);

            Assert.Throws<ArgumentException>(() =>
                SourcesStore.AddWebDavSource(new string('x', 201), "https://example.invalid/x", "", ""));
            Assert.Throws<ArgumentException>(() =>
                SourcesStore.AddWebDavSource("A\nB", "https://example.invalid/x", "", ""));
            Assert.Throws<ArgumentException>(() =>
                SourcesStore.AddWebDavSource("A\n", "https://example.invalid/x", "", ""));
            Assert.Throws<ArgumentException>(() =>
                SourcesStore.AddWebDavSource("A", "https://example.invalid/x", "u\nv", ""));
            Assert.Throws<ArgumentException>(() =>
                SourcesStore.AddWebDavSource("A", "https://example.invalid/x", "u\n", ""));
            Assert.Throws<ArgumentException>(() =>
                SourcesStore.AddWebDavSource("A", "https://example.invalid/x\r\n", "", ""));
            Assert.Throws<ArgumentException>(() =>
                SourcesStore.AddWebDavSource("A", "https://example.invalid\\x", "", ""));
            Assert.Throws<ArgumentException>(() =>
                SourcesStore.AddWebDavSource("A", "https://example.invalid/x", new string('u', 257), ""));
            Assert.Throws<ArgumentException>(() =>
                SourcesStore.AddWebDavSource("A", "https://example.invalid/x", "u", new string('p', 4097)));
            Assert.Throws<ArgumentException>(() =>
                SourcesStore.AddWebDavSource("A", "https://" + new string('x', 4097), "", ""));
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void SourcesStoreRejectsNewerSchemaVersionWithoutChangingJournalMode()
    {
        var root = TestFiles.CreateDirectory("sources-version-");
        try
        {
            var dbPath = Path.Combine(root, "library.db");
            using (var connection = new SqliteConnection($"Data Source={dbPath};Mode=ReadWriteCreate;Pooling=False"))
            {
                connection.Open();
                using var version = connection.CreateCommand();
                version.CommandText = "PRAGMA user_version = 99;";
                version.ExecuteNonQuery();
            }

            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var error = Assert.Throws<InvalidOperationException>(() => SourcesStore.ListSources());
            Assert.Contains("99", error.Message);

            using (var connection = new SqliteConnection($"Data Source={dbPath};Mode=ReadWrite;Pooling=False"))
            {
                connection.Open();
                using var journal = connection.CreateCommand();
                journal.CommandText = "PRAGMA journal_mode;";
                Assert.Equal("delete", Convert.ToString(journal.ExecuteScalar())?.ToLowerInvariant());
            }
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }
}
