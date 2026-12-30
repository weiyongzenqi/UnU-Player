using Microsoft.Data.Sqlite;
using UnUPlayer.App.Data;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using UnUPlayer.App.Smb;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class SmbTests
{
    [Fact]
    public void ScanChecksEveryParentBeforeAccessingTheChild()
    {
        const string root = @"\\nas\媒体";
        const string path = "/动画/季度/春";
        var visited = new List<string>();
        FileAttributes Read(string name)
        {
            visited.Add(name);
            return FileAttributes.Directory;
        }
        Assert.Equal(root + @"\动画\季度\春", SmbMediaSource.ResolveScanDirectory(root, path, Read, default));
        Assert.Equal([root, root + @"\动画", root + @"\动画\季度", root + @"\动画\季度\春"], visited);
        visited.Clear();
        Assert.Throws<InvalidDataException>(() => SmbMediaSource.ResolveScanDirectory(root, path, name =>
            Read(name) | (name == root ? 0 : FileAttributes.ReparsePoint), default));
        Assert.Equal([root, root + @"\动画"], visited);
        Assert.Throws<UnauthorizedAccessException>(() => SmbMediaSource.ResolveScanDirectory(root, path,
            _ => throw new UnauthorizedAccessException(), default));
        Assert.Throws<InvalidDataException>(() => SmbMediaSource.ResolveScanDirectory(root, path,
            _ => FileAttributes.Normal, default));
        visited.Clear();
        Assert.Throws<ArgumentException>(() => SmbMediaSource.ResolveScanDirectory(root, "/../目录", Read, default));
        Assert.Throws<OperationCanceledException>(() => SmbMediaSource.ResolveScanDirectory(root, path, Read,
            new CancellationToken(true)));
        Assert.Empty(visited);
    }

    [Fact]
    public void ShareRootValidationAcceptsUncAndSmbFormsOnly()
    {
        foreach (var (input, expected) in new (string, string)[]
        {
            ("\\\\nas.local\\anime", "\\\\nas.local\\anime"),
            ("//nas.local/anime/", "\\\\nas.local\\anime"),
            ("smb://nas.local/anime", "\\\\nas.local\\anime"),
            ("nas.local/anime", "\\\\nas.local\\anime"),
            ("\\\\192.168.1.10\\Media", "\\\\192.168.1.10\\Media"),
            ("\\\\NAS_01\\My Share", "\\\\NAS_01\\My Share"),
        })
        {
            var validation = SmbPathPolicy.ValidateShareRoot(input);
            Assert.True(validation.IsValid, input);
            Assert.Equal(expected, validation.NormalizedRoot);
        }

        foreach (var invalid in new[]
        {
            "",
            "   ",
            "\\\\nas",
            "\\\\nas\\",
            "\\\\nas\\share\\sub",
            "\\\\nas\\\\share",
            "\\\\\\nas\\share",
            "http://nas/share",
            "smb://user:pass@nas/share",
            "\\\\nas:445\\share",
            "\\\\[fe80::1]\\share",
            "\\\\bad host\\share",
            "\\\\nas\\bad|share",
            "\\\\nas\\..",
        })
        {
            var validation = SmbPathPolicy.ValidateShareRoot(invalid);
            Assert.False(validation.IsValid, invalid);
            Assert.NotNull(validation.ErrorMessage);
        }
    }

    [Fact]
    public void MountPathsAreNormalizedAndCannotEscapeShareRoot()
    {
        Assert.True(SmbPathPolicy.TryNormalizeMountPath(null, out var root));
        Assert.Equal("/", root);
        Assert.True(SmbPathPolicy.TryNormalizeMountPath("", out root));
        Assert.Equal("/", root);
        Assert.True(SmbPathPolicy.TryNormalizeMountPath("/", out root));
        Assert.Equal("/", root);
        Assert.True(SmbPathPolicy.TryNormalizeMountPath("/anime/S01/", out var nested));
        Assert.Equal("/anime/S01", nested);
        Assert.True(SmbPathPolicy.TryNormalizeMountPath("anime/01.mkv", out var relative));
        Assert.Equal("/anime/01.mkv", relative);

        foreach (var invalid in new[]
        {
            "..",
            "../secret",
            "/a/../b",
            "/a//b",
            "/a\\b",
            "/a/b.",
            "/a/b ",
            "/a/b:c",
            "/a/\u0001b",
        })
        {
            Assert.False(SmbPathPolicy.TryNormalizeMountPath(invalid, out _), invalid);
        }

        Assert.True(SmbPathPolicy.TryCombineMountPath("/", "anime", out var combined));
        Assert.Equal("/anime", combined);
        Assert.True(SmbPathPolicy.TryCombineMountPath("/anime/", "01.mkv", out combined));
        Assert.Equal("/anime/01.mkv", combined);
        Assert.False(SmbPathPolicy.TryCombineMountPath("/anime", "../x", out _));
        Assert.False(SmbPathPolicy.TryCombineMountPath("/anime", "a/b", out _));
        Assert.Null(SmbPathPolicy.GetParentMountPath("/"));
        Assert.Equal("/", SmbPathPolicy.GetParentMountPath("/anime"));
        Assert.Equal("/anime", SmbPathPolicy.GetParentMountPath("/anime/01.mkv"));

        Assert.True(SmbPathPolicy.TryResolveUncPath("\\\\nas.local\\anime", "/", out var unc));
        Assert.Equal("\\\\nas.local\\anime", unc);
        Assert.True(SmbPathPolicy.TryResolveUncPath("//nas.local/anime", "/S01/01.mkv", out unc));
        Assert.Equal("\\\\nas.local\\anime\\S01\\01.mkv", unc);
        Assert.False(SmbPathPolicy.TryResolveUncPath("\\\\nas.local\\anime", "/../outside", out _));
        Assert.Throws<ArgumentException>(() => SmbPathPolicy.NormalizeMountPathOrThrow("/a/../b"));
    }

    [Fact]
    public void CredentialTextValidationRejectsControlCharactersAndLimits()
    {
        Assert.Null(SmbPathPolicy.ValidateDisplayName(" 家里 NAS ", out var name));
        Assert.Equal("家里 NAS", name);
        Assert.NotNull(SmbPathPolicy.ValidateDisplayName(" ", out _));
        Assert.NotNull(SmbPathPolicy.ValidateDisplayName("a\u0007b", out _));
        Assert.Null(SmbPathPolicy.ValidateUsername(" DOMAIN\\user ", out var user));
        Assert.Equal("DOMAIN\\user", user);
        Assert.NotNull(SmbPathPolicy.ValidateUsername("a\nb", out _));
        Assert.Null(SmbPathPolicy.ValidatePassword(" p a s s ", out var password));
        Assert.Equal(" p a s s ", password);
        Assert.NotNull(SmbPathPolicy.ValidatePassword("a\0b", out _));
        Assert.NotNull(SmbPathPolicy.ValidatePassword(new string('x', SmbPathPolicy.MaxPasswordChars + 1), out _));
    }

    [Fact]
    public void ConnectionErrorMessagesAreChineseAndDoNotLeakSecrets()
    {
        Assert.Contains("身份验证失败", SmbConnectionManager.DescribeError(5));
        Assert.Contains("身份验证失败", SmbConnectionManager.DescribeError(1326));
        Assert.Contains("共享名", SmbConnectionManager.DescribeError(67));
        Assert.Contains("其他凭据", SmbConnectionManager.DescribeError(1219));
        Assert.Contains("123", SmbConnectionManager.DescribeError(123));
    }

    [Fact]
    public async Task SmbSourceValidatesPathsBeforeAnyNativeConnection()
    {
        var source = new SmbMediaSource(
            "conn-1",
            "家里 NAS",
            "smb://nas.local/anime/",
            "user",
            "pass");
        Assert.Equal(MediaSourceKind.Smb, source.Kind);
        Assert.Equal("\\\\nas.local\\anime", source.ShareRoot);
        Assert.Equal("家里 NAS", source.DisplayName);
        Assert.Throws<ArgumentException>(() => new SmbMediaSource("id", "n", "\\\\nas", "", ""));
        Assert.Throws<ArgumentException>(() => new SmbMediaSource("id", "n", "\\\\nas\\share", "bad\u0001", ""));
        Assert.Throws<ArgumentException>(() => new SmbMediaSource("", "n", "\\\\nas\\share", "", ""));

        await Assert.ThrowsAsync<ArgumentException>(() => source.ListFolderAsync("../secret"));
        await Assert.ThrowsAsync<ArgumentException>(() => source.ListFolderAllAsync("/a/../b"));
        await Assert.ThrowsAsync<ArgumentException>(() => source.ResolvePlayMediaAsync(
            new MediaEntry("x", "/anime/../secret.mp4", IsDirectory: false)));
        await Assert.ThrowsAsync<ArgumentException>(() => source.ResolvePlayMediaAsync(
            new MediaEntry("root", "/", IsDirectory: true)));
        Assert.Null(await source.ReadTextFileAsync("../secret"));
        Assert.False(await source.DownloadToFileAsync("../secret", "unused.mp4", 10));
        Assert.False(await source.DeleteFileAsync("/anime/01.mkv"));
        source.Dispose();
    }

    [Fact]
    public void SmbConnectionFormSubmitsAndHidesPassword()
    {
        var form = new SmbConnectionForm();
        Assert.Equal("\\\\", form.ShareRoot);
        Assert.Null(form.Request(SmbFormAction.Save));
        Assert.Equal("连接名称不能为空", form.ErrorMessage);

        form.Name = " 家里 NAS ";
        form.ShareRoot = " //nas.local/anime/ ";
        form.Username = " user ";
        form.Password = "secret-pass";
        var add = form.Request(SmbFormAction.Save);
        Assert.NotNull(add);
        Assert.Null(add!.Id);
        Assert.Equal("家里 NAS", add.DisplayName);
        Assert.Equal("\\\\nas.local\\anime", add.NormalizedShareRoot);
        Assert.Equal("user", add.Username);
        Assert.Equal(SmbSecretChange.Replace, add.SecretChange);
        Assert.Equal(SmbFormAction.Save, add.Action);
        Assert.DoesNotContain("secret-pass", add.ToString());

        form.Password = string.Empty;
        var anonymous = form.Request(SmbFormAction.Test);
        Assert.NotNull(anonymous);
        Assert.Equal(SmbSecretChange.Clear, anonymous!.SecretChange);
        Assert.Equal(SmbFormAction.Test, anonymous.Action);

        form.ShareRoot = "\\\\nas.local\\anime";
        form.Name = "NAS";
        form.Username = "u";
        form.Password = "existing-pass";
        var existing = new MediaSourceRecord(
            "id-1",
            MediaSourceKind.Smb,
            "NAS",
            "\\\\nas.local\\anime",
            "u",
            "protected");
        var editForm = new SmbConnectionForm(existing, "existing-pass");
        var keep = editForm.Request(SmbFormAction.Save);
        Assert.NotNull(keep);
        Assert.Equal("id-1", keep!.Id);
        Assert.Equal(SmbSecretChange.KeepExisting, keep.SecretChange);

        editForm.Password = "new-pass";
        var replace = editForm.Request(SmbFormAction.Save);
        Assert.Equal(SmbSecretChange.Replace, replace!.SecretChange);
        editForm.Password = string.Empty;
        var clear = editForm.Request(SmbFormAction.Save);
        Assert.Equal(SmbSecretChange.Clear, clear!.SecretChange);

        var unavailable = new SmbConnectionForm(existing, "ignored", credentialUnavailable: true);
        Assert.Null(unavailable.Request(SmbFormAction.Save));
        Assert.Contains("凭据已失效", unavailable.ErrorMessage);
        unavailable.Password = "new-pass";
        var reentered = unavailable.Request(SmbFormAction.Save);
        Assert.NotNull(reentered);
        Assert.Equal(SmbSecretChange.Replace, reentered!.SecretChange);
    }

    [Fact]
    public void SmbStoreProtectsCredentialsAndMaintainsUniqueness()
    {
        var root = TestFiles.CreateDirectory("sources-smb-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var (record, added) = SourcesStore.AddSmbSource(
                " 家里 NAS ",
                "smb://nas.local/anime/",
                " user ",
                "secret-pass");
            Assert.True(added);
            Assert.Equal(MediaSourceKind.Smb, record.Kind);
            Assert.Equal("家里 NAS", record.DisplayName);
            Assert.Equal("\\\\nas.local\\anime", record.Address);
            Assert.Equal("user", record.Username);
            Assert.StartsWith(SecretVault.ProtectedPrefix, record.SecretProtected);
            Assert.DoesNotContain("secret-pass", record.SecretProtected);
            Assert.DoesNotContain("secret-pass", record.ToString());

            var (duplicate, addedDuplicate) = SourcesStore.AddSmbSource(
                "其他名称",
                "\\\\NAS.LOCAL\\Anime",
                "USER",
                "other-pass");
            Assert.False(addedDuplicate);
            Assert.Equal(record.Id, duplicate.Id);
            Assert.Equal(record.SecretProtected, duplicate.SecretProtected);

            var credentials = SourcesStore.GetSmbSourceCredentials(record.Id);
            Assert.NotNull(credentials);
            Assert.False(credentials!.CredentialUnavailable);
            Assert.Equal("secret-pass", credentials.Password);
            Assert.DoesNotContain("secret-pass", credentials.ToString());
            Assert.Null(SourcesStore.GetSmbSourceCredentials("missing-id"));

            var folder = Path.Combine(root, "videos");
            Directory.CreateDirectory(folder);
            var (local, _) = SourcesStore.AddLocalFolder(folder);
            Assert.Null(SourcesStore.GetSmbSourceCredentials(local.Id));

            var kept = SourcesStore.UpdateSmbSource(
                record.Id,
                "新名称",
                "\\\\nas.local\\anime",
                "user",
                SmbSecretChange.KeepExisting);
            Assert.NotNull(kept);
            Assert.Equal("新名称", kept!.DisplayName);
            Assert.Equal(record.SecretProtected, kept.SecretProtected);

            var samePassword = SourcesStore.UpdateSmbSource(
                record.Id,
                "新名称",
                "\\\\nas.local\\anime",
                "user",
                SmbSecretChange.Replace,
                "secret-pass");
            Assert.Equal(record.SecretProtected, samePassword!.SecretProtected);

            var replaced = SourcesStore.UpdateSmbSource(
                record.Id,
                "新名称",
                "\\\\nas.local\\anime",
                "user",
                SmbSecretChange.Replace,
                "new-pass");
            Assert.NotEqual(record.SecretProtected, replaced!.SecretProtected);
            Assert.Equal("new-pass", SourcesStore.GetSmbSourceCredentials(record.Id)!.Password);

            var (other, addedOther) = SourcesStore.AddSmbSource("其他", "\\\\nas.local\\other", "user", "p");
            Assert.True(addedOther);
            Assert.Throws<InvalidOperationException>(() => SourcesStore.UpdateSmbSource(
                other.Id,
                "其他",
                "\\\\nas.local\\anime",
                "user",
                SmbSecretChange.KeepExisting));
            Assert.Throws<ArgumentException>(() => SourcesStore.UpdateSmbSource(
                record.Id,
                "新名称",
                "\\\\nas.local\\anime",
                "user",
                SmbSecretChange.Replace,
                string.Empty));
            Assert.Throws<ArgumentException>(() => SourcesStore.UpdateSmbSource(
                record.Id,
                "新名称",
                "\\\\nas.local\\anime",
                "user",
                SmbSecretChange.KeepExisting,
                "unexpected"));
            Assert.Throws<ArgumentException>(() => SourcesStore.AddSmbSource("x", "http://nas/share", "u", "p"));
            Assert.Throws<ArgumentException>(() => SourcesStore.AddSmbSource("x", "\\\\nas\\share", "u\u0001", "p"));
            Assert.Throws<ArgumentException>(() => SourcesStore.AddSmbSource("", "\\\\nas\\share", "u", "p"));

            var cleared = SourcesStore.UpdateSmbSource(
                record.Id,
                "新名称",
                "\\\\nas.local\\anime",
                "user",
                SmbSecretChange.Clear);
            Assert.Equal(string.Empty, cleared!.SecretProtected);
            Assert.Equal(string.Empty, SourcesStore.GetSmbSourceCredentials(record.Id)!.Password);

            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var smbRecords = SourcesStore.ListSources().Where(item => item.Kind == MediaSourceKind.Smb).ToList();
            Assert.Equal(2, smbRecords.Count);
            Assert.Equal(string.Empty, SourcesStore.GetSmbSourceCredentials(record.Id)!.Password);

            using (var connection = new SqliteConnection($"Data Source={Path.Combine(root, "library.db")};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE media_sources SET secret_protected = 'unu-sec:v2:AAAA' WHERE id = @id;";
                command.Parameters.AddWithValue("@id", record.Id);
                command.ExecuteNonQuery();
            }
            var unavailable = SourcesStore.GetSmbSourceCredentials(record.Id);
            Assert.NotNull(unavailable);
            Assert.True(unavailable!.CredentialUnavailable);
            Assert.Equal(string.Empty, unavailable.Password);
            Assert.Throws<SecretProtectionException>(() => SourcesStore.UpdateSmbSource(
                record.Id,
                "新名称",
                "\\\\nas.local\\anime",
                "user",
                SmbSecretChange.KeepExisting));
            Assert.Throws<SecretProtectionException>(() => SourcesStore.AddSmbSource(
                "重复",
                "\\\\nas.local\\anime",
                "user",
                "secret-pass"));
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task SmbCredentialFingerprintIsUnambiguousAndShutdownRejectsNewConnections()
    {
        SmbConnectionManager.ResetForTests();
        try
        {
            var first = SmbConnectionManager.ComputeCredentialFingerprint("\\\\nas.local\\anime", "a|b", "c");
            var second = SmbConnectionManager.ComputeCredentialFingerprint("\\\\nas.local\\anime", "a", "b|c");
            Assert.NotEqual(first, second);
            Assert.Equal(
                first,
                SmbConnectionManager.ComputeCredentialFingerprint("\\\\NAS.LOCAL\\Anime", "A|B", "c"));

            await SmbConnectionManager.ShutdownAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                SmbConnectionManager.AcquireAsync("\\\\nas.local\\anime", "user", "pass"));
        }
        finally
        {
            SmbConnectionManager.ResetForTests();
        }
    }

    [Fact]
    public void SmbHistoryUsesStableKeysAndRejectsInvalidRecords()
    {
        var root = TestFiles.CreateDirectory("smb-history-");
        try
        {
            PlaybackHistoryStore.ResetForTests();
            PlaybackHistoryStore.LoadFrom(root);
            Assert.True(MediaKeys.TryParseSmb("smb:conn-1:/anime/01.mkv", out var connectionId, out var entryPath));
            Assert.Equal("conn-1", connectionId);
            Assert.Equal("/anime/01.mkv", entryPath);
            Assert.False(MediaKeys.TryParseSmb("smb:conn-1:relative.mkv", out _, out _));
            Assert.False(MediaKeys.TryParseSmb("webdav:conn-1:/a.mkv", out _, out _));
            Assert.False(MediaKeys.TryParseSmb("smb:conn-1:/../x", out _, out _));
            Assert.False(MediaKeys.TryParseSmb("smb:conn-1:/a//b", out _, out _));
            Assert.False(MediaKeys.TryParseSmb("smb:conn-1:/a\\b", out _, out _));
            Assert.False(MediaKeys.TryParseSmb("smb:conn-1:/a/\u0001b", out _, out _));
            Assert.False(MediaKeys.TryParseSmb("smb:conn\u0001:/a.mkv", out _, out _));
            Assert.False(MediaKeys.TryParseSmb("smb:conn-1:/a/", out _, out _));
            Assert.True(MediaKeys.TryParseSmb("smb:conn-1:/", out _, out var rootPath));
            Assert.Equal("/", rootPath);

            PlaybackHistoryStore.RecordSmb("smb:conn-1:/anime/01.mkv", " 第一话 ", 120, 1440);
            var entry = PlaybackHistoryStore.Find("smb:conn-1:/anime/01.mkv");
            Assert.NotNull(entry);
            Assert.True(entry!.IsSmb);
            Assert.False(entry.IsWebDav);
            Assert.Equal("第一话", entry.Title);
            Assert.Equal("conn-1", entry.ConnectionId);
            Assert.Equal("/anime/01.mkv", entry.EntryPath);

            PlaybackHistoryStore.RecordSmb("smb:conn-1:relative.mkv", "坏键", 10, 100);
            Assert.Null(PlaybackHistoryStore.Find("smb:conn-1:relative.mkv"));
            Assert.Single(PlaybackHistoryStore.Snapshot());

            PlaybackHistoryStore.RecordSmb(
                "smb:conn-1:/anime/02.mkv",
                " 标题\u0001\n" + new string('长', 600),
                10,
                100);
            var cleaned = PlaybackHistoryStore.Find("smb:conn-1:/anime/02.mkv");
            Assert.NotNull(cleaned);
            Assert.StartsWith("标题", cleaned!.Title);
            Assert.Equal(512, cleaned.Title.Length);
            Assert.DoesNotContain(cleaned.Title, ch => char.IsControl(ch));

            PlaybackHistoryStore.SaveNow();
            PlaybackHistoryStore.ResetForTests();
            PlaybackHistoryStore.LoadFrom(root);
            var reloaded = PlaybackHistoryStore.Find("smb:conn-1:/anime/01.mkv");
            Assert.NotNull(reloaded);
            Assert.Equal(120, reloaded!.Position);
            Assert.Equal(1440, reloaded.Duration);
        }
        finally
        {
            PlaybackHistoryStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }
}
