using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace UnUPlayer.App.Services;

/// <summary>凭据保护失败：只暴露固定安全消息，不包含明文、密文或底层数据。</summary>
public sealed class SecretProtectionException : Exception
{
    public SecretProtectionException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// Windows DPAPI (CurrentUser) 凭据保护封装。使用独立版本前缀 unu-sec:v2: 与 purpose 附加熵，
/// 不读取旧版 unu-sec:v1: 密文；密文跨字段替换或当前用户不同都会解密失败。
/// </summary>
public static class SecretVault
{
    public const string ProtectedPrefix = "unu-sec:v2:";
    private const int CryptProtectUiForbidden = 0x1;
    private const string EntropyPrefix = "UnU-Player.SecretVault.v2|";
    private const string Description = "UnU-Player credential";

    public static bool IsProtected(string? value) =>
        value is not null && value.StartsWith(ProtectedPrefix, StringComparison.Ordinal);

    public static string Protect(string purpose, string plaintext)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        ArgumentNullException.ThrowIfNull(plaintext);
        byte[]? plainBytes = null;
        byte[]? entropyBytes = null;
        IntPtr inputPtr = IntPtr.Zero;
        IntPtr entropyPtr = IntPtr.Zero;
        DataBlob output = default;
        try
        {
            plainBytes = Encoding.UTF8.GetBytes(plaintext);
            entropyBytes = Encoding.UTF8.GetBytes(EntropyPrefix + purpose);
            inputPtr = AllocBlob(plainBytes, out var input);
            entropyPtr = AllocBlob(entropyBytes, out var entropy);
            if (!CryptProtectData(ref input, Description, ref entropy, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out output))
            {
                throw new SecretProtectionException("凭据加密失败，请稍后重试");
            }
            var cipher = new byte[output.cbData];
            if (output.cbData > 0) Marshal.Copy(output.pbData, cipher, 0, output.cbData);
            return ProtectedPrefix + Convert.ToBase64String(cipher);
        }
        catch (SecretProtectionException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new SecretProtectionException("凭据加密失败，请稍后重试", ex);
        }
        finally
        {
            ReleaseBlob(inputPtr, plainBytes?.Length ?? 0);
            ReleaseBlob(entropyPtr, entropyBytes?.Length ?? 0);
            if (output.pbData != IntPtr.Zero)
            {
                ZeroUnmanaged(output.pbData, output.cbData);
                LocalFree(output.pbData);
            }
            if (plainBytes is not null) CryptographicOperations.ZeroMemory(plainBytes);
            if (entropyBytes is not null) CryptographicOperations.ZeroMemory(entropyBytes);
        }
    }

    public static string Unprotect(string purpose, string protectedValue)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        const string failure = "安全凭据无法解密，请重新输入";
        if (!IsProtected(protectedValue))
        {
            throw new SecretProtectionException(failure);
        }
        byte[] cipher;
        try
        {
            cipher = Convert.FromBase64String(protectedValue[ProtectedPrefix.Length..]);
        }
        catch (FormatException ex)
        {
            throw new SecretProtectionException(failure, ex);
        }
        if (cipher.Length == 0)
        {
            CryptographicOperations.ZeroMemory(cipher);
            throw new SecretProtectionException(failure);
        }
        byte[]? entropyBytes = null;
        byte[]? plainBytes = null;
        IntPtr inputPtr = IntPtr.Zero;
        IntPtr entropyPtr = IntPtr.Zero;
        DataBlob output = default;
        try
        {
            entropyBytes = Encoding.UTF8.GetBytes(EntropyPrefix + purpose);
            inputPtr = AllocBlob(cipher, out var input);
            entropyPtr = AllocBlob(entropyBytes, out var entropy);
            if (!CryptUnprotectData(ref input, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out output))
            {
                throw new SecretProtectionException(failure);
            }
            plainBytes = new byte[output.cbData];
            if (output.cbData > 0) Marshal.Copy(output.pbData, plainBytes, 0, output.cbData);
            return Encoding.UTF8.GetString(plainBytes);
        }
        catch (SecretProtectionException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new SecretProtectionException(failure, ex);
        }
        finally
        {
            ReleaseBlob(inputPtr, cipher.Length);
            ReleaseBlob(entropyPtr, entropyBytes?.Length ?? 0);
            if (output.pbData != IntPtr.Zero)
            {
                ZeroUnmanaged(output.pbData, output.cbData);
                LocalFree(output.pbData);
            }
            CryptographicOperations.ZeroMemory(cipher);
            if (entropyBytes is not null) CryptographicOperations.ZeroMemory(entropyBytes);
            if (plainBytes is not null) CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    private static IntPtr AllocBlob(byte[] data, out DataBlob blob)
    {
        var size = Math.Max(1, data.Length);
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            if (data.Length > 0) Marshal.Copy(data, 0, ptr, data.Length);
            else Marshal.WriteByte(ptr, 0);
            blob = new DataBlob { cbData = data.Length, pbData = ptr };
            return ptr;
        }
        catch
        {
            Marshal.FreeHGlobal(ptr);
            throw;
        }
    }

    private static void ReleaseBlob(IntPtr ptr, int length)
    {
        if (ptr == IntPtr.Zero) return;
        ZeroUnmanaged(ptr, length);
        Marshal.FreeHGlobal(ptr);
    }

    private static unsafe void ZeroUnmanaged(IntPtr ptr, int length)
    {
        if (ptr == IntPtr.Zero || length <= 0) return;
        new Span<byte>((void*)ptr, length).Clear();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        [MarshalAs(UnmanagedType.LPWStr)] string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
