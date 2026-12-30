using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using UnUPlayer.App.Schedule;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private static (LibraryShowRecord? Show, string? Root) ReadDetailShow(string showId)
    {
        var record = SourcesStore.GetLibraryShow(showId);
        if (record is { SourceKind: "webdav" or "smb" })
            record = RemoteLibraryArtwork.FilterThumbnailReferences(record, AppPaths.LibraryPosterCacheDir);
        var source = record is { SourceKind: "local" } ? SourcesStore.GetSource(record.LibraryId) : null;
        return (record, source?.Kind == MediaSourceKind.Local ? source.Address : null);
    }

    private void ShowDetailPoster(ImageSource poster, string? path)
    {
        // 库内横幅优先，缺图时才让封面兼作背景。
        if (ScheduleDetailBackdrop.Source is null || ReferenceEquals(ScheduleDetailBackdrop.Source, ScheduleDetailPoster.Source))
        {
            ScheduleDetailBackdrop.Source = poster;
            ScheduleDetailBackdrop.Tag = path;
        }
        ScheduleDetailPoster.Source = poster;
        ScheduleDetailPoster.Tag = path;
        SchedulePosterAction.Visibility = Visibility.Visible;
        ScheduleDetailPosterPlaceholder.Visibility = Visibility.Collapsed;
    }

    private void ScheduleDetailScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 由视口而非内容决定横幅高度，避免图片载入、简介展开反过来触发布局振荡。
        var (width, height) = (e.NewSize.Width, e.NewSize.Height);
        if (width <= 0 || height <= 0) return;
        var compact = height < 510 || width < 580;
        var cover = Math.Clamp(Math.Round(height * 0.185), 72, width < 580 ? 98 : 144);
        ScheduleDetailPosterFrame.Visibility = width < 390 ? Visibility.Collapsed : Visibility.Visible;
        ScheduleDetailPosterFrame.Width = cover;
        ScheduleDetailPosterFrame.Height = cover * 1.5;
        ScheduleDetailContent.Margin = compact ? new Thickness(16, 14, 18, 8) : new Thickness(22, 22, 24, 12);
        ScheduleDetailContent.ColumnSpacing = compact ? 14 : 22;
        ScheduleDetailSections.Margin = compact ? new Thickness(16, 0, 16, 14) : new Thickness(22, 0, 22, 22);
        ScheduleDetailSections.Spacing = compact ? 7 : 10;
        ScheduleDetailTitle.FontSize = compact ? 21 : 26;
    }

    private static void ResetDetailSummary(TextBlock text, Button action, string value)
    {
        text.MaxLines = 3;
        text.Text = value;
        text.Visibility = string.IsNullOrWhiteSpace(value) ? Visibility.Collapsed : Visibility.Visible;
        action.Content = "展开简介";
        action.Visibility = text.IsTextTrimmed && text.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DetailSummary_Trimmed(TextBlock sender, IsTextTrimmedChangedEventArgs args)
    {
        var toggle = ReferenceEquals(sender, ScheduleDetailSummary) ? ScheduleSummaryToggle : LibrarySummaryToggle;
        if (toggle is not null && sender.MaxLines > 0)
            toggle.Visibility = sender.IsTextTrimmed ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DetailSummary_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button action) return;
        var text = ReferenceEquals(action, ScheduleSummaryToggle) ? ScheduleDetailSummary : LibraryDetailOverview;
        var expand = text.MaxLines > 0;
        text.MaxLines = expand ? 0 : 3;
        action.Content = expand ? "收起简介" : "展开简介";
    }

    private void DetailEpisode_Clearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is FrameworkElement { Tag: LibraryEpisodeItem item }) item.ReleaseThumbnail();
        else if (args.Element is FrameworkElement { Tag: DetailEpisodeSummary summary }) summary.ReleaseThumbnail();
    }

    private async Task ExerciseScheduleDetailsAsync()
    {
        if (!AppPaths.Options.SmokePackage || SettingsStore.Current.Library.RecognizeAnime)
            throw new InvalidOperationException("详情样本仅供离线包验证使用。");
        var oldView = _scheduleView;
        var oldWatches = _scheduleWatches;
        var oldResults = _scheduleSearchResults;
        try
        {
            // 搜索预览先显示，详情打开后本地观看状态才返回，不应要求用户重新打开。
            var preview = _scheduleEntries[0] with { Status = ScheduleStatus.None };
            _scheduleView = "search";
            _scheduleSearchResults = [preview];
            _scheduleWatches = [];
            OpenScheduleDetail(preview);
            var cancelMark = _scheduleDetailStatusButtons[ScheduleStatus.None];
            if (cancelMark.Visibility != Visibility.Collapsed) throw new InvalidOperationException("未标记的预览不应允许取消标记。");
            _scheduleWatches = [new ScheduleWatch(preview.SubjectId, preview.Title, preview.Weekday, null, null,
                1, ScheduleStatus.Watching, 1)];
            RefreshScheduleSearchSnapshot();
            if (_scheduleSearchResults[0].Status != ScheduleStatus.Watching ||
                _scheduleDetailEntry?.Status != ScheduleStatus.Watching || cancelMark.Visibility != Visibility.Visible)
                throw new InvalidOperationException("搜索预览和已打开的详情未同步观看状态。");
            if (ScheduleDetailOverlay.Visibility != Visibility.Visible || ScheduleDetailPoster.Source is null)
                throw new InvalidOperationException("详情未立即复用时间表封面。");
            Artwork_Click(SchedulePosterAction, new RoutedEventArgs());
            SuppressScheduleBackgroundControls();
            await VerifyArtworkViewerAsync();
            var sample = new LibraryEpisodeRecord("ep1", "s1", 1, 1, "样本.mkv", "样本.mkv",
                null, null, 10, "夜航", null, null, null, null, 24);
            if (_navButtons.Values.Any(button => button.IsEnabled) || _topNavButtons.Any(pair => pair.Item2.IsEnabled))
                throw new InvalidOperationException("详情展示时仍有可用的背景导航入口。");
            var items = Enumerable.Range(1, 120).Select(number =>
            {
                var item = new LibraryEpisodeItem
                {
                    Episode = sample with { Id = $"ep{number}", EpisodeNumber = number },
                    ResolveThumbnail = static (_, path) => path,
                };
                item.SetInitialThumbnailPath(_schedulePosterPaths[1]);
                return item;
            }).ToList();
            ScheduleDetailLocalPanel.Visibility = Visibility.Visible;
            ScheduleDetailLocalStatusText.Text = "共 120 集";
            BindEpisodeRail(ScheduleRail, ScheduleDetailLocalEpisodesPanel, items);
            var episodes = Enumerable.Range(1, 300).Select(i =>
                new BangumiScrapeEpisode(i, i, i, $"夜航 · {i}", "2026-01-01", "离线样本")).ToList();
            ApplyScheduleDetailEpisodes(episodes, failed: false);
            try
            {
                BindCommunityEpisodes(CommunityEpisodeChoice.ForSchedule(episodes));
                if (GetSelectedLibraryEpisode()?.Mapping.Episode?.EpisodeId != 1)
                    throw new InvalidOperationException("时间表单集评论首集未绑定。");
                LibraryCommunityEpisodeCombo.SelectedIndex = episodes.Count - 1;
                if (GetSelectedLibraryEpisode()?.Mapping.Episode?.EpisodeId != episodes.Count)
                    throw new InvalidOperationException("时间表单集评论未切到末集。");
            }
            finally
            {
                ResetLibraryEpisodeTabState();
            }
            if (GetSelectedLibraryEpisode() is not null || LibraryCommunityEpisodeCombo.ItemsSource is not null)
                throw new InvalidOperationException("关闭后仍持有评论选集数据。");
            AppLog.Info("时间表单集评论选择首末集与释放验证完成");
            if (AppPaths.Options.SmokeMs > 6000)
            {
                ResetDetailSummary(ScheduleDetailSummary, ScheduleSummaryToggle,
                    "入夜后，观测站收到一封来自海上的信。年轻的领航员带着一张没有标记的星图，开始寻找失去联络的夜航船。");
                await Task.Delay(Math.Min(AppPaths.Options.SmokeMs, 30000));
            }
            await Task.Delay(150);
            var loaded = items.Count(item => item.HasLoadedThumbnail);
            if (loaded == 0 || loaded >= items.Count)
                throw new InvalidOperationException($"本地剧集首屏集照绑定异常，持有 {loaded} 张。");
            await VerifyEpisodeRailAsync(ScheduleRail, ScheduleDetailLocalEpisodesPanel, items.Count);
            ScheduleDetailScroll.ChangeView(null, ScheduleDetailScroll.ScrollableHeight, null, true);
            var deadline = Environment.TickCount64 + 3500;
            while (ScheduleDetailEpisodesPanel.TryGetElement(299) is null || items.Count(item => item.HasLoadedThumbnail) > 1)
            {
                if (Environment.TickCount64 >= deadline) throw new TimeoutException("无法滚动到最后一集。");
                await Task.Delay(50);
                ScheduleDetailScroll.ChangeView(null, ScheduleDetailScroll.ScrollableHeight, null, true);
            }
            var held = items.Count(item => item.HasLoadedThumbnail);
            // StackLayout 可保留一个测量项，校验回收数量，不假定该项的索引。
            if (held >= loaded || held > 1)
                throw new InvalidOperationException($"滚出视口后未回收集照，首屏 {loaded}，末尾 {held}。");
            AppLog.Info($"本地 120 集，首屏持有 {loaded} 张集照，滚入放送列表末尾持有 {held} 张");
            var count = VisualTreeHelper.GetChildrenCount(ScheduleDetailEpisodesPanel);
            if (count >= 100) throw new InvalidOperationException($"详情列表未虚拟化，已创建 {count} 个控件。");
            AppLog.Info($"时间表详情封面复用与末集滚动验证完成，300 集已创建 {count} 个控件");
        }
        finally
        {
            CloseScheduleDetail(restoreFocus: false);
            _scheduleView = oldView;
            _scheduleWatches = oldWatches;
            _scheduleSearchResults = oldResults;
        }
    }
}
