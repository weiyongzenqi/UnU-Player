using System.Security.Cryptography;
using System.Text;
using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using UnUPlayer.App.Smb;
using UnUPlayer.App.WebDav;

namespace UnUPlayer.App.Danmaku;

/// <summary>只允许从已准备播放的连接取样，重新读取凭据，禁止把临时播放 URL 或认证头当作下载依据。</summary>
internal static class RemoteDanmakuHash
{
    private static readonly SemaphoreSlim Slots = new(2, 2);

    internal static string Identity(string id, string address, string username, string path, string? playbackUrl = null) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{id}\n{address}\n{username}\n{path}\n{playbackUrl}")));

    internal static bool TryGetPath(string? key, out MediaSourceKind kind, out string id, out string path)
    {
        if (MediaKeys.TryParseWebDav(key, out id, out path)) kind = MediaSourceKind.WebDav;
        else if (MediaKeys.TryParseSmb(key, out id, out path)) kind = MediaSourceKind.Smb;
        else { kind = default; return false; }
        // 多层转义的分隔符或点段在反向代理重复解码后可能改变挂载边界。
        return RemoteLibraryPath.Contains(kind, "/", path) && VideoFileFilter.IsVideoFile(path) &&
            (kind != MediaSourceKind.WebDav || !HasNestedEscapes(path));
    }

    internal static bool HasNestedEscapes(string path)
    {
        if (!path.Contains("%25", StringComparison.Ordinal)) return false;
        var decoded = Uri.UnescapeDataString(path);
        return Uri.UnescapeDataString(decoded) != decoded;
    }

    internal static async Task<(long FileSize, string FileHash)?> ComputeAsync(
        DanmakuPlaybackSource source, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (source.ServerOrigin is { } origin)
            return origin.MatchesKey(source.MediaKey) ? await RunBoundedAsync(origin.ReadHashAsync, ct).ConfigureAwait(false) : null;
        if (source.RemoteHashIdentity is null ||
            !TryGetPath(source.MediaKey, out var kind, out var id, out var path)) return null;
        return await RunBoundedAsync(token => ReadAsync(source, kind, id, path, token), ct).ConfigureAwait(false);
    }

    private static async Task<(long, string)?> RunBoundedAsync(
        Func<CancellationToken, Task<(long, string)?>> read, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        try
        {
            // UNC 打开文件等系统调用可能暂不响应取消。取消等待后，工作槽仍由实际读取者持有。
            var result = await Task.Run(async () =>
            {
                await Slots.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    return await read(token).ConfigureAwait(false);
                }
                catch (Exception) { return null; }
                finally { Slots.Release(); }
            }, token).WaitAsync(token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }

    private static async Task<(long, string)?> ReadAsync(DanmakuPlaybackSource source,
        MediaSourceKind kind, string id, string path, CancellationToken ct)
    {
        bool Matches(MediaSourceRecord record) => record.Kind == kind && record.Id == id &&
            Identity(id, record.Address, record.Username, path, kind == MediaSourceKind.WebDav ? source.UrlOrPath : null)
                == source.RemoteHashIdentity;
        MediaSourceRecord original;
        (long, string)? result;
        if (kind == MediaSourceKind.WebDav)
        {
            var credentials = SourcesStore.GetWebDavSourceCredentials(id);
            if (credentials is not { CredentialUnavailable: false } || !Matches(credentials.Record)) return null;
            original = credentials.Record;
            var transport = WebDavHttpTransport.Shared;
            var client = new WebDavClient(transport, original.Address, original.Username, credentials.Password);
            result = await client.ReadHashPrefixAsync(path, ct).ConfigureAwait(false);
            if (transport.IsDisposed) return null;
        }
        else
        {
            var credentials = SourcesStore.GetSmbSourceCredentials(id);
            if (credentials is not { CredentialUnavailable: false } || !Matches(credentials.Record)) return null;
            original = credentials.Record;
            if (!SmbPathPolicy.TryResolveUncPath(original.Address, path, out var unc) ||
                !unc.Equals(source.UrlOrPath, StringComparison.OrdinalIgnoreCase)) return null;
            using var lease = await SmbConnectionManager.AcquireAsync(
                original.Address, original.Username, credentials.Password, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            using var root = new LocalMediaSource(original.Address);
            if (root.SafeExistingPath(unc) is not { } safe) return null;
            ct.ThrowIfCancellationRequested();
            await using var stream = new FileStream(safe, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess);
            result = await ReadPrefixAsync(stream, stream.Length, ct).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
        return SourcesStore.GetSource(id) is { } latest && Matches(latest) &&
            original.SecretProtected == latest.SecretProtected ? result : null;
    }

    internal static async Task<(long, string)?> ReadResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var headers = response.Content.Headers;
        if (headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            return null;
        long total;
        if (response.StatusCode == System.Net.HttpStatusCode.OK)
        {
            if (headers.Contains("Content-Range") || headers.ContentLength is not long size || size <= 0) return null;
            total = size;
        }
        else
        {
            if (response.StatusCode != System.Net.HttpStatusCode.PartialContent ||
                headers.ContentRange is not { From: 0, Length: long size } range || size <= 0 ||
                !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase)) return null;
            var expected = Math.Min(size, DanmakuFileHash.HashWindowBytes);
            if (range.To != expected - 1 || (headers.ContentLength is not null && headers.ContentLength != expected))
                return null;
            total = size;
        }
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await ReadPrefixAsync(stream, total, ct).ConfigureAwait(false);
    }

    internal static async Task<(long, string)?> ReadPrefixAsync(Stream stream, long total, CancellationToken ct)
    {
        if (total <= 0) return null;
        var limit = (int)Math.Min(total, DanmakuFileHash.HashWindowBytes);
        var hash = await DanmakuFileHash.ComputeHashAsync(stream, limit, ct, requireExactBytes: true)
            .ConfigureAwait(false);
        return (total, hash);
    }
}
