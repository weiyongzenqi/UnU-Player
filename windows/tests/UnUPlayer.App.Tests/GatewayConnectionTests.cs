using UnUPlayer.App.Network;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class GatewayConnectionTests
{
    [Fact]
    public void BaseUrlNormalizationAcceptsHttpsOriginAndPrefix()
    {
        Assert.True(GatewayConnectionPolicy.TryNormalizeGatewayBaseUrl("", out var empty, out var emptyError));
        Assert.Equal(string.Empty, empty);
        Assert.Null(emptyError);

        Assert.True(GatewayConnectionPolicy.TryNormalizeGatewayBaseUrl(
            "  https://gateway.example.com/  ", out var origin, out _));
        Assert.Equal("https://gateway.example.com", origin);

        Assert.True(GatewayConnectionPolicy.TryNormalizeGatewayBaseUrl(
            "https://gateway.example.com:8443/prefix/v1/", out var prefixed, out _));
        Assert.Equal("https://gateway.example.com:8443/prefix/v1", prefixed);

        Assert.True(GatewayConnectionPolicy.TryNormalizeGatewayBaseUrl(
            "https://[2001:db8::1]:8443/prefix", out var ipv6Host, out _));
        Assert.Equal("https://[2001:db8::1]:8443/prefix", ipv6Host);
    }

    [Theory]
    [InlineData("http://gateway.example.com", "必须使用 https://")]
    [InlineData("https:///only-path", "缺少主机名")]
    [InlineData("https://user:pass@gateway.example.com", "不能包含账号或密码")]
    [InlineData("https://@gateway.example.com", "不能包含账号或密码")]
    [InlineData("https://gateway.example.com/?a=1", "查询参数或片段")]
    [InlineData("https://gateway.example.com/?", "查询参数或片段")]
    [InlineData("https://gateway.example.com/#frag", "查询参数或片段")]
    [InlineData("https://gateway.example.com/a//b", "连续斜杠")]
    [InlineData("https://gateway.example.com/a/./b", "不能包含 . 或 ..")]
    [InlineData("https://gateway.example.com/a/%2e%2e/b", "编码的点")]
    [InlineData("https://gateway.example.com/a/%2Fb", "编码的点")]
    [InlineData("https://gateway.example.com/a/%2", "无效的百分号编码")]
    [InlineData("https://gateway.example.com/a\\b", "反斜杠")]
    [InlineData("https://gateway.example.com/a b", "空白或控制字符")]
    [InlineData("https://[fe80::1]/", "非单播 IPv6")]
    [InlineData("https://[::e000:1]/", "非单播 IPv6")]
    [InlineData("https://[::a9fe:101]/", "非单播 IPv6")]
    [InlineData("https://224.0.0.1/", "非单播 IPv4")]
    public void BaseUrlNormalizationRejectsUnsafeValues(string raw, string expectedErrorPart)
    {
        Assert.False(GatewayConnectionPolicy.TryNormalizeGatewayBaseUrl(raw, out _, out var error));
        Assert.Contains(expectedErrorPart, error);
    }

    [Fact]
    public void PreferredIpsNormalizeOrderDeduplicateAndAllowIpv6WhenEnabled()
    {
        Assert.False(GatewayConnectionPolicy.TryNormalizePreferredIps(
            " 1.1.1.1, 8.8.8.8;1.1.1.1\n0.0.0.0 ", false, out _, out _));
        Assert.True(GatewayConnectionPolicy.TryNormalizePreferredIps(
            "1.1.1.1, 8.8.8.8;1.1.1.1\n8.8.4.4", false, out var normalized, out _));
        Assert.Equal("1.1.1.1\n8.8.8.8\n8.8.4.4", normalized);

        Assert.True(GatewayConnectionPolicy.TryNormalizePreferredIps(
            "1.1.1.1，[2001:db8::1]\n2001:db8:0:0:0:0:0:1", true, out var dual, out _));
        Assert.Equal("1.1.1.1\n2001:db8::1", dual);

        Assert.False(GatewayConnectionPolicy.TryNormalizePreferredIps(
            "2001:db8::1", false, out _, out var ipv6Error));
        Assert.Contains("请先启用 IPv6", ipv6Error);
    }

    [Theory]
    [InlineData("gateway.example.com")]
    [InlineData("https://1.1.1.1")]
    [InlineData("1.1.1.1:443")]
    [InlineData("01.1.1.1")]
    [InlineData("256.1.1.1")]
    [InlineData("224.0.0.1")]
    [InlineData("169.254.1.1")]
    [InlineData("255.255.255.255")]
    [InlineData("0.0.0.0")]
    [InlineData("2001:db8::1%eth0")]
    [InlineData("fe80::1")]
    [InlineData("ff02::1")]
    [InlineData("::")]
    [InlineData("::ffff:224.0.0.1")]
    [InlineData("::ffff:169.254.1.1")]
    [InlineData("::ffff:255.255.255.255")]
    [InlineData("::ffff:0.0.0.0")]
    [InlineData("::e000:1")]
    [InlineData("::a9fe:101")]
    [InlineData("::ffff:ffff")]
    [InlineData("::192.0.2.1")]
    public void PreferredIpsRejectNonNumericOrUnicastUnsafeValues(string raw)
    {
        Assert.False(GatewayConnectionPolicy.TryNormalizePreferredIps(raw, true, out _, out _));
    }

    [Fact]
    public void PreferredIpsAcceptIpv6LoopbackAndRejectIpv4CompatibleTransitionAddresses()
    {
        Assert.True(GatewayConnectionPolicy.TryNormalizePreferredIps("::1", true, out var loopback, out _));
        Assert.Equal("::1", loopback);
        Assert.False(GatewayConnectionPolicy.TryNormalizePreferredIps("::e000:1", true, out _, out _));
        Assert.False(GatewayConnectionPolicy.TryNormalizePreferredIps("::a9fe:101", true, out _, out _));
    }

    [Fact]
    public void PreferredIpsRejectMoreThanEightDistinctEntries()
    {
        var raw = string.Join('\n', Enumerable.Range(1, 9).Select(index => $"1.1.1.{index}"));
        Assert.False(GatewayConnectionPolicy.TryNormalizePreferredIps(raw, false, out _, out var error));
        Assert.Contains("最多填写 8 个 IP", error);
    }

    [Fact]
    public void PreferredIpsAcceptExactlyEightEntriesAndLengthBoundariesAreExplicit()
    {
        var eight = string.Join('\n', Enumerable.Range(1, 8).Select(index => $"1.1.1.{index}"));
        Assert.True(GatewayConnectionPolicy.TryNormalizePreferredIps(eight, false, out var normalized, out _));
        Assert.Equal(8, normalized.Split('\n').Length);

        var prefix = "https://example.com/";
        var base512 = prefix + new string('a', 512 - prefix.Length);
        Assert.Equal(512, base512.Length);
        Assert.True(GatewayConnectionPolicy.TryNormalizeGatewayBaseUrl(base512, out _, out _));
        var base513 = prefix + new string('a', 513 - prefix.Length);
        Assert.False(GatewayConnectionPolicy.TryNormalizeGatewayBaseUrl(base513, out _, out var lengthError));
        Assert.Contains("512", lengthError);

        Assert.False(GatewayConnectionPolicy.TryNormalizePreferredIps(
            new string(' ', 2049), false, out _, out var ipsLengthError));
        Assert.Contains("过长", ipsLengthError);
    }

    [Fact]
    public void NormalizePreservesInvalidValuesInsteadOfSanitizingThemIntoValid()
    {
        var settings = new GatewaySettings
        {
            BaseUrl = "  https://gateway.example.com/a b  ",
            PreferredIps = "  1.1.1.1\n2001:db8::1  ",
            Ipv6Enabled = false,
        };
        settings.Normalize();
        Assert.Equal("https://gateway.example.com/a b", settings.BaseUrl);
        Assert.Equal("1.1.1.1\n2001:db8::1", settings.PreferredIps);
        Assert.False(GatewayConnectionPolicy.TryNormalizeGatewayBaseUrl(settings.BaseUrl, out _, out _));
        Assert.False(GatewayConnectionPolicy.TryNormalizePreferredIps(
            settings.PreferredIps,
            settings.Ipv6Enabled,
            out _,
            out _));

        var tooLong = new GatewaySettings
        {
            BaseUrl = "https://gateway.example.com/" + new string('a', 600),
        };
        tooLong.Normalize();
        Assert.Equal(tooLong.BaseUrl.Trim(), tooLong.BaseUrl);
        Assert.False(GatewayConnectionPolicy.TryNormalizeGatewayBaseUrl(tooLong.BaseUrl, out _, out _));
    }

    [Fact]
    public void RuntimeSnapshotToStringRedactsApiKey()
    {
        var snapshot = new GatewayRuntimeSnapshot(
            new GatewayConnectionOptions("1.1.1.1", false, "https://gateway.example.com"),
            "0123456789abcdef");
        var text = snapshot.ToString();
        Assert.DoesNotContain("0123456789abcdef", text);
        Assert.Contains("<redacted>", text);
    }

    [Fact]
    public async Task SaveAsyncPersistsNormalizedSettingsAndAppliesRuntimePolicy()
    {
        var settings = new GatewaySettings();
        var persisted = 0;
        var plainKey = "0123456789abcdef";
        try
        {
            var state = await GatewayConnectionService.SaveAsync(
                settings,
                "https://gateway.example.com/prefix/",
                "1.1.1.1\n8.8.8.8",
                ipv6Enabled: false,
                plainKey,
                clearApiKey: false,
                () => persisted++);
            Assert.Equal(1, persisted);
            Assert.Null(state.ErrorMessage);
            Assert.True(state.UsesCustomBaseUrl);
            Assert.True(state.HasIndependentApiKey);
            Assert.Equal("https://gateway.example.com/prefix", settings.BaseUrl);
            Assert.Equal("1.1.1.1\n8.8.8.8", settings.PreferredIps);
            Assert.False(settings.Ipv6Enabled);
            Assert.True(SecretVault.IsProtected(settings.ApiKeyProtected));
            Assert.DoesNotContain(plainKey, settings.ApiKeyProtected);
            Assert.Equal("https://gateway.example.com/prefix", GatewayConnectionPolicy.Current.GatewayBaseUrl);
            Assert.Equal("1.1.1.1\n8.8.8.8", GatewayConnectionPolicy.Current.PreferredIps);
            Assert.Equal(plainKey, GatewayConnectionPolicy.ApiKeyOverride);
            Assert.Equal(
                "https://gateway.example.com/prefix/bgm/q",
                GatewayConnectionPolicy.ResolveModuleUrl("https://builtin.example/bgm/q", "/bgm/q"));

            var preservedProtected = settings.ApiKeyProtected;
            var second = await GatewayConnectionService.SaveAsync(
                settings,
                "",
                "",
                ipv6Enabled: false,
                apiKey: "",
                clearApiKey: false,
                () => persisted++);
            Assert.Equal(2, persisted);
            Assert.Null(second.ErrorMessage);
            Assert.False(second.UsesCustomBaseUrl);
            Assert.True(second.HasIndependentApiKey);
            Assert.Equal(preservedProtected, settings.ApiKeyProtected);
            Assert.Equal("https://builtin.example/bgm/q", GatewayConnectionPolicy.ResolveModuleUrl(
                "https://builtin.example/bgm/q",
                "/bgm/q"));

            var cleared = await GatewayConnectionService.SaveAsync(
                settings,
                "",
                "",
                ipv6Enabled: false,
                apiKey: "",
                clearApiKey: true,
                () => persisted++);
            Assert.Equal(3, persisted);
            Assert.False(cleared.HasIndependentApiKey);
            Assert.Equal(string.Empty, settings.ApiKeyProtected);
            Assert.False(settings.ApiKeyNeedsReentry);
            Assert.Equal(string.Empty, GatewayConnectionPolicy.ApiKeyOverride);
            Assert.Throws<ArgumentException>(() =>
                GatewayConnectionPolicy.ResolveModuleUrl("https://builtin.example/bgm/q", "bgm/q"));
        }
        finally
        {
            GatewayConnectionPolicy.ResetForTests();
        }
    }

    [Fact]
    public void ConfigureValidatesInputsAndPublishesAtomicSnapshot()
    {
        try
        {
            Assert.Throws<ArgumentException>(() => GatewayConnectionPolicy.Configure(
                new GatewayConnectionOptions("example.com", false, ""), ""));
            Assert.Throws<ArgumentException>(() => GatewayConnectionPolicy.Configure(
                new GatewayConnectionOptions("", false, ""), "short"));
            GatewayConnectionPolicy.Configure(
                new GatewayConnectionOptions("8.8.8.8", false, "https://gateway.example.com/"),
                "0123456789abcdef");
            var snapshot = GatewayConnectionPolicy.Snapshot;
            Assert.Equal("https://gateway.example.com", snapshot.Options.GatewayBaseUrl);
            Assert.Equal("8.8.8.8", snapshot.Options.PreferredIps);
            Assert.Equal("0123456789abcdef", snapshot.ApiKey);
        }
        finally
        {
            GatewayConnectionPolicy.ResetForTests();
        }
    }

    [Fact]
    public async Task SaveAsyncRejectsInvalidInputAndRollsBackWhenPersistFails()
    {
        var settings = new GatewaySettings
        {
            BaseUrl = "https://gateway.example.com",
            PreferredIps = "1.1.1.1",
        };
        try
        {
            GatewayConnectionService.ApplyFromSettings(settings);
            await Assert.ThrowsAsync<ArgumentException>(() => GatewayConnectionService.SaveAsync(
                settings,
                "http://gateway.example.com",
                "",
                false,
                "",
                false));
            await Assert.ThrowsAsync<ArgumentException>(() => GatewayConnectionService.SaveAsync(
                settings,
                "",
                "example.com",
                false,
                "",
                false));
            await Assert.ThrowsAsync<ArgumentException>(() => GatewayConnectionService.SaveAsync(
                settings,
                "",
                "",
                false,
                "short",
                false));
            Assert.Equal("https://gateway.example.com", GatewayConnectionPolicy.Current.GatewayBaseUrl);
            Assert.Equal("1.1.1.1", settings.PreferredIps);

            await Assert.ThrowsAsync<InvalidOperationException>(() => GatewayConnectionService.SaveAsync(
                settings,
                "https://other.example.com",
                "8.8.8.8",
                true,
                "0123456789abcdef",
                false,
                () => throw new InvalidOperationException("disk full")));
            Assert.Equal("https://gateway.example.com", settings.BaseUrl);
            Assert.Equal("1.1.1.1", settings.PreferredIps);
            Assert.False(settings.Ipv6Enabled);
            Assert.Equal(string.Empty, settings.ApiKeyProtected);
            Assert.Equal("https://gateway.example.com", GatewayConnectionPolicy.Current.GatewayBaseUrl);
            Assert.Equal(string.Empty, GatewayConnectionPolicy.ApiKeyOverride);
        }
        finally
        {
            GatewayConnectionPolicy.ResetForTests();
        }
    }

    [Fact]
    public void SettingsPersistenceStoresOnlyProtectedKeyAndNormalizesOnReload()
    {
        var root = TestFiles.CreateDirectory("gateway-settings-");
        try
        {
            SettingsStore.LoadFrom(root);
            var settings = SettingsStore.Current.Gateway;
            settings.BaseUrl = "https://gateway.example.com/prefix";
            settings.PreferredIps = "1.1.1.1\n8.8.8.8";
            settings.Ipv6Enabled = false;
            settings.ApiKeyProtected = SecretVault.Protect(GatewaySettings.ApiKeyPurpose, "0123456789abcdef");
            SettingsStore.RequestSave();
            SettingsStore.SaveNow();
            var raw = File.ReadAllText(Path.Combine(root, "settings.json"));
            Assert.Contains("unu-sec:v2:", raw);
            Assert.DoesNotContain("0123456789abcdef", raw);

            SettingsStore.LoadFrom(root);
            var loaded = SettingsStore.Current.Gateway;
            Assert.Equal("https://gateway.example.com/prefix", loaded.BaseUrl);
            Assert.Equal("1.1.1.1\n8.8.8.8", loaded.PreferredIps);
            Assert.False(loaded.Ipv6Enabled);
            Assert.True(GatewayConnectionService.Inspect(loaded).HasIndependentApiKey);

            File.WriteAllText(
                Path.Combine(root, "settings.json"),
                """{"version":1,"gateway":{"baseUrl":"http://bad.example.com","preferredIps":"example.com","ipv6Enabled":false,"apiKeyProtected":"plaintext"}}""");
            SettingsStore.LoadFrom(root);
            var sanitized = SettingsStore.Current.Gateway;
            Assert.Equal("http://bad.example.com", sanitized.BaseUrl);
            Assert.Equal("example.com", sanitized.PreferredIps);
            Assert.Equal(string.Empty, sanitized.ApiKeyProtected);
            Assert.True(sanitized.ApiKeyNeedsReentry);
            var badState = GatewayConnectionService.Inspect(sanitized);
            Assert.NotNull(badState.ErrorMessage);
            Assert.NotNull(badState.ApiKeyErrorMessage);
        }
        finally
        {
            SettingsStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void CorruptedGatewaySectionDoesNotDiscardOtherSettings()
    {
        var root = TestFiles.CreateDirectory("gateway-tolerant-");
        try
        {
            File.WriteAllText(
                Path.Combine(root, "settings.json"),
                """{"version":1,"disclaimerAccepted":true,"theme":{"presetId":"custom"},"gateway":{"baseUrl":123,"preferredIps":["bad"],"ipv6Enabled":"true","apiKeyProtected":{"bad":1},"apiKeyNeedsReentry":"true"}}""");
            SettingsStore.LoadFrom(root);
            var current = SettingsStore.Current;
            Assert.True(current.DisclaimerAccepted);
            Assert.Equal("custom", current.Theme.PresetId);
            Assert.Equal(string.Empty, current.Gateway.BaseUrl);
            Assert.Equal(string.Empty, current.Gateway.PreferredIps);
            Assert.True(current.Gateway.Ipv6Enabled);
            Assert.Equal(string.Empty, current.Gateway.ApiKeyProtected);
            Assert.True(current.Gateway.ApiKeyNeedsReentry);

            File.WriteAllText(
                Path.Combine(root, "settings.json"),
                """{"version":1,"disclaimerAccepted":true,"gateway":"broken"}""");
            SettingsStore.LoadFrom(root);
            Assert.True(SettingsStore.Current.DisclaimerAccepted);
            Assert.Equal(string.Empty, SettingsStore.Current.Gateway.BaseUrl);
        }
        finally
        {
            SettingsStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void ApplyFromSettingsFallsBackWhenSavedKeyIsCorrupted()
    {
        var settings = new GatewaySettings
        {
            BaseUrl = "https://gateway.example.com/prefix/",
            PreferredIps = "1.1.1.1, 8.8.8.8",
            ApiKeyProtected = "not-a-valid-envelope",
        };
        try
        {
            var state = GatewayConnectionService.ApplyFromSettings(settings);
            Assert.NotNull(state.ErrorMessage);
            Assert.False(state.HasIndependentApiKey);
            Assert.Equal("https://gateway.example.com/prefix", GatewayConnectionPolicy.Current.GatewayBaseUrl);
            Assert.Equal("1.1.1.1\n8.8.8.8", GatewayConnectionPolicy.Current.PreferredIps);
            Assert.Equal(string.Empty, GatewayConnectionPolicy.ApiKeyOverride);

            settings.Normalize();
            Assert.Equal("https://gateway.example.com/prefix", settings.BaseUrl);
            Assert.Equal("1.1.1.1\n8.8.8.8", settings.PreferredIps);
            Assert.Equal(string.Empty, settings.ApiKeyProtected);
            Assert.True(settings.ApiKeyNeedsReentry);
            Assert.NotNull(GatewayConnectionService.Inspect(settings).ApiKeyErrorMessage);
        }
        finally
        {
            GatewayConnectionPolicy.ResetForTests();
        }
    }

    [Fact]
    public void MixedIpv6ListWhileDisabledReportsErrorWithoutClearingSavedList()
    {
        var settings = new GatewaySettings
        {
            BaseUrl = "https://gateway.example.com",
            PreferredIps = "1.1.1.1\n2001:db8::1",
            Ipv6Enabled = false,
        };
        try
        {
            var state = GatewayConnectionService.ApplyFromSettings(settings);
            Assert.NotNull(state.ErrorMessage);
            Assert.Equal(string.Empty, GatewayConnectionPolicy.Current.PreferredIps);
            Assert.Equal("https://gateway.example.com", GatewayConnectionPolicy.Current.GatewayBaseUrl);
            settings.Normalize();
            Assert.Equal("1.1.1.1\n2001:db8::1", settings.PreferredIps);
        }
        finally
        {
            GatewayConnectionPolicy.ResetForTests();
        }
    }

    [Fact]
    public async Task SaveAsyncRejectsConflictingClearInputAndHonorsCancellation()
    {
        var settings = new GatewaySettings();
        try
        {
            await Assert.ThrowsAsync<ArgumentException>(() => GatewayConnectionService.SaveAsync(
                settings,
                "",
                "",
                false,
                "0123456789abcdef",
                clearApiKey: true));
            Assert.Equal(string.Empty, settings.ApiKeyProtected);

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GatewayConnectionService.SaveAsync(
                settings,
                "https://gateway.example.com",
                "",
                false,
                "",
                clearApiKey: false,
                persist: null,
                cts.Token));
            Assert.Equal(string.Empty, settings.BaseUrl);
        }
        finally
        {
            GatewayConnectionPolicy.ResetForTests();
        }
    }

    [Fact]
    public async Task SaveAsyncRejectsKeepingCorruptedSavedKey()
    {
        var settings = new GatewaySettings { ApiKeyProtected = "not-a-valid-envelope" };
        try
        {
            var error = await Assert.ThrowsAsync<SecretProtectionException>(() => GatewayConnectionService.SaveAsync(
                settings,
                "",
                "",
                false,
                "",
                clearApiKey: false));
            Assert.Contains("清除独立密钥", error.Message);
            Assert.Equal("not-a-valid-envelope", settings.ApiKeyProtected);

            var reentry = new GatewaySettings { ApiKeyNeedsReentry = true };
            var reentryError = await Assert.ThrowsAsync<SecretProtectionException>(() => GatewayConnectionService.SaveAsync(
                reentry,
                "",
                "",
                false,
                "",
                clearApiKey: false));
            Assert.Contains("清除独立密钥", reentryError.Message);

            var cleared = await GatewayConnectionService.SaveAsync(
                reentry,
                "",
                "",
                false,
                "",
                clearApiKey: true);
            Assert.False(cleared.HasIndependentApiKey);
            Assert.False(reentry.ApiKeyNeedsReentry);
        }
        finally
        {
            GatewayConnectionPolicy.ResetForTests();
        }
    }

    [Fact]
    public async Task ApplyFromSettingsWaitsForInProgressSaveCommit()
    {
        var settings = new GatewaySettings();
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        try
        {
            var saveTask = Task.Run(() => GatewayConnectionService.SaveAsync(
                settings,
                "https://gateway.example.com",
                "1.1.1.1",
                false,
                "",
                false,
                () =>
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(5));
                }));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            var applyTask = Task.Run(() => GatewayConnectionService.ApplyFromSettings(settings));
            var completed = await Task.WhenAny(applyTask, Task.Delay(100));
            Assert.NotSame(applyTask, completed);
            release.Set();
            var saved = await saveTask;
            var applied = await applyTask;
            Assert.Null(saved.ErrorMessage);
            Assert.Null(applied.ErrorMessage);
            Assert.Equal("https://gateway.example.com", GatewayConnectionPolicy.Current.GatewayBaseUrl);
            Assert.Equal("1.1.1.1", GatewayConnectionPolicy.Current.PreferredIps);
        }
        finally
        {
            release.Set();
            GatewayConnectionPolicy.ResetForTests();
        }
    }
}
