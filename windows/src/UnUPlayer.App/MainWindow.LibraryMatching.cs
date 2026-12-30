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
    private async void LibraryAutoScrapeButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var show = _activeLibraryShow;
            if (show is null || _libraryScrapeBusy) return;
            if (!SettingsStore.Current.Library.RecognizeAnime)
            {
                LibraryDetailStatusText.Text = "已在设置中关闭番剧识别与在线刮削，请先在「设置 → 番剧识别与在线刮削」开启。";
                return;
            }
            await RunLibraryScrapeAsync(show, manual: false, subjectId: null);
        }
        catch (Exception ex)
        {
            AppLog.Error("自动匹配发生异常", ex);
            LibraryDetailStatusText.Text = "在线刮削失败";
        }
    }

    private async void LibraryManualMatchButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var show = _activeLibraryShow;
            if (show is null || _libraryScrapeBusy || _libraryMatchDialog is not null) return;
            if (!SettingsStore.Current.Library.RecognizeAnime)
            {
                LibraryDetailStatusText.Text = "已在设置中关闭番剧识别与在线刮削，请先在「设置 → 番剧识别与在线刮削」开启。";
                return;
            }
            var subjectId = await ShowBangumiMatchDialogAsync(show);
            if (subjectId is null) return;
            if (_activeLibraryShow?.Id != show.Id) return;
            await RunLibraryScrapeAsync(show, manual: true, subjectId);
        }
        catch (Exception ex)
        {
            AppLog.Error("手动匹配 Bangumi 发生异常", ex);
            LibraryDetailStatusText.Text = "手动匹配失败";
        }
    }

    private async void LibraryTmdbMatchButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var show = _activeLibraryShow;
            if (show is null || _libraryScrapeBusy || _libraryMatchDialog is not null) return;
            if (!SettingsStore.Current.Library.RecognizeAnime)
            {
                LibraryDetailStatusText.Text = "已在设置中关闭番剧识别与在线刮削，请先在「设置 → 番剧识别与在线刮削」开启。";
                return;
            }
            var tmdbId = await ShowTmdbMatchDialogAsync(show);
            if (tmdbId is null) return;
            if (_activeLibraryShow?.Id != show.Id) return;
            await RunLibraryTmdbManualMatchAsync(show, tmdbId.Value);
        }
        catch (Exception ex)
        {
            AppLog.Error("手动匹配 TMDB 发生异常", ex);
            LibraryDetailStatusText.Text = "手动匹配失败";
        }
    }

    private async Task RunLibraryTmdbManualMatchAsync(LibraryShowRecord show, long tmdbId)
    {
        if (_libraryScrapeBusy) return;
        CancelEpisodeThumbnailGeneration();
        var detailGeneration = _libraryDetailGeneration;
        _libraryScrapeBusy = true;
        UpdateLibraryWallState();
        SetLibraryScrapeButtonsEnabled(false);
        var cts = new CancellationTokenSource();
        _libraryScrapeCts = cts;
        LibraryDetailStatusText.Text = "正在获取所选 TMDB 条目…";
        LibraryTmdbScrapeOutcome? outcome;
        try
        {
            using var api = new TmdbGatewayClient();
            using var posterCache = new LibraryPosterCache(AppPaths.LibraryPosterCacheDir);
            outcome = await LibraryTmdbScrapeService.MatchShowAsync(show, api, posterCache, tmdbId, cts.Token);
        }
        catch (OperationCanceledException)
        {
            outcome = null;
        }
        catch (Exception ex)
        {
            AppLog.Error("番剧 TMDB 手动匹配发生异常", ex);
            outcome = new LibraryTmdbScrapeOutcome(LibraryScrapeOutcomeKind.Failed, null, "TMDB 刮削失败", false);
        }
        finally
        {
            if (ReferenceEquals(_libraryScrapeCts, cts)) _libraryScrapeCts = null;
            cts.Dispose();
            _libraryScrapeBusy = false;
            SetLibraryScrapeButtonsEnabled(true);
            UpdateLibraryWallState();
        }
        if (_currentPage != "library" ||
            _libraryDetailGeneration != detailGeneration ||
            _activeLibraryShow?.Id != show.Id)
        {
            return;
        }
        if (outcome is null)
        {
            LibraryDetailStatusText.Text = "已停止在线刮削";
            return;
        }
        if (outcome.Kind == LibraryScrapeOutcomeKind.Applied)
        {
            AppLog.Info($"番剧 TMDB 手动匹配完成: tmdb={outcome.TmdbId} poster={outcome.PosterDownloaded}");
            await OpenLibraryShowAsync(show.Id, SelectedLibrarySeason(show)?.SeasonNumber);
            if (_currentPage == "library" && _activeLibraryShow?.Id == show.Id)
            {
                LibraryDetailStatusText.Text = outcome.Message;
            }
            return;
        }
        LibraryDetailStatusText.Text = outcome.Message;
    }

    private async void LibraryShowOverrideButton_Click(object sender, RoutedEventArgs e)
    {
        var show = _activeLibraryShow;
        if (show is null || _libraryMatchDialog is not null) return;
        var identityKey = ShowOverrideIdentity.KeyFor(show.TmdbId, show.LibraryId, show.ShowPath);
        await ShowShowOverrideDialogAsync(show, identityKey);
    }

    private async Task ShowShowOverrideDialogAsync(LibraryShowRecord show, string identityKey)
    {
        var generation = _libraryDetailGeneration;
        bool IsCurrent() => !_disposed && !_hiddenToTray && _currentPage == "library" &&
            _libraryDetailGeneration == generation && _activeLibraryShow?.Id == show.Id && _libraryMatchDialog is null;

        ShowOverrideSettings loaded;
        try
        {
            loaded = await Task.Run(() => SourcesStore.GetShowOverride(identityKey)) ?? new ShowOverrideSettings();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"读取节目专属设置失败: {ex.GetType().Name}");
            if (IsCurrent()) LibraryDetailStatusText.Text = "读取本部专属设置失败";
            return;
        }
        if (!IsCurrent()) return;

        var global = SettingsStore.Current.Danmaku.Clone();
        global.Normalize();
        var local = loaded;
        var syncing = false;
        var saveLock = new object();
        var pendingPatches = new Dictionary<ShowOverrideField, ShowOverridePatch>();
        var pendingReset = false;
        var saving = false;
        var writer = Task.CompletedTask;
        var statusText = new TextBlock
        {
            Text = "「" + show.Title + "」未自定义的项跟随全局；调整后自动保存，仅影响本节目。",
            FontSize = 12,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
        };
        var fieldsPanel = new StackPanel { Spacing = 10, MinWidth = 480 };
        var syncActions = new List<Action>();

        void DrainPersist()
        {
            while (true)
            {
                bool reset;
                List<ShowOverridePatch> patches;
                lock (saveLock)
                {
                    if (!pendingReset && pendingPatches.Count == 0)
                    {
                        saving = false;
                        return;
                    }
                    reset = pendingReset;
                    pendingReset = false;
                    patches = pendingPatches.Values.ToList();
                    pendingPatches.Clear();
                }
                try
                {
                    if (reset) SourcesStore.ClearShowOverride(identityKey);
                    if (patches.Count > 0)
                    {
                        SourcesStore.ApplyShowOverridePatches(
                            identityKey,
                            patches,
                            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    }
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"保存节目专属设置失败: {ex.GetType().Name}");
                }
            }
        }

        void StartWriterLocked()
        {
            if (saving) return;
            saving = true;
            writer = Task.Run(DrainPersist);
        }

        void QueuePatch(ShowOverridePatch patch)
        {
            lock (saveLock)
            {
                // 按字段合并待写补丁：滑块连续拖动只保留最新值，写入时只修改该字段，不覆盖其他窗口的修改。
                pendingPatches[patch.Field] = patch;
                StartWriterLocked();
            }
        }

        void QueueReset()
        {
            lock (saveLock)
            {
                pendingPatches.Clear();
                pendingReset = true;
                StartWriterLocked();
            }
        }

        static ShowOverridePatch CreateNumberPatch(ShowOverrideField field, double value) =>
            field == ShowOverrideField.MaxOnScreen
                ? new ShowOverridePatch(field, Integer: (int)Math.Round(value))
                : new ShowOverridePatch(field, Number: value);

        void AddSlider(
            string label,
            ShowOverrideField field,
            double min,
            double max,
            double step,
            double globalValue,
            Func<ShowOverrideSettings, double?> get,
            Func<ShowOverrideSettings, double?, ShowOverrideSettings> set,
            Func<double, string> format)
        {
            var row = new StackPanel { Spacing = 2 };
            var header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var custom = new CheckBox { Content = label, IsChecked = get(local) is not null };
            var valueText = new TextBlock { FontSize = 12, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(valueText, 1);
            header.Children.Add(custom);
            header.Children.Add(valueText);
            var slider = new Slider { Minimum = min, Maximum = max, StepFrequency = step };
            row.Children.Add(header);
            row.Children.Add(slider);

            void SyncRow()
            {
                var previous = syncing;
                syncing = true;
                try
                {
                    var hasOverride = get(local) is not null;
                    custom.IsChecked = hasOverride;
                    slider.IsEnabled = hasOverride;
                    var value = get(local) ?? globalValue;
                    slider.Value = Math.Clamp(value, min, max);
                    valueText.Text = format(value);
                }
                finally
                {
                    syncing = previous;
                }
            }

            custom.Checked += (_, _) =>
            {
                if (syncing) return;
                var value = get(local) ?? Math.Clamp(slider.Value, min, max);
                local = set(local, value);
                SyncRow();
                QueuePatch(CreateNumberPatch(field, value));
            };
            custom.Unchecked += (_, _) =>
            {
                if (syncing) return;
                local = set(local, null);
                SyncRow();
                QueuePatch(new ShowOverridePatch(field));
            };
            slider.ValueChanged += (_, args) =>
            {
                if (syncing || custom.IsChecked != true) return;
                local = set(local, args.NewValue);
                var value = get(local) ?? args.NewValue;
                valueText.Text = format(value);
                QueuePatch(CreateNumberPatch(field, value));
            };
            syncActions.Add(SyncRow);
            fieldsPanel.Children.Add(row);
        }

        AddSlider("不透明度", ShowOverrideField.Opacity, 0.2, 1.0, 0.05, global.Opacity,
            o => o.DanmakuOpacity,
            (o, v) => o with { DanmakuOpacity = v },
            v => $"{Math.Round(v * 100):0}%");
        AddSlider("字号", ShowOverrideField.FontSize, 0, 48, 1, global.FontSize,
            o => o.DanmakuFontSize,
            (o, v) => o with { DanmakuFontSize = v },
            v => v <= 0 ? "随画面" : v.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " DIP");
        AddSlider("显示区域", ShowOverrideField.DisplayArea, 0.3, 1.0, 0.05, global.DisplayArea,
            o => o.DanmakuDisplayArea,
            (o, v) => o with { DanmakuDisplayArea = v },
            v => $"{Math.Round(v * 100):0}%");
        AddSlider("滚动速度", ShowOverrideField.SpeedMultiplier, 0.5, 2.0, 0.05, global.SpeedMultiplier,
            o => o.DanmakuSpeedMultiplier,
            (o, v) => o with { DanmakuSpeedMultiplier = v },
            v => v.ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture) + "x");
        AddSlider("同屏上限", ShowOverrideField.MaxOnScreen, 0,
            DanmakuSettings.DensitySliderLimit(Math.Max(global.MaxOnScreen, local.DanmakuMaxOnScreen ?? 0)),
            1, global.MaxOnScreen,
            o => o.DanmakuMaxOnScreen,
            (o, v) => o with { DanmakuMaxOnScreen = v is null ? null : (int)Math.Round(v.Value) },
            v => v <= 0 ? "自动（最多 5000）" : ((int)Math.Round(v)).ToString(System.Globalization.CultureInfo.InvariantCulture));
        AddSlider("描边粗细", ShowOverrideField.StrokeWidth, 0, 6, 0.5, global.StrokeWidth,
            o => o.DanmakuStrokeWidth,
            (o, v) => o with { DanmakuStrokeWidth = v },
            v => v <= 0 ? "无描边" : v.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " DIP");
        AddSlider("时间偏移", ShowOverrideField.TimeOffsetSec, -5, 5, 0.5, global.TimeOffsetSec,
            o => o.DanmakuTimeOffsetSec,
            (o, v) => o with { DanmakuTimeOffsetSec = v },
            v => v switch
            {
                > 0 => "推迟 " + v.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " 秒",
                < 0 => "提前 " + (-v).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " 秒",
                _ => "同步",
            });

        void AddToggle(
            string label,
            ShowOverrideField field,
            bool globalValue,
            Func<ShowOverrideSettings, bool?> get,
            Func<ShowOverrideSettings, bool?, ShowOverrideSettings> set)
        {
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var labelText = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
            var custom = new CheckBox { Content = "自定义" };
            var valueCheck = new CheckBox { Content = "隐藏" };
            Grid.SetColumn(custom, 1);
            Grid.SetColumn(valueCheck, 2);
            row.Children.Add(labelText);
            row.Children.Add(custom);
            row.Children.Add(valueCheck);

            void SyncRow()
            {
                var previous = syncing;
                syncing = true;
                try
                {
                    var hasOverride = get(local) is not null;
                    custom.IsChecked = hasOverride;
                    valueCheck.IsEnabled = hasOverride;
                    valueCheck.IsChecked = get(local) ?? globalValue;
                }
                finally
                {
                    syncing = previous;
                }
            }

            custom.Checked += (_, _) =>
            {
                if (syncing) return;
                var value = get(local) ?? valueCheck.IsChecked == true;
                local = set(local, value);
                SyncRow();
                QueuePatch(new ShowOverridePatch(field, Flag: value));
            };
            custom.Unchecked += (_, _) =>
            {
                if (syncing) return;
                local = set(local, null);
                SyncRow();
                QueuePatch(new ShowOverridePatch(field));
            };
            valueCheck.Checked += (_, _) =>
            {
                if (syncing || custom.IsChecked != true) return;
                local = set(local, true);
                QueuePatch(new ShowOverridePatch(field, Flag: true));
            };
            valueCheck.Unchecked += (_, _) =>
            {
                if (syncing || custom.IsChecked != true) return;
                local = set(local, false);
                QueuePatch(new ShowOverridePatch(field, Flag: false));
            };
            syncActions.Add(SyncRow);
            fieldsPanel.Children.Add(row);
        }

        AddToggle("隐藏滚动弹幕", ShowOverrideField.HideScroll, global.HideScroll,
            o => o.DanmakuHideScroll,
            (o, v) => o with { DanmakuHideScroll = v });
        AddToggle("隐藏顶部弹幕", ShowOverrideField.HideTop, global.HideTop,
            o => o.DanmakuHideTop,
            (o, v) => o with { DanmakuHideTop = v });
        AddToggle("隐藏底部弹幕", ShowOverrideField.HideBottom, global.HideBottom,
            o => o.DanmakuHideBottom,
            (o, v) => o with { DanmakuHideBottom = v });

        var dialog = new ContentDialog
        {
            Title = "本部专属设置：" + show.Title,
            Content = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    statusText,
                    new ScrollViewer
                    {
                        MaxHeight = 420,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                        Content = fieldsPanel,
                    },
                },
            },
            PrimaryButtonText = "完成",
            SecondaryButtonText = "恢复跟随全局",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot,
        };
        foreach (var sync in syncActions) sync();
        dialog.SecondaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            local = new ShowOverrideSettings();
            foreach (var sync in syncActions) sync();
            statusText.Text = "已恢复跟随全局设置。";
            QueueReset();
        };
        _libraryMatchDialog = dialog;
        try
        {
            try
            {
                await dialog.ShowAsync();
            }
            catch (Exception ex)
            {
                AppLog.Warn($"打开本部专属设置对话框失败: {ex.GetType().Name}");
            }
            Task latestWriter;
            lock (saveLock) latestWriter = writer;
            try
            {
                await latestWriter;
            }
            catch
            {
            }
        }
        finally
        {
            // 等本轮最后写库完成后再释放对话框忙标记，避免快速重开读到旧覆盖。
            if (ReferenceEquals(_libraryMatchDialog, dialog)) _libraryMatchDialog = null;
        }
    }

    private async Task RunLibraryScrapeAsync(LibraryShowRecord show, bool manual, long? subjectId)
    {
        if (_libraryScrapeBusy) return;
        CancelEpisodeThumbnailGeneration();
        var detailGeneration = _libraryDetailGeneration;
        _libraryScrapeBusy = true;
        UpdateLibraryWallState();
        SetLibraryScrapeButtonsEnabled(false);
        var cts = new CancellationTokenSource();
        _libraryScrapeCts = cts;
        LibraryDetailStatusText.Text = manual ? "正在获取所选 Bangumi 条目…" : "正在在线匹配 Bangumi 与 TMDB…";
        LibraryScrapeOutcome? outcome;
        LibraryTmdbScrapeOutcome? tmdbOutcome = null;
        try
        {
            using var api = new BangumiScrapeClient();
            using var posterCache = new LibraryPosterCache(AppPaths.LibraryPosterCacheDir);
            outcome = await LibraryScrapeService.ScrapeShowAsync(
                show,
                api,
                posterCache,
                manual,
                subjectId,
                cts.Token,
                uniqueAutoApply: SettingsStore.Current.Library.ScrapeUniqueAutoApply);
            if (!manual && outcome.Kind != LibraryScrapeOutcomeKind.Failed)
            {
                LibraryDetailStatusText.Text = "正在补全 TMDB…";
                var refreshed = await Task.Run(() => SourcesStore.GetLibraryShow(show.Id), cts.Token);
                if (refreshed is not null)
                {
                    using var tmdb = new TmdbGatewayClient();
                    tmdbOutcome = await LibraryTmdbScrapeService.EnrichShowAsync(
                        refreshed,
                        tmdb,
                        posterCache,
                        cts.Token,
                        uniqueAutoApply: SettingsStore.Current.Library.ScrapeUniqueAutoApply);
                }
            }
        }
        catch (OperationCanceledException)
        {
            outcome = null;
        }
        catch (Exception ex)
        {
            AppLog.Error("番剧在线刮削发生异常", ex);
            outcome = new LibraryScrapeOutcome(LibraryScrapeOutcomeKind.Failed, null, "在线刮削失败", false);
        }
        finally
        {
            if (ReferenceEquals(_libraryScrapeCts, cts)) _libraryScrapeCts = null;
            cts.Dispose();
            _libraryScrapeBusy = false;
            SetLibraryScrapeButtonsEnabled(true);
            UpdateLibraryWallState();
        }
        if (_currentPage != "library" ||
            _libraryDetailGeneration != detailGeneration ||
            _activeLibraryShow?.Id != show.Id)
        {
            return;
        }
        if (outcome is null)
        {
            LibraryDetailStatusText.Text = "已停止在线刮削";
            return;
        }
        var applied = outcome.Kind == LibraryScrapeOutcomeKind.Applied ||
            tmdbOutcome?.Kind == LibraryScrapeOutcomeKind.Applied;
        if (applied)
        {
            var message = ComposeLibraryScrapeMessage(outcome, tmdbOutcome);
            AppLog.Info($"番剧在线刮削完成: subject={outcome.SubjectId} tmdb={tmdbOutcome?.TmdbId} " +
                        $"poster={outcome.PosterDownloaded || tmdbOutcome?.PosterDownloaded == true}");
            await OpenLibraryShowAsync(show.Id, SelectedLibrarySeason(show)?.SeasonNumber);
            if (_currentPage == "library" && _activeLibraryShow?.Id == show.Id)
            {
                LibraryDetailStatusText.Text = message;
            }
            return;
        }
        LibraryDetailStatusText.Text = ComposeLibraryScrapeMessage(outcome, tmdbOutcome);
    }

    private static string ComposeLibraryScrapeMessage(
        LibraryScrapeOutcome bangumi,
        LibraryTmdbScrapeOutcome? tmdb)
    {
        if (tmdb is null) return bangumi.Message;
        var bangumiApplied = bangumi.Kind == LibraryScrapeOutcomeKind.Applied;
        var tmdbApplied = tmdb.Kind == LibraryScrapeOutcomeKind.Applied;
        if (bangumiApplied && tmdbApplied) return $"{bangumi.Message}；{tmdb.Message}";
        if (tmdbApplied) return tmdb.Message;
        if (bangumiApplied)
        {
            return tmdb.Kind switch
            {
                LibraryScrapeOutcomeKind.Locked => $"{bangumi.Message}；TMDB 已锁定手动匹配",
                LibraryScrapeOutcomeKind.NoMatch or LibraryScrapeOutcomeKind.NotFound =>
                    $"{bangumi.Message}；未找到 TMDB 条目",
                LibraryScrapeOutcomeKind.Failed => $"{bangumi.Message}；TMDB 补全失败",
                _ => $"{bangumi.Message}；{tmdb.Message}",
            };
        }
        if (bangumi.Kind == LibraryScrapeOutcomeKind.NoMatch &&
            tmdb.Kind == LibraryScrapeOutcomeKind.NoMatch)
        {
            return "未找到匹配的 Bangumi 或 TMDB 条目";
        }
        return tmdb.Message;
    }

    private void SetLibraryScrapeButtonsEnabled(bool enabled)
    {
        var allow = enabled && !_libraryMaintenanceBusy && _activeLibraryShow is { IsScanPreview: false } &&
            LibraryCommunityOverlay.Visibility != Visibility.Visible;
        LibraryAutoScrapeButton.IsEnabled = allow;
        LibraryManualMatchButton.IsEnabled = allow;
        LibraryTmdbMatchButton.IsEnabled = allow;
        UpdateLibraryCommunityButtonState();
        UpdateLibraryThumbnailButtonState();
        UpdateLibraryMaintenanceMenuState();
    }

    private async Task<long?> ShowBangumiMatchDialogAsync(LibraryShowRecord show)
    {
        if (_libraryMatchDialog is not null) return null;
        var searchBox = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(show.OriginalTitle) ? show.Title : show.OriginalTitle,
            PlaceholderText = "输入番剧名称搜索 Bangumi",
            VerticalAlignment = VerticalAlignment.Center,
        };
        var searchButton = new Button
        {
            Content = "搜索",
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var searchRow = new Grid();
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        searchRow.Children.Add(searchBox);
        searchRow.Children.Add(searchButton);
        Grid.SetColumn(searchButton, 1);

        var statusText = new TextBlock
        {
            Text = "输入关键词搜索 Bangumi 动画条目，选择候选后点击「应用匹配」。",
            FontSize = 12,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
        };
        var resultList = new ListView
        {
            Height = 280,
            SelectionMode = ListViewSelectionMode.Single,
            IsItemClickEnabled = false,
        };
        var panel = new StackPanel { Spacing = 10, MinWidth = 460 };
        panel.Children.Add(searchRow);
        panel.Children.Add(statusText);
        panel.Children.Add(resultList);

        var results = new List<BangumiScrapeSubject>();
        long? selectedId = null;
        var dialog = new ContentDialog
        {
            Title = $"手动匹配 Bangumi：{show.Title}",
            Content = panel,
            PrimaryButtonText = "应用匹配",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            XamlRoot = RootGrid.XamlRoot,
        };
        var searchCts = new CancellationTokenSource();
        var dialogClosed = false;
        var searchActive = false;
        var searchCtsDisposed = false;
        void DisposeSearchCtsIfIdle()
        {
            if (!dialogClosed || searchActive || searchCtsDisposed) return;
            searchCtsDisposed = true;
            try
            {
                searchCts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }
        _libraryMatchDialog = dialog;
        dialog.Closing += (_, _) =>
        {
            dialogClosed = true;
            if (!searchCtsDisposed)
            {
                try
                {
                    searchCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
            DisposeSearchCtsIfIdle();
        };
        resultList.SelectionChanged += (_, _) =>
        {
            var index = resultList.SelectedIndex;
            dialog.IsPrimaryButtonEnabled = index >= 0 && index < results.Count;
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var index = resultList.SelectedIndex;
            if (index < 0 || index >= results.Count)
            {
                args.Cancel = true;
                statusText.Text = "请先选择一个候选条目";
                return;
            }
            selectedId = results[index].SubjectId;
        };
        searchButton.Click += async (_, _) =>
        {
            if (!searchButton.IsEnabled) return;
            var keyword = (searchBox.Text ?? string.Empty).Trim();
            if (keyword.Length == 0)
            {
                statusText.Text = "请输入搜索关键词";
                return;
            }
            searchActive = true;
            searchButton.IsEnabled = false;
            resultList.IsEnabled = false;
            dialog.IsPrimaryButtonEnabled = false;
            selectedId = null;
            results.Clear();
            resultList.Items.Clear();
            statusText.Text = "正在搜索 Bangumi…";
            try
            {
                using var api = new BangumiScrapeClient();
                var found = await api.SearchAsync(keyword, 10, searchCts.Token);
                if (searchCts.IsCancellationRequested) return;
                foreach (var subject in found)
                {
                    results.Add(subject);
                    resultList.Items.Add(FormatBangumiCandidate(subject));
                }
                statusText.Text = found.Count == 0
                    ? "未找到相关动画条目，可尝试更换关键词。"
                    : $"找到 {found.Count} 个候选，选择一个后点击「应用匹配」。";
            }
            catch (OperationCanceledException)
            {
                // 对话框关闭时取消搜索。
            }
            catch (BangumiApiException ex)
            {
                if (!searchCts.IsCancellationRequested) statusText.Text = "搜索失败：" + ex.Message;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Bangumi 搜索失败: {ex.GetType().Name}");
                if (!searchCts.IsCancellationRequested) statusText.Text = "搜索失败，请稍后重试。";
            }
            finally
            {
                if (!searchCtsDisposed && !searchCts.IsCancellationRequested)
                {
                    searchButton.IsEnabled = true;
                    resultList.IsEnabled = true;
                    dialog.IsPrimaryButtonEnabled = resultList.SelectedIndex >= 0 &&
                        resultList.SelectedIndex < results.Count;
                }
                searchActive = false;
                DisposeSearchCtsIfIdle();
            }
        };

        try
        {
            var result = await dialog.ShowAsync();
            return result == ContentDialogResult.Primary ? selectedId : null;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"打开手动匹配对话框失败: {ex.GetType().Name}");
            return null;
        }
        finally
        {
            dialogClosed = true;
            if (!searchCtsDisposed)
            {
                try
                {
                    searchCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
            DisposeSearchCtsIfIdle();
            if (ReferenceEquals(_libraryMatchDialog, dialog)) _libraryMatchDialog = null;
        }
    }

    private static string FormatBangumiCandidate(BangumiScrapeSubject subject)
    {
        var title = subject.Title;
        if (!string.IsNullOrWhiteSpace(subject.OriginalTitle) &&
            !string.Equals(subject.OriginalTitle, subject.Title, StringComparison.Ordinal))
        {
            title += $" / {subject.OriginalTitle}";
        }
        var parts = new List<string> { title };
        if (!string.IsNullOrWhiteSpace(subject.Date))
        {
            var date = subject.Date!.Trim();
            parts.Add(date.Length >= 4 ? date[..4] : date);
        }
        if (subject.EpisodeCount is int episodes) parts.Add($"{episodes} 集");
        if (subject.Rating is double rating) parts.Add($"★ {rating:0.0}");
        return string.Join(" · ", parts);
    }

    private async Task<long?> ShowTmdbMatchDialogAsync(LibraryShowRecord show)
    {
        if (_libraryMatchDialog is not null) return null;
        var searchBox = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(show.OriginalTitle) ? show.Title : show.OriginalTitle,
            PlaceholderText = "输入番剧名称搜索 TMDB",
            VerticalAlignment = VerticalAlignment.Center,
        };
        var searchButton = new Button
        {
            Content = "搜索",
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var searchRow = new Grid();
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        searchRow.Children.Add(searchBox);
        searchRow.Children.Add(searchButton);
        Grid.SetColumn(searchButton, 1);

        var statusText = new TextBlock
        {
            Text = "输入关键词搜索 TMDB 剧集，选择候选后点击「应用匹配」。",
            FontSize = 12,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
        };
        var resultList = new ListView
        {
            Height = 280,
            SelectionMode = ListViewSelectionMode.Single,
            IsItemClickEnabled = false,
        };
        var panel = new StackPanel { Spacing = 10, MinWidth = 460 };
        panel.Children.Add(searchRow);
        panel.Children.Add(statusText);
        panel.Children.Add(resultList);

        var results = new List<TmdbTvCandidate>();
        long? selectedId = null;
        var dialog = new ContentDialog
        {
            Title = $"手动匹配 TMDB：{show.Title}",
            Content = panel,
            PrimaryButtonText = "应用匹配",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            XamlRoot = RootGrid.XamlRoot,
        };
        var searchCts = new CancellationTokenSource();
        var dialogClosed = false;
        var searchActive = false;
        var searchCtsDisposed = false;
        void DisposeSearchCtsIfIdle()
        {
            if (!dialogClosed || searchActive || searchCtsDisposed) return;
            searchCtsDisposed = true;
            try
            {
                searchCts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }
        _libraryMatchDialog = dialog;
        dialog.Closing += (_, _) =>
        {
            dialogClosed = true;
            if (!searchCtsDisposed)
            {
                try
                {
                    searchCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
            DisposeSearchCtsIfIdle();
        };
        resultList.SelectionChanged += (_, _) =>
        {
            var index = resultList.SelectedIndex;
            dialog.IsPrimaryButtonEnabled = index >= 0 && index < results.Count;
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var index = resultList.SelectedIndex;
            if (index < 0 || index >= results.Count)
            {
                args.Cancel = true;
                statusText.Text = "请先选择一个候选条目";
                return;
            }
            selectedId = results[index].TmdbId;
        };
        searchButton.Click += async (_, _) =>
        {
            if (!searchButton.IsEnabled) return;
            var keyword = (searchBox.Text ?? string.Empty).Trim();
            if (keyword.Length == 0)
            {
                statusText.Text = "请输入搜索关键词";
                return;
            }
            searchActive = true;
            searchButton.IsEnabled = false;
            resultList.IsEnabled = false;
            dialog.IsPrimaryButtonEnabled = false;
            selectedId = null;
            results.Clear();
            resultList.Items.Clear();
            statusText.Text = "正在搜索 TMDB…";
            try
            {
                using var api = new TmdbGatewayClient();
                var found = await api.SearchTvAsync(keyword, null, searchCts.Token);
                if (searchCts.IsCancellationRequested) return;
                foreach (var candidate in found)
                {
                    results.Add(candidate);
                    resultList.Items.Add(FormatTmdbCandidate(candidate));
                }
                statusText.Text = found.Count == 0
                    ? "未找到相关 TMDB 条目，可尝试更换关键词。"
                    : $"找到 {found.Count} 个候选，选择一个后点击「应用匹配」。";
            }
            catch (OperationCanceledException)
            {
                // 对话框关闭时取消搜索。
            }
            catch (TmdbApiException ex)
            {
                if (!searchCts.IsCancellationRequested) statusText.Text = "搜索失败：" + ex.Message;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"TMDB 搜索失败: {ex.GetType().Name}");
                if (!searchCts.IsCancellationRequested) statusText.Text = "搜索失败，请稍后重试。";
            }
            finally
            {
                if (!searchCtsDisposed && !searchCts.IsCancellationRequested)
                {
                    searchButton.IsEnabled = true;
                    resultList.IsEnabled = true;
                    dialog.IsPrimaryButtonEnabled = resultList.SelectedIndex >= 0 &&
                        resultList.SelectedIndex < results.Count;
                }
                searchActive = false;
                DisposeSearchCtsIfIdle();
            }
        };

        try
        {
            var result = await dialog.ShowAsync();
            return result == ContentDialogResult.Primary ? selectedId : null;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"打开 TMDB 手动匹配对话框失败: {ex.GetType().Name}");
            return null;
        }
        finally
        {
            dialogClosed = true;
            if (!searchCtsDisposed)
            {
                try
                {
                    searchCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
            DisposeSearchCtsIfIdle();
            if (ReferenceEquals(_libraryMatchDialog, dialog)) _libraryMatchDialog = null;
        }
    }

    private static string FormatTmdbCandidate(TmdbTvCandidate candidate)
    {
        var title = candidate.Name;
        if (!string.IsNullOrWhiteSpace(candidate.OriginalName) &&
            !string.Equals(candidate.OriginalName, candidate.Name, StringComparison.Ordinal))
        {
            title += $" / {candidate.OriginalName}";
        }
        var parts = new List<string> { title };
        if (!string.IsNullOrWhiteSpace(candidate.FirstAirDate))
        {
            var date = candidate.FirstAirDate!.Trim();
            parts.Add(date.Length >= 4 ? date[..4] : date);
        }
        parts.Add($"TMDB {candidate.TmdbId}");
        return string.Join(" · ", parts);
    }
}
