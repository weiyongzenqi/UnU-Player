using System.IO;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using UnUPlayer.App.Data;
using UnUPlayer.App.Media;
using UnUPlayer.App.Library;
using UnUPlayer.App.WebDav;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    // 独立的联网诊断。从导航开始计时，区分列表数据就绪与可见海报解码完成。
    internal async Task MeasureScheduleAsync()
    {
        var start = Environment.TickCount64;
        Navigate("schedule");
        var cards = -1L;
        var poster = -1L;
        var deadline = start + 25000;
        while (!_disposed && Environment.TickCount64 < deadline)
        {
            var elapsed = Environment.TickCount64 - start;
            if (cards < 0 && SchedulePosterGrid.Items.Count > 0) cards = elapsed;
            var visiblePosters = _schedulePosterImages.Values.Count(image => image.Source is not null);
            if (poster < 0 && visiblePosters > 0) poster = elapsed;
            if (poster >= 0 && !_scheduleLoading && elapsed - poster >= 1600)
            {
                AppLog.Info($"时间表首屏，条目 {SchedulePosterGrid.Items.Count}，数据 {cards} ms，首图 {poster} ms，已解码 {visiblePosters} 张");
                return;
            }
            await Task.Delay(16);
        }
        throw new TimeoutException($"时间表首屏未就绪，数据 {cards} ms，首图 {poster} ms");
    }

    // 只在新数据根验证随包组件。跳过需要联网的时间表，不触发关联注册或文件选择器。
    internal async Task ExercisePackageAsync()
    {
        await Task.Run(ExerciseLocalStore);
        await CheckPageAsync("sources", SourcesPage, "影视源");
        if (AutomationProperties.GetName(AddLocalFolderButton) != "添加本地目录")
            throw new InvalidOperationException("影视源按钮的中文辅助功能名称不正确。");
        await ExerciseBrowserTemplateAsync();
        await ExerciseCatalogTemplateAsync();
        await CheckPageAsync("recent", RecentPage, "最近播放");
        await ExerciseRecentSearchAsync();
        if (OpenTestPatternButton.Content as string != "播放测试图案")
            throw new InvalidOperationException("最近播放按钮的中文内容不正确。");

        HideToTray();
        if (!IsHiddenToTray || _appWindow.IsVisible) throw new InvalidOperationException("隐藏主窗口失败。");
        ShowFromBackground();
        if (IsHiddenToTray || !_appWindow.IsVisible) throw new InvalidOperationException("恢复主窗口失败。");
        AppLog.Info("影视源、最近播放与托盘隐藏复显验证完成");

        await CheckPageAsync("settings", SettingsPage, "设置");
        if (CloseToTrayToggle.Header as string != "关闭窗口后驻留后台")
            throw new InvalidOperationException("设置开关的中文标题不正确。");
        var expected = !SettingsStore.Current.General.CloseToTray;
        if (!LocalReadAheadToggle.IsOn) throw new InvalidOperationException("本地预读偏好未正确加载。");
        LocalReadAheadToggle.IsOn = false;
        CloseToTrayToggle.IsOn = expected;
        SelectComboByTag(StartupPageCombo, "recent");
        PreferSeasonPosterToggle.IsOn = false;
        if (DavSeasonToggle.IsOn || DavSeasonPattern.IsEnabled || ScanConcurrencyBox.Value != 4)
            throw new InvalidOperationException("网络导航或扫描初始值异常。");
        DavSeasonToggle.IsOn = true;
        DavSeasonPattern.Text = "季度*";
        ScanConcurrencyBox.Value = 2;
        ScanDepthBox.Value = 12;
        ScanTimeoutBox.Value = 300;
        ScanIntervalBox.Value = 75;
        if (!DavSearchEnableToggle.IsOn || DavSearchScopeCombo.SelectedIndex != 1 || DavSearchDepthBox.Value != 3 ||
            DavSearchTimeoutCombo.SelectedIndex != 1 || DavSearchIntervalBox.Value != 100 ||
            DavSearchMaxResultsBox.Value != 500 || DavSearchFoldersCheck.IsChecked != true ||
            DavSearchVideosCheck.IsChecked != true)
            throw new InvalidOperationException("WebDAV 搜索偏好初始值异常。");
        SelectComboByTag(DavSearchScopeCombo, "global");
        DavSearchDepthBox.Value = 5;
        DavSearchIntervalBox.Value = 250;
        DavSearchMaxResultsBox.Value = 800;
        SelectComboByTag(DavSearchTimeoutCombo, "60");
        DavSearchFoldersCheck.IsChecked = false;
        DavSearchTargetCheck_Click(DavSearchFoldersCheck, new RoutedEventArgs());
        // TextBox 的 TextChanged 会在下一次界面调度发布。
        await Task.Delay(100);
        await SettingsStore.SaveNowAsync();
        var json = await File.ReadAllTextAsync(AppPaths.SettingsFile);
        var saved = JsonSerializer.Deserialize(json, SettingsJsonContext.Default.AppSettings);
        if (saved?.General.CloseToTray != expected || SettingsStore.Current.General.CloseToTray != expected)
            throw new InvalidOperationException("设置开关与保存的设置不一致。");
        if (saved?.General.StartupPage != "recent" || saved.Library.PreferSeasonPoster)
            throw new InvalidOperationException("启动页或季度海报选项未正确保存。");
        if (saved.Playback.ReduceLocalReadAhead)
            throw new InvalidOperationException("本地预读偏好未保存。");
        if (!DavSeasonPattern.IsEnabled || !saved.Network.WebDavAutoEnterSeasonFolder ||
            saved.Network.WebDavSeasonFolderPattern != "季度*" || saved.Library.ScanConcurrency != 2 ||
            saved.Library.ScanRequestIntervalMs != 75 || saved.Library.ScanDepth != 12 || saved.Library.ScanTimeoutSeconds != 300)
            throw new InvalidOperationException("WebDAV 自动选季或远程扫描偏好未正确保存。");
        if (saved.Network.WebDavSearchScope != "global" || saved.Network.WebDavSearchDepthLimit != 5 ||
            saved.Network.WebDavSearchTimeoutSeconds != 60 || saved.Network.WebDavSearchRequestIntervalMs != 250 ||
            saved.Network.WebDavSearchMaxResults != 800 || saved.Network.WebDavSearchIncludeFolders ||
            !saved.Network.WebDavSearchIncludeVideos)
            throw new InvalidOperationException("WebDAV 搜索偏好未正确保存。");
        DavSeasonToggle.IsOn = false;
        ResetRemoteScan();
        ResetDavSearch();
        if (ScanConcurrencyBox.Value != 4 || ScanTimeoutBox.Value != 600 || ScanIntervalBox.Value != 0 || ScanDepthBox.Value != 16)
            throw new InvalidOperationException("远程扫描设置未恢复默认值。");
        if (!DavSearchEnableToggle.IsOn || DavSearchScopeCombo.SelectedIndex != 1 || DavSearchDepthBox.Value != 3 ||
            DavSearchTimeoutCombo.SelectedIndex != 1 || DavSearchIntervalBox.Value != 100 ||
            DavSearchMaxResultsBox.Value != 500 || DavSearchFoldersCheck.IsChecked != true ||
            DavSearchVideosCheck.IsChecked != true)
            throw new InvalidOperationException("WebDAV 搜索设置未恢复默认值。");
        AppLog.Info("自动选季、搜索偏好、远程扫描设置与恢复默认验证完成");
        LocalReadAheadToggle.IsOn = true;
        AppLog.Info("设置开关与文件读写验证完成");

        SettingsCategoryList.SelectedIndex = _settingsCategories.FindIndex(item => item.Category == SettingsCategory.Gateway);
        if (GatewayCard.Visibility != Visibility.Visible || BehaviorCard.Visibility == Visibility.Visible)
            throw new InvalidOperationException("设置类别未能切换。");
        SettingsCategoryCombo.SelectedIndex = _settingsCategories.FindIndex(item => item.Category == SettingsCategory.General);
        if (GatewayCard.Visibility == Visibility.Visible || BehaviorCard.Visibility != Visibility.Visible)
            throw new InvalidOperationException("窄窗设置类别未能切换。");
        ExerciseSettingsSearch();
        var previousSize = _appWindow.Size;
        try
        {
            SelectSettingsCategory(SettingsCategory.Playback);
            // 小屏测试会话的系统窗口可能被钳制到工作区，用真实宽版布局额外核对分类栏的间距。
            if (AppPaths.Options.SmokeMs > 6000) _appWindow.Resize(new Windows.Graphics.SizeInt32(1480, 810));
            SettingsPage.Width = 1120;
            var deadline = Environment.TickCount64 + 3000;
            do { await Task.Delay(80); }
            while (Environment.TickCount64 < deadline && (SettingsPage.ActualWidth < 1100 ||
                SettingsCategoryList.Visibility != Visibility.Visible || PlaybackCard.ActualWidth < 100));
            var gap = PlaybackCard.TransformToVisual(SettingsScrollViewer).TransformPoint(default).X;
            if (SettingsCategoryList.Visibility != Visibility.Visible ||
                PlaybackCard.ActualWidth < 100 || gap is < -2 or > 24)
                throw new InvalidOperationException($"播放设置未与分类栏对齐，页宽 {SettingsPage.ActualWidth:F1}，卡片宽 {PlaybackCard.ActualWidth:F1}，左侧间距 {gap:F1}");
            AppLog.Info($"播放设置内容宽 {PlaybackCard.ActualWidth:F0}，距内容区左侧 {gap:F1}");
            if (AppPaths.Options.SmokeMs > 6000) await Task.Delay(9000);
        }
        finally
        {
            SettingsPage.Width = double.NaN;
            if (_appWindow.Size.Width != previousSize.Width) _appWindow.Resize(previousSize);
        }
        await ExerciseScheduleAsync();
        if (AppPaths.Options.SmokeMs > 6000)
            await Task.Delay(Math.Min(AppPaths.Options.SmokeMs, 120000));
        await ExerciseOfflinePosterResumeAsync();
        await ExerciseScanNavigationAsync();
        await ExercisePreviewDetailAsync();
        await ExerciseLibraryPartsAsync();
        await ExerciseLibraryAsync();
        await Task.Run(ExerciseLibraryFoldersAsync);

        async Task CheckPageAsync(string page, FrameworkElement element, string title)
        {
            Navigate(page);
            var deadline = Environment.TickCount64 + 3500;
            while (!element.IsLoaded || element.ActualWidth <= 0 || element.ActualHeight <= 0)
            {
                if (Environment.TickCount64 >= deadline) throw new TimeoutException($"{title}页面未完成布局。");
                await Task.Delay(50);
            }
            if (element.Visibility != Visibility.Visible || _currentPage != page)
                throw new InvalidOperationException($"{title}页面导航失败。");
        }
    }

    private async Task ExerciseBrowserTemplateAsync()
    {
        // 使用正式的 WebDAV 路径规则与 XAML 容器，目录内容在内存提供，不发起连接。
        var record = new MediaSourceRecord("smoke-webdav", MediaSourceKind.WebDav, "测试媒体库", "https://example.invalid/dav/");
        var showCrumbs = SettingsStore.Current.General.ShowBreadcrumbs;
        try
        {
            SettingsStore.Current.General.ShowBreadcrumbs = true;
            _activeSourceRecord = record;
            _activeSource = new WebDavSource(record.Id, record.DisplayName, record.Address, "", "", WebDavHttpTransport.Shared);
            _browserRootPath = "/";
            SourcesListView.Visibility = Visibility.Collapsed;
            SourceBrowserView.Visibility = BrowserTools.Visibility = Visibility.Visible;
            BrowserSourceNameText.Text = record.DisplayName;
            var rows = Enumerable.Range(1, 200).Select(i => new MediaEntry($"第 {i} 话.mkv", $"/{i}.mkv", false)).ToList();
            rows.Insert(0, new MediaEntry("冬季新番", "/%E5%86%AC%E5%AD%A3%E6%96%B0%E7%95%AA/", true));
            await LoadBrowserAsync("/", rows);
            await CheckLayoutAsync(1);
            SettingsStore.Current.General.ShowBreadcrumbs = false;
            RefreshBrowserCrumbs();
            SourceBrowserView.UpdateLayout();
            SettingsStore.Current.General.ShowBreadcrumbs = true;
            RefreshBrowserCrumbs();
            await CheckLayoutAsync(1);
            await LoadBrowserAsync(rows[0].Path + "Season%201/Season%201/", rows);
            await CheckLayoutAsync(4);
            if (BrowserPathText.Text != "/冬季新番/Season 1/Season 1/" ||
                _browserCrumbs[1].Label != "冬季新番" || _browserCrumbs[2].Path == _browserCrumbs[3].Path)
                throw new InvalidOperationException("目录标签或同名目录跳转路径不正确。");
            await LoadBrowserAsync("/", rows);
            await CheckLayoutAsync(1);
            AppLog.Info("WebDAV 根目录、导航开关、重复目录与列表容器验证完成");
        }
        finally
        {
            SettingsStore.Current.General.ShowBreadcrumbs = showCrumbs;
            CloseActiveSource();
        }

        async Task CheckLayoutAsync(int count)
        {
            SourceBrowserView.UpdateLayout();
            await Task.Delay(80);
            if (BrowserCrumbs.ActualWidth <= 0 || _browserCrumbs.Count != count ||
                BrowserEntriesList.Items.Count != 201 || BrowserEntriesList.ContainerFromIndex(0) is null)
                throw new InvalidOperationException($"WebDAV 目录布局未就绪，路径层级 {_browserCrumbs.Count}，条目 {BrowserEntriesList.Items.Count}。");
        }
    }

    private async Task ExerciseScanNavigationAsync()
    {
        Navigate("library");
        await RefreshLibraryAsync();
        var preview = new LibraryShowSummary("scan:sample", "sample", "webdav", "夜航", null, null, null,
            null, [], 1, 2, 0, null, 0, false) { ShowPath = "/sample", IsScanPreview = true };
        await LibraryWall.ExerciseScanPreviewsAsync(preview);
        using var cts = new CancellationTokenSource();
        _libraryScanning = true;
        _libraryScanCts = cts;
        _scanScopeLabel = "扫描中";
        var gate = new TaskCompletionSource<LocalLibraryScanOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<LibraryScanProgress>? report = null;
        var running = ObserveLibraryScanAsync(callback =>
        {
            report = callback;
            return gate.Task.WaitAsync(cts.Token);
        }, cts.Token);
        try
        {
            report!(new(1, 1, 2, preview));
            await CheckPreviewAsync();
            Navigate("sources");
            if (cts.IsCancellationRequested || LibraryWall.HasScanPreview || AddLibraryFolderButton.Content as string != "查看扫描")
                throw new InvalidOperationException("切页后未保留扫描任务或未切换影视源入口");
            report(new(5, 1, 2, null));
            OpenBrowserLibraryAction();
            await CheckPreviewAsync();
            HideToTray();
            if (cts.IsCancellationRequested || LibraryWall.HasScanPreview)
                throw new InvalidOperationException("托盘隐藏未正确分离扫描与页面");
            report(new(8, 1, 2, null));
            ShowFromBackground();
            await CheckPreviewAsync();
            if (!_libraryScanStatusText.Contains("8 个目录", StringComparison.Ordinal))
                throw new InvalidOperationException("托盘唤回未保留目录计数");
            CancelLibraryScan();
            if (!cts.IsCancellationRequested) throw new InvalidOperationException("主动停止扫描无效");
        }
        finally
        {
            cts.Cancel();
            try { await running; }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
            _libraryScanCts = null;
            _libraryScanning = false;
            _libraryScanStatusText = string.Empty;
            UpdateLibraryWallState();
        }
        if (LibraryWall.HasScanPreview || _scanBuffer is not null || AddLibraryFolderButton.Content as string != "加入番剧库")
            throw new InvalidOperationException("停止后仍保留预览");
        AppLog.Info("实时预览、切页与托盘继续扫描、进度恢复及主动停止验证完成");

        async Task CheckPreviewAsync()
        {
            var deadline = Environment.TickCount64 + 5000;
            while (!LibraryWall.HasScanPreview || LibraryWall.RefreshPending)
            {
                if (cts.IsCancellationRequested || Environment.TickCount64 >= deadline)
                    throw new InvalidOperationException("等待扫描预览恢复失败");
                await Task.Delay(50);
            }
        }
    }

    private async Task ExercisePreviewDetailAsync()
    {
        var (root, source) = await Task.Run(() =>
        {
            var path = Directory.CreateDirectory(Path.Combine(AppPaths.DataRoot, "预览切换")).FullName;
            return (path, SourcesStore.AddLocalFolder(path).Record);
        });
        var ep = new ScannedEpisode(2, 1, Path.Combine(root, "S02E01.mkv"), "S02E01.mkv", null, null,
            0, "归航", null, null, 2026, "2026-07-03", null);
        var season = new ScannedSeason(2, null, 2026, "2026-07-03", root, null, null, [ep]);
        var detail = new ScannedShow(root, "预览切换", "夜航", null, 2026, "离线样本", null,
            null, null, null, null, null, [], [], [season], true, 1);
        var gate = new TaskCompletionSource<LocalLibraryScanOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? id = null;
        var running = ObserveLibraryScanAsync(callback =>
        {
            var reporter = new LibraryScanReporter(new(source.Id, MediaSourceKind.Local, source.Id, root),
                progress => { id = progress.Preview?.Id; callback(progress); });
            reporter.ShowScanned(detail);
            return gate.Task;
        }, default);
        try
        {
            await OpenLibraryShowAsync(id!);
            if (_activeLibraryShow is not { IsScanPreview: true } || _libraryEpisodeItems.Count != 1 ||
                LibrarySeasonBadge.Text != "第2季" || LibraryDetailActions.Visibility != Visibility.Collapsed ||
                _libraryEpisodeItems[0].Episode.VideoPath.Length != 0)
                throw new InvalidOperationException("扫描中的详情未正确绑定只读季和集信息");
            await Task.Run(() => SourcesStore.UpsertScannedShow(source.Id, "local", detail, true));
            gate.SetResult(new(false, 1, 1, 0, 1, [], 0));
            await running;
            if (_activeLibraryShow is not { IsScanPreview: false } ||
                _libraryEpisodeItems.Single().Episode.VideoPath != ep.VideoPath ||
                LibraryDetailActions.Visibility != Visibility.Visible)
                throw new InvalidOperationException("入库后没有接管当前预览详情");
            AppLog.Info("扫描中打开第二季详情并自动切换为正式剧集验证完成");
            foreach (var stopped in new[] { false, true })
            {
                var completion = new TaskCompletionSource<LocalLibraryScanOutcome>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var pending = ObserveLibraryScanAsync(callback =>
                {
                    new LibraryScanReporter(new(source.Id, MediaSourceKind.Local, source.Id, root), callback)
                        .ShowScanned(detail);
                    return completion.Task;
                }, default);
                try
                {
                    await OpenLibraryShowAsync(id!);
                    HideToTray();
                    completion.SetResult(new(stopped, 1, 1, 0, 1, [], 0));
                    await pending;
                    // 恢复时可能已开始扫描下一个根，不能把上一根的预览 ID 用于新的缓冲区。
                    _scanBuffer = new LibraryScanBuffer();
                    ShowFromBackground();
                    var deadline = Environment.TickCount64 + 3500;
                    while (stopped ? !LibraryListVisible : _activeLibraryShow is not { IsScanPreview: false })
                    {
                        if (Environment.TickCount64 >= deadline)
                            throw new TimeoutException("托盘恢复未正确处理已结束的预览详情");
                        await Task.Delay(30);
                    }
                }
                finally
                {
                    completion.TrySetResult(new(true, 0, 0, 0, 0, [], 0));
                    await pending;
                    _scanBuffer = null;
                }
            }
            AppLog.Info("托盘期间完成或停止扫描并切换根后恢复详情验证完成");
        }
        finally
        {
            gate.TrySetResult(new(true, 0, 0, 0, 1, [], 0));
            await running;
            ShowLibraryList();
            await Task.Run(() => SourcesStore.RemoveSource(source.Id));
            await RefreshLibraryAsync();
        }
    }

    private async Task ExerciseLibraryPartsAsync()
    {
        var (target, first, second) = await Task.Run(async () =>
        {
            var root = Directory.CreateDirectory(Path.Combine(AppPaths.DataRoot, "同季分段")).FullName;
            foreach (var (folder, season) in new[] { ("上篇", 1), ("下篇", 1), ("续篇", 2) })
            {
                var path = Directory.CreateDirectory(Path.Combine(root, folder)).FullName;
                File.WriteAllText(Path.Combine(path, "tvshow.nfo"),
                    $"<tvshow><title>{folder}</title><tmdbid>81</tmdbid><year>2026</year><genre>冒险</genre>" +
                    "<plot>夜色落下，海面的灯塔依次亮起。两位领航员重返海岸，循着星图出发。</plot></tvshow>");
                await CreateSmokeLandscapeAsync(Path.Combine(path, "poster.jpg"), season, portrait: true);
                await CreateSmokeLandscapeAsync(Path.Combine(path, "fanart.jpg"), season);
                for (var n = 1; n <= (folder == "上篇" ? 1 : 12); n++)
                {
                    var stem = Path.Combine(path, $"S{season:D2}E{n:D2}");
                    File.WriteAllBytes(stem + ".mkv", []);
                    await CreateSmokeLandscapeAsync(stem + "-thumb.jpg", n);
                }
            }
            var library = LibraryScanTarget.AddLocal(root, "分段样本", LibraryScanMode.Nfo, []);
            await library.ScanAsync(default);
            var shows = SourcesStore.ListLibraryShows(library.SourceId);
            return (library, shows.Single(s => s.Title == "上篇"), shows.Single(s => s.Title == "下篇"));
        });
        try
        {
            await RefreshLibraryAsync();
            await OpenLibraryShowAsync(first.Id);
            if (LibrarySeasonCombo.Items.Count != 3) throw new InvalidOperationException("季选择器缺少其他分段");
            var change = OpenLibraryShowAsync(second.Id, 1, 81);
            if (!change.IsCompleted && (LibraryDetailTitle.Text != first.Title || _libraryEpisodeItems.Count != 1))
                throw new InvalidOperationException("分段读取中清空了旧详情。");
            HideToTray();
            await change;
            ShowFromBackground();
            var resumeDeadline = Environment.TickCount64 + 4500;
            while (_activeLibraryShow?.Id != second.Id || _pendingDetail is not null)
            {
                if (Environment.TickCount64 >= resumeDeadline) throw new TimeoutException("托盘恢复丢失了目标分段。");
                await Task.Delay(40);
            }
            if (!LibraryDetailEpisodesCard.IsHitTestVisible || !LibraryDetailActions.IsHitTestVisible)
                throw new InvalidOperationException("托盘恢复后剧集不可操作。");
            LibrarySeasonCombo.SelectedItem = LibrarySeasonCombo.Items.OfType<ComboBoxItem>()
                .Single(item => item.Tag is LibraryPart part && part.ShowId == first.Id);
            HideToTray();
            ShowFromBackground();
            resumeDeadline = Environment.TickCount64 + 4500;
            while (_activeLibraryShow?.Id != first.Id || _pendingDetail is not null)
            {
                if (Environment.TickCount64 >= resumeDeadline) throw new TimeoutException("托盘恢复丢失下拉框选择。");
                await Task.Delay(40);
            }
            LibrarySeasonCombo.SelectedItem = LibrarySeasonCombo.Items.OfType<ComboBoxItem>()
                .Single(item => item.Tag is LibraryPart part && part.ShowId == second.Id);
            var deadline = Environment.TickCount64 + 4000;
            while (_activeLibraryShow?.Id != second.Id)
            {
                if (Environment.TickCount64 > deadline) throw new TimeoutException("分段切换超时");
                await Task.Delay(30);
            }
            if (_libraryEpisodeItems.Count != 12 || Path.GetDirectoryName(_libraryEpisodeItems[0].Episode.VideoPath) != second.ShowPath)
                throw new InvalidOperationException("切换分段仍指向之前的物理剧集");
            deadline = Environment.TickCount64 + 5000;
            while (LibraryDetailPoster.Source is null || LibraryDetailBackdrop.Source is null ||
                   ReferenceEquals(LibraryDetailPoster.Source, LibraryDetailBackdrop.Source) || !LibraryRailNext.IsEnabled)
            {
                if (Environment.TickCount64 > deadline) throw new TimeoutException("海报、横幅或剧集翻页按钮未就绪。");
                await Task.Delay(60);
            }
            if (LibraryDetailBanner.ActualHeight < LibraryDetailRoot.ActualHeight - 1)
                throw new InvalidOperationException("详情背景没有铺满下半页。");
            await VerifyEpisodeRailAsync(LibraryRail, LibraryEpisodesList, _libraryEpisodeItems.Count);
            LibraryRail.ChangeView(0, null, null, true);
            deadline = Environment.TickCount64 + 3500;
            while (!_libraryEpisodeItems.Take(3).All(item => item.HasLoadedThumbnail))
            {
                if (Environment.TickCount64 > deadline)
                    throw new TimeoutException($"回看未显示集照，有本地集照的剧集 {_libraryEpisodeItems.Count(i => i.Episode.ThumbPath is not null)}，已解码 {_libraryEpisodeItems.Count(i => i.HasLoadedThumbnail)}。");
                await Task.Delay(50);
            }
            AppLog.Info("番剧详情回看首屏集照已解码");
            LibraryRail.ChangeView(220, null, null, true);
            await Task.Delay(80);
            var offset = LibraryRail.HorizontalOffset;
            HideToTray();
            ShowFromBackground();
            deadline = Environment.TickCount64 + 4000;
            while (!_libraryEpisodeItems.Skip(1).Take(3).All(item => item.HasLoadedThumbnail))
            {
                if (Environment.TickCount64 > deadline) throw new TimeoutException("托盘唤醒未恢复本地集照。");
                await Task.Delay(50);
            }
            if (offset < 1 || Math.Abs(LibraryRail.HorizontalOffset - offset) > 1)
                throw new InvalidOperationException("托盘恢复丢失剧集横向位置。");
            LibraryRail.ChangeView(0, null, null, true);
            AppLog.Info("本地集照与横排位置托盘恢复正常");
            var originalPart = LibrarySeasonCombo.SelectedItem;
            LibrarySeasonCombo.SelectedItem = LibrarySeasonCombo.Items.OfType<ComboBoxItem>()
                .Single(item => item.Tag is LibraryPart part && part.ShowId == first.Id);
            HideToTray();
            ShowFromBackground();
            if (_pendingDetail is not null) LibrarySeasonCombo.SelectedItem = originalPart;
            else await OpenLibraryShowAsync(second.Id);
            deadline = Environment.TickCount64 + 4000;
            while (LibraryDetailBackdrop.Source is null || LibraryDetailPoster.Source is null ||
                _activeLibraryShow?.Id != second.Id || !_libraryEpisodeItems[0].HasLoadedThumbnail)
            {
                if (Environment.TickCount64 > deadline) throw new TimeoutException("唤醒后立即切回原季未能恢复图片。");
                await Task.Delay(50);
            }
            AppLog.Info("托盘唤醒后立即切回原季的图片恢复正常");
            Artwork_Click(LibraryBackdropAction, new RoutedEventArgs());
            await VerifyArtworkViewerAsync();
            await ChangeLibraryPreferenceAsync(LibraryPreference.Favorite);
            if (_libraryPresentation?.Favorite != true) throw new InvalidOperationException("收藏未写入");
            if (AppPaths.Options.SmokeMs > 6000)
            {
                var previousSize = _appWindow.Size;
                try
                {
                    if (AppPaths.Options.SmokeMs > 12000) _appWindow.Resize(new Windows.Graphics.SizeInt32(1440, 810));
                    await Task.Delay(Math.Min(AppPaths.Options.SmokeMs, 30000));
                }
                finally { _appWindow.Resize(previousSize); }
            }
            await ChangeLibraryPreferenceAsync(LibraryPreference.Hidden);
            await RefreshLibraryAsync();
            await OpenLibraryShowAsync(second.Id);
            if (_libraryPresentation is not { Hidden: true, Favorite: true }) throw new InvalidOperationException("隐藏后丢失标记");
            await ChangeLibraryPreferenceAsync(LibraryPreference.Hidden);
            var visible = await Task.Run(() => SourcesStore.ListLibraryShows(target.SourceId).Single(s => s.Id == second.Id));
            if (visible.IsHidden || !visible.IsFavorite) throw new InvalidOperationException("恢复分段失败");
            AppLog.Info("同季分段切换、实际剧集路径、收藏、隐藏及恢复验证完成");
        }
        finally
        {
            ShowLibraryList();
            await Task.Run(() => target.Remove());
            await RefreshLibraryAsync();
        }
    }

    private static async Task ExerciseLibraryFoldersAsync()
    {
        // 仅遍历本次冒烟新建的样本目录，绕开联网补刮和用户媒体库。
        var root = Path.Combine(AppPaths.DataRoot, "刮削样本-" + Guid.NewGuid().ToString("N"));
        var first = Directory.CreateDirectory(Path.Combine(root, "雨夜")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(root, "晴空")).FullName;
        File.WriteAllText(Path.Combine(first, "tvshow.nfo"), "<tvshow><title>雨夜来信</title></tvshow>");
        File.WriteAllBytes(Path.Combine(first, "S01E01.mkv"), []);
        File.WriteAllBytes(Path.Combine(second, "S01E01.mkv"), []);
        var cover = Path.Combine(second, "自定.JPG");
        File.WriteAllBytes(cover, [1]);
        var target = LibraryScanTarget.AddLocal(root, "刮削验证", LibraryScanMode.Nfo, ["自定.jpg"]);
        var season = Directory.CreateDirectory(Path.Combine(first, "Season 2")).FullName;
        File.WriteAllBytes(Path.Combine(season, "S02E01-trailer.mkv"), []);
        var outcome = await target.ScanAsync(default);
        var nfo = SourcesStore.ListLibraryShows(target.SourceId).Single();
        var show = SourcesStore.GetLibraryShow(nfo.Id);
        if (outcome.StoredShows != 1 || outcome.Episodes != 1 || nfo.EpisodeCount != 1 ||
            show?.Seasons.Single().Episodes.Single().VideoPath != Path.Combine(first, "S01E01.mkv"))
            throw new InvalidOperationException("NFO 刮削没有保留直属视频。");
        var mixed = target.Edit("混合目录", LibraryScanMode.Automatic, ["自定.jpg"]);
        if (target.IsCurrent() || (await mixed.ScanAsync(default)).StoredShows != 2 ||
            SourcesStore.ListLibraryShows(mixed.SourceId).Count(mixed.Contains) != 2)
            throw new InvalidOperationException("混合目录未按番剧识别。");
        var third = Directory.CreateDirectory(Path.Combine(root, "夏日")).FullName;
        File.WriteAllBytes(Path.Combine(third, "S01E01.mkv"), []);
        File.WriteAllBytes(Path.Combine(first, "S01E02.mkv"), []);
        var addition = await mixed.ScanAsync(default, incremental: true);
        var repeat = await mixed.ScanAsync(default, incremental: true);
        if (addition is not { StoredShows: 1, UpdatedShows: 1, Episodes: 2 } ||
            repeat is not { StoredShows: 0, UpdatedShows: 0, Episodes: 0 } ||
            SourcesStore.GetLibraryShow(nfo.Id)?.Seasons.Single().Episodes.Count != 2 ||
            SourcesStore.ListLibraryShows(mixed.SourceId).Count != 3)
            throw new InvalidOperationException("增量扫描重复入库或丢失旧索引。");
        File.WriteAllBytes(Path.Combine(root, "自定.jpg"), [1]);
        var anchor = mixed.Edit("封面验证", LibraryScanMode.Anchor, ["自定.jpg"]);
        var anchored = await anchor.ScanAsync(default);
        if (anchored.StoredShows != 3 || anchored.Episodes != 4 ||
            !SourcesStore.ListLibraryShows(anchor.SourceId).Any(show =>
                string.Equals(show.PosterPath, cover, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("封面锚点未生效。");
        if (!anchor.Remove() || SourcesStore.GetSource(anchor.SourceId) is null ||
            SourcesStore.ListLibraryShows(anchor.SourceId).Count != 0 || !File.Exists(cover))
            throw new InvalidOperationException("移除刮削库未保留影视源、文件或未清理索引。");
        AppLog.Info("刮削库添加、NFO、混合扫描、增量扫描、封面锚点与移除验证完成");
    }

    private static void ExerciseLocalStore()
    {
        var folder = Directory.CreateDirectory(Path.Combine(AppPaths.DataRoot, "测试媒体")).FullName;
        var (source, added) = SourcesStore.AddLocalFolder(folder);
        if (!added || SourcesStore.GetSource(source.Id)?.Address != folder)
            throw new InvalidOperationException("本地目录写入或读取失败。");
        var duplicate = SourcesStore.AddLocalFolder(folder);
        if (duplicate.Added || duplicate.Record.Id != source.Id || SourcesStore.ListSources().Count != 1)
            throw new InvalidOperationException("本地目录判重失败。");
        if (!SourcesStore.RemoveSource(source.Id) || SourcesStore.GetSource(source.Id) is not null)
            throw new InvalidOperationException("本地目录移除失败。");
        AppLog.Info("SQLite 本地目录新增、读取、判重与移除验证完成");
    }
}
