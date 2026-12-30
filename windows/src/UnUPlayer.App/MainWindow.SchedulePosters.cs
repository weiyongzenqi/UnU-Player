using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using UnUPlayer.App.Library;
using UnUPlayer.App.Schedule;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    // 图片路径随当前列表保留，只有可见容器和有界回看缓存持有位图。
    private readonly Dictionary<long, string> _schedulePosterPaths = [];
    private readonly Dictionary<long, Image> _schedulePosterImages = [];
    private readonly SchedulePosterFrames<WriteableBitmap> _scheduleFrames = new();
    private readonly SemaphoreSlim _scheduleDecodeSlots = new(3);
    private readonly Dictionary<Image, TileDecode> _scheduleDecodes = [];
    private readonly Dictionary<string, TileDecode> _schedulePendingDecodes = new(StringComparer.OrdinalIgnoreCase);

    private sealed class TileDecode(string path)
    {
        internal string Path { get; } = path;
        internal CancellationTokenSource Source { get; } = new();
        internal HashSet<Image> Targets { get; } = [];
    }

    // 同一路径只解码一次。预取区与视口重叠、同一条目更换容器时不重复排队。
    private void TrySetSchedulePoster(Image image, string path)
    {
        if (!IsSchedulePageActive() || image.Tag as string == path && image.Source is not null) return;
        if (_scheduleDecodes.TryGetValue(image, out var current) && current.Path == path) return;
        CancelTileDecode(image);
        if (_scheduleFrames.Find(path) is { } cached)
        {
            image.Source = cached;
            image.Tag = path;
            return;
        }

        var start = !_schedulePendingDecodes.TryGetValue(path, out var pending);
        pending ??= new TileDecode(path);
        pending.Targets.Add(image);
        _scheduleDecodes[image] = pending;
        if (!start) return;
        _schedulePendingDecodes.Add(path, pending);
        // 回收时会同步触发布局、可见性和绑定事件。让输入先行，跳过这一轮滚动中已经移出的容器。
        if (!_uiQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (pending.Source.IsCancellationRequested) pending.Source.Dispose();
                else _ = DecodeTileAsync(pending);
            }))
            _ = DecodeTileAsync(pending);
    }

    private void CancelTileDecode(Image image)
    {
        if (!_scheduleDecodes.Remove(image, out var pending)) return;
        pending.Targets.Remove(image);
        if (pending.Targets.Count != 0) return;
        _schedulePendingDecodes.Remove(pending.Path);
        pending.Source.Cancel();
    }

    private async Task DecodeTileAsync(TileDecode pending)
    {
        var token = pending.Source.Token;
        var path = pending.Path;
        try
        {
            await _scheduleDecodeSlots.WaitAsync(token);
            try
            {
                var width = LibraryWallPosters.TileDecodeWidth(
                    (SchedulePosterGrid.ItemsPanelRoot as ItemsWrapGrid)?.ItemWidth ?? 190,
                    SchedulePosterGrid.XamlRoot?.RasterizationScale ?? 1);
                var bitmap = await LibraryWallPosters.DecodeTileAsync(path, width, token);
                if (bitmap is null || token.IsCancellationRequested || !IsSchedulePageActive() ||
                    !_schedulePendingDecodes.TryGetValue(path, out var active) || active != pending) return;
                _scheduleFrames.Remember(path, bitmap, bitmap.PixelWidth, bitmap.PixelHeight);
                foreach (var image in pending.Targets.ToArray())
                {
                    if (!_scheduleDecodes.TryGetValue(image, out var request) || request != pending) continue;
                    image.Source = bitmap;
                    image.Tag = path;
                }
            }
            finally { _scheduleDecodeSlots.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { AppLog.Warn($"时间表海报解码失败: {ex.GetType().Name}"); }
        finally
        {
            if (_schedulePendingDecodes.TryGetValue(path, out var active) && active == pending)
                _schedulePendingDecodes.Remove(path);
            foreach (var image in pending.Targets)
                if (_scheduleDecodes.TryGetValue(image, out var request) && request == pending)
                    _scheduleDecodes.Remove(image);
            pending.Source.Dispose();
        }
    }

    private void ScheduleToolbar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < 560;
        ScheduleSearchBox.PlaceholderText = !narrow && e.NewSize.Width < 680 ? "搜索" : "搜索番剧或条目 ID";
        Grid.SetColumnSpan(ScheduleSections, narrow ? 2 : 1);
        Grid.SetRow(ScheduleSearchRow, narrow ? 1 : 0);
        Grid.SetColumn(ScheduleSearchRow, narrow ? 0 : 1);
        Grid.SetColumnSpan(ScheduleSearchRow, narrow ? 2 : 1);
        ScheduleToolbar.RowSpacing = narrow ? 6 : 0;

        var stackDates = e.NewSize.Width < 390;
        Grid.SetColumnSpan(ScheduleWeekdayPanel, stackDates ? 2 : 1);
        Grid.SetRow(ScheduleQuarterBar, stackDates ? 1 : 0);
        Grid.SetColumn(ScheduleQuarterBar, stackDates ? 0 : 1);
        Grid.SetColumnSpan(ScheduleQuarterBar, stackDates ? 2 : 1);
        ScheduleCalendar.RowSpacing = stackDates ? 6 : 0;
    }

    private void StyleScheduleTab(Button button, bool selected)
    {
        button.Background = new SolidColorBrush(selected
            ? ThemePresets.Blend(_themeSurface3Color, _accentColor, 0.24)
            : Colors.Transparent);
        button.BorderBrush = new SolidColorBrush(selected ? _accentColor : Colors.Transparent);
        button.BorderThickness = new Thickness(0, 0, 0, 2);
        button.Foreground = new SolidColorBrush(selected ? _textColor : _themeDimColor);
        button.FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        AutomationProperties.SetItemStatus(button, selected ? "已选中" : "未选中");
    }

    private void SchedulePosterGrid_Loaded(object sender, RoutedEventArgs e) => ResizeScheduleTiles();
    private void SchedulePosterGrid_SizeChanged(object sender, SizeChangedEventArgs e) => ResizeScheduleTiles();

    private void ResizeScheduleTiles()
    {
        if (SchedulePosterGrid.ItemsPanelRoot is not ItemsWrapGrid panel || SchedulePosterGrid.ActualWidth < 48) return;
        var size = SchedulePosterLayout.Measure(SchedulePosterGrid.ActualWidth, SettingsStore.Current.Theme.Density);
        if (panel.ItemWidth != size.Width) panel.ItemWidth = size.Width;
        if (panel.ItemHeight != size.Height) panel.ItemHeight = size.Height;
    }

    private void ScheduleTile_Loaded(object sender, RoutedEventArgs e) => BindScheduleTile((Grid)sender);

    private void ScheduleTile_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is Grid { IsLoaded: true } tile) BindScheduleTile(tile);
    }

    private void ScheduleTile_Unloaded(object sender, RoutedEventArgs e) => ReleaseScheduleTile((Grid)sender);

    private readonly Dictionary<long, ScheduleEntry> _scheduleCardEntries = [];
    private readonly Dictionary<long, ScheduleTileBinding> _scheduleTileBindings = [];

    // 卸载后模板名称作用域可能已经拆除。只引用当前视口已实现的控件。
    private sealed class ScheduleTileBinding(
        long id, Grid card, Image poster, Button badge, TextBlock title, TextBlock time, Border library,
        TextBlock libraryLabel, FontIcon badgeIcon, ToolTip detailsTip, ToolTip badgeTip)
    {
        internal long Id { get; set; } = id;
        internal Grid Card { get; } = card;
        internal Image Poster { get; } = poster;
        internal Button Badge { get; } = badge;
        internal TextBlock Title { get; } = title;
        internal TextBlock Time { get; } = time;
        internal Border Library { get; } = library;
        internal TextBlock LibraryLabel { get; } = libraryLabel;
        internal FontIcon BadgeIcon { get; } = badgeIcon;
        internal ToolTip DetailsTip { get; } = detailsTip;
        internal ToolTip BadgeTip { get; } = badgeTip;
        internal Control? Container { get; set; }
    }

    private void ReleaseScheduleTile(Grid tile, string? nextPath = null, bool keepPoster = false)
    {
        if (tile.Tag is not ScheduleTileBinding binding) return;
        tile.Tag = null;
        var id = binding.Id;
        var image = binding.Poster;
        // 条目换位时可能继续使用同一张封面。只保留与下一次绑定精确对应的像素和解码任务。
        if (nextPath is null || !_scheduleDecodes.TryGetValue(image, out var pending) || pending.Path != nextPath)
            CancelTileDecode(image);
        if (!keepPoster && (nextPath is null || image.Tag as string != nextPath))
        {
            image.Source = null;
            image.Tag = null;
        }
        // 回收旧容器时，新查询可能已为同一条目建立了替代容器。
        if (!_schedulePosterImages.TryGetValue(id, out var active) || !ReferenceEquals(active, image)) return;
        _schedulePosterLoader?.SetVisible(id, false);
        _schedulePosterImages.Remove(id);
        _scheduleTileBindings.Remove(id);
        _scheduleDetailButtons.Remove(id);
        _scheduleSubscribeButtons.Remove(id);
    }

    private void BindScheduleTile(Grid tile)
    {
        var previous = tile.Tag as ScheduleTileBinding;
        if (tile.DataContext is not ScheduleEntry item ||
            !_scheduleCardEntries.TryGetValue(item.SubjectId, out var entry))
        {
            ReleaseScheduleTile(tile);
            return;
        }
        var id = entry.SubjectId;
        if (previous?.Id == id && _scheduleTileBindings.TryGetValue(id, out var existing) &&
            ReferenceEquals(existing, previous))
        {
            if (previous.Container is null && FindScheduleItemContainer(tile) is { } container)
            {
                previous.Container = container;
                _scheduleDetailButtons[id] = container;
                RefreshScheduleTile(previous, entry);
            }
            return;
        }
        _schedulePosterPaths.TryGetValue(id, out var path);
        // 新条目已有回看位图时直接换图，避免先清空再赋值造成两次图像布局失效；非激活页不能保留旧图。
        ReleaseScheduleTile(tile, path, keepPoster: IsSchedulePageActive() && path is not null && _scheduleFrames.Find(path) is not null);
        ScheduleTileBinding binding;
        if (previous is not null)
        {
            previous.Id = id;
            binding = previous;
        }
        else
        {
            if (tile.FindName("TileStatus") is not Button badge ||
                tile.FindName("TileImage") is not Image image ||
                tile.FindName("TileTitle") is not TextBlock title ||
                tile.FindName("TileTime") is not TextBlock time ||
                tile.FindName("TileLibrary") is not Border library ||
                tile.FindName("TileLibraryLabel") is not TextBlock libraryLabel) return;
            // 工具提示首次绑定后复用，滚动回收只更新既有 ToolTip 内容，不反复重设 ToolTipService。
            var detailTip = new ToolTip();
            ToolTipService.SetToolTip(tile, detailTip);
            var badgeTip = new ToolTip();
            ToolTipService.SetToolTip(badge, badgeTip);
            binding = new(id, tile, image, badge, title, time, library, libraryLabel,
                new FontIcon { Glyph = "\uE710", FontSize = 13 }, detailTip, badgeTip);
        }
        tile.Tag = binding;
        binding.Container ??= FindScheduleItemContainer(tile);
        _scheduleTileBindings[id] = binding;
        _schedulePosterImages[id] = binding.Poster;
        _schedulePosterLoader?.SetVisible(id, true);
        if (binding.Container is not null) _scheduleDetailButtons[id] = binding.Container;
        _scheduleSubscribeButtons[id] = binding.Badge;
        RefreshScheduleTile(binding, entry);
        if (path is not null) TrySetSchedulePoster(binding.Poster, path);
    }

    private void RefreshScheduleTile(ScheduleTileBinding binding, ScheduleEntry entry)
    {
        binding.Title.Text = entry.Title;
        var time = entry.BroadcastLabel;
        binding.Time.Text = time ?? string.Empty;
        binding.Time.Visibility = time is null ? Visibility.Collapsed : Visibility.Visible;
        var detailName = time is null ? $"查看《{entry.Title}》详情" :
            $"查看《{entry.Title}》详情，当地时间 {time} 放送";
        AutomationProperties.SetName(binding.Container ?? (DependencyObject)binding.Card, detailName);
        var detailTip = $"{entry.Title}\n{BuildScheduleMetaLine(entry)}";
        if (binding.DetailsTip.Content as string != detailTip) binding.DetailsTip.Content = detailTip;
        binding.Library.Visibility = entry.LibraryMatch is null ? Visibility.Collapsed : Visibility.Visible;
        if (entry.LibraryMatch is { } match)
            binding.LibraryLabel.Text = match.Confirmed ? "本地库" : "候选";
        StyleScheduleBadge(binding, entry);
        binding.Badge.IsEnabled = !_scheduleStatusBusy.Contains(entry.SubjectId);
    }

    private static readonly Windows.UI.Color ScheduleBadgeDark = ThemePresets.ParseColor("#101522");
    private SolidColorBrush? _scheduleBadgeWhiteBrush;
    private readonly Dictionary<ScheduleStatus, SolidColorBrush> _scheduleBadgeBrushes = [];

    private void RefreshScheduleBadgeBrushes()
    {
        // 原地更新颜色，使非激活时间表页上已实现卡片的共享画刷也随主题同步变化。
        _scheduleBadgeWhiteBrush ??= new SolidColorBrush(Colors.White);
        _scheduleBadgeWhiteBrush.Color = Colors.White;
        foreach (var status in new[] { ScheduleStatus.None, ScheduleStatus.Want, ScheduleStatus.Watching, ScheduleStatus.Dropped })
        {
            var color = status == ScheduleStatus.None
                ? ThemePresets.WithAlpha("#0A1120", 0xC0)
                : ThemePresets.Blend(ScheduleBadgeDark, _accentColor, status == ScheduleStatus.Watching ? 0.58 : 0.42);
            if (_scheduleBadgeBrushes.TryGetValue(status, out var brush))
                brush.Color = color;
            else
                _scheduleBadgeBrushes[status] = new SolidColorBrush(color);
        }
    }

    private void StyleScheduleBadge(ScheduleTileBinding binding, ScheduleEntry entry)
    {
        StyleScheduleBadgeCore(binding.Badge, entry, binding.BadgeIcon);
        var tip = SettingsStore.Current.Library.RecognizeAnime ? "标记或添加订阅" : "更改标记";
        if (binding.BadgeTip.Content as string != tip) binding.BadgeTip.Content = tip;
    }

    private void StyleScheduleBadgeCore(Button button, ScheduleEntry entry, FontIcon? icon)
    {
        button.Tag = entry;
        var marked = entry.Status != ScheduleStatus.None;
        var label = marked ? ScheduleStatuses.Label(entry.Status) : "标记";
        if (marked)
        {
            if (button.Content as string != label) button.Content = label;
        }
        else if (button.Content is not FontIcon) button.Content = icon ?? new FontIcon { Glyph = "\uE710", FontSize = 13 };
        var white = _scheduleBadgeWhiteBrush ??= new SolidColorBrush(Colors.White);
        if (!ReferenceEquals(button.Foreground, white)) button.Foreground = white;
        if (_scheduleBadgeBrushes.TryGetValue(entry.Status, out var background) &&
            !ReferenceEquals(button.Background, background))
            button.Background = background;
        AutomationProperties.SetName(button, $"《{entry.Title}》{label}，更多操作");
    }

    private void SchedulePosterGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not ScheduleEntry entry) return;
        OpenScheduleDetail(FindScheduleEntry(entry.SubjectId) ?? entry);
    }

    private void SchedulePosterGrid_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (sender is not GridView list) return;
        // 标记按钮自带 Enter/Space 激活，不能把卡片详情热键抢走。
        if (e.OriginalSource is DependencyObject source && IsInsideButton(source, list)) return;
        if (ListKeyboardActivation.TryGetActivatedItem(list, e, out var item) && item is ScheduleEntry entry)
            OpenScheduleDetail(FindScheduleEntry(entry.SubjectId) ?? entry);
    }

    private static bool IsInsideButton(DependencyObject source, DependencyObject stopAt)
    {
        for (var node = source; node is not null && !ReferenceEquals(node, stopAt);
             node = VisualTreeHelper.GetParent(node))
            if (node is Button) return true;
        return false;
    }

    private static Control? FindScheduleItemContainer(DependencyObject tile)
    {
        for (var parent = VisualTreeHelper.GetParent(tile); parent is not null;
             parent = VisualTreeHelper.GetParent(parent))
            if (parent is GridViewItem container) return container;
        return null;
    }

    private void ScheduleTileStatus_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ScheduleEntry item } button) return;
        var entry = FindScheduleEntry(item.SubjectId) ?? item;
        var menu = new MenuFlyout();
        foreach (var status in new[] { ScheduleStatus.Want, ScheduleStatus.Watching, ScheduleStatus.Dropped, ScheduleStatus.None })
        {
            if (status == ScheduleStatus.None && entry.Status == ScheduleStatus.None) continue;
            var action = new MenuFlyoutItem
            {
                Text = status == ScheduleStatus.None ? "取消标记" : ScheduleStatuses.Label(status),
                IsEnabled = entry.Status != status,
            };
            if (entry.Status == status) action.Icon = new FontIcon { Glyph = "\uE73E" };
            action.Click += async (_, _) => await SetScheduleStatusAsync(FindScheduleEntry(entry.SubjectId) ?? entry, status);
            menu.Items.Add(action);
        }
        if (SettingsStore.Current.Library.RecognizeAnime)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var subscribe = new MenuFlyoutItem { Text = "添加 Ani-RSS 订阅" };
            subscribe.Click += (_, _) =>
            {
                if (button.Tag is ScheduleEntry current && current.SubjectId == entry.SubjectId)
                    ScheduleCardAniRssButton_Click(button, e);
            };
            menu.Items.Add(subscribe);
        }
        menu.ShowAt(button);
    }
}
