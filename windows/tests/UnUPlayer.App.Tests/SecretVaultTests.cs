using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class SecretVaultTests
{
    [Fact]
    public void ProtectUnprotectRoundTripsWithPurposeBinding()
    {
        const string purpose = "webdav:connection-1";
        const string secret = "秘密-pass-123";
        var token = SecretVault.Protect(purpose, secret);
        Assert.StartsWith(SecretVault.ProtectedPrefix, token);
        Assert.DoesNotContain("秘密", token);
        Assert.DoesNotContain("pass-123", token);
        Assert.True(SecretVault.IsProtected(token));
        Assert.Equal(secret, SecretVault.Unprotect(purpose, token));

        Assert.Throws<SecretProtectionException>(() => SecretVault.Unprotect("webdav:connection-2", token));
    }

    [Fact]
    public void TamperedOrLegacyTokenIsRejected()
    {
        var token = SecretVault.Protect("jellyfin:user", "token-value");
        var cipher = Convert.FromBase64String(token[SecretVault.ProtectedPrefix.Length..]);
        cipher[^1] ^= 0xFF;
        var tampered = SecretVault.ProtectedPrefix + Convert.ToBase64String(cipher);
        Assert.Throws<SecretProtectionException>(() => SecretVault.Unprotect("jellyfin:user", tampered));

        Assert.False(SecretVault.IsProtected("unu-sec:v1:AAAA"));
        Assert.Throws<SecretProtectionException>(() => SecretVault.Unprotect("jellyfin:user", "unu-sec:v1:AAAA"));
        Assert.Throws<SecretProtectionException>(() => SecretVault.Unprotect("jellyfin:user", "not-a-token"));
    }

    [Fact]
    public void EmptyPlaintextRoundTrips()
    {
        var token = SecretVault.Protect("webdav:empty", "");
        Assert.StartsWith(SecretVault.ProtectedPrefix, token);
        Assert.Equal("", SecretVault.Unprotect("webdav:empty", token));
    }

    [Fact]
    public void InvalidPayloadsPurposesAndErrorMessagesAreSafe()
    {
        Assert.Throws<ArgumentException>(() => SecretVault.Protect("", "value"));
        Assert.Throws<ArgumentException>(() => SecretVault.Protect("   ", "value"));
        Assert.Throws<ArgumentException>(() => SecretVault.Unprotect("", "unu-sec:v2:AAAA"));
        Assert.Throws<ArgumentException>(() => SecretVault.Unprotect(" \t", "unu-sec:v2:AAAA"));

        const string failure = "安全凭据无法解密，请重新输入";
        var token = SecretVault.Protect("jellyfin:user", "top-secret-value");
        var wrongPurpose = Assert.Throws<SecretProtectionException>(() => SecretVault.Unprotect("jellyfin:other", token));
        Assert.Equal(failure, wrongPurpose.Message);
        Assert.DoesNotContain("top-secret-value", wrongPurpose.Message);
        Assert.DoesNotContain(token[SecretVault.ProtectedPrefix.Length..][..8], wrongPurpose.Message);

        var emptyPayload = Assert.Throws<SecretProtectionException>(
            () => SecretVault.Unprotect("jellyfin:user", SecretVault.ProtectedPrefix));
        Assert.Equal(failure, emptyPayload.Message);

        var badBase64 = Assert.Throws<SecretProtectionException>(
            () => SecretVault.Unprotect("jellyfin:user", SecretVault.ProtectedPrefix + "!!!not-base64!!!"));
        Assert.Equal(failure, badBase64.Message);
    }
}
