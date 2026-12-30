using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using UnUPlayer.App.Data;
using UnUPlayer.App.Danmaku;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using UnUPlayer.App.MediaServer;
using UnUPlayer.App.Player;
using UnUPlayer.App.Schedule;
using UnUPlayer.App.Services;
using UnUPlayer.App.Smb;
using UnUPlayer.App.WebDav;
using Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private void PlaybackEndBehaviorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi) return;
        if (PlaybackEndBehaviorCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        if (!string.Equals(tag, PlaybackEndBehaviors.AutoNext, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(tag, PlaybackEndBehaviors.Pause, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        var mode = PlaybackEndBehaviors.Normalize(tag);
        if (string.Equals(SettingsStore.Current.Playback.EndBehavior, mode, StringComparison.Ordinal)) return;
        SettingsStore.Current.Playback.EndBehavior = mode;
        SettingsStore.RequestSave();
    }

    private void PlaybackHwdecCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi) return;
        var value = PlaybackOptions.NormalizeHwdec(
            SelectedTag(PlaybackHwdecCombo, PlaybackOptions.DefaultHwdec));
        var playback = SettingsStore.Current.Playback;
        if (string.Equals(playback.Hwdec, value, StringComparison.Ordinal)) return;
        playback.Hwdec = value;
        SettingsStore.RequestSave();
    }

    private void PlaybackAudioOutputCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi) return;
        var value = PlaybackOptions.NormalizeAudioOutput(
            SelectedTag(PlaybackAudioOutputCombo, "auto"));
        var playback = SettingsStore.Current.Playback;
        if (string.Equals(playback.AudioOutput, value, StringComparison.Ordinal)) return;
        playback.AudioOutput = value;
        var normalizedDevice = PlaybackOptions.NormalizeAudioDeviceForOutput(value, playback.AudioDevice);
        var deviceReset = !string.Equals(playback.AudioDevice, normalizedDevice, StringComparison.Ordinal);
        if (deviceReset)
        {
            playback.AudioDevice = normalizedDevice;
            _audioDeviceResetPending = true;
        }
        SettingsStore.RequestSave();
        RebuildAudioDeviceCombo();
    }

    private void PlaybackAudioDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi) return;
        if (PlaybackAudioDeviceCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        var output = PlaybackOptions.NormalizeAudioOutput(SettingsStore.Current.Playback.AudioOutput);
        var value = PlaybackOptions.NormalizeAudioDeviceForOutput(output, tag);
        var playback = SettingsStore.Current.Playback;
        if (string.Equals(playback.AudioDevice, value, StringComparison.Ordinal)) return;
        playback.AudioDevice = value;
        SettingsStore.RequestSave();
    }

    private async Task RefreshAudioDevicesAsync()
    {
        if (_disposed || _audioDeviceProbeBusy) return;
        _audioDeviceProbeBusy = true;
        var generation = ++_audioDevicesLoadGeneration;
        PlaybackAudioDeviceStatusText.Text = "正在枚举音频输出设备…";
        try
        {
            var result = await Task.Run(() => AudioDeviceProbe.Enumerate());
            if (_disposed || generation != _audioDevicesLoadGeneration) return;
            _audioDevices = result.Devices;
            _audioDeviceProbeSucceeded = result.Succeeded;
            _audioDeviceProbeBusy = false;
            RebuildAudioDeviceCombo();
        }
        catch (Exception ex)
        {
            if (_disposed || generation != _audioDevicesLoadGeneration) return;
            _audioDevices = Array.Empty<AudioDeviceOption>();
            _audioDeviceProbeSucceeded = false;
            _audioDeviceProbeBusy = false;
            RebuildAudioDeviceCombo();
            AppLog.Warn($"枚举音频输出设备失败: {ex.GetType().Name}");
        }
        finally
        {
            if (generation == _audioDevicesLoadGeneration) _audioDeviceProbeBusy = false;
        }
    }

    private void RebuildAudioDeviceCombo(bool updateStatus = true)
    {
        var playback = SettingsStore.Current.Playback;
        var model = AudioDeviceSelectionPolicy.Build(
            _audioDevices,
            _audioDeviceProbeSucceeded,
            playback.AudioOutput,
            playback.AudioDevice,
            probeInProgress: _audioDeviceProbeBusy,
            previousDeviceMismatch: _audioDeviceResetPending);
        var previousSyncing = _syncingUi;
        _syncingUi = true;
        try
        {
            PlaybackAudioDeviceCombo.Items.Clear();
            PlaybackAudioDeviceCombo.Items.Add(new ComboBoxItem
            {
                Content = "自动（推荐）",
                Tag = AudioDeviceSelectionPolicy.AutoTag,
            });
            foreach (var device in model.Devices)
            {
                PlaybackAudioDeviceCombo.Items.Add(new ComboBoxItem
                {
                    Content = device.DisplayLabel,
                    Tag = device.Name,
                });
            }
            if (model.SavedFallbackDevice is { Length: > 0 } fallback)
            {
                PlaybackAudioDeviceCombo.Items.Add(new ComboBoxItem
                {
                    Content = $"已保存设备（当前未检测到）：{fallback}",
                    Tag = fallback,
                });
            }
            SelectComboByTag(PlaybackAudioDeviceCombo, model.SelectedTag);
            if (updateStatus) PlaybackAudioDeviceStatusText.Text = model.StatusText;
        }
        finally
        {
            _syncingUi = previousSyncing;
        }
        if (updateStatus && !_audioDeviceProbeBusy && _audioDeviceResetPending)
        {
            _audioDeviceResetPending = false;
        }
    }

    private void LocalReadAheadToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingUi || _disposed || sender is not ToggleSwitch toggle) return;
        SettingsStore.Current.Playback.ReduceLocalReadAhead = toggle.IsOn;
        SettingsStore.RequestSave();
    }

    private void PlaybackCacheSizeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi) return;
        if (!int.TryParse(
                SelectedTag(PlaybackCacheSizeCombo, "32"),
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out var raw))
        {
            return;
        }
        var value = PlaybackOptions.NormalizeCacheSize(raw);
        var playback = SettingsStore.Current.Playback;
        if (playback.CacheSizeMiB == value) return;
        playback.CacheSizeMiB = value;
        SettingsStore.RequestSave();
    }

    private void PlaybackCacheSecsCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi) return;
        if (!int.TryParse(
                SelectedTag(PlaybackCacheSecsCombo, "20"),
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out var raw))
        {
            return;
        }
        var value = PlaybackOptions.NormalizeCacheSecs(raw);
        var playback = SettingsStore.Current.Playback;
        if (playback.CacheSecs == value) return;
        playback.CacheSecs = value;
        SettingsStore.RequestSave();
    }

    private void PosterCacheLimitBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_syncingUi || _disposed || !sender.IsLoaded) return;
        var settings = SettingsStore.Current.Library;
        var value = double.IsFinite(args.NewValue)
            ? (int)Math.Round(args.NewValue, MidpointRounding.AwayFromZero)
            : settings.PosterCacheMiB;
        if (settings.PosterCacheMiB != value)
        {
            settings.PosterCacheMiB = value;
            SettingsStore.RequestSave();
        }
        if (sender.Value != settings.PosterCacheMiB) sender.Value = settings.PosterCacheMiB;
    }

    private HashSet<string> SelectedCacheAreas() =>
        CacheAreaChoices.Children.OfType<CheckBox>()
            .Where(box => box.IsChecked == true)
            .Select(box => box.Tag).OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

    private void ResetAniRssCoverCache()
    {
        CancelAniRssSubscriptionCoverLoading();
        CancelAniRssWizardCoverLoading();
        _aniRssSubscriptionCoverMemo.Clear();
        _aniRssWizardCoverMemo.Clear();
    }

    private async void CacheRefreshButton_Click(object sender, RoutedEventArgs e)
    {
        if (_cacheOperationBusy || _disposed) return;
        CacheStatusText.Text = string.Empty;
        await RefreshCacheSummaryAsync();
    }

    private async void CacheClearButton_Click(object sender, RoutedEventArgs e)
    {
        if (_cacheOperationBusy || _disposed) return;
        var clearAll = ReferenceEquals(sender, CacheClearButton);
        var selected = SelectedCacheAreas();
        if (!clearAll && selected.Count == 0) return;
        var generation = ++_cacheSummaryGeneration;
        SetCacheOperationBusy(true);
        CacheStatusText.Text = string.Empty;
        try
        {
            var usage = await Task.Run(() => AppCacheManager.Inspect(AppPaths.DataRoot));
            if (_disposed || generation != _cacheSummaryGeneration) return;
            RenderCacheSummary(usage);
            var targets = usage.Areas.Where(area => area.Available && (clearAll || selected.Contains(area.Id))).ToArray();
            var files = targets.Sum(area => area.Files);
            if (files == 0)
            {
                CacheStatusText.Text = "这些分类当前没有可清理的缓存。";
                return;
            }
            var ids = targets.Select(area => area.Id).ToArray();
            var labels = string.Join("、", targets.Select(area => area.Label));
            var bytes = AppCacheManager.FormatBytes(targets.Sum(area => area.Bytes));
            var dialog = new ContentDialog
            {
                Title = clearAll ? "清理全部缓存" : "清理所选缓存",
                Content = $"将清理{labels}，共 {files} 个文件，约 {bytes}。\n\n保留其他分类、媒体库、播放记录、设置、字体、来源凭据和手动匹配。需要时会重新下载或生成缓存。",
                PrimaryButtonText = clearAll ? "清理全部" : "清理所选",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = RootGrid.XamlRoot,
            };
            var choice = await dialog.ShowAsync();
            if (_disposed || generation != _cacheSummaryGeneration) return;
            if (choice != ContentDialogResult.Primary)
            {
                CacheStatusText.Text = "已取消清理。";
                return;
            }
            CacheStatusText.Text = "正在清理缓存…";
            var clearPosters = ids.Contains("posters");
            if (clearPosters) ResetAniRssCoverCache();
            var result = await Task.Run(() =>
            {
                // 仅使用确认框列出的分类，期间恢复可用的目录也留待下次确认。
                var cleared = AppCacheManager.ClearSelected(AppPaths.DataRoot, ids);
                var after = AppCacheManager.Inspect(AppPaths.DataRoot);
                return (Cleared: cleared, After: after);
            });
            if (_disposed || generation != _cacheSummaryGeneration) return;
            if (clearPosters)
            {
                ResetAniRssCoverCache();
                InvalidateSchedulePosterCache();
            }
            if (clearPosters && IsSchedulePageActive())
            {
                // 清理期间用户若已切到时间表，清理完成后重绘以重新加载封面，避免取消后停留在占位图。
                if (_currentPage == "schedule" && _scheduleView == AniRssScheduleView) RenderScheduleEntries();
                if (_aniRssWizardOpen) RenderAniRssWizard();
            }
            RenderCacheSummary(result.After, resetSelection: true);
            var status = $"已清理 {result.Cleared.RemovedFiles} 个文件，释放 {AppCacheManager.FormatBytes(result.Cleared.RemovedBytes)}。";
            if (result.Cleared.FailedFiles > 0)
            {
                status += $"{result.Cleared.FailedFiles} 个文件暂时无法删除（可能正被占用），可稍后重试。";
            }
            if (result.Cleared.SkippedEntries > 0)
            {
                status += $" 已跳过 {result.Cleared.SkippedEntries} 个链接或不可访问目录。";
            }
            CacheStatusText.Text = status;
            AppLog.Info(
                $"清理应用缓存: removed={result.Cleared.RemovedFiles} bytes={result.Cleared.RemovedBytes} failed={result.Cleared.FailedFiles} skipped={result.Cleared.SkippedEntries}");
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                CacheStatusText.Text = $"清理缓存失败：{ex.Message}";
                AppLog.Warn($"清理应用缓存失败: {ex.Message}");
            }
        }
        finally
        {
            _cacheOperationBusy = false;
            if (!_disposed) SetCacheOperationBusy(false);
        }
    }

    private async Task RefreshCacheSummaryAsync()
    {
        if (_disposed || _cacheOperationBusy) return;
        SetCacheOperationBusy(true);
        var generation = ++_cacheSummaryGeneration;
        CacheSummaryText.Text = "正在统计缓存占用…";
        try
        {
            var usage = await Task.Run(() => AppCacheManager.Inspect(AppPaths.DataRoot));
            if (_disposed || generation != _cacheSummaryGeneration) return;
            RenderCacheSummary(usage);
        }
        catch (Exception ex)
        {
            if (_disposed || generation != _cacheSummaryGeneration) return;
            CacheSummaryText.Text = "统计缓存占用失败。";
            AppLog.Warn($"统计应用缓存占用失败: {ex.Message}");
        }
        finally
        {
            if (!_disposed && generation == _cacheSummaryGeneration) SetCacheOperationBusy(false);
        }
    }

    private void RenderCacheSummary(AppCacheUsage usage, bool resetSelection = false)
    {
        var selected = SelectedCacheAreas();
        CacheAreaChoices.Children.Clear();
        foreach (var area in usage.Areas)
        {
            var enabled = area.Available && area.Files > 0;
            var box = new CheckBox
            {
                Tag = enabled ? area.Id : null,
                Content = area.Available
                    ? $"{area.Label}   {AppCacheManager.FormatBytes(area.Bytes)}（{area.Files} 个文件）"
                    : $"{area.Label}   目录不可安全访问，已跳过",
                IsEnabled = enabled && !_cacheOperationBusy,
                IsChecked = enabled && !resetSelection && selected.Contains(area.Id),
            };
            box.Click += CacheAreaChoice_Click;
            CacheAreaChoices.Children.Add(box);
        }
        CacheSummaryText.Text = $"合计 {AppCacheManager.FormatBytes(usage.TotalBytes)}（{usage.TotalFiles} 个文件）";
    }

    private void CacheAreaChoice_Click(object sender, RoutedEventArgs e) =>
        CacheClearSelectedButton.IsEnabled = !_cacheOperationBusy && SelectedCacheAreas().Count > 0;

    private void SetCacheOperationBusy(bool busy)
    {
        _cacheOperationBusy = busy;
        foreach (var box in CacheAreaChoices.Children.OfType<CheckBox>())
            box.IsEnabled = !busy && box.Tag is string;
        CacheRefreshButton.IsEnabled = !busy;
        CacheClearButton.IsEnabled = !busy;
        CacheClearSelectedButton.IsEnabled = !busy && SelectedCacheAreas().Count > 0;
    }

    private void DanmakuEnabledToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        SettingsStore.Current.Danmaku.Enabled = DanmakuEnabledToggle.IsOn;
        SettingsStore.RequestSave();
        AppLog.Info(DanmakuEnabledToggle.IsOn ? "已开启弹幕显示" : "已关闭弹幕显示");
    }

    private void DanmakuUseProxyToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        SettingsStore.Current.Danmaku.UseProxy = DanmakuUseProxyToggle.IsOn;
        SettingsStore.RequestSave();
        UpdateDanmakuProxyUi(DanmakuUseProxyToggle.IsOn);
    }

    private void DanmakuAutoManualMatchToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        SettingsStore.Current.Danmaku.AutoManualMatch = DanmakuAutoManualMatchToggle.IsOn;
        SettingsStore.RequestSave();
    }

    private void DanmakuShowMatchToastToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        SettingsStore.Current.Danmaku.ShowMatchToast = DanmakuShowMatchToastToggle.IsOn;
        SettingsStore.RequestSave();
    }

    private void DandanplayAppIdBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        var settings = SettingsStore.Current.Danmaku;
        var appId = (DandanplayAppIdBox.Text ?? string.Empty).Trim();
        if (appId.Any(char.IsControl))
        {
            DandanplayStatusText.Text = "AppId 包含非法字符，未保存";
            DandanplayAppIdBox.Text = settings.AppId;
            return;
        }
        settings.AppId = appId;
        settings.Normalize();
        DandanplayAppIdBox.Text = settings.AppId;
        SettingsStore.RequestSave();
    }

    private async void SaveDanmakuCredentialsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        var settings = SettingsStore.Current.Danmaku;
        var appId = (DandanplayAppIdBox.Text ?? string.Empty).Trim();
        if (appId.Any(char.IsControl))
        {
            DandanplayStatusText.Text = "AppId 包含非法字符，未保存";
            return;
        }
        settings.AppId = appId;
        var plainSecret = DandanplayAppSecretBox.Password ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(plainSecret))
        {
            SaveDanmakuCredentialsButton.IsEnabled = false;
            DandanplayStatusText.Text = "正在加密保存 AppSecret…";
            try
            {
                var protectedSecret = await Task.Run(() => DanmakuAccess.ProtectAppSecret(plainSecret));
                settings.AppSecretProtected = protectedSecret;
                DandanplayAppSecretBox.Password = string.Empty;
            }
            catch (SecretProtectionException ex)
            {
                DandanplayStatusText.Text = ex.Message;
                return;
            }
            catch
            {
                DandanplayStatusText.Text = "凭据加密失败，请稍后重试";
                return;
            }
            finally
            {
                SaveDanmakuCredentialsButton.IsEnabled = true;
            }
        }
        settings.Normalize();
        DandanplayAppIdBox.Text = settings.AppId;
        DandanplaySecretStatusText.Text = string.IsNullOrEmpty(settings.AppSecretProtected)
            ? "尚未保存 AppSecret"
            : "AppSecret 已加密保存（当前用户 DPAPI；留空保持不变）";
        SettingsStore.RequestSave();
        DandanplayStatusText.Text = "弹幕凭证已保存";
    }

    private async void TestDandanplayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        if (!string.IsNullOrWhiteSpace(DandanplayAppSecretBox.Password))
        {
            DandanplayStatusText.Text = "已输入新的 AppSecret，请先点击“保存凭证”再测试";
            return;
        }
        var snapshot = SettingsStore.Current.Danmaku.Clone();
        snapshot.AppId = (DandanplayAppIdBox.Text ?? string.Empty).Trim();
        snapshot.Normalize();
        if (!snapshot.UseProxy &&
            (snapshot.AppId.Length == 0 || string.IsNullOrWhiteSpace(snapshot.AppSecretProtected)))
        {
            DandanplayStatusText.Text = "请先填写 AppId / AppSecret 并保存，或启用内置代理模式";
            return;
        }
        TestDandanplayButton.IsEnabled = false;
        DandanplayStatusText.Text = "正在测试弹弹play 连接…";
        try
        {
            using var client = await Task.Run(() => DanmakuAccess.CreateClient(snapshot));
            if (client is null)
            {
                DandanplayStatusText.Text = "请先配置弹弹play 凭证或启用内置代理模式";
                return;
            }
            var response = await client.SearchEpisodesByTmdbAsync(206629L);
            DandanplayStatusText.Text = response.Animes.Count > 0
                ? $"连接成功：匹配 {response.Animes.Count} 部番剧"
                : "连接成功，但测试条目未返回番剧";
        }
        catch (SecretProtectionException ex)
        {
            DandanplayStatusText.Text = ex.Message;
        }
        catch (DandanplayApiException ex)
        {
            DandanplayStatusText.Text = $"连接失败：{ex.Message}";
            AppLog.Warn($"弹弹play 连接测试失败: status={ex.StatusCode?.ToString() ?? "-"}");
        }
        catch (Exception ex)
        {
            DandanplayStatusText.Text = "连接失败，请检查网络或凭证";
            AppLog.Warn($"弹弹play 连接测试异常: {ex.GetType().Name}");
        }
        finally
        {
            TestDandanplayButton.IsEnabled = true;
        }
    }

    private void DanmakuSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingUi || sender is not Slider slider) return;
        var settings = SettingsStore.Current.Danmaku;
        switch (slider.Name)
        {
            case nameof(DanmakuOpacitySlider):
                settings.Opacity = Math.Round(e.NewValue, 2);
                break;
            case nameof(DanmakuFontSizeSlider):
                settings.FontSize = Math.Round(e.NewValue, 0);
                break;
            case nameof(DanmakuSpeedSlider):
                settings.SpeedMultiplier = Math.Round(e.NewValue, 2);
                break;
            case nameof(DanmakuDisplayAreaSlider):
                settings.DisplayArea = Math.Round(e.NewValue, 2);
                break;
            case nameof(DanmakuMaxOnScreenSlider):
                settings.MaxOnScreen = (int)Math.Round(e.NewValue);
                break;
            case nameof(DanmakuStrokeSlider):
                settings.StrokeWidth = Math.Round(e.NewValue, 1);
                break;
            case nameof(DanmakuTimeOffsetSlider):
                settings.TimeOffsetSec = Math.Round(e.NewValue, 1);
                break;
            default:
                return;
        }
        settings.Normalize();
        UpdateDanmakuValueTexts(settings);
        SettingsStore.RequestSave();
    }

    private static readonly string[] DanmakuMatchOrderDefaults = ["TMDB_DATABASE", "TMDB_PATH", "HASH"];

    private void SyncDanmakuMatchOrderUi(string? priority)
    {
        var parsed = DanmakuMatcher.ParseMatchOrder(priority)
            .Select(method => method switch
            {
                DanmakuMatchMethod.TmdbDatabase => "TMDB_DATABASE",
                DanmakuMatchMethod.TmdbPath => "TMDB_PATH",
                DanmakuMatchMethod.Hash => "HASH",
                _ => string.Empty,
            })
            .Where(method => method.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        ApplyDanmakuMatchOrderUi(parsed);
    }

    private void ApplyDanmakuMatchOrderUi(IReadOnlyList<string> enabledOrder)
    {
        var rows = new (string Method, Grid Row, CheckBox Check, Button Up, Button Down)[]
        {
            ("TMDB_DATABASE", DanmakuMatchRowTmdbDatabase, DanmakuMatchTmdbDatabaseCheck,
                DanmakuMatchTmdbDatabaseUp, DanmakuMatchTmdbDatabaseDown),
            ("TMDB_PATH", DanmakuMatchRowTmdbPath, DanmakuMatchTmdbPathCheck,
                DanmakuMatchTmdbPathUp, DanmakuMatchTmdbPathDown),
            ("HASH", DanmakuMatchRowHash, DanmakuMatchHashCheck,
                DanmakuMatchHashUp, DanmakuMatchHashDown),
        };
        var order = enabledOrder
            .Concat(DanmakuMatchOrderDefaults.Where(method => !enabledOrder.Contains(method, StringComparer.Ordinal)))
            .ToList();
        DanmakuMatchOrderPanel.Children.Clear();
        foreach (var method in order)
        {
            var row = rows.First(item => item.Method == method);
            row.Row.Tag = method;
            DanmakuMatchOrderPanel.Children.Add(row.Row);
            var enabled = enabledOrder.Contains(method, StringComparer.Ordinal);
            row.Check.IsChecked = enabled;
            var index = enabled ? enabledOrder.ToList().IndexOf(method) : -1;
            row.Up.IsEnabled = enabled && index > 0;
            row.Down.IsEnabled = enabled && index >= 0 && index < enabledOrder.Count - 1;
        }
        TmdbPatternPanel.Visibility = enabledOrder.Contains("TMDB_PATH", StringComparer.Ordinal)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private List<string> CurrentDanmakuMatchOrder() =>
        DanmakuMatchOrderPanel.Children
            .OfType<FrameworkElement>()
            .Select(row => row.Tag as string)
            .Where(method => method is not null && DanmakuMatchOrderDefaults.Contains(method, StringComparer.Ordinal))
            .Select(method => method!)
            .ToList();

    private void CommitDanmakuMatchOrder(List<string> order)
    {
        var settings = SettingsStore.Current.Danmaku;
        settings.MatchPriority = string.Join(",", order);
        SettingsStore.RequestSave();
        ApplyDanmakuMatchOrderUi(order);
        DanmakuMatchStatusText.Text = order.Count == 0
            ? "自动匹配已关闭，仍可手动选择剧集"
            : "弹幕匹配顺序已保存";
    }

    private void DanmakuMatchCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        var checks = new Dictionary<string, CheckBox>(StringComparer.Ordinal)
        {
            ["TMDB_DATABASE"] = DanmakuMatchTmdbDatabaseCheck,
            ["TMDB_PATH"] = DanmakuMatchTmdbPathCheck,
            ["HASH"] = DanmakuMatchHashCheck,
        };
        var order = CurrentDanmakuMatchOrder()
            .Where(method => checks[method].IsChecked == true)
            .ToList();
        CommitDanmakuMatchOrder(order);
    }

    private void DanmakuMatchMoveUp_Click(object sender, RoutedEventArgs e) =>
        MoveDanmakuMatchOrder(sender, -1);

    private void DanmakuMatchMoveDown_Click(object sender, RoutedEventArgs e) =>
        MoveDanmakuMatchOrder(sender, 1);

    private void MoveDanmakuMatchOrder(object sender, int delta)
    {
        if (_syncingUi || sender is not Button { Tag: string method }) return;
        var settings = SettingsStore.Current.Danmaku;
        var order = CurrentDanmakuMatchOrder()
            .Where(item => DanmakuMatcher.ParseMatchOrder(settings.MatchPriority)
                .Select(ToDanmakuMatchMethod).Contains(item, StringComparer.Ordinal))
            .ToList();
        var index = order.IndexOf(method);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= order.Count) return;
        (order[index], order[target]) = (order[target], order[index]);
        CommitDanmakuMatchOrder(order);
    }

    private static string ToDanmakuMatchMethod(DanmakuMatchMethod method) => method switch
    {
        DanmakuMatchMethod.TmdbDatabase => "TMDB_DATABASE",
        DanmakuMatchMethod.TmdbPath => "TMDB_PATH",
        DanmakuMatchMethod.Hash => "HASH",
        _ => string.Empty,
    };

    private void DanmakuRemoteHashCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        var server = ReferenceEquals(sender, DanmakuMediaServerHashCheck);
        var label = server ? "Jellyfin 和 Emby" : "WebDAV 和 SMB";
        var enabled = (server ? DanmakuMediaServerHashCheck : DanmakuRemoteHashCheck).IsChecked == true;
        if (server) SettingsStore.Current.Danmaku.AllowMediaServerHash = enabled;
        else SettingsStore.Current.Danmaku.AllowRemoteHash = enabled;
        SettingsStore.RequestSave();
        DanmakuMatchStatusText.Text = enabled
            ? $"下次使用哈希匹配时允许读取 {label} 视频"
            : $"已关闭 {label} 视频哈希取样";
    }

    private void TmdbIdPatternBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        var settings = SettingsStore.Current.Danmaku;
        var pattern = (TmdbIdPatternBox.Text ?? string.Empty).Trim();
        if (!DanmakuMatcher.IsValidTmdbMatchPattern(pattern))
        {
            TmdbPatternStatusText.Text = "正则无效或超过 64 字符，未保存";
            return;
        }
        settings.TmdbIdPattern = pattern;
        TmdbIdPatternBox.Text = pattern;
        TmdbPatternStatusText.Text = "正则已保存";
        SettingsStore.RequestSave();
    }

    /// <summary>弹幕滑块与字幕样式滑块的取值范围在代码中设置，避免 XAML 小数属性在 NativeAOT 下解析异常。</summary>
    private void ConfigureDanmakuSliderRanges()
    {
        var previousSyncing = _syncingUi;
        _syncingUi = true;
        try
        {
            DanmakuOpacitySlider.Minimum = 0.2;
            DanmakuOpacitySlider.Maximum = 1.0;
            DanmakuOpacitySlider.StepFrequency = 0.05;
            DanmakuFontSizeSlider.Minimum = 0;
            DanmakuFontSizeSlider.Maximum = 48;
            DanmakuFontSizeSlider.StepFrequency = 1;
            DanmakuSpeedSlider.Minimum = 0.5;
            DanmakuSpeedSlider.Maximum = 2.0;
            DanmakuSpeedSlider.StepFrequency = 0.05;
            DanmakuDisplayAreaSlider.Minimum = 0.3;
            DanmakuDisplayAreaSlider.Maximum = 1.0;
            DanmakuDisplayAreaSlider.StepFrequency = 0.05;
            DanmakuMaxOnScreenSlider.Minimum = 0;
            DanmakuMaxOnScreenSlider.Maximum = DanmakuRenderEngine.MaxOnScreenHardLimit;
            DanmakuMaxOnScreenSlider.StepFrequency = 1;
            DanmakuStrokeSlider.Minimum = 0;
            DanmakuStrokeSlider.Maximum = 6;
            DanmakuStrokeSlider.StepFrequency = 0.5;
            DanmakuTimeOffsetSlider.Minimum = -5;
            DanmakuTimeOffsetSlider.Maximum = 5;
            DanmakuTimeOffsetSlider.StepFrequency = 0.5;
        }
        finally
        {
            _syncingUi = previousSyncing;
        }
    }

    private void ConfigureSubtitleSliderRanges()
    {
        var previousSyncing = _syncingUi;
        _syncingUi = true;
        try
        {
            SubtitleScaleSlider.Minimum = SubtitleStyle.MinScale;
            SubtitleScaleSlider.Maximum = SubtitleStyle.MaxScale;
            SubtitleScaleSlider.StepFrequency = 0.1;
            SubtitleBorderSlider.Minimum = SubtitleStyle.MinBorderSize;
            SubtitleBorderSlider.Maximum = SubtitleStyle.MaxBorderSize;
            SubtitleBorderSlider.StepFrequency = 0.1;
        }
        finally
        {
            _syncingUi = previousSyncing;
        }
    }

    private void UpdateDanmakuProxyUi(bool useProxy)
    {
        DanmakuDirectPanel.Opacity = useProxy ? 0.55 : 1.0;
    }

    private void UpdateDanmakuValueTexts(DanmakuSettings settings)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        DanmakuOpacityValueText.Text = $"{Math.Round(settings.Opacity * 100):0}%";
        DanmakuFontSizeValueText.Text = settings.FontSize <= 0
            ? "随画面"
            : settings.FontSize.ToString("0", inv) + " DIP";
        DanmakuSpeedValueText.Text = settings.SpeedMultiplier.ToString("0.0#", inv) + "x";
        DanmakuDisplayAreaValueText.Text = $"{Math.Round(settings.DisplayArea * 100):0}%";
        DanmakuMaxOnScreenValueText.Text = settings.MaxOnScreen <= 0
            ? "自动（最多 5000）"
            : settings.MaxOnScreen.ToString(inv);
        DanmakuStrokeValueText.Text = settings.StrokeWidth <= 0
            ? "无描边"
            : settings.StrokeWidth.ToString("0.0", inv) + (settings.FontSize <= 0 ? "（随字号）" : " DIP");
        DanmakuTimeOffsetValueText.Text = settings.TimeOffsetSec switch
        {
            > 0 => "推迟 " + settings.TimeOffsetSec.ToString("0.0", inv) + " 秒",
            < 0 => "提前 " + (-settings.TimeOffsetSec).ToString("0.0", inv) + " 秒",
            _ => "同步",
        };
    }

    private void CommitTrackPattern(bool isSubtitle)
    {
        var box = isSubtitle ? DefaultSubtitlePatternBox : DefaultAudioPatternBox;
        var subtitle = SettingsStore.Current.Subtitle;
        if (isSubtitle)
        {
            subtitle.DefaultSubtitleTrackPattern = box.Text ?? string.Empty;
        }
        else
        {
            subtitle.DefaultAudioTrackPattern = box.Text ?? string.Empty;
        }
        subtitle.Normalize();
        var normalized = isSubtitle
            ? subtitle.DefaultSubtitleTrackPattern
            : subtitle.DefaultAudioTrackPattern;
        if (!string.Equals(box.Text, normalized, StringComparison.Ordinal))
        {
            box.Text = normalized;
        }
        SettingsStore.RequestSave();
    }

    private static string SelectedTag(ComboBox combo, string fallback) =>
        combo.SelectedItem is ComboBoxItem { Tag: string tag } ? tag : fallback;
}
