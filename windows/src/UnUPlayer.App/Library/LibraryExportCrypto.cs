using System.Security.Cryptography;
using System.Text;

namespace UnUPlayer.App.Library;

/// <summary>
/// 迁移口令密码封装（与 Android <c>LibraryExportPasswordCipher</c> 完全相同）：
/// <c>unu-export-sec:v1:</c> + Base64(salt16 + iv12 + AES-256-GCM 密文 + tag16)，
/// PBKDF2-HMAC-SHA256 600,000 次，AAD 为前缀 UTF-8 字节。
/// 解开后由各平台凭据仓库分别保存（Windows 端走 DPAPI <c>unu-sec:v2:</c>）。
/// </summary>
internal static class LibraryExportCrypto
{
    internal const string PasswordPrefix = "unu-export-sec:v1:";
    internal const int PasswordIterations = 600_000;
    internal const int MinPasswordLength = 8;
    private const int KeyBytes = 32;
    private const int SaltBytes = 16;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private static readonly byte[] AssociatedData = Encoding.UTF8.GetBytes(PasswordPrefix);

    internal static string Protect(string exportPassword, string plaintext)
    {
        ArgumentNullException.ThrowIfNull(exportPassword);
        ArgumentNullException.ThrowIfNull(plaintext);
        if (exportPassword.Length < MinPasswordLength)
            throw new ArgumentException($"导出密码至少需要 {MinPasswordLength} 个字符", nameof(exportPassword));
        try
        {
            var salt = RandomNumberGenerator.GetBytes(SaltBytes);
            var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
            var key = DeriveKey(exportPassword, salt);
            var plainBytes = Encoding.UTF8.GetBytes(plaintext);
            var cipherBytes = new byte[plainBytes.Length];
            var tag = new byte[TagBytes];
            try
            {
                using var aes = new AesGcm(key, TagBytes);
                aes.Encrypt(nonce, plainBytes, cipherBytes, tag, AssociatedData);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
            var payload = new byte[SaltBytes + NonceBytes + cipherBytes.Length + TagBytes];
            salt.CopyTo(payload, 0);
            nonce.CopyTo(payload, SaltBytes);
            cipherBytes.CopyTo(payload, SaltBytes + NonceBytes);
            tag.CopyTo(payload, SaltBytes + NonceBytes + cipherBytes.Length);
            return PasswordPrefix + Convert.ToBase64String(payload);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException("导出包密码保护失败", ex);
        }
    }

    internal static string Unprotect(string exportPassword, string protectedValue)
    {
        ArgumentNullException.ThrowIfNull(exportPassword);
        if (string.IsNullOrEmpty(protectedValue) || !protectedValue.StartsWith(PasswordPrefix, StringComparison.Ordinal))
            throw new ArgumentException("导出包密码格式无效");
        try
        {
            var payload = Convert.FromBase64String(protectedValue[PasswordPrefix.Length..]);
            if (payload.Length < SaltBytes + NonceBytes + TagBytes)
                throw new ArgumentException("导出包密码载荷无效");
            var salt = payload.AsSpan(0, SaltBytes).ToArray();
            var nonce = payload.AsSpan(SaltBytes, NonceBytes).ToArray();
            var cipherLength = payload.Length - SaltBytes - NonceBytes - TagBytes;
            var cipherBytes = payload.AsSpan(SaltBytes + NonceBytes, cipherLength).ToArray();
            var tag = payload.AsSpan(SaltBytes + NonceBytes + cipherLength, TagBytes).ToArray();
            var plainBytes = new byte[cipherLength];
            var key = DeriveKey(exportPassword, salt);
            try
            {
                using var aes = new AesGcm(key, TagBytes);
                aes.Decrypt(nonce, cipherBytes, tag, plainBytes, AssociatedData);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
            return Encoding.UTF8.GetString(plainBytes);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
        {
            throw new InvalidOperationException("导出包密码错误或已损坏", ex);
        }
    }

    private static byte[] DeriveKey(string exportPassword, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(exportPassword),
            salt,
            PasswordIterations,
            HashAlgorithmName.SHA256,
            KeyBytes);
}
