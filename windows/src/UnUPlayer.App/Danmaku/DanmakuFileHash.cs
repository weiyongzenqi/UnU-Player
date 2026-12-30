using System.Security.Cryptography;

namespace UnUPlayer.App.Danmaku;

/// <summary>弹幕文件哈希：取文件前 16MiB 的 MD5 小写十六进制，对齐弹弹play 文件识别算法。</summary>
public static class DanmakuFileHash
{
    public const int HashWindowBytes = 16 * 1024 * 1024;
    private const int BufferSize = 64 * 1024;

    public static async Task<string> ComputeAsync(string path, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("文件路径不能为空", nameof(path));
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            BufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await ComputeHashAsync(stream, HashWindowBytes, ct).ConfigureAwait(false);
    }

    internal static async Task<string> ComputeHashAsync(Stream stream, int maxBytes, CancellationToken ct = default,
        bool requireExactBytes = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var buffer = new byte[BufferSize];
        var remaining = maxBytes;
        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            var read = await stream
                .ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), ct)
                .ConfigureAwait(false);
            if (read <= 0) break;
            hash.AppendData(buffer, 0, read);
            remaining -= read;
        }
        if (requireExactBytes && remaining != 0) throw new EndOfStreamException("视频取样未完成");
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }
}
