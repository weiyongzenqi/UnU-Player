using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using UnUPlayer.App.Data;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private bool _maintenanceBusy;
    private bool _settingsSaveWarningShown;
    private bool _settingsSaveRetryBusy;

    private void OnSettingsSaveStateChanged()
    {
        if (_disposed) return;
        _uiQueue.TryEnqueue(RefreshSettingsSaveWarning);
    }

    private void RefreshSettingsSaveWarning()
    {
        if (_disposed) return;
        if (SettingsStore.HasSaveFailure)
        {
            if (_settingsSaveWarningShown) return;
            _settingsSaveWarningShown = true;
            StorageWarning.Title = "设置未保存";
            StorageWarning.Message = "设置更改尚未写入数据目录，请检查文件是否被占用、目录权限或磁盘空间后重试。";
            StorageWarning.Visibility = Visibility.Visible;
            StorageWarning.IsOpen = true;
            StorageRetryButton.Visibility = Visibility.Visible;
            return;
        }
        if (!_settingsSaveWarningShown) return;
        _settingsSaveWarningShown = false;
        StorageRetryButton.Visibility = Visibility.Collapsed;
        if (SettingsStore.IsSaveBlocked || PlaybackHistoryStore.IsSaveBlocked)
        {
            StorageWarning.Title = string.Empty;
            StorageWarning.Message = string.Empty;
            ShowStorageWarningIfNeeded();
        }
        else
        {
            StorageWarning.IsOpen = false;
            StorageWarning.Visibility = Visibility.Collapsed;
        }
    }

    private async void StorageRetryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsSaveRetryBusy || _disposed) return;
        _settingsSaveRetryBusy = true;
        StorageRetryButton.IsEnabled = false;
        StorageRetryButton.Content = "正在重试…";
        try
        {
            var ok = await SettingsStore.SaveNowAsync();
            if (_disposed) return;
            if (ok)
            {
                AppLog.Info("设置重试保存成功");
                RefreshSettingsSaveWarning();
            }
            else
            {
                StorageWarning.Message = "设置仍未保存，请检查文件是否被占用、目录权限或磁盘空间后重试。";
            }
        }
        finally
        {
            _settingsSaveRetryBusy = false;
            if (!_disposed)
            {
                StorageRetryButton.IsEnabled = true;
                StorageRetryButton.Content = "重试保存";
            }
        }
    }

    private void RefreshLoggingSettingsFromStore()
    {
        if (_disposed) return;
        var general = SettingsStore.Current.General;
        var previousSyncing = _syncingUi;
        _syncingUi = true;
        try
        {
            EnableLogsToggle.IsOn = AppLog.IsForcedByCommandLine || general.EnableLogs;
            SelectComboByTag(LogLevelCombo, AppLogLevels.Normalize(general.LogLevel));
            SelectComboByTag(MpvLogLevelCombo, MpvLogLevels.Normalize(general.MpvLogLevel));
            WalAutoCheckpointToggle.IsOn = SettingsStore.Current.Library.WalAutoCheckpoint;
        }
        finally
        {
            _syncingUi = previousSyncing;
        }
        UpdateLoggingControls();
    }

    private void UpdateLoggingControls()
    {
        var forced = AppLog.IsForcedByCommandLine;
        var enabled = AppLog.IsEnabled;
        EnableLogsToggle.IsEnabled = !forced;
        LogLevelCombo.IsEnabled = enabled;
        MpvLogLevelCombo.IsEnabled = enabled || AppPaths.Options.MpvLog;
        LogPathText.Text = $"日志目录：{AppPaths.LogsDir}";
        var levelLabel = AppLogLevels.Label(SettingsStore.Current.General.LogLevel);
        if (forced)
        {
            LoggingStatusText.Text = "命令行参数已强制启用日志，设置页开关仅在未携带 --log/--smoke 启动时生效。";
        }
        else if (enabled)
        {
            LoggingStatusText.Text = $"日志已开启，当前级别：{levelLabel}。写入前会统一脱敏。";
        }
        else
        {
            LoggingStatusText.Text = "日志默认关闭；开启后写入应用数据目录 logs/app.log。";
        }
    }

    private void EnableLogsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        var requested = EnableLogsToggle.IsOn;
        if (AppLog.IsForcedByCommandLine)
        {
            UpdateLoggingControls();
            return;
        }
        var general = SettingsStore.Current.General;
        if (general.EnableLogs != requested)
        {
            general.EnableLogs = requested;
        }
        AppLog.SetEnabled(requested);
        SettingsStore.RequestSave();
        UpdateLoggingControls();
        if (requested) AppLog.Info($"已开启应用日志（级别：{AppLogLevels.Label(general.LogLevel)}）");
    }

    private void LogLevelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi) return;
        if (LogLevelCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        var level = AppLogLevels.Normalize(tag);
        var general = SettingsStore.Current.General;
        if (string.Equals(general.LogLevel, level, StringComparison.Ordinal))
        {
            UpdateLoggingControls();
            return;
        }
        general.LogLevel = level;
        AppLog.SetLevel(level);
        SettingsStore.RequestSave();
        UpdateLoggingControls();
        AppLog.Info($"日志级别已切换为 {AppLogLevels.Label(level)}");
    }

    private void WalAutoCheckpointToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        var library = SettingsStore.Current.Library;
        if (library.WalAutoCheckpoint == WalAutoCheckpointToggle.IsOn) return;
        library.WalAutoCheckpoint = WalAutoCheckpointToggle.IsOn;
        SettingsStore.RequestSave();
    }

    private void MpvLogLevelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi) return;
        if (MpvLogLevelCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        var level = MpvLogLevels.Normalize(tag);
        var general = SettingsStore.Current.General;
        if (string.Equals(general.MpvLogLevel, level, StringComparison.Ordinal))
        {
            UpdateLoggingControls();
            return;
        }
        general.MpvLogLevel = level;
        SettingsStore.RequestSave();
        UpdateLoggingControls();
        AppLog.Info($"mpv 日志级别已切换为 {MpvLogLevels.Label(level)}");
    }

    private async void OpenLogsDirectoryButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var directory = await Task.Run(() => AppPaths.EnsureLogsDir());
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{directory}\"",
                UseShellExecute = true,
            });
            AppLog.Info("打开日志目录");
        }
        catch (Exception ex)
        {
            if (_disposed) return;
            LoggingStatusText.Text = $"打开日志目录失败：{ex.Message}";
            AppLog.Warn($"打开日志目录失败: {ex.Message}");
        }
    }

    private async void OptimizeDatabaseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_maintenanceBusy || _disposed) return;
        SetMaintenanceBusy(true);
        MaintenanceStatusText.Text = "正在优化数据库（WAL 截断）…";
        try
        {
            var ok = await Task.Run(() => SourcesStore.CheckpointTruncate());
            if (_disposed) return;
            MaintenanceStatusText.Text = ok
                ? "已压缩数据库 WAL。"
                : "数据库仍被占用，未能压缩 WAL，请稍后重试。";
            AppLog.Info($"数据库 WAL 截断: ok={ok}");
        }
        catch (Exception ex)
        {
            if (_disposed) return;
            MaintenanceStatusText.Text = $"优化数据库失败：{ex.Message}";
            AppLog.Warn($"优化数据库失败: {ex.Message}");
        }
        finally
        {
            SetMaintenanceBusy(false);
        }
    }

    private async void ClearScrapedDataButton_Click(object sender, RoutedEventArgs e)
    {
        if (_maintenanceBusy || _disposed) return;
        if (_libraryScanning)
        {
            MaintenanceStatusText.Text = "正在扫描番剧库，请等待扫描完成或停止扫描后再清空刮削索引。";
            return;
        }
        var dialog = new ContentDialog
        {
            Title = "清空刮削索引与海报缓存",
            Content = "将删除所有番剧、季、剧集索引和本地刮削结果，并清空海报缓存。\n\n" +
                "保留刮削库配置、连接与凭据、播放记录、观看计划、节目专属设置和其他缓存分类。完成后需要重新扫描才能看到番剧。",
            PrimaryButtonText = "清空",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootGrid.XamlRoot,
        };
        var choice = await dialog.ShowAsync();
        if (_disposed || choice != ContentDialogResult.Primary) return;
        if (_libraryScanning)
        {
            MaintenanceStatusText.Text = "正在扫描番剧库，请等待扫描完成或停止扫描后再清空刮削索引。";
            return;
        }
        SetMaintenanceBusy(true);
        MaintenanceStatusText.Text = "正在清空刮削索引与海报缓存…";
        try
        {
            var outcome = await Task.Run(() =>
            {
                var removedShows = SourcesStore.DeleteAllScrapedData();
                var clearedPosters = AppCacheManager.ClearSelected(AppPaths.DataRoot, ["posters"]);
                return (removedShows, clearedPosters);
            });
            if (_disposed) return;
            ResetAniRssCoverCache();
            InvalidateSchedulePosterCache();
            InvalidateLibraryWallLoad();
            if (_currentPage == "library") _ = RefreshLibraryAsync();
            var status = $"已清空 {outcome.removedShows} 部番剧索引，清理 {outcome.clearedPosters.RemovedFiles} 个海报缓存文件；请重新扫描刮削库。";
            if (outcome.clearedPosters.FailedFiles > 0)
            {
                status += $"{outcome.clearedPosters.FailedFiles} 个海报缓存文件暂时无法删除，可稍后重试。";
            }
            MaintenanceStatusText.Text = status;
            AppLog.Info(
                $"清空刮削索引: shows={outcome.removedShows} posterFiles={outcome.clearedPosters.RemovedFiles} failed={outcome.clearedPosters.FailedFiles}");
        }
        catch (Exception ex)
        {
            if (_disposed) return;
            MaintenanceStatusText.Text = $"清空刮削索引失败：{ex.Message}";
            AppLog.Warn($"清空刮削索引失败: {ex.Message}");
        }
        finally
        {
            SetMaintenanceBusy(false);
        }
    }

    private void SetMaintenanceBusy(bool busy)
    {
        _maintenanceBusy = busy;
        if (_disposed) return;
        OptimizeDatabaseButton.IsEnabled = !busy;
        ClearScrapedDataButton.IsEnabled = !busy;
    }
}
