using Microsoft.UI.Xaml.Media.Imaging;
using UnUPlayer.App.Media;
using UnUPlayer.App.Network;
using UnUPlayer.App.Services;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace UnUPlayer.App.Library;

/// <summary>界面记录解码结果，后台按路径领取下一次补图机会。坏图不会触发递归下载或磁盘删除。</summary>
internal sealed class LibraryWallPosterRepairs
{
    private const int MaxFailures = 128;
    private const int RetryDelayMs = 5 * 60 * 1000;
    private readonly Dictionary<string, long> _retryAt = new(StringComparer.OrdinalIgnoreCase);

    internal void Decoded(string path, bool success)
    {
        lock (_retryAt)
        {
            if (success) _retryAt.Remove(path);
            else if (!_retryAt.ContainsKey(path))
            {
                if (_retryAt.Count >= MaxFailures) _retryAt.Remove(_retryAt.MinBy(pair => pair.Value).Key);
                _retryAt[path] = Environment.TickCount64;
            }
        }
    }

    internal bool TryRetry(string path, long now)
    {
        lock (_retryAt)
        {
            if (!_retryAt.TryGetValue(path, out var next) || now < next) return false;
            _retryAt[path] = now + RetryDelayMs;
            return true;
        }
    }
}

/// <summary>分别校验季海报、总海报和头图。现有图片优先，只有整张卡片缺图才尝试补取。</summary>
internal static class LibraryWallPosters
{
    private static IEnumerable<(string Path, string Slot)> Candidates(LibraryShowSummary show)
    {
        if (show.PosterSeasonNumber is { } season && show.PosterPath is { Length: > 0 } seasonPath)
            yield return (seasonPath, $"s{season}");
        // 扫描预览只有总海报；入库后的首选图也可能是头图。
        var poster = show.PosterSeasonNumber.HasValue || show.PosterPath == show.FanartPath
            ? show.DefaultPosterPath : show.PosterPath;
        if (poster is { Length: > 0 }) yield return (poster, "poster");
        if (show.FanartPath is { Length: > 0 } backdrop) yield return (backdrop, "backdrop");
    }

    internal static async Task<string?> FindAsync(LibraryShowSummary show, string cacheDir,
        LibraryPosterCache? cache, CancellationToken ct, LibraryWallPosterRepairs? repairs = null,
        SemaphoreSlim? onlineSlots = null)
    {
        ct.ThrowIfCancellationRequested();
        List<(string Path, string Slot)>? missing = null;
        foreach (var (path, slot) in Candidates(show))
        {
            ct.ThrowIfCancellationRequested();
            string? found;
            try { found = Resolve(show, cacheDir, path, slot); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
            {
                continue;
            }
            if (found is not null)
            {
                if (slot != "poster" || show.IsScanPreview || !show.IsAnchorScan || cache is null || repairs is null)
                    return found;
                return await RefillPosterAsync(show, cacheDir, path, cache, onlineSlots, ct, found, repairs)
                    .ConfigureAwait(false) ?? found;
            }
            if (!show.IsScanPreview && (show.SourceKind == "webdav" || show.IsAnchorScan && cache is not null))
                (missing ??= []).Add((path, slot));
        }
        if (missing is null) return null;
        foreach (var (path, slot) in missing)
        {
            ct.ThrowIfCancellationRequested();
            if (show.SourceKind == "webdav" && show.ShowPath is not null &&
                await WebDavArtworkRepair.RecoverAsync(cacheDir, path, show.Id, show.LibraryId,
                    show.ShowPath, slot, ct).ConfigureAwait(false) is { } recovered) return recovered;
            if (slot == "poster" && show.IsAnchorScan && cache is not null &&
                await RefillPosterAsync(show, cacheDir, path, cache, onlineSlots, ct).ConfigureAwait(false) is { } online)
                return online;
        }
        return null;
    }

    private static string? Resolve(LibraryShowSummary show, string cacheDir, string path, string slot)
    {
        if (!Path.IsPathFullyQualified(path)) return null;
        var full = Path.GetFullPath(path);
        if (!LocalPathUtil.IsWithinRoot(cacheDir, full))
        {
            if (show.SourceKind != "local" || show.LocalRoot is not { Length: > 0 } root ||
                show.ShowPath is not { Length: > 0 } folder ||
                !Path.IsPathFullyQualified(root) || !Path.IsPathFullyQualified(folder) ||
                !LocalPathUtil.IsWithinRoot(root, folder) || !LocalPathUtil.IsWithinRoot(folder, full) ||
                Path.GetExtension(full).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp" or ".gif"))
                return null;
            if (slot == "backdrop" && !LocalLibraryScanner.IsLocalFanartPath(show.SourceKind, folder, full)) return null;
            if (slot is not ("poster" or "backdrop"))
            {
                var seasonFile = $"season{show.PosterSeasonNumber:00}-poster.jpg";
                var parent = Path.GetDirectoryName(full);
                var inSeason = show.SeasonFolderPath is { Length: > 0 } seasonPath &&
                    Path.IsPathFullyQualified(seasonPath) && string.Equals(parent, LocalPathUtil.Normalize(seasonPath),
                        StringComparison.OrdinalIgnoreCase);
                if (!inSeason && !string.Equals(parent, LocalPathUtil.Normalize(folder), StringComparison.OrdinalIgnoreCase))
                    return null;
                var name = Path.GetFileName(full);
                if (!name.Equals(seasonFile, StringComparison.OrdinalIgnoreCase) &&
                    !(inSeason && name.Equals("poster.jpg", StringComparison.OrdinalIgnoreCase))) return null;
            }
            using var source = new LocalMediaSource(root);
            return source.SafeExistingPath(full);
        }
        if (!string.Equals(Path.GetDirectoryName(full), LocalPathUtil.Normalize(cacheDir), StringComparison.OrdinalIgnoreCase))
            return null;
        var key = Path.GetFileNameWithoutExtension(full);
        if (show.SourceKind is "webdav" or "smb" && show.ShowPath is not null && key.StartsWith("source-", StringComparison.Ordinal))
            return show.SourceKind == "webdav" && !show.IsScanPreview
                ? WebDavArtworkRepair.FindCached(cacheDir, full, show.LibraryId, show.ShowPath, slot)
                : RemoteLibraryArtwork.Resolve(cacheDir, full, show.LibraryId, show.ShowPath, slot);
        if (slot == "poster" && show.BangumiSubjectId is > 0 && key == $"bangumi-{show.BangumiSubjectId}")
            return LibraryPosterCache.TryGetCachedPath(cacheDir, show.BangumiSubjectId.Value);
        if (show.TmdbId is not > 0 || key != $"tmdb-{show.TmdbId}-{slot}") return null;
        return LibraryPosterCache.TryGetCachedTmdbPath(cacheDir, show.TmdbId.Value, slot == "backdrop",
            slot is "poster" or "backdrop" ? null : show.PosterSeasonNumber);
    }

    private static async Task<string?> RefillPosterAsync(LibraryShowSummary show, string cacheDir,
        string path, LibraryPosterCache cache, SemaphoreSlim? onlineSlots, CancellationToken ct,
        string? cached = null, LibraryWallPosterRepairs? repairs = null)
    {
        if (!Path.IsPathFullyQualified(path) ||
            !string.Equals(Path.GetDirectoryName(path), LocalPathUtil.Normalize(cacheDir), StringComparison.OrdinalIgnoreCase))
            return null;
        var key = Path.GetFileNameWithoutExtension(path);
        var bangumi = show.BangumiSubjectId is > 0 && key == $"bangumi-{show.BangumiSubjectId}";
        var tmdb = show.TmdbId is > 0 && key == $"tmdb-{show.TmdbId}-poster";
        if ((!bangumi && !tmdb) || !CanRefetch(show.PosterUrl, bangumi)) return null;
        ct.ThrowIfCancellationRequested();
        if (cached is not null && repairs?.TryRetry(cached, Environment.TickCount64) != true) return cached;
        if (onlineSlots is not null) await onlineSlots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = bangumi
                ? await cache.DownloadAsync(show.BangumiSubjectId!.Value, show.PosterUrl, ct).ConfigureAwait(false)
                : await cache.DownloadTmdbPosterAsync(show.TmdbId!.Value, show.PosterUrl, ct).ConfigureAwait(false);
            return result.Path;
        }
        finally { onlineSlots?.Release(); }
    }

    internal static bool CanRefetch(string? url, bool bangumi)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length > 0 || uri.Fragment.Length > 0) return false;
        var gateway = GatewayConnectionPolicy.Snapshot;
        if (bangumi)
        {
            return (uri.IsDefaultPort && uri.Host == "lain.bgm.tv" && uri.AbsolutePath.StartsWith("/pic/", StringComparison.Ordinal))
                || BangumiEndpointPolicy.IsTrustedImageEndpoint(uri, BangumiEndpointPolicy.Current, gateway);
        }
        if (uri.IsDefaultPort && uri.Host == "image.tmdb.org" && uri.AbsolutePath.StartsWith("/t/p/", StringComparison.Ordinal))
            return true;
        return GatewayEndpointResolver.IsTmdbImageUrl(uri, gateway);
    }

    // 预取容器在布局前常没有 ActualWidth，用网格列宽估算实际像素，向上对齐到 16 像素。
    internal static int TileDecodeWidth(double columnWidth, double rasterizationScale)
    {
        var physical = columnWidth * rasterizationScale;
        return !double.IsFinite(physical) || physical <= 0 ? 256 :
            (int)Math.Clamp(Math.Ceiling(physical / 16) * 16, 128, 340);
    }

    private sealed record PreparedPoster(Windows.Storage.Streams.IRandomAccessStream Stream,
        BitmapDecoder Decoder, int Width, int Height) : IDisposable
    {
        public void Dispose() => Stream.Dispose();
    }

    // 文件定位、流打开、方向和像素安全预检全部在后台完成。只把已通过检查的流交给界面线程。
    private static async Task<PreparedPoster?> PrepareAsync(string path, bool backdrop, CancellationToken ct, bool tile = false)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        ct.ThrowIfCancellationRequested();
        var file = await StorageFile.GetFileFromPathAsync(path).AsTask(ct).ConfigureAwait(false);
        var stream = await file.OpenReadAsync().AsTask(ct).ConfigureAwait(false);
        var transferred = false;
        try
        {
            if (stream.Size == 0 || stream.Size > 32UL * 1024 * 1024) return null;
            var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(ct).ConfigureAwait(false);
            var size = LibraryDetailPosterResolver.DecodeSize(decoder.OrientedPixelWidth, decoder.OrientedPixelHeight, backdrop);
            if (size is not { } dimensions) return null;
            if (!tile) stream.Seek(0);
            transferred = true;
            return new(stream, decoder, dimensions.Width, dimensions.Height);
        }
        finally
        {
            if (!transferred) stream.Dispose();
        }
    }

    // 缓存解码后的缩略图像素。流式 BitmapImage 从视觉树脱离时可能释放像素，重新挂接时又要等待解码。
    internal static async Task<WriteableBitmap?> DecodeTileAsync(string path, int width, CancellationToken ct)
    {
        using var pixels = await ReadTilePixelsAsync(path, width, ct);
        if (pixels is null || ct.IsCancellationRequested ||
            pixels.PixelWidth is < 1 or > 340 || pixels.PixelHeight is < 1 or > 510) return null;
        // 只在界面线程生成最终的 XAML 位图。拷贝在内存中完成，不保留解码器或文件流。
        var bitmap = new WriteableBitmap(pixels.PixelWidth, pixels.PixelHeight);
        pixels.CopyToBuffer(bitmap.PixelBuffer);
        bitmap.Invalidate();
        return bitmap;
    }

    private static async Task<SoftwareBitmap?> ReadTilePixelsAsync(string path, int width, CancellationToken ct)
    {
        using var prepared = await PrepareAsync(path, false, ct, tile: true).ConfigureAwait(false);
        if (prepared is null) return null;
        ct.ThrowIfCancellationRequested();
        var decoder = prepared.Decoder;
        // 缩放先于 EXIF 旋转。按原始方向给出尺寸，使用旋转后的宽度计算显示比例。
        var scale = Math.Min(1.0, Math.Min((double)Math.Clamp(width, 1, 340) / decoder.OrientedPixelWidth,
            510.0 / decoder.OrientedPixelHeight));
        var transform = new BitmapTransform
        {
            // 大图缩成海报时按覆盖面积采样，避免细字和斜线产生锯齿。
            InterpolationMode = BitmapInterpolationMode.Fant,
            ScaledWidth = (uint)Math.Max(1, Math.Round(decoder.PixelWidth * scale)),
            ScaledHeight = (uint)Math.Max(1, Math.Round(decoder.PixelHeight * scale)),
        };
        return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb)
            .AsTask(ct).ConfigureAwait(false);
    }

    /// <summary>WinUI 位图在界面线程异步创建，流在解码完成或取消后释放。</summary>
    public static async Task<BitmapImage?> DecodeAsync(
        string? safePath, bool backdrop, CancellationToken ct, int? maxDecodeWidth = null)
    {
        if (safePath is null || ct.IsCancellationRequested) return null;
        using var prepared = await PrepareAsync(safePath, backdrop, ct);
        if (prepared is null || ct.IsCancellationRequested) return null;
        var (width, height) = (prepared.Width, prepared.Height);
        if (maxDecodeWidth is > 0 && width > maxDecodeWidth.Value)
        {
            height = Math.Max(1, (int)Math.Round((double)height * maxDecodeWidth.Value / width));
            width = maxDecodeWidth.Value;
        }
        var bitmap = new BitmapImage { DecodePixelWidth = width, DecodePixelHeight = height };
        await bitmap.SetSourceAsync(prepared.Stream).AsTask(ct);
        return bitmap;
    }
}
