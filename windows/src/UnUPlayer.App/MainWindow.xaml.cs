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

public sealed partial class MainWindow : Window
{
    private readonly Dictionary<string, Button> _navButtons = [];
    private readonly List<(string Key, Button Button)> _topNavButtons = [];
    private readonly IntPtr _hwnd;
    private readonly AppWindow _appWindow;
    private WindowPlacementController? _windowPlacement;
    private readonly DispatcherQueue _uiQueue;
    private SystemTrayIcon? _trayIcon;
    private bool _disposed;
    private bool _syncingUi;
    private bool _hiddenToTray;
    private string _currentPage = "sources";
    private Windows.UI.Color _accentColor = ThemePresets.ParseColor("#6E8BFF");
    private Windows.UI.Color _accent2Color = ThemePresets.ParseColor("#56D6FF");
    private Windows.UI.Color _textColor = ThemePresets.ParseColor("#F4F7FF");
    private readonly DispatcherTimer _disclaimerTimer = new();
    private int _disclaimerRemaining;
    private bool _disclaimerActive;
    private readonly List<Button> _scheduleWeekdayButtons = [];
    private readonly Dictionary<long, ScheduleLocalWatchWrite> _scheduleLocalStatusWrites = [];
    private readonly HashSet<long> _scheduleStatusBusy = new();
    private long _scheduleStatusWriteVersion;
    private bool _scheduleUserSelectedWeekday;
    private IReadOnlyList<ScheduleEntry> _scheduleEntries = [];
    private int _scheduleSelectedWeekday = ScheduleTime.CurrentWeekday(DateTimeOffset.Now);
    private string _scheduleFilter = "all";
    private bool _scheduleLoaded;
    private long _scheduleRefreshedAtMs;
    private int _scheduleLoadGeneration;
    private CancellationTokenSource? _scheduleLoadCts;
    private bool _scheduleLoading;
    private bool _schedulePageReady;
    private int _schedulePosterGeneration;
    private CancellationTokenSource? _schedulePosterCts;
    private Windows.UI.Color _themeCardColor = ThemePresets.ParseColor("#12151D");
    private Windows.UI.Color _themeSurface2Color = ThemePresets.ParseColor("#0F131B");
    private Windows.UI.Color _themeSurface3Color = ThemePresets.ParseColor("#1A2438");
    private Windows.UI.Color _themeStrokeColor = ThemePresets.ParseColor("#2B3A57");
    private Windows.UI.Color _themeDimColor = ThemePresets.ParseColor("#A7B0C2");

    internal bool ShellDeferred { get; private set; }

    public MainWindow() : this(false) { }

    internal MainWindow(bool deferShell)
    {
        _libraryArtwork = new(ApplyLibraryDetailArtwork,
            ex => AppLog.Warn($"加载番剧详情图片失败: {ex.GetType().Name}"));
        Title = "UnU-Player";
        _uiQueue = DispatcherQueue;
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _appWindow = this.AppWindow;
        _windowPlacement = new WindowPlacementController(
            _appWindow, SettingsStore.Current.Window, 1280, 820, 480, 360);
        _appWindow.Closing += AppWindow_Closing;
        Activated += MainWindow_Activated;
        var iconPath = AppPaths.AssetPath("AppIcon.ico");
        try
        {
            if (File.Exists(iconPath)) _appWindow.SetIcon(iconPath);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"设置窗口图标失败: {ex.GetType().Name}");
        }
        ShellDeferred = deferShell;
        _hiddenToTray = deferShell;
        if (!deferShell) InitializeShell();
        _trayIcon = new SystemTrayIcon(
            _hwnd,
            () => DispatcherQueue.TryEnqueue(ShowFromBackground),
            () => DispatcherQueue.TryEnqueue(() => App.Instance.ExitApplication()),
            iconPath);
        if (deferShell) AppLog.Info("等待首次唤起主界面，暂不加载页面");
    }

    private void InitializeShell()
    {
        InitializeComponent();
        LibraryRail.RegisterPropertyChangedCallback(ScrollViewer.ScrollableWidthProperty,
            (_, _) => UpdateRailButtons(LibraryRail));
        ScheduleRail.RegisterPropertyChangedCallback(ScrollViewer.ScrollableWidthProperty,
            (_, _) => UpdateRailButtons(ScheduleRail));
        ScheduleDetailScroll.ViewChanged += DetailVerticalScroll_Changed;
        LibraryDetailScroll.ViewChanged += DetailVerticalScroll_Changed;
        // 首次阅读免责声明时主内容区隐藏，保留系统标题栏以便拖动窗口。
        if (CanOpenStartupContent()) ConfigureShellTitleBar();
        LoadBrandLogo();

        _navButtons["sources"] = NavSources;
        _navButtons["schedule"] = NavSchedule;
        _navButtons["library"] = NavLibrary;
        _navButtons["recent"] = NavRecent;
        _navButtons["settings"] = NavSettings;

        BuildPresetCards();
        BuildSwatches(AccentSwatchPanel, ThemePresets.AccentSwatches, _accentSwatches, "accent");
        BuildSwatches(Accent2SwatchPanel, ThemePresets.Accent2Swatches, _accent2Swatches, "accent2");
        BuildSwatches(BackgroundSwatchPanel, ThemePresets.BackgroundSwatches, _backgroundSwatches, "bg");
        BuildTopNav();
        ShellBar.RowDefinitions.Add(new RowDefinition());
        ShellBar.RowDefinitions.Add(new RowDefinition { Height = new GridLength(0) });
        RootGrid.SizeChanged += (_, _) => ApplyNavigationLayout();
        RootGrid.Loaded += ShellRoot_Loaded;
        SetupDragDrop();
        ConfigureDanmakuSliderRanges();
        ConfigureSubtitleSliderRanges();
        BuildScheduleWeekdayButtons();
        LibraryWall.ManageRequested += ManageLibraryFolders;
        LibraryWall.ScanRequested += ScanLibraryRequested;
        LibraryWall.StopRequested += CancelLibraryScan;
        LibraryWall.ShowRequested += id => _ = OpenLibraryShowAsync(id);
        LibraryWall.AddRequested += AddLibraryRequested;
        LibraryWall.RetryRequested += () => _ = RefreshLibraryAsync();

        RebuildAudioDeviceCombo(updateStatus: false);
        SyncSettingsUi();
        _libraryThumbSettingsReady = true;
        _aniRssSettingsReady = true;
        RefreshAniRssSettingsFromStore();
        _gatewaySettingsReady = true;
        RefreshGatewaySettingsFromStore(forceFormSync: true);
        _bangumiSourceSettingsReady = true;
        RefreshBangumiSourceSettingsFromStore(forceFormSync: true);
        SettingsStore.SettingsChanged += OnSettingsStoreChanged;
        SettingsStore.SaveStateChanged += OnSettingsSaveStateChanged;
        ApplyTheme();
        UpdateDiagnostics();
        ShowStorageWarningIfNeeded();
        if (CanOpenStartupContent())
        {
            Navigate(SettingsStore.Current.General.StartupPage);
        }
        else
        {
            ShowDisclaimer();
        }

        AppLog.Info("主窗口创建完成");
    }

    public bool IsHiddenToTray => _hiddenToTray;

    private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated) return;
        _windowPlacement?.ApplyStartupMaximize();
        // 从 Windows 默认应用设置页切回时刷新状态，用户无需重新进入设置分类。
        if (!_disposed && _currentPage == "settings" && _currentSettingsCategory == SettingsCategory.General)
            RefreshDefaultPlayerStatus();
    }

    private void ConfigureShellTitleBar()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(ShellDrag);
    }

    private void LoadBrandLogo()
    {
        var path = AppPaths.AssetPath("AppIcon.png");
        if (!File.Exists(path)) return;
        try
        {
            BrandLogo.Source = new BitmapImage { UriSource = LibraryPosterCard.BuildPosterFileUri(path) };
        }
        catch (Exception ex)
        {
            AppLog.Warn($"加载品牌图标失败: {ex.GetType().Name}");
        }
    }

    private void ShellRoot_Loaded(object sender, RoutedEventArgs e)
    {
        RootGrid.Loaded -= ShellRoot_Loaded;
        if (_disposed) return;
        RootGrid.XamlRoot.Changed += ShellRoot_Changed;
        ApplyNavigationLayout();
    }

    private void ShellRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        // 跨显示器时逻辑宽度可能不变，但系统标题按钮的物理尺寸会改变。
        if (!_disposed && sender.RasterizationScale != _shellScale) ApplyNavigationLayout();
    }

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (App.Instance.IsExiting)
        {
            return;
        }

        _windowPlacement?.CaptureNow();
        // 始终先拦截关闭：要么隐藏到托盘，要么交由 App 统一退出流程。
        args.Cancel = true;
        if (!CanOpenStartupContent())
        {
            // 首次免责声明期间关闭窗口视为明确退出，不走后台驻留。
            App.Instance.ExitApplication();
            return;
        }
        if (SettingsStore.Current.General.CloseToTray)
        {
            HideToTray();
        }
        else
        {
            App.Instance.ExitApplication();
        }
    }

    public void HideToTray()
    {
        _windowPlacement?.CaptureNow();
        if (_hiddenToTray) return;
        CloseArtworkViewer();
        var hadLibraryWork = _libraryScanning || _libraryLocalRemoving > 0 || _managingLibraryFolders ||
            _libraryScrapeBusy || _episodeThumbBusy || _libraryMatchDialog is not null || LibraryWall.RefreshPending;
        var hadScheduleWork = _currentPage == "schedule" &&
            (_scheduleLoading || _scheduleSeasonLoading || _scheduleSearchBusy || _scheduleWatchesBusy);
        SuspendSourceBrowser();
        CloseWebDavForm();
        CloseSmbForm();
        CloseMediaServerForm();
        CloseMediaServerDetail();
        CancelPendingRecentWebDavOpen();
        ReleaseRecentArtwork();
        CancelLibraryScrape();
        CancelScheduleLoad();
        CancelScheduleSeasonLoad();
        CancelSchedulePosters(releaseImages: true);
        CancelScheduleSearch();
        CancelAniRssSubscriptionLoad();
        CancelAniRssOperation();
        CancelAniRssSettingsOperations();
        CancelGatewaySettingsOperations();
        CloseAniRssWizard(restoreFocus: false);
        CloseScheduleDetail();
        CloseLibraryCommunity(restoreFocus: false);
        _libraryDetailGeneration++;
        ClearLibraryArtwork();
        InvalidateLibraryWallLoad();
        if (_currentPage == "library" && hadLibraryWork) _libraryRefreshPendingOnShow = true;
        if (hadScheduleWork) _scheduleStatusUiDirty = true;
        _hiddenToTray = true;
        _appWindow.Hide();
        if (!App.Instance.IsExiting) _ = SettingsStore.SaveNowAsync();
        AppLog.Info("主窗口已隐藏到托盘（后台驻留，等待快速唤起）");
    }

    public void ShowFromBackground()
    {
        if (_disposed || App.Instance.IsExiting) return;
        var start = Environment.TickCount64;
        if (ShellDeferred)
        {
            // 首次构建页面的导航已发起加载，无需再次执行恢复逻辑。
            ShellDeferred = false;
            _hiddenToTray = false;
            InitializeShell();
            Activate();
            NativeMethods.SetForegroundWindow(_hwnd);
            return;
        }
        if (_appWindow.Presenter is OverlappedPresenter presenter &&
            presenter.State == OverlappedPresenterState.Minimized)
        {
            presenter.Restore();
        }
        _appWindow.Show();
        Activate();
        if (NativeMethods.IsIconic(_hwnd))
        {
            NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_RESTORE);
        }
        NativeMethods.SetForegroundWindow(_hwnd);
        var wasHidden = _hiddenToTray;
        _hiddenToTray = false;
        if (wasHidden) ResumeSourceBrowser();
        if (wasHidden && _currentPage == "recent") RefreshRecentList();
        if (_currentPage == "schedule")
        {
            ResumeScheduleOnShow();
        }
        if (_currentPage == "settings")
        {
            RefreshGatewaySettingsFromStore();
            RefreshAniRssSettingsFromStore();
            _ = RefreshAniRssProfileAsync();
            RefreshDefaultPlayerStatus();
        }
        var libraryRefreshPending = _libraryRefreshPendingOnShow;
        _libraryRefreshPendingOnShow = false;
        if ((wasHidden || libraryRefreshPending) && _currentPage == "library")
        {
            if (LibraryDetailView.Visibility == Visibility.Visible)
            {
                if (_libraryDetailShowId is { } previewId && previewId.StartsWith("scan:", StringComparison.Ordinal)
                    && _scanBuffer?.Find(previewId) is null)
                {
                    _ = CompletePreviewAsync(previewId);
                }
                else if (_pendingDetail is { } pending)
                {
                    _ = OpenLibraryShowAsync(pending.Id, _libraryRequestedSeason, pending.Series);
                }
                else if (_activeLibraryShow is { } activeShow)
                {
                    if (libraryRefreshPending)
                    {
                        var selectedSeasonNumber = LibrarySeasonCombo.SelectedItem is ComboBoxItem { Tag: int seasonNumber }
                            ? seasonNumber
                            : (int?)null;
                        _ = OpenLibraryShowAsync(activeShow.Id, selectedSeasonNumber);
                    }
                    else
                    {
                        var selectedSeason = LibrarySeasonCombo.SelectedItem is ComboBoxItem { Tag: int seasonNumber }
                            ? activeShow.Seasons.FirstOrDefault(season => season.SeasonNumber == seasonNumber)
                            : activeShow.Seasons.FirstOrDefault();
                        UpdateLibraryEpisodes(selectedSeason, resetPosition: false);
                        LoadLibraryDetailArtwork(activeShow, selectedSeason);
                    }
                }
                else if (_libraryDetailShowId is { Length: > 0 } detailShowId)
                {
                    _ = OpenLibraryShowAsync(detailShowId, _libraryRequestedSeason);
                }
                else
                {
                    ShowLibraryList();
                    _ = RefreshLibraryAsync();
                }
            }
            else if (libraryRefreshPending)
            {
                ShowLibraryList();
                _ = RefreshLibraryAsync();
            }
        }
        if (wasHidden && _currentPage == "library" && LibraryDetailView.Visibility != Visibility.Visible) LibraryWall.ShowList();
        AppLog.Info($"主窗口已唤起（{Environment.TickCount64 - start} ms）");
    }

    /// <summary>退出流程开始时调用：阻止在途字体操作在最终保存后继续改设置或操作控件。</summary>
    public void BeginExit()
    {
        _windowPlacement?.CaptureNow();
        CloseArtworkViewer();
        _disposed = true;
        // 真正退出时先通知后台扫描，再由应用统一限时等待。普通切页和托盘隐藏不触发。
        CancelLibraryScan();
        if (ShellDeferred) return;
        if (RootGrid.XamlRoot is { } root) root.Changed -= ShellRoot_Changed;
        _sourceBrowser.Reset();
        LibraryWall.Shutdown();
        _libraryDetailGeneration++;
        ClearLibraryArtwork();
        _aniRssProfileGeneration++;
        CancelAniRssSubscriptionLoad();
        CancelAniRssOperation();
        CancelAniRssSettingsOperations();
        CancelGatewaySettingsOperations();
        PrepareAniRssWizardForExit();
        _subtitleFontsLoadGeneration++;
        _cacheSummaryGeneration++;
        _audioDevicesLoadGeneration++;
        _audioDeviceProbeBusy = false;
        StopSubtitleStyleSaveTimer();
    }

    public void DisposeTray()
    {
        _windowPlacement?.Dispose();
        _windowPlacement = null;
        _disposed = true;
        _trayIcon?.Dispose();
        _trayIcon = null;
        if (ShellDeferred) return;
        _subtitleFontsLoadGeneration++;
        _cacheSummaryGeneration++;
        _audioDevicesLoadGeneration++;
        _audioDeviceProbeBusy = false;
        _disclaimerTimer.Stop();
        _disclaimerTimer.Tick -= DisclaimerTimer_Tick;
        StopSubtitleStyleSaveTimer();
        if (_subtitleStyleSaveTimer is { } saveTimer)
        {
            saveTimer.Tick -= SubtitleStyleSaveTimer_Tick;
            _subtitleStyleSaveTimer = null;
        }
        SettingsStore.SettingsChanged -= OnSettingsStoreChanged;
        SettingsStore.SaveStateChanged -= OnSettingsSaveStateChanged;
        CloseWebDavForm();
        CloseSmbForm();
        CloseMediaServerForm();
        CloseActiveSource();
        CancelScheduleLoad();
        CancelScheduleSeasonLoad();
        CancelSchedulePosters(releaseImages: true);
        CancelScheduleSearch();
        CancelAniRssSubscriptionLoad();
        CancelAniRssOperation();
        CancelAniRssSettingsOperations();
        CancelGatewaySettingsOperations();
        CloseAniRssWizard(restoreFocus: false);
        CloseScheduleDetail();
        CloseLibraryCommunity(restoreFocus: false);
        _libraryAvatarCache?.Dispose();
        _libraryAvatarCache = null;
        _libraryContentImageCache?.Dispose();
        _libraryContentImageCache = null;
        CancelPendingRecentWebDavOpen();
        ReleaseRecentArtwork();
        CancelLibraryScrape();
        CancelLibraryMaintenance();
        CancelLibraryScan();
        _libraryDetailGeneration++;
        ClearLibraryArtwork();
        InvalidateLibraryWallLoad();
    }

    private static bool CanOpenStartupContent() =>
        SettingsStore.Current.DisclaimerAccepted || AppPaths.Options.Smoke;

    private void ShowStorageWarningIfNeeded()
    {
        var affected = (SettingsStore.IsSaveBlocked, PlaybackHistoryStore.IsSaveBlocked) switch
        {
            (true, true) => "设置和播放记录",
            (true, false) => "设置",
            (false, true) => "播放记录",
            _ => null,
        };
        if (affected is null) return;
        StorageWarning.Title = $"无法读取{affected}，已保留原文件";
        StorageWarning.Message = $"本次对{affected}的更改只在当前会话有效。请检查数据目录中的文件是否被占用或损坏，处理后重启应用。";
        StorageWarning.Visibility = Visibility.Visible;
        StorageWarning.IsOpen = true;
        if (SettingsStore.IsSaveBlocked)
        {
            DisclaimerSubtitle.Text = "无法读取原设置，本次同意仅在当前会话有效。请阅读以下条款，3 秒后可以同意。";
        }
    }

    private void UpdateDiagnostics()
    {
        var dataRootLabel = AppPaths.IsPortable ? $"{AppPaths.DataRoot}（便携模式）" : AppPaths.DataRoot;
        DiagDataRootText.Text = $"数据目录：{dataRootLabel}";
        DiagRuntimeText.Text = "渲染：libmpv · D3D11 · 按需合成弹幕";
        DiagInteractionText.Text = "交互模型：单实例命名管道 + 托盘后台常驻 + 事件驱动渲染";
        DataRootText.Text = AppPaths.IsPortable ? "便携模式" : "本机数据";
        ToolTipService.SetToolTip(DataRootText, dataRootLabel);
        UpdateTrayStatus();
    }

    private void UpdateTrayStatus()
    {
        var closeToTray = SettingsStore.Current.General.CloseToTray;
        TrayStatusText.Text = closeToTray ? "后台驻留已启用" : "关闭窗口即退出";
        TrayStatusText.Foreground = new SolidColorBrush(_themeDimColor);
        ToolTipService.SetToolTip(TrayStatusText,
            closeToTray ? "关闭主窗口后继续在系统托盘运行" : "关闭主窗口将直接退出程序");
        TrayIndicator.Fill = new SolidColorBrush(closeToTray ? _accent2Color : _themeDimColor);
    }

    // ---------------- 页面导航 ----------------

    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage == "schedule" && (ScheduleDetailOverlay.Visibility == Visibility.Visible ||
            AniRssWizardOverlay.Visibility == Visibility.Visible)) return;
        if (sender is Button button && button.Tag is string page)
        {
            Navigate(page);
        }
    }

    private void Navigate(string page)
    {
        CloseArtworkViewer();
        var previousPage = _currentPage;
        _currentPage = page;
        PlaceholderPage.Visibility = Visibility.Collapsed;
        SourcesPage.Visibility = Visibility.Collapsed;
        SchedulePage.Visibility = Visibility.Collapsed;
        RecentPage.Visibility = Visibility.Collapsed;
        LibraryPage.Visibility = Visibility.Collapsed;
        SettingsPage.Visibility = Visibility.Collapsed;
        if (!IsLibraryCommunityHostActive()) CloseLibraryCommunity(restoreFocus: false);
        if (page != "library")
        {
            // 页面只释放自己的详情和图片，目录扫描由主窗口持有，切页不取消。
            _pendingDetail = null;
            CancelLibraryScrape();
            CancelLibraryMaintenance();
            CloseLibraryCommunity(restoreFocus: false);
            _libraryDetailGeneration++;
            ClearLibraryArtwork();
            InvalidateLibraryWallLoad();
        }
        if (page != "sources")
        {
            CloseWebDavForm();
            CloseSmbForm();
            CloseMediaServerForm();
            CloseActiveSource();
        }
        if (page != "recent")
        {
            CancelPendingRecentWebDavOpen();
            ReleaseRecentArtwork();
        }
        if (page != "schedule")
        {
            CancelScheduleLoad();
            CancelScheduleSeasonLoad();
            CancelSchedulePosters(releaseImages: true);
            CancelScheduleSearch();
            CancelAniRssSubscriptionLoad();
            CancelAniRssOperation();
            CloseAniRssWizard(restoreFocus: false);
            CloseScheduleDetail();
        }
        if (page != "settings")
        {
            CancelAniRssSettingsOperations();
            CancelGatewaySettingsOperations();
        }

        switch (page)
        {
            case "sources":
                SourcesPage.Visibility = Visibility.Visible;
                CloseActiveSource();
                SourcesStatusText.Text = string.Empty;
                _ = RefreshSourcesAsync();
                break;
            case "schedule":
                SchedulePage.Visibility = Visibility.Visible;
                _ = LoadScheduleAsync(forceRefresh: false);
                EnsureScheduleSeasonLoaded();
                if (_scheduleView == AniRssScheduleView)
                {
                    UpdateScheduleViewUi();
                    RenderScheduleEntries();
                    _ = LoadAniRssSubscriptionsAsync(forceRefresh: false);
                }
                break;
            case "library":
                if (LibraryDetailView.Visibility == Visibility.Visible)
                {
                    CancelLibraryScrape();
                    _libraryDetailGeneration++;
                }
                LibraryPage.Visibility = Visibility.Visible;
                ShowLibraryList();
                _ = RefreshLibraryAsync();
                break;
            case "recent":
                RecentPage.Visibility = Visibility.Visible;
                RefreshRecentList();
                break;
            case "settings":
                SettingsPage.Visibility = Visibility.Visible;
                // 切换页面不覆盖正在编辑的凭证输入与状态文本。
                SyncSettingsUi(includeCredentials: false);
                _ = RefreshSubtitleFontsAsync();
                _ = RefreshCacheSummaryAsync();
                _ = RefreshAudioDevicesAsync();
                _ = RefreshBlockedShowsAsync();
                RefreshDefaultPlayerStatus();
                if (previousPage != "settings")
                {
                    RefreshAniRssSettingsFromStore(forceFormSync: true);
                    RefreshGatewaySettingsFromStore(forceFormSync: true);
                }
                if (previousPage != "settings" || !_aniRssSettingsBusy)
                {
                    // 重复点击设置导航不强制同步表单，但允许重试之前失败的连接状态检查。
                    _ = RefreshAniRssProfileAsync();
                }
                break;
        }

        UpdateNavSelection();
        FrameworkElement? target = page switch
        {
            "sources" => SourcesPage,
            "schedule" => SchedulePage,
            "recent" => RecentPage,
            "library" => LibraryPage,
            "settings" => SettingsPage,
            _ => PlaceholderPage,
        };
        ApplyPageTransition(target);
    }

    // ---------------- 免责声明 ----------------

    private void ShowDisclaimer()
    {
        _disclaimerTimer.Stop();
        _disclaimerActive = true;
        SidebarBorder.Visibility = Visibility.Collapsed;
        MainArea.Visibility = Visibility.Collapsed;
        DisclaimerPage.Visibility = Visibility.Visible;
        _disclaimerRemaining = 3;
        DisclaimerAgreeButton.IsEnabled = false;
        DisclaimerAgreeButton.Content = $"请阅读 {_disclaimerRemaining}s";
        _disclaimerTimer.Interval = TimeSpan.FromSeconds(1);
        _disclaimerTimer.Tick -= DisclaimerTimer_Tick;
        _disclaimerTimer.Tick += DisclaimerTimer_Tick;
        _disclaimerTimer.Start();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_disclaimerActive) DisclaimerDisagreeButton.Focus(FocusState.Programmatic);
        });
    }

    private void DisclaimerTimer_Tick(object? sender, object e)
    {
        _disclaimerRemaining = Math.Max(0, _disclaimerRemaining - 1);
        if (_disclaimerRemaining == 0)
        {
            _disclaimerTimer.Stop();
            DisclaimerAgreeButton.Content = "我已阅读并同意";
            DisclaimerAgreeButton.IsEnabled = true;
        }
        else
        {
            DisclaimerAgreeButton.Content = $"请阅读 {_disclaimerRemaining}s";
        }
    }

    private void DisclaimerAgreeButton_Click(object sender, RoutedEventArgs e)
    {
        if (!DisclaimerAgreeButton.IsEnabled) return;
        _disclaimerTimer.Stop();
        _disclaimerActive = false;
        SettingsStore.Current.DisclaimerAccepted = true;
        SettingsStore.RequestSave();
        AppLog.Info("已同意首次免责声明");
        DisclaimerPage.Visibility = Visibility.Collapsed;
        MainArea.Visibility = Visibility.Visible;
        ConfigureShellTitleBar();
        ApplyTheme();
        ShowStorageWarningIfNeeded();
        RefreshSettingsSaveWarning();
        Navigate(SettingsStore.Current.General.StartupPage);
        App.Instance.OnDisclaimerAccepted();
    }

    private void DisclaimerDisagreeButton_Click(object sender, RoutedEventArgs e)
    {
        _disclaimerTimer.Stop();
        App.Instance.ExitApplication();
    }

    // ---------------- 播放入口 ----------------

    private async void OpenFileButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
            var file = await picker.PickSingleFileAsync();
            if (file is not null)
            {
                App.Instance.OpenPlayer(file.Path);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("打开文件选择器失败", ex);
        }
    }

    private void OpenTestPatternButton_Click(object sender, RoutedEventArgs e)
    {
        App.Instance.OpenPlayer(null);
    }

    private void SetupDragDrop()
    {
        RootGrid.AllowDrop = true;
        RootGrid.DragOver += (_, e) =>
        {
            if (!CanOpenStartupContent())
            {
                e.AcceptedOperation = DataPackageOperation.None;
                e.Handled = true;
                return;
            }
            e.AcceptedOperation = DataPackageOperation.Copy;
        };
        RootGrid.Drop += async (_, e) =>
        {
            try
            {
                if (!CanOpenStartupContent()) return;
                if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
                var items = await e.DataView.GetStorageItemsAsync();
                foreach (var item in items)
                {
                    if (item is StorageFile file)
                    {
                        App.Instance.OpenPlayer(file.Path);
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("拖放打开文件失败", ex);
            }
        };
    }
}

internal static class ColorHexExtensions
{
    public static string ToStringHex(this Windows.UI.Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
}
