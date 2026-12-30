using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private string? _failedBrowserPath;
    private BrowserDirectory? _browserDirectory;
    private BrowserProgress? _browserProgress;
    private IReadOnlyList<BrowserCrumb> _browserCrumbs = [];

    private void ResetBrowserTools()
    {
        _browserDirectory = null;
        _browserProgress = null;
        _failedBrowserPath = null;
        BrowserRetryButton.Visibility = Visibility.Collapsed;
        _browserCrumbs = [];
        BrowserCrumbs.ItemsSource = null;
        BrowserCrumbs.Visibility = BrowserTools.Visibility = Visibility.Collapsed;
        BrowserPathText.Visibility = Visibility.Visible;
        BrowserFilter.Text = string.Empty;
        BrowserEmptyText.Text = "目录中没有视频或子目录";
    }

    private void RefreshBrowserCrumbs()
    {
        if (!CanBrowseSources || _activeSource is null || _browserRootPath is null || _browserCurrentPath is null)
            return;
        _browserCrumbs = SettingsStore.Current.General.ShowBreadcrumbs
            ? BrowserCrumb.Build(_activeSource.Kind, _browserRootPath, _browserCurrentPath)
            : [];
        // BreadcrumbBar 的溢出按钮也会使用 ItemTemplate，不能假定每一项都是 BrowserCrumb。
        // 让 WinUI 处理纯文本与省略号，实际路径始终取自本次目录的快照。
        BrowserCrumbs.ItemsSource = _browserCrumbs.Count == 0 ? null : _browserCrumbs.Select(c => c.Label).ToList();
        BrowserCrumbs.Visibility = _browserCrumbs.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        BrowserPathText.Visibility = _browserCrumbs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BrowserCrumbsToggle_Click(object sender, RoutedEventArgs e)
    {
        if (!CanBrowseSources || _activeSource is null) return;
        SettingsStore.Current.General.ShowBreadcrumbs = BrowserCrumbsToggle.IsChecked == true;
        SettingsStore.RequestSave();
        RefreshBrowserCrumbs();
    }

    private void BrowserCrumbs_ItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (!CanBrowseSources || _activeSource is null || args.Index < 0 || args.Index >= _browserCrumbs.Count - 1)
            return;
        var crumb = _browserCrumbs[args.Index];
        if (args.Item is string label && label == crumb.Label)
            _ = LoadBrowserAsync(crumb.Path);
    }

    private void BrowserRetryButton_Click(object sender, RoutedEventArgs e)
    {
        if (CanBrowseSources && _activeSource is not null && _failedBrowserPath is { } path && !_sourceBrowser.IsLoading)
            _ = LoadBrowserAsync(path);
    }

    private void BrowserSortCombo_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!CanBrowseSources || _browserDirectory is null ||
            BrowserSortCombo.SelectedItem is not ComboBoxItem { Tag: string sort }) return;
        var settings = SettingsStore.Current.General;
        if (settings.BrowserSort == sort) return;
        settings.BrowserSort = sort;
        SettingsStore.RequestSave();
        _ = ProjectBrowserAsync();
    }

    private void BrowserFilter_TextChanged(object sender, TextChangedEventArgs args)
    {
        if (!CanBrowseSources || _browserDirectory is null) return;
        if (!_sourceBrowser.IsProjecting && _browserDirectory.Filter == BrowserFilter.Text.Trim()) return;
        _ = ProjectBrowserAsync(debounce: true);
    }

    private async Task ProjectBrowserAsync(bool debounce = false)
    {
        if (!CanBrowseSources || _browserDirectory is not { } directory) return;
        using var request = _sourceBrowser.BeginProjection();
        if (request is null) return;
        var filter = BrowserFilter.Text;
        var sort = SettingsStore.Current.General.BrowserSort;
        try
        {
            if (debounce && filter.Length > 0 && directory.Count > 300) await Task.Delay(90, request.Token);
            var result = await Task.Run(() => directory.Project(sort, filter, request.Token), request.Token);
            if (request.IsCurrent && CanBrowseSources) PublishBrowserDirectory(request, result);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
            // 后续筛选、目录切换或窗口隐藏已接管。
        }
        catch (Exception ex)
        {
            if (!request.IsCurrent || !CanBrowseSources) return;
            AppLog.Warn($"目录筛选排序失败: {ex.GetType().Name}");
            BrowserStatusText.Text = "筛选或排序失败，已保留原列表";
        }
    }

    private void PublishBrowserDirectory(SourceBrowserSession.Request request, BrowserDirectory directory)
    {
        if (!_sourceBrowser.TryPublishEntries(request, directory.Visible)) return;
        _browserDirectory = directory;
        if (!ReferenceEquals(BrowserEntriesList.ItemsSource, directory.Visible))
            BrowserEntriesList.ItemsSource = directory.Visible;
        _failedBrowserPath = null;
        BrowserRetryButton.Visibility = Visibility.Collapsed;
        var filtered = directory.Filter.Length > 0;
        BrowserEmptyText.Text = filtered ? "当前目录没有匹配项" : "目录中没有视频或子目录";
        BrowserEmptyText.Visibility = directory.Visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BrowserStatusText.Text = filtered
            ? $"匹配 {directory.Visible.Count} 项，共 {directory.Count} 项"
            : $"共 {directory.Count} 项";
    }

    // 只更新已实现的列表容器，后续滚动按需填充，不替换绑定的原始条目或播放探测快照。
    private void RefreshBrowserProgress()
    {
        if (!CanBrowseSources || _activeSource is null || _activeSourceRecord is null) return;
        var (history, archive) = PlaybackHistoryStore.ProgressSnapshot();
        _browserProgress = new BrowserProgress(_activeSource.Kind, _activeSourceRecord.Id, history, archive);
        if (BrowserEntriesList.ItemsPanelRoot is not { } panel) return;
        foreach (var child in panel.Children)
            if (child is ListViewItem item) UpdateBrowserProgress(item, item.Content as MediaEntry);
    }

    private void BrowserEntriesList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (!CanBrowseSources || args.InRecycleQueue) return;
        if (args.ItemContainer.ContentTemplateRoot is null && args.Phase == 0)
            args.RegisterUpdateCallback(BrowserEntriesList_ContainerContentChanging);
        else UpdateBrowserProgress(args.ItemContainer, args.Item as MediaEntry);
    }

    private void UpdateBrowserProgress(SelectorItem container, MediaEntry? entry)
    {
        if (container.ContentTemplateRoot is not FrameworkElement root ||
            root.FindName("BrowserProgressLabel") is not TextBlock label) return;
        label.Text = entry is null ? "" : _browserProgress?.Label(entry) ?? "";
        label.Visibility = label.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}
