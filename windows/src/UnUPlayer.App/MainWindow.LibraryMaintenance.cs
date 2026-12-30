using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private bool _libraryMaintenanceBusy;
    private CancellationTokenSource? _libraryMaintenanceCts;
    private LibraryScanMode? _activeLibraryScanMode;
    private int _blockedShowsLoadGeneration;

    private void UpdateLibraryMaintenanceMenuState()
    {
        if (_disposed) return;
        var available = _activeLibraryShow is { IsScanPreview: false } &&
            !_libraryMaintenanceBusy && !_libraryScrapeBusy && !_changingLibraryPreference &&
            LibraryCommunityOverlay.Visibility != Visibility.Visible;
        LibraryRefreshMenu.IsEnabled = available;
        LibraryClearCacheRefreshMenu.IsEnabled = available;
        LibraryRestoreNfoMenu.IsEnabled = available && _activeLibraryScanMode == LibraryScanMode.Nfo;
        LibraryBangumiLinkMenu.IsEnabled = available;
        LibraryBlockMenu.IsEnabled = available;
        LibraryDeleteMenu.IsEnabled = available;
    }

    private void CancelLibraryMaintenance()
    {
        var cts = _libraryMaintenanceCts;
        _libraryMaintenanceCts = null;
        if (cts is null) return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn($"取消番剧维护失败: {ex.GetType().Name}");
        }
        try
        {
            cts.Dispose();
        }
        catch
        {
            // 清理失败不影响当前流程
        }
    }

    private async void LibraryRefreshMenu_Click(object sender, RoutedEventArgs e) =>
        await RunLibraryShowMaintenanceAsync(LibraryShowRefreshMode.Refresh);

    private async void LibraryClearCacheRefreshMenu_Click(object sender, RoutedEventArgs e) =>
        await RunLibraryShowMaintenanceAsync(LibraryShowRefreshMode.ClearCache);

    private async void LibraryRestoreNfoMenu_Click(object sender, RoutedEventArgs e) =>
        await RunLibraryShowMaintenanceAsync(LibraryShowRefreshMode.RestoreNfo);

    private async Task RunLibraryShowMaintenanceAsync(LibraryShowRefreshMode mode)
    {
        if (_libraryMaintenanceBusy || _libraryScrapeBusy || _disposed) return;
        if (_activeLibraryShow is not { IsScanPreview: false } show) return;
        if (mode == LibraryShowRefreshMode.RestoreNfo && _activeLibraryScanMode != LibraryScanMode.Nfo)
        {
            LibraryDetailStatusText.Text = "只有 NFO 刮削库支持恢复 NFO 刮削。";
            return;
        }
        if (_libraryScanning)
        {
            LibraryDetailStatusText.Text = "正在扫描番剧库，请等待扫描完成后再试。";
            return;
        }
        if (mode is LibraryShowRefreshMode.ClearCache or LibraryShowRefreshMode.RestoreNfo)
        {
            var confirmed = await ConfirmLibraryMaintenanceAsync(show, mode);
            if (!confirmed || _disposed) return;
            if (_activeLibraryShow?.Id != show.Id) return;
            if (_libraryScanning)
            {
                LibraryDetailStatusText.Text = "正在扫描番剧库，请等待扫描完成后再试。";
                return;
            }
        }

        var generation = _libraryDetailGeneration;
        var seasonNumber = SelectedLibrarySeason(show)?.SeasonNumber;
        _libraryMaintenanceBusy = true;
        var cts = new CancellationTokenSource();
        _libraryMaintenanceCts = cts;
        var token = cts.Token;
        CancelEpisodeThumbnailGeneration();
        SetLibraryScrapeButtonsEnabled(false);
        UpdateLibraryMaintenanceMenuState();
        UpdateLibraryPreferenceButtons();
        LibraryDetailStatusText.Text = mode switch
        {
            LibraryShowRefreshMode.ClearCache => "正在清除缓存并刷新番剧…",
            LibraryShowRefreshMode.RestoreNfo => "正在恢复 NFO 刮削内容…",
            _ => "正在刷新番剧…",
        };
        try
        {
            var result = await Task.Run(() => LibraryShowMaintenanceService.RefreshAsync(show.Id, mode, token), token);
            if (_disposed) return;
            if (_currentPage != "library" || generation != _libraryDetailGeneration || _activeLibraryShow?.Id != show.Id)
                return;
            if (!result.Success)
            {
                LibraryDetailStatusText.Text = result.Message;
                AppLog.Warn($"番剧维护未完成: mode={mode} message={result.Message}");
                return;
            }
            AppLog.Info(
                $"番剧维护完成: mode={mode} show={show.Id} episodes={result.Episodes} removedCache={result.RemovedCacheFiles}");
            await OpenLibraryShowAsync(show.Id, seasonNumber);
            if (!_disposed && _currentPage == "library" && _activeLibraryShow?.Id == show.Id)
                LibraryDetailStatusText.Text = result.Message;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!_disposed && _currentPage == "library" && generation == _libraryDetailGeneration &&
                _activeLibraryShow?.Id == show.Id)
                LibraryDetailStatusText.Text = "已取消刷新。";
        }
        catch (Exception ex)
        {
            AppLog.Error("番剧维护失败", ex);
            if (!_disposed && _currentPage == "library" && generation == _libraryDetailGeneration &&
                _activeLibraryShow?.Id == show.Id)
                LibraryDetailStatusText.Text = "刷新失败，请稍后重试。";
        }
        finally
        {
            if (ReferenceEquals(_libraryMaintenanceCts, cts)) _libraryMaintenanceCts = null;
            cts.Dispose();
            _libraryMaintenanceBusy = false;
            if (!_disposed)
            {
                SetLibraryScrapeButtonsEnabled(!_libraryScrapeBusy);
                UpdateLibraryMaintenanceMenuState();
                UpdateLibraryPreferenceButtons();
            }
        }
    }

    private async Task<bool> ConfirmLibraryMaintenanceAsync(LibraryShowRecord show, LibraryShowRefreshMode mode)
    {
        var (title, content, primary) = mode switch
        {
            LibraryShowRefreshMode.ClearCache => (
                "刷新（清除缓存）",
                $"「{show.Title}」\n\n将清除海报、头图和集照缓存，重置隐藏状态并重新扫描。\n" +
                "标记、在线身份、刮削文本和播放进度保留。在线图片会在后续刮削或手动匹配时重新下载，本地视频可重新生成集照。",
                "清除并刷新"),
            _ => (
                "恢复 NFO 刮削",
                "将删除本部的在线刮削展示数据和图片缓存，并重新读取 tvshow.nfo、season.nfo 和剧集 nfo。\n\n" +
                "媒体文件和播放进度不会被删除。",
                "恢复"),
        };
        var dialog = new ContentDialog
        {
            Title = title,
            Content = content,
            PrimaryButtonText = primary,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootGrid.XamlRoot,
            RequestedTheme = RootGrid.RequestedTheme,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async void LibraryBlockMenu_Click(object sender, RoutedEventArgs e)
    {
        if (_libraryMaintenanceBusy || _libraryScrapeBusy || _disposed) return;
        if (_activeLibraryShow is not { IsScanPreview: false } show) return;
        if (_libraryScanning)
        {
            LibraryDetailStatusText.Text = "正在扫描番剧库，请等待扫描完成后再试。";
            return;
        }
        var dialog = new ContentDialog
        {
            Title = "屏蔽番剧",
            Content = $"「{show.Title}」将从海报墙移除（记录保留），可在「设置 → 番剧与时间表 → 屏蔽管理」恢复。",
            PrimaryButtonText = "屏蔽",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootGrid.XamlRoot,
            RequestedTheme = RootGrid.RequestedTheme,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || _disposed) return;
        if (_activeLibraryShow?.Id != show.Id) return;
        try
        {
            var saved = await Task.Run(() => SourcesStore.BlockLibraryShow(show.Id));
            if (_disposed) return;
            if (!saved)
            {
                LibraryDetailStatusText.Text = "节目已变更，请返回海报墙刷新。";
                return;
            }
            AppLog.Info($"已屏蔽番剧: show={show.Id}");
            _pendingScanNotice = "已屏蔽此条目，可在设置中的屏蔽管理恢复。";
            ReturnToLibraryWall();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"屏蔽番剧失败: {ex.GetType().Name}");
            if (!_disposed) LibraryDetailStatusText.Text = "屏蔽失败，请重试。";
        }
    }

    private async void LibraryDeleteMenu_Click(object sender, RoutedEventArgs e)
    {
        if (_libraryMaintenanceBusy || _libraryScrapeBusy || _disposed) return;
        if (_activeLibraryShow is not { IsScanPreview: false } show) return;
        if (_libraryScanning)
        {
            LibraryDetailStatusText.Text = "正在扫描番剧库，请等待扫描完成后再试。";
            return;
        }
        var dialog = new ContentDialog
        {
            Title = "删除番剧",
            Content = $"「{show.Title}」\n\n选择删除方式：\n" +
                "• 删除文件夹：永久删除番剧源文件（含所有季/剧集，不可恢复）\n" +
                "• 仅删记录：仅从库移除，源文件保留\n\n" +
                "两种方式都会屏蔽此番剧（防止重新扫描出现），可在「设置 → 番剧与时间表 → 屏蔽管理」恢复。",
            PrimaryButtonText = "删除文件夹",
            SecondaryButtonText = "仅删记录",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootGrid.XamlRoot,
            RequestedTheme = RootGrid.RequestedTheme,
        };
        var choice = await dialog.ShowAsync();
        if (_disposed || choice == ContentDialogResult.None) return;
        if (_activeLibraryShow?.Id != show.Id) return;
        if (_libraryScanning)
        {
            LibraryDetailStatusText.Text = "正在扫描番剧库，请等待扫描完成后再试。";
            return;
        }
        var deleteFolder = choice == ContentDialogResult.Primary;
        _libraryMaintenanceBusy = true;
        UpdateLibraryMaintenanceMenuState();
        UpdateLibraryPreferenceButtons();
        SetLibraryScrapeButtonsEnabled(false);
        LibraryDetailStatusText.Text = deleteFolder ? "正在删除番剧文件夹…" : "正在删除番剧记录…";
        try
        {
            var fileDeleted = false;
            if (deleteFolder)
            {
                fileDeleted = await Task.Run(() => LibraryShowMaintenanceService.DeleteShowFolderAsync(show));
                if (_disposed) return;
            }
            var removed = await Task.Run(() => SourcesStore.DeleteLibraryShowAndBlock(show.Id));
            if (_disposed) return;
            if (!removed)
            {
                LibraryDetailStatusText.Text = "节目已变更，请返回海报墙刷新。";
                return;
            }
            AppLog.Info($"删除番剧并屏蔽: show={show.Id} folderDeleted={fileDeleted}");
            _pendingScanNotice = deleteFolder
                ? fileDeleted ? "已删除番剧文件夹并屏蔽路径。" : "文件删除失败，已删除记录并屏蔽路径。"
                : "已删除番剧记录并屏蔽路径。";
            _libraryMaintenanceBusy = false;
            ReturnToLibraryWall();
        }
        catch (Exception ex)
        {
            AppLog.Error("删除番剧失败", ex);
            if (!_disposed) LibraryDetailStatusText.Text = "删除失败，请稍后重试。";
        }
        finally
        {
            _libraryMaintenanceBusy = false;
            if (!_disposed)
            {
                SetLibraryScrapeButtonsEnabled(!_libraryScrapeBusy);
                UpdateLibraryMaintenanceMenuState();
            }
        }
    }

    private async Task RefreshBlockedShowsAsync()
    {
        if (_disposed) return;
        var generation = ++_blockedShowsLoadGeneration;
        try
        {
            var blocked = await Task.Run(() => SourcesStore.ListBlockedLibraryShows());
            if (_disposed || generation != _blockedShowsLoadGeneration) return;
            RenderBlockedShows(blocked);
        }
        catch (Exception ex)
        {
            if (!_disposed && generation == _blockedShowsLoadGeneration)
                BlockedShowsStatusText.Text = "读取屏蔽列表失败。";
            AppLog.Warn($"读取屏蔽列表失败: {ex.GetType().Name}");
        }
    }

    private void RenderBlockedShows(IReadOnlyList<LibraryBlockedRecord> items)
    {
        BlockedShowsList.Children.Clear();
        if (items.Count == 0)
        {
            BlockedShowsStatusText.Text = "无屏蔽番剧";
            return;
        }
        BlockedShowsStatusText.Text =
            $"已屏蔽 {items.Count} 部番剧；恢复后若索引记录已删除，将在下次扫描时重新入库。";
        foreach (var item in items)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var display = string.IsNullOrWhiteSpace(item.Title) ? item.ShowPath : item.Title;
            var label = new TextBlock
            {
                Text = display,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            ToolTipService.SetToolTip(label, string.IsNullOrWhiteSpace(item.LibraryName)
                ? item.ShowPath
                : $"{item.LibraryName} · {item.ShowPath}");
            var restore = new Button
            {
                Content = "恢复",
                Padding = new Thickness(10, 4, 10, 4),
                Tag = item.Id,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(restore, $"恢复 {display}");
            restore.Click += BlockedShowRestore_Click;
            Grid.SetColumn(restore, 1);
            row.Children.Add(label);
            row.Children.Add(restore);
            BlockedShowsList.Children.Add(row);
        }
    }

    private async void BlockedShowRestore_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: long blockedId } || _disposed) return;
        try
        {
            var restored = await Task.Run(() => SourcesStore.UnblockLibraryShow(blockedId));
            if (_disposed) return;
            if (!restored) BlockedShowsStatusText.Text = "该屏蔽记录已不存在。";
            await RefreshBlockedShowsAsync();
            InvalidateLibraryWallLoad();
            if (_currentPage == "library") await RefreshLibraryAsync();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"恢复屏蔽番剧失败: {ex.GetType().Name}");
            if (!_disposed) BlockedShowsStatusText.Text = "恢复失败，请稍后重试。";
        }
    }
}
