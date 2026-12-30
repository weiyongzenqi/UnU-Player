using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using Windows.Storage.Pickers;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private sealed record DetailImage(BitmapImage Bitmap, string Path, string? Caption = null);
    private string? _scheduleArtworkRoot;
    private int _episodeArtRequest;
    private bool _episodeArtworkSaving;

    private void ApplyLibraryDetailArtwork(DetailImage? poster, DetailImage? backdrop)
    {
        ReplaceArtwork(LibraryDetailPoster, LibraryPreviousPoster, poster);
        ReplaceArtwork(LibraryDetailBackdrop, LibraryPreviousBackdrop, backdrop);
        LibraryPosterAction.Visibility = poster is null ? Visibility.Collapsed : Visibility.Visible;
        LibraryDetailPosterPlaceholder.Visibility = poster is null ? Visibility.Visible : Visibility.Collapsed;
        LibraryDetailBackdrop.Opacity = ReferenceEquals(backdrop, poster) ? 0.56 : 1;
        LibraryDetailBanner.Visibility = backdrop is null ? Visibility.Collapsed : Visibility.Visible;
        LibraryBackdropAction.Visibility = backdrop is not null && !ReferenceEquals(backdrop, poster)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    // 淡出上一张已解码图，不复制像素。快速切季时只留当前图和上一张。
    private static void ReplaceArtwork(Image current, Image outgoing, DetailImage? next)
    {
        if (ReferenceEquals(current.Source, next?.Bitmap)) return;
        if (outgoing.Tag is Storyboard active) active.Stop();
        outgoing.Tag = null;
        outgoing.Source = next is null ? null : current.Source;
        outgoing.Opacity = current.Opacity;
        current.Source = next?.Bitmap;
        current.Tag = next;
        if (outgoing.Source is null) return;
        try
        {
            var duration = TransitionDuration();
            if (duration > 0)
            {
                var fade = new DoubleAnimation
                {
                    From = outgoing.Opacity,
                    To = 0,
                    Duration = TimeSpan.FromMilliseconds(duration),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                };
                Storyboard.SetTarget(fade, outgoing);
                Storyboard.SetTargetProperty(fade, "Opacity");
                var storyboard = new Storyboard();
                storyboard.Children.Add(fade);
                outgoing.Tag = storyboard;
                storyboard.Completed += (_, _) =>
                {
                    if (!ReferenceEquals(outgoing.Tag, storyboard)) return;
                    outgoing.Source = null;
                    outgoing.Tag = null;
                    storyboard.Stop();
                };
                storyboard.Begin();
                return;
            }
        }
        catch (Exception ex) { AppLog.Warn($"插图过渡失败: {ex.GetType().Name}"); }
        outgoing.Source = null;
        outgoing.Tag = null;
    }

    private void Artwork_Click(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, SchedulePosterAction) || ReferenceEquals(sender, ScheduleBackdropAction))
        {
            var source = ReferenceEquals(sender, SchedulePosterAction) ? ScheduleDetailPoster : ScheduleDetailBackdrop;
            OpenArtworkViewer(source.Tag as string, ScheduleDetailTitle.Text);
        }
        else if (ReferenceEquals(sender, CatalogPosterAction))
            OpenArtworkViewer(MediaServerDetailPoster.Tag as string, MediaServerDetailTitle.Text);
        else
        {
            var image = ReferenceEquals(sender, LibraryPosterAction) ? LibraryDetailPoster : LibraryDetailBackdrop;
            if (image.Tag is DetailImage art) OpenArtworkViewer(art.Path, art.Caption);
        }
    }

    private void LibraryHero_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender)) return;
        var schedule = ReferenceEquals(sender, ScheduleDetailContent);
        var art = schedule ? ScheduleDetailBackdrop : LibraryDetailBackdrop;
        if (art.Source is null) return;
        e.Handled = true;
        if (schedule) OpenArtworkViewer(art.Tag as string, ScheduleDetailTitle.Text);
        else if (art.Tag is DetailImage image) OpenArtworkViewer(image.Path, image.Caption);
    }

    private void EpisodeArt_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (sender is not Button { Tag: LibraryEpisodeItem item } button || args.Handled) return;
        var hasStill = !item.IsLoadingThumbnail && item.ShowThumbnail &&
            item.ThumbnailPath is { Length: > 0 } && item.HasLoadedThumbnail;
        var flyout = new MenuFlyout();
        var view = new MenuFlyoutItem { Text = "查看大图", IsEnabled = hasStill };
        view.Click += async (_, _) => await OpenEpisodeArtworkAsync(item, button, save: false);
        var save = new MenuFlyoutItem { Text = "保存图片…", IsEnabled = hasStill };
        save.Click += async (_, _) => await OpenEpisodeArtworkAsync(item, button, save: true);
        flyout.Items.Add(view);
        flyout.Items.Add(save);
        if (args.TryGetPosition(button, out var point))
            flyout.ShowAt(button, new FlyoutShowOptions { Position = point });
        else
            flyout.ShowAt(button);
        args.Handled = true;
    }

    private async Task OpenEpisodeArtworkAsync(LibraryEpisodeItem item, Button button, bool save)
    {
        if (item.IsLoadingThumbnail) return;
        var schedule = ScheduleDetailOverlay.Visibility == Visibility.Visible;
        var notice = schedule ? ScheduleDetailLocalStatusText : LibraryDetailStatusText;
        if (item.ThumbnailPath is not { Length: > 0 } path || !item.HasLoadedThumbnail)
        {
            notice.Text = "这张集照已不可用，请重新打开详情。";
            return;
        }
        var show = schedule ? _scheduleDetailLocalShow : _activeLibraryShow;
        if (item.ResolveThumbnail is not { } resolve) return;
        var episode = item.Episode;
        if (show is null || show.IsScanPreview) return;
        if (save && _episodeArtworkSaving)
        {
            if (IsEpisodeArtworkLocationCurrent(item, button, path, show, episode, schedule))
                notice.Text = "正在保存上一张集照，请稍候…";
            return;
        }
        var request = ++_episodeArtRequest;
        try
        {
            var verified = await Task.Run(() => resolve(episode, path));
            if (!IsEpisodeArtworkCurrent(item, button, path, show, episode, schedule, request))
                return;
            if (verified is null)
            {
                notice.Text = "这张集照已不可用，请重新打开详情。";
                return;
            }
            if (!save)
            {
                OpenArtworkViewer(verified, item.Heading);
                return;
            }
            await SaveEpisodeArtworkAsync(verified, item.Heading, schedule,
                () => IsEpisodeArtworkLocationCurrent(item, button, path, show, episode, schedule));
        }
        catch (Exception ex) { AppLog.Warn($"检查集照失败: {ex.GetType().Name}"); }
    }

    private bool IsEpisodeArtworkLocationCurrent(LibraryEpisodeItem item, Button button, string path,
        LibraryShowRecord show, LibraryEpisodeRecord episode, bool schedule) =>
        button.IsLoaded && ReferenceEquals(button.Tag, item) && item.ThumbnailPath == path &&
        (schedule ? _scheduleDetailLocalShow == show && _scheduleDetailLocalSeason?.Episodes.Contains(episode) == true
            : _currentPage == "library" && _activeLibraryShow == show && _libraryEpisodeItems.Contains(item));

    private bool IsEpisodeArtworkCurrent(LibraryEpisodeItem item, Button button, string path,
        LibraryShowRecord show, LibraryEpisodeRecord episode, bool schedule, int request) =>
        request == _episodeArtRequest && !ArtworkViewerOpen &&
        IsEpisodeArtworkLocationCurrent(item, button, path, show, episode, schedule);

    private async Task SaveEpisodeArtworkAsync(string validatedPath, string caption, bool schedule, Func<bool> isCurrent)
    {
        if (_episodeArtworkSaving) return;
        _episodeArtworkSaving = true;
        var notice = schedule ? ScheduleDetailLocalStatusText : LibraryDetailStatusText;
        var previousNotice = notice.Text;
        ArtworkOriginal? original = null;
        try
        {
            original = await Task.Run(() => ArtworkOriginal.OpenAsync(validatedPath, default));
            if (_disposed || !isCurrent()) return;
            var picker = new FileSavePicker { SuggestedFileName = ArtworkOriginal.SuggestedName(caption) };
            picker.FileTypeChoices.Add("图片文件", new List<string> { original.Extension });
            WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
            var target = await picker.PickSaveFileAsync();
            if (target is null || _disposed) return;
            if (isCurrent()) notice.Text = "正在保存集照…";
            await Task.Run(() => original.SaveAsync(target));
            if (!_disposed && isCurrent()) notice.Text = "集照已保存";
        }
        catch (OperationCanceledException)
        {
            if (!_disposed && isCurrent()) notice.Text = previousNotice;
        }
        catch (Exception ex)
        {
            if (!_disposed && isCurrent()) notice.Text = "保存集照失败，请检查文件类型，或选择其他目录";
            AppLog.Warn($"保存集照失败: {ex.GetType().Name}");
        }
        finally
        {
            _episodeArtworkSaving = false;
            original?.Dispose();
        }
    }

    // 预览和另存走相同的校验。远程缓存键必须属于该来源、节目和具体集号。
    private static string? ResolveEpisodeArtwork(LibraryShowRecord show, string? root, LibraryEpisodeRecord episode, string path)
    {
        if (show.IsScanPreview || !Path.IsPathFullyQualified(path)) return null;
        if (show.SourceKind is "webdav" or "smb")
        {
            var remote = RemoteLibraryArtwork.Resolve(AppPaths.LibraryPosterCacheDir, path, show.LibraryId,
                show.ShowPath, $"s{episode.SeasonNumber}e{episode.EpisodeNumber}");
            if (remote is not null) return remote;
            return LibraryDetailPosterResolver.ResolveEpisodeStill(
                path, show, episode, AppPaths.DataRoot, AppPaths.LibraryPosterCacheDir);
        }
        if (show.SourceKind != "local" || root is null ||
            Path.GetExtension(path).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png" or ".webp")) return null;
        if (LocalPathUtil.IsWithinRoot(show.ShowPath, path))
        {
            using var local = new LocalMediaSource(root);
            return local.SafeExistingPath(path);
        }
        var options = SettingsStore.Current.Library;
        var generated = EpisodeThumbnailPolicy.BuildCachePath(AppPaths.DataRoot, episode.VideoPath,
            episode.FileSize, options.EpisodeThumbnailPositionMode, options.EpisodeThumbnailPercent,
            options.EpisodeThumbnailSeconds);
        if (string.Equals(generated, path, StringComparison.OrdinalIgnoreCase))
        {
            using var cache = new LocalMediaSource(AppPaths.DataRoot);
            return cache.SafeExistingPath(path);
        }
        return LibraryDetailPosterResolver.ResolveEpisodeStill(
            path, show, episode, AppPaths.DataRoot, AppPaths.LibraryPosterCacheDir);
    }

    private void BindEpisodeRail(ScrollViewer rail, ItemsRepeater list, List<LibraryEpisodeItem> items,
        bool resetPosition = true)
    {
        ++_episodeArtRequest;
        if (resetPosition) rail.ChangeView(0, null, null, true);
        list.Tag = false;
        list.ItemsSource = items;
        if (resetPosition) ApplyPageTransition(list, 0.62);
        _uiQueue.TryEnqueue(() =>
        {
            UpdateRailButtons(rail);
            UpdateRailVisibility(rail);
        });
    }

    private void EpisodeRail_Click(object sender, RoutedEventArgs e)
    {
        var rail = ReferenceEquals(sender, LibraryRailPrevious) || ReferenceEquals(sender, LibraryRailNext)
            ? LibraryRail : ScheduleRail;
        var step = Math.Max(1, Math.Floor(rail.ViewportWidth / 220)) * 220;
        ScrollEpisodes(rail, sender is Button { Tag: "previous" } ? -step : step);
    }

    private void EpisodeRail_Wheel(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not ScrollViewer rail || e.Handled) return;
        var input = e.GetCurrentPoint(rail).Properties;
        if (!input.IsHorizontalMouseWheel)
            e.Handled = ScrollEpisodes(rail, -input.MouseWheelDelta * (220d / 120));
    }

    private static bool ScrollEpisodes(ScrollViewer rail, double delta)
    {
        var target = Math.Clamp(rail.HorizontalOffset + delta, 0, rail.ScrollableWidth);
        return Math.Abs(target - rail.HorizontalOffset) > 0.5 && rail.ChangeView(target, null, null, false);
    }

    private void EpisodeRail_Resized(object sender, SizeChangedEventArgs e)
    {
        var rail = (ScrollViewer)sender;
        UpdateRailButtons(rail);
        UpdateRailVisibility(rail);
    }

    private void DetailVerticalScroll_Changed(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!e.IsIntermediate)
            UpdateRailVisibility(ReferenceEquals(sender, LibraryDetailScroll) ? LibraryRail : ScheduleRail);
    }

    // 横向列表在外层纵向滚出后仍可保留整个末屏。保留几何和偏移，仅挂起图片请求。
    private void UpdateRailVisibility(ScrollViewer rail)
    {
        if (!rail.IsLoaded || rail.ActualHeight <= 0) return;
        var library = ReferenceEquals(rail, LibraryRail);
        var parent = library ? LibraryDetailScroll : ScheduleDetailScroll;
        var list = library ? LibraryEpisodesList : ScheduleDetailLocalEpisodesPanel;
        if (parent.ActualHeight <= 0 || list.ItemsSource is not List<LibraryEpisodeItem> items || items.Count == 0) return;
        var top = rail.TransformToVisual(parent).TransformPoint(default).Y;
        var hidden = top + rail.ActualHeight <= 0 || top >= parent.ActualHeight;
        if (list.Tag is bool before && before == hidden) return;
        list.Tag = hidden;
        foreach (var item in items) item.SuspendThumbnail(hidden);
    }
    private void EpisodeRail_Scrolled(object sender, ScrollViewerViewChangedEventArgs e) => UpdateRailButtons((ScrollViewer)sender);

    private void UpdateRailButtons(ScrollViewer rail)
    {
        var library = ReferenceEquals(rail, LibraryRail);
        var previous = library ? LibraryRailPrevious : ScheduleRailPrevious;
        var next = library ? LibraryRailNext : ScheduleRailNext;
        if (previous is null || next is null) return;
        previous.IsEnabled = rail.HorizontalOffset > 0.5;
        next.IsEnabled = rail.ScrollableWidth - rail.HorizontalOffset > 0.5;
    }
}
