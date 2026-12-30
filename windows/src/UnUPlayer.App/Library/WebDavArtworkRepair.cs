using System.Net.Http;
using UnUPlayer.App.Data;
using UnUPlayer.App.Media;
using UnUPlayer.App.WebDav;

namespace UnUPlayer.App.Library;

/// <summary>只补回扫描时已确认存在、当前仍属本库的图片。绝不从缓存路径构造下载地址。</summary>
internal static class WebDavArtworkRepair
{
    private static readonly SemaphoreSlim Slots = new(2, 2);
    private static readonly Dictionary<string, long> RetryAt = new(StringComparer.Ordinal);

    // 延迟补图的候选最初使用 .jpg，实际下载文件可能按图片内容保存为其他格式。
    internal static string? FindCached(string directory, string path, string library, string folder, string slot)
    {
        if (RemoteLibraryArtwork.Resolve(directory, path, library, folder, slot) is { } exact) return exact;
        if (!RemoteLibraryArtwork.Owns(directory, path, library, folder, slot)) return null;
        foreach (var extension in LibraryPosterCache.KnownExtensions)
        {
            var candidate = Path.ChangeExtension(path, extension);
            if (candidate.Equals(path, StringComparison.OrdinalIgnoreCase)) continue;
            if (RemoteLibraryArtwork.Resolve(directory, candidate, library, folder, slot) is { } file) return file;
        }
        return null;
    }

    internal static async Task<string?> RecoverAsync(string directory, string path, string id, string library,
        string folder, string slot, CancellationToken ct, Func<RemoteLibraryRoot, MediaSource?>? open = null)
    {
        if (!RemoteLibraryArtwork.Owns(directory, path, library, folder, slot)) return null;
        var key = Path.GetFileNameWithoutExtension(path);
        if (FindCached(directory, path, library, folder, slot) is { } hit) return hit;
        // 快速滑过的占位卡不触发远程连接。
        await Task.Delay(110, ct).ConfigureAwait(false);
        await Slots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (FindCached(directory, path, library, folder, slot) is { } ready) return ready;
            lock (RetryAt)
                if (RetryAt.TryGetValue(key, out var next) && next > Environment.TickCount64) return null;
            if (SourcesStore.GetLibraryShow(id) is not { SourceKind: "webdav" } show ||
                show.LibraryId != library || show.ShowPath != folder) return null;
            var season = show.Seasons.FirstOrDefault(s => s.ShowId == id && slot == $"s{s.SeasonNumber}");
            if (path != (slot switch
                {
                    "poster" => show.PosterPath,
                    "backdrop" => show.FanartPath,
                    _ => season?.SeasonPosterPath,
                })) return null;
            var root = SourcesStore.ListRemoteLibraryRoots().SingleOrDefault(r =>
                r.SourceId == library && r.Kind == MediaSourceKind.WebDav &&
                RemoteLibraryPath.Contains(r.Kind, r.RootPath, folder));
            if (root is null) return null;
            using var source = (open ?? RemoteLibraryScanner.Open)(root);
            if (source is null) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var token = timeout.Token;
            var artwork = new RemoteLibraryArtwork(root, source, directory, onDemand: true);
            var folders = season is null ? new[] { folder } : new[] { folder, season.SeasonPath };
            foreach (var parent in folders.Distinct(StringComparer.Ordinal))
            {
                if (!RemoteLibraryPath.Contains(root.Kind, folder, parent)) continue;
                var entries = source is WebDavSource web
                    ? await web.ListForScanAsync(parent, token).ConfigureAwait(false)
                    : await source.ListFolderAllAsync(parent, token).ConfigureAwait(false);
                var prefix = parent.TrimEnd('/') + "/";
                foreach (var entry in entries)
                {
                    if (entry.IsDirectory || !entry.Path.StartsWith(prefix, StringComparison.Ordinal) ||
                        entry.Path.AsSpan(prefix.Length).Contains('/') ||
                        !RemoteLibraryPath.Contains(root.Kind, parent, entry.Path) ||
                        artwork.Key(folder, slot, entry.Path, show.SourceNfoTmdbId) != key) continue;
                    var result = await artwork.GetAsync(folder, slot, entry.Path, token, show.SourceNfoTmdbId)
                        .ConfigureAwait(false);
                    if (result is not null) return result;
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or WebDavException or HttpRequestException or OperationCanceledException or
            UnauthorizedAccessException or InvalidOperationException)
        {
            // 可选图失败时显示占位或回退总海报，避免每次容器复用都请求同一失效图片。
        }
        finally { Slots.Release(); }
        ct.ThrowIfCancellationRequested();
        lock (RetryAt)
        {
            if (RetryAt.Count >= 256) RetryAt.Remove(RetryAt.MinBy(pair => pair.Value).Key);
            RetryAt[key] = Environment.TickCount64 + 300_000;
        }
        return null;
    }
}
