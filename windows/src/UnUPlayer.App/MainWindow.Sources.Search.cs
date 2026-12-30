using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using UnUPlayer.App.WebDav;
using Windows.System;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private readonly ObservableCollection<MediaEntry> _davSearchMatches = [];

    private void DavSearchOpen_Click(object sender, RoutedEventArgs e)
    {
        if (!CanBrowseSources || _activeSource is not WebDavSource || _browserDirectory is null ||
            !SettingsStore.Current.Network.WebDavEnableSearch ||
            _sourceBrowser.IsLoading || DavSearchPanel.Visibility == Visibility.Visible) return;
        _sourceBrowser.CancelProbe();
        BrowserTools.Visibility = BrowserListCard.Visibility = BrowserStatusBar.Visibility = Visibility.Collapsed;
        DavSearchTools.Visibility = DavSearchPanel.Visibility = Visibility.Visible;
        DavSearchResults.ItemTemplate = BrowserEntriesList.ItemTemplate;
        DavSearchResults.ItemsSource = _davSearchMatches;
        DavSearchQuery.Text = BrowserFilter.Text;
        DavSearchStatus.Text = $"{DescribeDavSearchSettings(SettingsStore.Current.Network)}。点击视频定位到所在目录。";
        DavSearchQuery.Focus(FocusState.Programmatic);
        DavSearchQuery.SelectAll();
    }

    private void DavSearchClose_Click(object sender, RoutedEventArgs e) => CloseDavSearch();

    private void CloseDavSearch()
    {
        if (DavSearchPanel.Visibility != Visibility.Visible) return;
        _sourceBrowser.CancelSearch();
        SetDavSearchRunning(false);
        DavSearchResults.ItemsSource = null;
        _davSearchMatches.Clear();
        DavSearchQuery.Text = "";
        DavSearchTools.Visibility = DavSearchPanel.Visibility = Visibility.Collapsed;
        BrowserTools.Visibility = BrowserListCard.Visibility = BrowserStatusBar.Visibility = Visibility.Visible;
    }

    private void DavSearchQuery_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Enter or VirtualKey.Escape)) return;
        e.Handled = true;
        if (e.Key == VirtualKey.Escape) CloseDavSearch();
        else if (!_sourceBrowser.IsSearching) _ = RunDavSearchAsync();
    }

    private void DavSearchStart_Click(object sender, RoutedEventArgs e)
    {
        if (!_sourceBrowser.IsSearching)
        {
            _ = RunDavSearchAsync();
            return;
        }
        _sourceBrowser.CancelSearch();
        SetDavSearchRunning(false);
        DavSearchStatus.Text = $"已停止 · 保留 {_davSearchMatches.Count} 项";
    }

    private void SetDavSearchRunning(bool running)
    {
        DavSearchQuery.IsEnabled = !running;
        DavSearchStart.Content = running ? "停止" : "搜索";
    }

    private void RefreshDavSearchAvailability()
    {
        if (_disposed) return;
        var enabled = SettingsStore.Current.Network.WebDavEnableSearch;
        if (!enabled) CloseDavSearch();
        var show = enabled && CanBrowseSources && _activeSource is WebDavSource;
        DavSearchOpen.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        DavSearchOpen.IsEnabled = show && _browserDirectory is not null;
    }

    private static string DescribeDavSearchSettings(NetworkSettings network)
    {
        var (scopeLabel, depth) = network.WebDavSearchScope switch
        {
            "current_directory" => ("仅当前目录", 0),
            "global" => ("从根目录搜索", Math.Clamp(network.WebDavSearchDepthLimit, 1, 10)),
            _ => ("当前目录及子目录", Math.Clamp(network.WebDavSearchDepthLimit, 1, 10)),
        };
        if (scopeLabel == "当前目录及子目录") scopeLabel += $"（{depth} 层）";
        else if (scopeLabel == "从根目录搜索") scopeLabel += $"（{depth} 层）";
        var targets = network.WebDavSearchIncludeFolders && network.WebDavSearchIncludeVideos
            ? "文件夹与视频"
            : network.WebDavSearchIncludeFolders ? "仅文件夹" : "仅视频";
        var timeout = network.WebDavSearchTimeoutSeconds > 0
            ? $"{network.WebDavSearchTimeoutSeconds} 秒"
            : "无超时";
        var interval = Math.Clamp(network.WebDavSearchRequestIntervalMs, 0, 1000);
        var maxResults = Math.Clamp(network.WebDavSearchMaxResults, 50, 2000);
        return $"范围：{scopeLabel} · 目标：{targets} · 超时：{timeout} · 间隔：{interval} ms · 最多 {maxResults} 项";
    }

    private async Task RunDavSearchAsync()
    {
        if (!CanBrowseSources || _activeSource is not WebDavSource source || _browserCurrentPath is not { } path ||
            DavSearchPanel.Visibility != Visibility.Visible || _sourceBrowser.IsSearching) return;
        var query = DavSearchQuery.Text.Trim();
        if (query.Length == 0)
        {
            DavSearchStatus.Text = "请输入目录名或视频名";
            DavSearchQuery.Focus(FocusState.Programmatic);
            return;
        }
        var network = SettingsStore.Current.Network;
        var scope = network.WebDavSearchScope is "current_directory" or "global"
            ? network.WebDavSearchScope
            : NetworkSettings.DefaultWebDavSearchScope;
        var depthLimit = Math.Clamp(network.WebDavSearchDepthLimit, 1, 10);
        var root = scope == "global" ? "/" : path;
        var loaded = root == path ? _browserDirectory : null;
        var depth = scope == "current_directory" ? 0 : depthLimit;
        var options = new WebDavSearchOptions(
            TimeoutSeconds: network.WebDavSearchTimeoutSeconds,
            RequestIntervalMs: network.WebDavSearchRequestIntervalMs,
            MaxResults: network.WebDavSearchMaxResults,
            IncludeFolders: network.WebDavSearchIncludeFolders,
            IncludeVideos: network.WebDavSearchIncludeVideos).Normalize();
        using var request = _sourceBrowser.BeginSearch();
        if (request is null) return;
        _davSearchMatches.Clear();
        SetDavSearchRunning(true);
        DavSearchStatus.Text = "正在搜索…";
        bool Current() => request.IsCurrent && CanBrowseSources && ReferenceEquals(source, _activeSource);
        try
        {
            var search = new WebDavTreeSearch(source.ListFolderAsync);
            WebDavTreeSearch.Batch? last = null;
            var nextProgressAt = 0L;
            await foreach (var batch in search.SearchAsync(root, query, depth, options, loaded, request.Token))
            {
                if (!Current()) return;
                last = batch;
                foreach (var entry in batch.Matches)
                {
                    _davSearchMatches.Add(entry);
                    // 大量本地命中不能长时间占用界面线程。保留已显示结果，允许停止和导航。
                    if (_davSearchMatches.Count % 32 != 0) continue;
                    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (!_uiQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                        () => ready.TrySetResult())) return;
                    await ready.Task.WaitAsync(request.Token);
                    if (!Current()) return;
                }
                if (Environment.TickCount64 < nextProgressAt) continue;
                nextProgressAt = Environment.TickCount64 + 100;
                DavSearchStatus.Text = $"已搜索 {batch.Directories} 个目录 · 找到 {_davSearchMatches.Count} 项";
            }
            if (!Current() || last is null) return;
            var state = last.Limited ? "已达搜索上限" : "搜索完成";
            var skipped = last.Skipped > 0 ? $" · 跳过 {last.Skipped} 个不可访问目录" : "";
            DavSearchStatus.Text = $"{state} · {last.Directories} 个目录 · {_davSearchMatches.Count} 项{skipped}";
        }
        catch (OperationCanceledException)
        {
            if (Current())
            {
                var reason = options.TimeoutSeconds > 0 ? "搜索超时" : "搜索已取消";
                DavSearchStatus.Text = $"{reason} · 保留 {_davSearchMatches.Count} 项";
            }
        }
        catch (Exception ex)
        {
            if (Current()) DavSearchStatus.Text = $"{BrowserDirectory.WebDavFailure(ex)} · 保留 {_davSearchMatches.Count} 项";
        }
        finally
        {
            if (Current()) SetDavSearchRunning(false);
        }
    }

    private async void DavSearchResults_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is MediaEntry entry) await ActivateDavSearchResultAsync(entry);
    }

    private async void DavSearchResults_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is ListViewBase list &&
            ListKeyboardActivation.TryGetActivatedItem(list, e, out var item) &&
            item is MediaEntry entry)
        {
            await ActivateDavSearchResultAsync(entry);
        }
    }

    private async Task ActivateDavSearchResultAsync(MediaEntry entry)
    {
        if (!CanBrowseSources || _activeSource is not WebDavSource || DavSearchPanel.Visibility != Visibility.Visible ||
            !_davSearchMatches.Any(item => ReferenceEquals(item, entry))) return;
        // 使用原始挂载路径重新列出该目录，不用跨目录搜索结果构造播放队列。
        if (entry.IsDirectory) await LoadBrowserAsync(entry.Path, navigation: DavNavigation.Search);
        else if (WebDavUrlPolicy.GetParentWebDavPath(entry.Path) is { } parent)
            await LoadBrowserAsync(parent, locateFile: entry.Path, navigation: DavNavigation.Search);
    }
}
