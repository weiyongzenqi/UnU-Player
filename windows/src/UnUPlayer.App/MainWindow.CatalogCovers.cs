using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using UnUPlayer.App.MediaServer;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private readonly Dictionary<MediaEntry, (string? Tag, bool Wide)> _catalogImageTags = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Image, CancellationTokenSource?> _catalogCovers = new();
    private readonly SemaphoreSlim _catalogImageSlots = new(3);
    private static int _pendingCatalogTrims;

    private static bool UsesLandscapeImage(MediaServerItem item) =>
        item.Kind is MediaServerItemKind.Episode or MediaServerItemKind.Video or MediaServerItemKind.Folder;

    private void CatalogCover_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image image && _catalogCovers.TryAdd(image, null)) StartCatalogCover(image);
    }

    private void CatalogCover_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is Image image && _catalogCovers.ContainsKey(image)) StartCatalogCover(image);
    }

    private void CatalogCover_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Image image) return;
        StopCatalogCover(image);
        _catalogCovers.Remove(image);
    }

    private void StopCatalogCover(Image image)
    {
        if (!_catalogCovers.TryGetValue(image, out var request)) return;
        _catalogCovers[image] = null;
        image.Source = null;
        try { request?.Cancel(); }
        catch (ObjectDisposedException) { }
        catch (AggregateException ex)
        {
            AppLog.Warn($"取消媒体库缩略图时有 {ex.InnerExceptions.Count} 个回调失败");
        }
    }

    private void SuspendCatalogCovers()
    {
        foreach (var image in _catalogCovers.Keys.ToArray()) StopCatalogCover(image);
    }

    private void ResumeCatalogCovers()
    {
        if (!CanBrowseSources || _activeCatalog is null) return;
        foreach (var image in _catalogCovers.Keys.ToArray())
            if (image.Source is null && _catalogCovers[image] is null) StartCatalogCover(image);
    }

    private async void StartCatalogCover(Image image)
    {
        StopCatalogCover(image);
        if (image.DataContext is not MediaEntry entry || !_catalogImageTags.TryGetValue(entry, out var photo)) return;
        // 所有条目等高，虚拟化容器复用时不改变滚动范围。
        image.Width = photo.Wide ? 112 : 42;
        if (!CanBrowseSources || _activeCatalog is not { } catalog || string.IsNullOrWhiteSpace(photo.Tag)) return;
        using var request = new CancellationTokenSource();
        _catalogCovers[image] = request;
        var token = request.Token;
        try
        {
            // 快速滚过的容器不用下载。详情不排在缩略图请求之后。
            await Task.Delay(55, token);
            await _catalogImageSlots.WaitAsync(token);
            try
            {
                var bitmap = await ReadCatalogImageAsync(catalog, entry.Path, photo.Tag, photo.Wide, true, token);
                if (!token.IsCancellationRequested && CanBrowseSources && ReferenceEquals(catalog, _activeCatalog) &&
                    ReferenceEquals(entry, image.DataContext)) image.Source = bitmap?.Bitmap;
            }
            finally
            {
                _catalogImageSlots.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppLog.Warn($"读取媒体库缩略图失败：{ex.GetType().Name}");
        }
        finally
        {
            if (_catalogCovers.TryGetValue(image, out var current) && ReferenceEquals(current, request))
                _catalogCovers[image] = null;
        }
    }

    private void CatalogDetailBody_SizeChanged(object sender, SizeChangedEventArgs e) =>
        LayoutCatalogDetail(e.NewSize.Width);

    private void LayoutCatalogDetail(double width)
    {
        if (_mediaServerDetailItem is not { } item) return;
        var wide = UsesLandscapeImage(item);
        var hasImage = !string.IsNullOrWhiteSpace(item.PrimaryImageTag);
        var stacked = width < (wide ? 590 : 480);
        CatalogDetailArtwork.Visibility = hasImage ? Visibility.Visible : Visibility.Collapsed;
        CatalogDetailArtwork.Width = wide ? 288 : 168;
        CatalogDetailArtwork.Height = wide ? 162 : 252;
        MediaServerDetailPosterPlaceholder.Text = wide ? "暂无集照" : "暂无海报";
        Grid.SetColumnSpan(CatalogDetailArtwork, stacked ? 2 : 1);
        Grid.SetColumn(CatalogDetailCopy, stacked || !hasImage ? 0 : 1);
        Grid.SetColumnSpan(CatalogDetailCopy, stacked || !hasImage ? 2 : 1);
        Grid.SetRow(CatalogDetailCopy, stacked && hasImage ? 1 : 0);
    }

    private async Task LoadCatalogDetailCoverAsync(
        MediaCatalogSource catalog, MediaServerItem item, int generation, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(item.PrimaryImageTag)) return;
        try
        {
            var bitmap = await ReadCatalogImageAsync(catalog, item.Id, item.PrimaryImageTag, UsesLandscapeImage(item), false, token);
            if (bitmap is null || !IsMediaServerDetailCurrent(catalog, item, generation)) return;
            MediaServerDetailPoster.Source = bitmap.Bitmap;
            MediaServerDetailPoster.Tag = bitmap.Path;
            CatalogPosterAction.Visibility = Visibility.Visible;
            MediaServerDetailPosterPlaceholder.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppLog.Warn($"加载媒体服务器详情图片失败：{ex.GetType().Name}");
        }
    }

    private static async Task<DetailImage?> ReadCatalogImageAsync(
        MediaCatalogSource catalog, string id, string tag, bool wide, bool thumbnail, CancellationToken token)
    {
        // 列表和详情共用带来源、尺寸、图片版本的缓存键。只缩小列表解码尺寸。
        var reference = catalog.ImageReference(id, imageTag: tag, maxWidth: wide ? 640 : 320, maxHeight: wide ? 360 : 480);
        var path = MediaServerImageCache.PathForCacheKey(AppPaths.CacheDir, reference.CacheKey);
        using var gate = await MediaServerImageCache.AcquireKeyAsync(reference.CacheKey, token);
        var ready = await Task.Run(async () =>
        {
            if (File.Exists(path))
            {
                MediaServerImageCache.Touch(path);
                return true;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!await catalog.DownloadImageAsync(reference, path, ct: token).ConfigureAwait(false)) return false;
            if (Interlocked.Increment(ref _pendingCatalogTrims) == 1) _ = TrimCatalogCacheAsync();
            return true;
        }, token);
        if (!ready) return null;
        try
        {
            var bitmap = await LibraryWallPosters.DecodeAsync(path, wide && !thumbnail, token,
                thumbnail ? (wide ? 224 : 84) : null);
            if (bitmap is not null) return new DetailImage(bitmap, path);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            await Task.Run(() => MediaServerImageCache.TryDelete(path), token);
            throw;
        }
        // 服务器错误页或损坏图像不能永久命中缓存，取消时则保留下载完成的文件。
        await Task.Run(() => MediaServerImageCache.TryDelete(path), token);
        return null;
    }

    private static async Task TrimCatalogCacheAsync()
    {
        // 成批下载后合并目录扫描，扫描过程中新增的文件在下一轮处理。
        int pending;
        do
        {
            await Task.Delay(100).ConfigureAwait(false);
            pending = Volatile.Read(ref _pendingCatalogTrims);
            try { MediaServerImageCache.EnforceLimits(AppPaths.CacheDir); }
            catch (Exception ex) { AppLog.Warn($"整理媒体图片缓存失败：{ex.GetType().Name}"); }
        }
        while (Interlocked.Add(ref _pendingCatalogTrims, -pending) > 0);
    }

    private async Task ExerciseCatalogTemplateAsync()
    {
        // 用无服务器、无凭据的内存条目走真实容器与详情，避免冒烟测试触发联网。
        try
        {
            SourcesListView.Visibility = BrowserEntriesList.Visibility = Visibility.Collapsed;
            SourceBrowserView.Visibility = CatalogEntriesList.Visibility = CatalogSearchTools.Visibility = Visibility.Visible;
            for (var index = 0; index < 200; index++)
            {
                var entry = new MediaEntry($"第 {index + 1} 话", $"episode-{index}", false) { KindLabelOverride = "剧集" };
                _catalogImageTags[entry] = (null, true);
                _mediaServerLoadedEntries.Add(entry);
            }
            CatalogEntriesList.ItemsSource = _mediaServerLoadedEntries;
            SourceBrowserView.UpdateLayout();
            for (var i = 0; i < 60 && _catalogCovers.Count == 0; i++) await Task.Delay(25);
            _mediaServerLoadedEntries.Add(new MediaEntry("下一页", "episode-200", false));
            if (_catalogCovers.Count is 0 or >= 200 || CatalogEntriesList.Items.Count != 201 ||
                CatalogEntriesList.ContainerFromIndex(0) is null)
                throw new InvalidOperationException("媒体库缩略图容器虚拟化或追加分页失败。");
            _mediaServerDetailItem = new MediaServerItem("episode-1", "测试剧集", MediaServerItemKind.Episode,
                false, "Video", null, null, null, null, "测试系列", 1, 1, "sample", null);
            ApplyMediaServerDetail(MediaServerDetailPresenter.Present(_mediaServerDetailItem, null, null));
            MediaServerDetailOverlay.Visibility = Visibility.Visible;
            LayoutCatalogDetail(CatalogDetailBody.ActualWidth);
            MediaServerDetailOverlay.UpdateLayout();
            await Task.Delay(80);
            if (CatalogDetailArtwork.ActualHeight <= 0 || CatalogDetailArtwork.ActualWidth <= CatalogDetailArtwork.ActualHeight)
                throw new InvalidOperationException("媒体服务器剧集详情横图布局失败。");
            AppLog.Info($"媒体库列表、追加分页与剧集详情验证完成，已实例化 {_catalogCovers.Count} 个图片控件");
        }
        finally
        {
            CloseActiveSource();
        }
    }
}
