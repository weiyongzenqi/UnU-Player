using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using UnUPlayer.App.Data;
using UnUPlayer.App.Danmaku;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using UnUPlayer.App.MediaServer;
using UnUPlayer.App.Player;
using UnUPlayer.App.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;

namespace UnUPlayer.App;

public sealed partial class PlayerWindow : Window
{
    private static readonly double[] SpeedPresets = [0.5, 0.75, 1.0, 1.25, 1.5, 2.0, 3.0, 4.0];
    private static readonly HashSet<string> SubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".srt", ".ass", ".ssa", ".vtt", ".sub", ".idx", ".sup",
    };

    private const int MaxTrackedMediaServerStops = 16;
    private const int MaxManualMatchSearchResults = 30;
    private const int MaxManualMatchEpisodeResults = 500;
    private readonly List<Task> _pendingMediaServerStops = [];
    private readonly List<(long Generation, string Path)> _externalSubtitleFiles = [];
    private readonly ConcurrentQueue<string> _failedSubtitleDeletions = new();
    private readonly object _subtitleDeletionLock = new();
    private Task _subtitleDeletionChain = Task.CompletedTask;
    private CancellationTokenSource? _externalSubtitleCts;
    private Task? _externalSubtitleLoadTask;
    private CancellationTokenSource? _siblingSubtitleCts;
    private Task? _siblingSubtitleLoadTask;
    private long _siblingSubtitleAttemptedGeneration;
    private CancellationTokenSource? _danmakuLoadCts;
    private DanmakuSettings? _automaticDanmakuSettings;
    private Task? _danmakuLoadTask;
    private readonly List<Task> _danmakuLoadTasks = [];
    private int _danmakuLoadSerial;
    private IReadOnlyList<DanmakuEntry> _currentDanmakuEntries = Array.Empty<DanmakuEntry>();
    private DanmakuPlaybackSource? _currentDanmakuSource;
    private bool _manualDanmakuSelected;
    private readonly List<Task> _manualMatchTasks = [];
    private CancellationTokenSource? _manualMatchCts;
    private CancellationTokenSource? _keywordHintCts;
    private int _manualMatchSerial;
    private int _manualMatchHintSerial;
    private bool _manualMatchOpen;
    private bool _manualMatchSearching;
    private long _manualMatchAnimeId;
    private string _manualMatchAnimeTitle = string.Empty;
    private long _manualMatchSelectedEpisodeId;
    private string _manualMatchSelectedEpisodeTitle = string.Empty;
    private bool _danmakuPanelSyncing;
    private long _hintFetchAttemptedGeneration;
    private long _hintFetchInFlightGeneration;
    private string? _currentShowOverrideKey;
    private ShowOverrideSettings? _currentShowOverride;
    private ShowOverrideSettings _localShowOverrideEdits = new();
    private readonly object _showOverrideSaveLock = new();
    private readonly Dictionary<(string Key, ShowOverrideField Field), ShowOverridePatch> _pendingShowOverridePatches = new();
    private bool _showOverrideSaving;
    private Task _showOverrideWriteTask = Task.CompletedTask;
    private Task? _showOverrideLoadTask;
    private bool _closed;
    private PlaybackQueue? _playbackQueue;
    private int _queueIndex = -1;
    private int _queueTransitionSerial;
    private CancellationTokenSource? _queueTransitionCts;
    private Task? _queueTransitionTask;
    private readonly List<Task> _queueTransitionTasks = [];
    private CancellationTokenSource? _seasonQueueCts;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _autoNextTimer;
    private long _autoNextGeneration;
    private int _autoNextIndex = -1;
    private bool _queueSyncing;
    private bool _queueTransitionAutomatic;
    private (long Generation, int Index)? _pendingQueueRetry;
    private string _endReason = string.Empty;
    private bool _lastObservedDanmakuEnabled;
    private bool _lastObservedDanmakuConfigured;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _uiQueue;
    private Task? _closeCleanupTask;
    private readonly string? _initialFile;
    private readonly PlayableMedia? _initialPlayable;
    private readonly IntPtr _hwnd;
    private readonly TaskbarProgress? _taskbarProgress;
    private readonly SystemMediaControls _systemMediaControls;
    private readonly AppWindow _appWindow;
    private WindowPlacementController? _windowPlacement;
    private readonly uint _uiThreadNativeId;
    private PlayerSession? _session;
    private string? _currentFile;
    private PlayableMedia? _currentPlayable;
    private MediaServerConnectionService? _mediaServerService;
    private MediaServerPlaybackTracker? _mediaServerTracker;
    private bool _mediaServerStartRequested;
    private long _lastMediaServerProgressTicks;
    private long _mediaServerTrackGeneration;
    private (int? Audio, int? Subtitle) _mediaServerTracks;
    private string _currentTitle = "UnU-Player · 测试图案";
    private bool _sessionStarted;
    private bool _sessionReady;
    private string? _pendingLoadFile;
    private PlayableMedia? _pendingLoadPlayable;
    private bool _pendingLoadTestPattern;
    private string? _pendingSubtitleFile;
    private bool _running;
    private bool _smokeStarted;
    private bool _syncingUi;
    private bool _isFullscreen;
    private bool _ended;
    private bool _taskbarSuppressed;
    private bool _suppressSaveOnClose;
    private long _sessionStartTicks;
    private long _lastHistorySaveTicks;
    private long _currentHistoryClearGeneration;
    private string _lastTimeText = string.Empty;
    private IReadOnlyList<PlayerChapterInfo> _chapters = Array.Empty<PlayerChapterInfo>();
    private int _currentChapterPosition = -1;
    private int _pendingChapterIndex = -1;
    private long _pendingChapterUntilTicks;
    private double _duration;
    private double _lastPosition;
    private double _lastKnownDuration;
    private double _volume = 100;
    private bool _muted;
    private double _speed = 1.0;

    // smoke 交互验证结果
    private double _exerciseVolume = -1;
    private bool _exerciseMuted;
    private bool _exerciseUnmuted;
    private double _exerciseSpeed = -1;
    private int _exerciseSubtitleTracks = -1;
    private bool _exerciseSubtitleSelected;
    private bool _exerciseScreenshotExists;
    private double _exerciseSeekPosition = -1;
    private long _overlaySampleMs;
    private long _exerciseDanmakuFrames = -1;
    private long _pausedOverlayFrames = -1;
    private long _hiddenPresentDelta = -1;
    private double _hiddenPositionDelta = -1;
    private int _hiddenDropDelta = -1;
    private double _hiddenRestartPosition = -1;
    private long _hiddenRestartPresents = -1;

    public PlayerWindow(string? initialFile, PlayableMedia? initialPlayable = null)
    {
        InitializeComponent();
        _initialFile = initialFile;
        _initialPlayable = initialPlayable;
        _uiQueue = DispatcherQueue;
        _lastObservedDanmakuEnabled = SettingsStore.Current.Danmaku.Enabled;
        _lastObservedDanmakuConfigured = DanmakuAccess.IsConfigured(SettingsStore.Current.Danmaku);
        SettingsStore.SettingsChanged += OnSettingsStoreChanged;
        SettingsStore.SubtitleStyleChanged += OnSubtitleStyleChanged;
        Activated += PlayerWindow_Activated;
        Root.KeyUp += Root_KeyUp;
        Root.LostFocus += Root_LostFocus;
        ConfigurePlayerDanmakuSliderRanges();
        SyncDanmakuPanelUi();
        InitializePlaybackOptions();
        SyncQueueUi();
        RefreshPlaybackBehaviorFromStore();
        Title = "UnU-Player 播放器";
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _taskbarProgress = new TaskbarProgress(_hwnd);
        _systemMediaControls = new SystemMediaControls(_hwnd);
        _systemMediaControls.ButtonPressed += OnMediaControlButtonPressed;
        _systemMediaControls.PositionRequested += OnMediaControlPositionRequested;
        _uiThreadNativeId = NativeMethods.GetCurrentThreadId();
        _appWindow = this.AppWindow;
        _windowPlacement = new WindowPlacementController(
            _appWindow, SettingsStore.Current.PlayerWindow, 1280, 720, 320, 180, () => _isFullscreen);
        InitializeControls();
        _appWindow.Changed += PresentationChanged;
        _appWindow.Closing += PlayerWindow_AppWindowClosing;
        Closed += PlayerWindow_Closed;
        if (initialPlayable is not null)
        {
            _currentTitle = PlayableTitle(initialPlayable);
        }
        else
        {
            _currentTitle = string.IsNullOrEmpty(initialFile) || IsSubtitleFile(initialFile)
                ? "UnU-Player · 测试图案"
                : Path.GetFileName(initialFile);
        }
        TitleText.Text = _currentTitle;
        ApplyThemeFromSettings();
    }

    private static string PlayableTitle(PlayableMedia playable) =>
        string.IsNullOrWhiteSpace(playable.Title) ? "UnU-Player" : playable.Title;

    /// <summary>应用主窗口当前主题的播放器控制层样式（gradient / glass / minimal）。</summary>
    public void ApplyThemeFromSettings()
    {
        try
        {
            var theme = SettingsStore.Current.Theme;
            theme.Normalize();
            var accent = ThemePresets.ParseColor(theme.Accent);
            var bg = ThemePresets.ParseColor(theme.Background);
            Root.Background = new SolidColorBrush(bg);
            switch (theme.Player)
            {
                case "glass":
                    var glassBg = new SolidColorBrush(Windows.UI.Color.FromArgb(0xB8, bg.R, bg.G, bg.B));
                    var glassStroke = new SolidColorBrush(ThemePresets.WithAlpha("#FFFFFF", 0x33));
                    TopBar.Background = glassBg;
                    TopBar.BorderBrush = glassStroke;
                    TopBar.BorderThickness = new Thickness(1);
                    TopBar.CornerRadius = new CornerRadius(12);
                    TopBar.Margin = new Thickness(12, 10, 12, 0);
                    ControlsBar.Background = glassBg;
                    ControlsBar.BorderBrush = glassStroke;
                    ControlsBar.BorderThickness = new Thickness(1);
                    ControlsBar.CornerRadius = new CornerRadius(12);
                    ControlsBar.Margin = new Thickness(12, 0, 12, 10);
                    break;
                case "minimal":
                    TopBar.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x33, 0, 0, 0));
                    TopBar.BorderThickness = new Thickness(0);
                    TopBar.CornerRadius = new CornerRadius(0);
                    TopBar.Margin = new Thickness(0);
                    ControlsBar.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x33, 0, 0, 0));
                    ControlsBar.BorderThickness = new Thickness(0);
                    ControlsBar.CornerRadius = new CornerRadius(0);
                    ControlsBar.Margin = new Thickness(0);
                    break;
                default:
                    TopBar.Background = new LinearGradientBrush
                    {
                        StartPoint = new Windows.Foundation.Point(0, 0),
                        EndPoint = new Windows.Foundation.Point(0, 1),
                        GradientStops =
                        {
                            new GradientStop { Color = Windows.UI.Color.FromArgb(0xE6, 0, 0, 0), Offset = 0 },
                            new GradientStop { Color = Windows.UI.Color.FromArgb(0xBD, 0, 0, 0), Offset = 0.52 },
                            new GradientStop { Color = Windows.UI.Color.FromArgb(0x00, 0, 0, 0), Offset = 1 },
                        },
                    };
                    TopBar.BorderThickness = new Thickness(0);
                    TopBar.CornerRadius = new CornerRadius(0);
                    TopBar.Margin = new Thickness(0);
                    ControlsBar.Background = new LinearGradientBrush
                    {
                        StartPoint = new Windows.Foundation.Point(0, 0),
                        EndPoint = new Windows.Foundation.Point(0, 1),
                        GradientStops =
                        {
                            new GradientStop { Color = Windows.UI.Color.FromArgb(0x00, 0, 0, 0), Offset = 0 },
                            new GradientStop { Color = Windows.UI.Color.FromArgb(0xCC, 0, 0, 0), Offset = 1 },
                        },
                    };
                    ControlsBar.BorderThickness = new Thickness(0);
                    ControlsBar.CornerRadius = new CornerRadius(0);
                    ControlsBar.Margin = new Thickness(0);
                    break;
            }
            Timeline.SetAccent(accent);
            VolumeSlider.Foreground = new SolidColorBrush(accent);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"应用播放器主题失败: {ex.Message}");
        }
    }

    private void OnSettingsStoreChanged()
    {
        if (_closed) return;
        if (_uiQueue.HasThreadAccess)
        {
            RefreshEpisodeAccess();
            RefreshDanmakuSettingsFromStore(allowAutoLoad: true);
            RefreshPlaybackBehaviorFromStore();
            ApplySubtitleStyleFromStore();
        }
        else
        {
            _uiQueue.TryEnqueue(() =>
            {
                RefreshEpisodeAccess();
                RefreshDanmakuSettingsFromStore(allowAutoLoad: true);
                RefreshPlaybackBehaviorFromStore();
                ApplySubtitleStyleFromStore();
            });
        }
    }

    private void OnSubtitleStyleChanged()
    {
        if (_closed) return;
        if (_uiQueue.HasThreadAccess)
        {
            ApplySubtitleStyleFromStore();
            return;
        }
        _uiQueue.TryEnqueue(ApplySubtitleStyleFromStore);
    }

    private void SyncLoadedSubtitleStyle(long generation)
    {
        var subtitle = SettingsStore.Current.Subtitle;
        var defaults = SubtitleStyle.FromSettings(subtitle, SubtitleFontStore.ResolveMpvDirectory(subtitle));
        SyncSubtitleOptions(_subtitleEdits.Resolve(generation, defaults));
    }

    private void ApplySubtitleStyleFromStore()
    {
        if (_closed || _session is null) return;
        var subtitle = SettingsStore.Current.Subtitle;
        var defaults = SubtitleStyle.FromSettings(subtitle, SubtitleFontStore.ResolveMpvDirectory(subtitle));
        var style = _subtitleEdits.Resolve(_session.LoadGeneration, defaults);
        SyncSubtitleOptions(style);
        _session.ApplySubtitleStyle(style);
    }

    private void PlayerWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        _playerActive = args.WindowActivationState != WindowActivationState.Deactivated;
        if (!_playerActive)
        {
            Root.SetHidden(false);
            CancelRightArrow();
            CancelPointerActions();
            _keyboardNavigation = false;
            if (ControlsBar.Visibility == Visibility.Visible) WakeControls();
            return;
        }
        _windowPlacement?.ApplyStartupMaximize();
        WakeControls();
        RefreshDanmakuSettingsFromStore(allowAutoLoad: false);
        RefreshPlaybackBehaviorFromStore();
        ApplySubtitleStyleFromStore();
    }

    private void RefreshDanmakuSettingsFromStore(bool allowAutoLoad)
    {
        if (!_uiQueue.HasThreadAccess)
        {
            _uiQueue.TryEnqueue(() => RefreshDanmakuSettingsFromStore(allowAutoLoad));
            return;
        }
        if (_closed) return;
        var danmaku = SettingsStore.Current.Danmaku;
        var enabled = danmaku.Enabled;
        if (DanmakuPlaybackLoader.ShouldCancelAutoLoad(_automaticDanmakuSettings, danmaku, _currentDanmakuSource))
        {
            CancelDanmakuLoading();
            ShowMatchSummary(enabled ? "匹配设置已更改，可重新匹配" : "已关闭弹幕，自动匹配已停止", retry: enabled);
        }
        var configured = DanmakuAccess.IsConfigured(danmaku);
        var enabledTurnedOn = enabled && !_lastObservedDanmakuEnabled;
        var configuredTurnedOn = configured && !_lastObservedDanmakuConfigured;
        _lastObservedDanmakuEnabled = enabled;
        _lastObservedDanmakuConfigured = configured;
        SyncDanmakuPanelUi();
        if (_session is null) return;
        ApplyPlayerDanmakuRuntimeConfig();
        if (allowAutoLoad && enabled && (enabledTurnedOn || configuredTurnedOn))
        {
            TryAutoLoadDanmakuForCurrentSource();
        }
    }

    private void PresentationChanged(AppWindow sender, AppWindowChangedEventArgs args) => UpdatePresentation();

    private void UpdatePresentation()
    {
        UpdateTechnicalInfoSampling();
        if (_closed || _session is null || AppPaths.Options.Smoke) return;
        var minimized = _appWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
        if (!_appWindow.IsVisible || minimized) Root.SetHidden(false);
        _session.SetPresentationVisible(_appWindow.IsVisible && !minimized);
    }

    private async void Root_Loaded(object sender, RoutedEventArgs e)
    {
        if (_sessionStarted || _closed || App.Instance.IsExiting) return;
        _sessionStarted = true;
        Root.Focus(FocusState.Programmatic);
        _session = new PlayerSession(VideoPanel);
        UpdatePresentation();
        _session.StatusChanged += OnStatusChanged;
        _session.ErrorOccurred += OnErrorOccurred;
        _session.FileEnded += OnFileEnded;
        _session.PauseChanged += OnPauseChanged;
        _session.TimeChanged += OnTimeChanged;
        _session.TracksChanged += OnTracksChanged;
        _session.ChaptersChanged += OnChaptersChanged;
        _session.FileLoaded += OnFileLoaded;
        _session.BufferingChanged += OnBufferingChanged;
        _session.VolumeChanged += OnVolumeChanged;
        _session.MuteChanged += OnMuteChanged;
        _session.SpeedChanged += OnSpeedChanged;
        _sessionStartTicks = Environment.TickCount64;
        var session = _session;
        try
        {
            session.Initialize();
            ApplySubtitleStyleFromStore();
            await session.ReadyTask;
            if (_closed || App.Instance.IsExiting || !ReferenceEquals(session, _session)) return;
            _sessionReady = true;
            UpdateTechnicalInfoSampling();
            AppLog.Info($"播放器就绪，初始化耗时 {Environment.TickCount64 - _sessionStartTicks} ms");
            if (_pendingLoadPlayable is not null)
            {
                var pending = _pendingLoadPlayable;
                _pendingLoadPlayable = null;
                LoadPlayable(pending);
            }
            else if (_pendingLoadFile is not null)
            {
                var pending = _pendingLoadFile;
                _pendingLoadFile = null;
                LoadPath(pending);
            }
            else if (_pendingLoadTestPattern)
            {
                _pendingLoadTestPattern = false;
                LoadTestPattern();
            }
            else if (_initialPlayable is not null)
            {
                LoadPlayable(_initialPlayable);
            }
            else if (!string.IsNullOrEmpty(_initialFile))
            {
                LoadPath(_initialFile);
            }
            else
            {
                LoadTestPattern();
            }
            if (_pendingSubtitleFile is not null)
            {
                var pendingSubtitle = _pendingSubtitleFile;
                _pendingSubtitleFile = null;
                LoadPath(pendingSubtitle);
            }

            if (AppPaths.Options.Smoke)
            {
                _ = RunSmokeAsync();
            }
        }
        catch (Exception ex)
        {
            if (_closed || App.Instance.IsExiting || !ReferenceEquals(session, _session)) return;
            StatusText.Text = $"初始化失败: {ex.Message}";
            AppLog.Error("播放器初始化失败", ex);
            if (AppPaths.Options.Smoke)
            {
                await TryWriteSmokeErrorAsync(ex);
                App.Instance.ExitApplication();
            }
        }
    }

    public void LoadFileFromOutside(string path)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                LoadPath(path);
            }
            catch (Exception ex)
            {
                StatusText.Text = "无法加载视频";
                AppLog.Error("加载视频失败", ex);
            }
        });
    }

    public void LoadPlayableFromOutside(PlayableMedia playable)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                LoadPlayable(playable);
            }
            catch (Exception ex)
            {
                StatusText.Text = "无法加载视频";
                AppLog.Error("加载网络视频失败", ex);
            }
        });
    }

    public void LoadTestPatternFromOutside()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                LoadTestPattern();
            }
            catch (Exception ex)
            {
                StatusText.Text = "无法加载测试图案";
                AppLog.Error("加载测试图案失败", ex);
            }
        });
    }

    private bool CanRequestLoad()
    {
        if (_closed || App.Instance.IsExiting) return false;
        // 就绪任务成功后仍可能遇到设备或线程故障。不要把后来的请求记作已播放。
        if (_session is not { IsStopping: true }) return true;
        StatusText.Text = "播放会话已停止，请关闭播放窗口后重新打开视频。";
        return false;
    }

    private void LoadTestPattern()
    {
        if (!CanRequestLoad()) return;
        if (_session is null || !_sessionReady)
        {
            _pendingLoadTestPattern = true;
            _pendingLoadFile = null;
            _pendingLoadPlayable = null;
            return;
        }
        SaveHistory();
        CancelRightArrow();
        var loadGeneration = _session.LoadTestPattern();
        if (loadGeneration == 0) return;
        SyncLoadedSubtitleStyle(loadGeneration);
        CancelQueueOperations();
        CancelExternalSubtitleLoading();
        CancelSiblingSubtitleLoading();
        StopMediaServerReporting(failed: false);
        _currentHistoryClearGeneration = PlaybackHistoryStore.ClearGeneration;
        CloseEpisodeInfo();
        _currentPlayable = null;
        _currentFile = null;
        _playbackQueue = null;
        _queueIndex = -1;
        SyncQueueUi();
        _currentTitle = "UnU-Player · 测试图案";
        _lastPosition = 0;
        _lastKnownDuration = 0;
        _duration = 0;
        _lastTimeText = string.Empty;
        _ended = false;
        _running = TaskbarProgressPolicy.ResolveRunningOnLoad(_session.UserPaused);
        _taskbarSuppressed = false;
        _endReason = string.Empty;
        TitleText.Text = _currentTitle;
        UpdateTransportIndicators();
        CloseManualMatchDialog();
        CancelDanmakuLoading();
        _currentDanmakuEntries = Array.Empty<DanmakuEntry>();
        _currentDanmakuSource = null;
        _manualDanmakuSelected = false;
        _currentShowOverrideKey = null;
        _currentShowOverride = null;
        _localShowOverrideEdits = new ShowOverrideSettings();
        _session.ClearDanmaku();
        CleanupExternalSubtitleFilesExcept(loadGeneration);
    }

    /// <summary>退出前的最终进度记录（由 App 在同步保存播放记录前调用）。</summary>
    public void FlushHistoryForExit() => SaveHistory();

    public Task CloseForExit()
    {
        CancelRightArrow();
        _suppressSaveOnClose = true;
        CancelDanmakuLoading();
        var session = _session;
        try
        {
            Close();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"关闭播放器窗口失败: {ex.Message}");
        }
        finally
        {
            // Closed 正常已触发 Dispose；兜底确保停止上报与后台清理任务一定启动并返回完成信号。
            _taskbarProgress?.Dispose();
            _systemMediaControls.Dispose();
            StopMediaServerReporting(failed: false);
            session?.Dispose();
            _session = null;
            _closeCleanupTask ??= BuildCloseCleanup(session?.CleanupCompletion);
        }
        return _closeCleanupTask ?? session?.CleanupCompletion ?? Task.CompletedTask;
    }

    /// <summary>退出前收集本窗口尚未完成的媒体服务器停止上报任务，供 App 在关闭共享传输前有界等待。</summary>
    public Task[] TakePendingMediaServerStopTasks()
    {
        PruneCompletedMediaServerStops();
        var tasks = _pendingMediaServerStops.ToArray();
        _pendingMediaServerStops.Clear();
        return tasks;
    }

    private bool HasCurrentMedia() =>
        _currentPlayable is not null ||
        (!string.IsNullOrEmpty(_currentFile) &&
         !_currentFile.StartsWith("av://", StringComparison.OrdinalIgnoreCase));

    private void LoadPlayable(PlayableMedia playable, double? startOverride = null)
    {
        if (!CanRequestLoad()) return;
        if (_session is null || !_sessionReady)
        {
            _pendingLoadPlayable = playable;
            _pendingLoadFile = null;
            _pendingLoadTestPattern = false;
            return;
        }
        CancelQueueOperations();
        SaveHistory();
        var start = startOverride ?? GetResumeSeconds(playable);
        long loadGeneration;
        try
        {
            CancelRightArrow();
            loadGeneration = _session.LoadPlayable(playable, start);
            if (loadGeneration == 0) return;
            SyncLoadedSubtitleStyle(loadGeneration);
        }
        catch (ArgumentException ex)
        {
            StatusText.Text = "无法播放：网络请求选项无效";
            AppLog.Error($"构建播放网络选项失败: {ex.Message}");
            return;
        }
        // 仅在本次加载请求已成功排队后停止旧上报；选项构建失败时旧媒体与旧上报继续保留。
        StopMediaServerReporting(failed: false);
        CancelExternalSubtitleLoading();
        CancelSiblingSubtitleLoading();
        CleanupExternalSubtitleFilesExcept(loadGeneration);
        var title = PlayableTitle(playable);
        _currentHistoryClearGeneration = PlaybackHistoryStore.ClearGeneration;
        CloseEpisodeInfo();
        _currentPlayable = playable;
        _playbackQueue = playable.Queue;
        _queueIndex = playable.Queue?.CurrentIndex ?? -1;
        SyncQueueUi();
        BeginMediaServerReporting(playable.MediaServerPlayback);
        _currentFile = null;
        _currentTitle = title;
        _ended = false;
        _running = TaskbarProgressPolicy.ResolveRunningOnLoad(_session.UserPaused);
        _taskbarSuppressed = false;
        _endReason = string.Empty;
        TitleText.Text = title;
        _lastPosition = start;
        _lastKnownDuration = 0;
        _duration = 0;
        _lastTimeText = string.Empty;
        UpdateTransportIndicators();
        if (start > 0.5) StatusText.Text = $"从 {FormatTime(start)} 续播 · {title}";
        BeginExternalSubtitleLoading(playable, loadGeneration);
        StartDanmakuAutoLoad(null, playable, loadGeneration);
    }

    private void LoadPath(string path, double? startOverride = null)
    {
        if (!CanRequestLoad()) return;
        if (_session is null || !_sessionReady)
        {
            if (IsSubtitleFile(path))
            {
                _pendingSubtitleFile = path;
                return;
            }
            _pendingLoadFile = path;
            _pendingLoadPlayable = null;
            _pendingLoadTestPattern = false;
            return;
        }
        if (IsSubtitleFile(path))
        {
            // 外部唤起或主窗口选择字幕文件时，不替换当前视频，按外挂字幕处理。
            if (!HasCurrentMedia())
            {
                StatusText.Text = "请先打开视频文件，再加载外挂字幕";
                return;
            }
            LoadManualSubtitle(path);
            StatusText.Text = $"正在加载字幕: {Path.GetFileName(path)}";
            return;
        }
        SaveHistory();
        var start = startOverride ?? PlaybackHistoryStore.ComputeResumeSeconds(PlaybackHistoryStore.Find(path));
        CancelRightArrow();
        var loadGeneration = _session.LoadFileWithStart(path, start);
        if (loadGeneration == 0) return;
        SyncLoadedSubtitleStyle(loadGeneration);
        CancelQueueOperations();
        CancelExternalSubtitleLoading();
        CancelSiblingSubtitleLoading();
        StopMediaServerReporting(failed: false);
        _currentHistoryClearGeneration = PlaybackHistoryStore.ClearGeneration;
        CloseEpisodeInfo();
        _currentPlayable = null;
        _playbackQueue = null;
        _queueIndex = -1;
        SyncQueueUi();
        _currentFile = path;
        _currentTitle = Path.GetFileName(path);
        _ended = false;
        _running = TaskbarProgressPolicy.ResolveRunningOnLoad(_session.UserPaused);
        _taskbarSuppressed = false;
        _endReason = string.Empty;
        TitleText.Text = _currentTitle;
        _lastPosition = start;
        _lastKnownDuration = 0;
        _duration = 0;
        _lastTimeText = string.Empty;
        UpdateTransportIndicators();
        if (start > 0.5) StatusText.Text = $"从 {FormatTime(start)} 续播 · {Path.GetFileName(path)}";
        CleanupExternalSubtitleFilesExcept(loadGeneration);
        StartDanmakuAutoLoad(path, null, loadGeneration);
    }

    // ---------------- 播放队列与下一集 ----------------

    private void CancelQueueTransition()
    {
        _queueTransitionSerial++;
        _queueTransitionAutomatic = false;
        _pendingQueueRetry = null;
        var cts = _queueTransitionCts;
        _queueTransitionCts = null;
        _queueTransitionTask = null;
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
            AppLog.Warn($"取消队列切换准备失败: {ex.GetType().Name}");
        }
    }

    private void CancelQueueOperations()
    {
        CancelPendingAutoNext();
        CancelQueueTransition();
        _seasonQueueCts?.Cancel();
        _seasonQueueCts = null;
    }

    private async Task CompleteServerSeasonAsync(PlaybackQueue current,
        Func<PlayableMedia, CancellationToken, Task<PlaybackQueue?>> complete, long generation)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _seasonQueueCts = cts;
        try
        {
            var season = await Task.Run(() => complete(current.Current, cts.Token), cts.Token);
            if (cts.IsCancellationRequested || _closed || (_ended && _endReason != "EOF") || generation != _session?.LoadGeneration ||
                !ReferenceEquals(_playbackQueue, current) || !ReferenceEquals(_seasonQueueCts, cts) ||
                HasQueueTransitionInFlight || season is null || season.Items.Count < current.Items.Count ||
                season.Current.MediaKey != current.Current.MediaKey) return;
            // 片尾才补齐的列表允许手动选集。只迁移原先已经安排、且仍指向同一集的自动播放。
            if (_autoNextTimer is not null)
            {
                if (PlaybackQueueAutoAdvance.RemapPending(current, _autoNextIndex, season) is int mapped)
                    _autoNextIndex = mapped;
                else CancelPendingAutoNext();
            }
            _playbackQueue = season;
            _queueIndex = season.CurrentIndex;
            SyncQueueUi();
            UpdateTransportIndicators();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppLog.Warn($"补充同季选集失败，保留原队列（{ex.GetType().Name}）");
        }
        finally
        {
            if (ReferenceEquals(_seasonQueueCts, cts)) _seasonQueueCts = null;
        }
    }

    private void CancelPendingAutoNext()
    {
        _autoNextGeneration = 0;
        _autoNextIndex = -1;
        var timer = _autoNextTimer;
        _autoNextTimer = null;
        if (timer is null) return;
        timer.Stop();
        timer.Tick -= AutoNextTimer_Tick;
    }

    private void ScheduleAutoNext(long generation, int nextIndex)
    {
        if (_closed) return;
        CancelPendingAutoNext();
        var timer = _uiQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(350);
        timer.IsRepeating = false;
        _autoNextTimer = timer;
        _autoNextGeneration = generation;
        _autoNextIndex = nextIndex;
        timer.Tick += AutoNextTimer_Tick;
        timer.Start();
    }

    private void AutoNextTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (!ReferenceEquals(sender, _autoNextTimer)) return;
        var generation = _autoNextGeneration;
        var nextIndex = _autoNextIndex;
        CancelPendingAutoNext();
        if (_closed || _session is null || !_ended) return;
        if (generation == 0 || generation != _session.LoadGeneration) return;
        if (!PlaybackEndBehaviors.IsAutoNext(SettingsStore.Current.Playback.EndBehavior)) return;
        var queue = _playbackQueue;
        if (queue is not { HasNext: true } || _queueIndex != queue.CurrentIndex || nextIndex != _queueIndex + 1) return;
        StartQueueIndexSelection(nextIndex, automatic: true);
    }

    private bool HasQueueTransitionInFlight =>
        _queueTransitionCts is not null || _queueTransitionTask is { IsCompleted: false };

    private void StartQueueIndexSelection(int index, bool automatic, double? retryAt = null)
    {
        if (!CanRequestLoad() || _session is null || !_sessionReady) return;
        var queue = _playbackQueue;
        if (queue is null || index < 0 || index >= queue.Items.Count) return;
        if (!automatic && index == _queueIndex && retryAt is null) return;
        // 键盘、按钮和系统媒体键共用一次重试，显式切集仍可取消准备中的旧请求。
        var generation = _session.LoadGeneration;
        if (PlaybackViewPolicy.IsPendingRetry(_pendingQueueRetry, generation, index, retryAt)) return;
        CancelRightArrow();
        CancelQueueOperations();
        var target = queue.Items[index];
        var prepare = queue.PrepareItemAsync;
        if (prepare is null)
        {
            LoadPlayable(target with { Queue = queue.MoveTo(index) }, retryAt);
            return;
        }
        var serial = ++_queueTransitionSerial;
        var cts = new CancellationTokenSource();
        _queueTransitionCts = cts;
        _queueTransitionAutomatic = automatic;
        _pendingQueueRetry = retryAt.HasValue ? (generation, index) : null;
        StatusText.Text = retryAt.HasValue ? "正在重新准备播放…" : automatic ? "正在准备下一集…" : "正在准备所选剧集…";
        _queueTransitionTasks.RemoveAll(task => task.IsCompleted);
        _queueTransitionTask = PrepareQueueItemAsync(queue, target, index, serial, cts, retryAt);
        _queueTransitionTasks.Add(_queueTransitionTask);
    }

    private async Task PrepareQueueItemAsync(
        PlaybackQueue queue,
        PlayableMedia target,
        int index,
        int serial,
        CancellationTokenSource cts,
        double? retryAt)
    {
        try
        {
            var prepare = queue.PrepareItemAsync;
            if (prepare is null) return;
            PlayableMedia? prepared = null;
            Exception? failure = null;
            try
            {
                prepared = await prepare(target, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            _uiQueue.TryEnqueue(() =>
            {
                if (_closed || serial != _queueTransitionSerial || !ReferenceEquals(_queueTransitionCts, cts)) return;
                var automatic = _queueTransitionAutomatic;
                _queueTransitionAutomatic = false;
                _pendingQueueRetry = null;
                _queueTransitionCts = null;
                _queueTransitionTask = null;
                if (!ReferenceEquals(_playbackQueue, queue)) return;
                if (PlaybackQueueAutoAdvance.ShouldAbortAutomaticTransition(
                        automatic, SettingsStore.Current.Playback.EndBehavior))
                {
                    if (_ended) StatusText.Text = PlaybackEndedStatusText();
                    return;
                }
                if (failure is not null)
                {
                    StatusText.Text = retryAt.HasValue ? "准备播放失败，请稍后按空格重试" : "无法切换所选剧集，请稍后重试";
                    AppLog.Warn($"准备队列媒体失败: {failure.GetType().Name}");
                    return;
                }
                if (prepared is null || string.IsNullOrWhiteSpace(prepared.Url))
                {
                    StatusText.Text = "无法切换所选剧集：媒体地址无效";
                    AppLog.Warn("准备队列媒体返回空地址");
                    return;
                }
                var updatedQueue = queue.ReplaceItem(index, prepared);
                LoadPlayable(prepared with { Queue = updatedQueue.MoveTo(index) }, retryAt);
            });
        }
        finally
        {
            cts.Dispose();
        }
    }

    private void SelectRelativeQueue(int delta)
    {
        var queue = _playbackQueue;
        if (queue is null || _queueIndex != queue.CurrentIndex || !queue.CanStep(delta)) return;
        StartQueueIndexSelection(_queueIndex + delta, automatic: false);
    }

    private void SyncQueueUi()
    {
        var queue = _playbackQueue;
        var hasQueue = queue is not null && _queueIndex >= 0 && _queueIndex < queue.Items.Count;
        if (queue is { Items.Count: 1 } && queue.Current.SourceKind is MediaSourceKind.Jellyfin or MediaSourceKind.Emby)
            hasQueue = false;
        if (!hasQueue)
        {
            QueuePanel.Visibility = Visibility.Collapsed;
            PreviousEpisodeButton.Visibility = Visibility.Collapsed;
            NextEpisodeButton.Visibility = Visibility.Collapsed;
            QueueButton.Visibility = Visibility.Collapsed;
            QueueList.ItemsSource = null;
            QueueCountText.Text = string.Empty;
            return;
        }
        QueueButton.Visibility = Visibility.Visible;
        PreviousEpisodeButton.Visibility = Visibility.Visible;
        NextEpisodeButton.Visibility = Visibility.Visible;
        PreviousEpisodeButton.IsEnabled = queue!.HasPrevious;
        NextEpisodeButton.IsEnabled = queue.HasNext;
        SyncQueuePanelUi();
    }

    private void SyncQueuePanelUi()
    {
        var queue = _playbackQueue;
        if (queue is null || _queueIndex < 0 || _queueIndex >= queue.Items.Count) return;
        if (QueuePanel.Visibility != Visibility.Visible) return;
        var previousSyncing = _queueSyncing;
        _queueSyncing = true;
        try
        {
            QueueCountText.Text = queue.CompleteSeasonAsync is null
                ? $"第 {_queueIndex + 1} / {queue.Items.Count} 项"
                : $"已载入 {queue.Items.Count} 项 · 仅连续集可连播";
            var views = new List<PlaybackQueueItemView>(queue.Items.Count);
            for (var index = 0; index < queue.Items.Count; index++)
            {
                var item = queue.Items[index];
                views.Add(new PlaybackQueueItemView
                {
                    Entry = item,
                    Index = index,
                    IndexLabel = (index + 1).ToString(CultureInfo.InvariantCulture),
                    Title = PlayableTitle(item),
                    Subtitle = QueueSourceLabel(item.SourceKind),
                    CurrentLabel = index == _queueIndex ? "当前播放" : string.Empty,
                });
            }
            QueueList.ItemsSource = views;
            // 刚显示面板时虚拟列表尚无视口，立即滚动会失效。后补的完整队列也需要重新定位。
            QueueList.LayoutUpdated -= RevealCurrentQueueItem;
            QueueList.LayoutUpdated += RevealCurrentQueueItem;
            SelectQueueEndBehaviorCombo(PlaybackEndBehaviors.Normalize(SettingsStore.Current.Playback.EndBehavior));
        }
        finally
        {
            _queueSyncing = previousSyncing;
        }
    }

    private string PlaybackEndedStatusText() =>
        _endReason.StartsWith("ERROR", StringComparison.Ordinal) ? $"播放失败，按空格重试（{_endReason}）" :
        string.IsNullOrEmpty(_endReason) ? "播放结束" : $"播放结束（{_endReason}）";

    private void RefreshPlaybackBehaviorFromStore()
    {
        if (_closed) return;
        if (!_uiQueue.HasThreadAccess)
        {
            _uiQueue.TryEnqueue(RefreshPlaybackBehaviorFromStore);
            return;
        }
        SyncKeyboardOptions();
        var previousSyncing = _queueSyncing;
        _queueSyncing = true;
        try
        {
            SelectQueueEndBehaviorCombo(PlaybackEndBehaviors.Normalize(SettingsStore.Current.Playback.EndBehavior));
        }
        finally
        {
            _queueSyncing = previousSyncing;
        }
        if (_queueTransitionAutomatic &&
            _queueTransitionCts is not null &&
            PlaybackQueueAutoAdvance.ShouldAbortAutomaticTransition(true, SettingsStore.Current.Playback.EndBehavior))
        {
            CancelQueueTransition();
            if (_ended) StatusText.Text = PlaybackEndedStatusText();
        }
    }

    private void SelectQueueEndBehaviorCombo(string normalizedMode)
    {
        var target = -1;
        for (var index = 0; index < QueueEndBehaviorCombo.Items.Count; index++)
        {
            if (QueueEndBehaviorCombo.Items[index] is ComboBoxItem { Tag: string tag } &&
                string.Equals(PlaybackEndBehaviors.Normalize(tag), normalizedMode, StringComparison.Ordinal))
            {
                target = index;
                break;
            }
        }
        if (target >= 0 && QueueEndBehaviorCombo.SelectedIndex != target)
        {
            QueueEndBehaviorCombo.SelectedIndex = target;
        }
    }

    private static string QueueSourceLabel(MediaSourceKind kind) => kind switch
    {
        MediaSourceKind.Local => "本地",
        MediaSourceKind.WebDav => "WebDAV",
        MediaSourceKind.Smb => "SMB",
        MediaSourceKind.Jellyfin => "Jellyfin",
        MediaSourceKind.Emby => "Emby",
        MediaSourceKind.Ftp => "FTP",
        _ => "外部",
    };

    private void QueueButton_Click(object sender, RoutedEventArgs e)
    {
        if (_playbackQueue is null) return;
        CloseEpisodeInfo();
        WakeControls();
        PlaybackOptions.Visibility = Visibility.Collapsed;
        var show = QueuePanel.Visibility != Visibility.Visible;
        QueuePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            DanmakuPanel.Visibility = Visibility.Collapsed;
            SyncQueuePanelUi();
        }
        Root.Focus(FocusState.Programmatic);
    }

    private void RevealCurrentQueueItem(object? sender, object e)
    {
        QueueList.LayoutUpdated -= RevealCurrentQueueItem;
        if (_closed || QueuePanel.Visibility != Visibility.Visible ||
            QueueList.ItemsSource is not IReadOnlyList<PlaybackQueueItemView> views ||
            (uint)_queueIndex >= (uint)views.Count) return;
        QueueList.ScrollIntoView(views[_queueIndex], ScrollIntoViewAlignment.Leading);
    }

    private void QueuePanelClose_Click(object sender, RoutedEventArgs e)
    {
        ClosePanels();
    }

    private void QueueList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is PlaybackQueueItemView item) SelectQueueItem(item);
    }

    private void QueueList_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is ListViewBase list &&
            ListKeyboardActivation.TryGetActivatedItem(list, e, out var item) &&
            item is PlaybackQueueItemView queueItem)
        {
            SelectQueueItem(queueItem);
        }
    }

    private void SelectQueueItem(PlaybackQueueItemView item)
    {
        // 补页可能在按下与抬起之间插入其他剧集，旧行的索引不能用于新队列。
        if (_playbackQueue is null || (uint)item.Index >= (uint)_playbackQueue.Items.Count ||
            !ReferenceEquals(item.Entry, _playbackQueue.Items[item.Index]))
        {
            Root.Focus(FocusState.Programmatic);
            return;
        }
        if (item.Index == _queueIndex)
        {
            Root.Focus(FocusState.Programmatic);
            return;
        }
        QueuePanel.Visibility = Visibility.Collapsed;
        Root.Focus(FocusState.Programmatic);
        StartQueueIndexSelection(item.Index, automatic: false);
    }

    private void QueueEndBehaviorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_queueSyncing) return;
        if (QueueEndBehaviorCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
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

    private void PreviousEpisode_Click(object sender, RoutedEventArgs e)
    {
        SelectRelativeQueue(-1);
        Root.Focus(FocusState.Programmatic);
    }

    private void NextEpisode_Click(object sender, RoutedEventArgs e)
    {
        SelectRelativeQueue(1);
        Root.Focus(FocusState.Programmatic);
    }

    internal static double GetResumeSeconds(PlayableMedia playable)
    {
        if (TryResolveMediaServerKey(playable, out var serverKey))
        {
            var history = PlaybackHistoryStore.Find(serverKey);
            if (history is not null)
            {
                // 已有本地历史时以本地记录为准（含已看完返回 0），避免回落到过期服务器进度。
                return PlaybackHistoryStore.ComputeResumeSeconds(history);
            }
            if (playable.InitialPositionSeconds is double initial)
            {
                return PlaybackHistoryStore.ComputeResumeSeconds(initial, null);
            }
            return 0;
        }
        if (playable.SourceKind == MediaSourceKind.WebDav &&
            playable.MediaKey is { Length: > 0 } mediaKey &&
            MediaKeys.TryParseWebDav(mediaKey, out _, out _))
        {
            return PlaybackHistoryStore.ComputeResumeSeconds(PlaybackHistoryStore.Find(mediaKey));
        }
        if (playable.SourceKind == MediaSourceKind.Smb &&
            playable.MediaKey is { Length: > 0 } smbMediaKey &&
            MediaKeys.TryParseSmb(smbMediaKey, out _, out _))
        {
            return PlaybackHistoryStore.ComputeResumeSeconds(PlaybackHistoryStore.Find(smbMediaKey));
        }
        if (playable.SourceKind == MediaSourceKind.Local &&
            !string.IsNullOrWhiteSpace(playable.Url) &&
            !playable.Url.StartsWith("av://", StringComparison.OrdinalIgnoreCase))
        {
            return PlaybackHistoryStore.ComputeResumeSeconds(PlaybackHistoryStore.FindLocalEpisode(playable));
        }
        return 0;
    }

    private void SaveHistory()
    {
        // 用户清空历史后，当前仍在播放的条目在切换新媒体前不再写回，避免清空结果被下一次自动保存撤销。
        if (_currentHistoryClearGeneration != PlaybackHistoryStore.ClearGeneration) return;
        if (_currentPlayable is not null)
        {
            if (_lastKnownDuration <= 0 && _lastPosition <= 0) return;
            if (_currentPlayable.SourceKind == MediaSourceKind.WebDav &&
                _currentPlayable.MediaKey is { Length: > 0 } mediaKey &&
                MediaKeys.TryParseWebDav(mediaKey, out _, out _))
            {
                PlaybackHistoryStore.RecordWebDav(
                    mediaKey,
                    PlayableTitle(_currentPlayable),
                    _lastPosition,
                    _lastKnownDuration,
                    _currentPlayable.ShowOverrideKey);
                _lastHistorySaveTicks = Environment.TickCount64;
            }
            else if (_currentPlayable.SourceKind == MediaSourceKind.Smb &&
                     _currentPlayable.MediaKey is { Length: > 0 } smbMediaKey &&
                     MediaKeys.TryParseSmb(smbMediaKey, out _, out _))
            {
                PlaybackHistoryStore.RecordSmb(
                    smbMediaKey,
                    PlayableTitle(_currentPlayable),
                    _lastPosition,
                    _lastKnownDuration,
                    _currentPlayable.ShowOverrideKey);
                _lastHistorySaveTicks = Environment.TickCount64;
            }
            else if (TryResolveMediaServerKey(_currentPlayable, out var serverKey))
            {
                PlaybackHistoryStore.RecordMediaServer(
                    serverKey,
                    PlayableTitle(_currentPlayable),
                    _lastPosition,
                    _lastKnownDuration);
                _lastHistorySaveTicks = Environment.TickCount64;
            }
            else if (_currentPlayable.SourceKind == MediaSourceKind.Local &&
                     !string.IsNullOrWhiteSpace(_currentPlayable.Url) &&
                     !_currentPlayable.Url.StartsWith("av://", StringComparison.OrdinalIgnoreCase))
            {
                PlaybackHistoryStore.Record(
                    _currentPlayable.Url,
                    _lastPosition,
                    _lastKnownDuration,
                    _currentPlayable.ShowOverrideKey, LocalEpisodeKey.From(_currentPlayable));
                _lastHistorySaveTicks = Environment.TickCount64;
            }
            return;
        }
        if (string.IsNullOrEmpty(_currentFile)) return;
        if (_currentFile.StartsWith("av://", StringComparison.OrdinalIgnoreCase)) return;
        if (_lastKnownDuration <= 0 && _lastPosition <= 0) return;
        PlaybackHistoryStore.Record(_currentFile, _lastPosition, _lastKnownDuration);
        _lastHistorySaveTicks = Environment.TickCount64;
    }

    private void BeginExternalSubtitleLoading(PlayableMedia playable, long generation)
    {
        CancelExternalSubtitleLoading();
        var subtitles = playable.ExternalSubtitles;
        if (subtitles is null || subtitles.Count == 0) return;
        var cts = new CancellationTokenSource();
        _externalSubtitleCts = cts;
        var headers = playable.ServerFile?.Origin.Resource.Headers ?? playable.Headers;
        _externalSubtitleLoadTask = LoadExternalSubtitlesAsync(subtitles, headers, generation, cts);
    }

    private void CancelExternalSubtitleLoading()
    {
        var cts = _externalSubtitleCts;
        _externalSubtitleCts = null;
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
            AppLog.Warn($"取消媒体服务器外挂字幕加载失败: {ex.Message}");
        }
    }

    private void CancelSiblingSubtitleLoading()
    {
        CancelSiblingPicker();
        if (!_closed && (_ended || _session?.LoadGeneration != _siblingPickerGeneration))
            SiblingPickerButton.Visibility = Visibility.Collapsed;
        CancelAutomaticSiblingLoading();
    }

    private void CancelAutomaticSiblingLoading()
    {
        var cts = _siblingSubtitleCts;
        _siblingSubtitleCts = null;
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
            AppLog.Warn($"取消同目录字幕加载失败: {ex.Message}");
        }
    }

    private void CancelDanmakuLoading()
    {
        var cts = _danmakuLoadCts;
        if (_automaticDanmakuSettings is not null)
        {
            _automaticDanmakuSettings = null;
            _hintFetchInFlightGeneration = 0;
        }
        _danmakuLoadCts = null;
        _danmakuLoadSerial++;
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
            AppLog.Warn($"取消弹幕加载失败: {ex.GetType().Name}");
        }
    }

    private void TrackDanmakuLoadTask(Task task)
    {
        _danmakuLoadTasks.RemoveAll(t => t.IsCompleted);
        _danmakuLoadTasks.Add(task);
    }

    internal static bool NeedsMediaServerDanmakuHint(DanmakuPlaybackSource source) =>
        string.IsNullOrWhiteSpace(source.SeriesName) &&
        (source.TmdbId is null || source.SeasonNumber is not null || source.EpisodeNumber is not null);

    private static async Task<MediaServerDanmakuHint?> FetchMediaServerDanmakuHintAsync(
        MediaServerPlaybackBinding binding,
        CancellationToken ct)
    {
        try
        {
            var service = new MediaServerConnectionService(
                new SourcesStoreMediaServerConnectionStore(),
                MediaServerClientIdentityProvider.GetOrCreate);
            return await MediaServerDanmakuHintBuilder.TryFetchForBindingAsync(
                service,
                binding,
                TimeSpan.FromMilliseconds(3000),
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal static DanmakuPlaybackSource MergeMediaServerDanmakuHint(
        DanmakuPlaybackSource source,
        MediaServerDanmakuHint hint,
        string? title)
    {
        var series = string.IsNullOrWhiteSpace(source.SeriesName)
            ? (string.IsNullOrWhiteSpace(hint.SeriesName) ? null : hint.SeriesName.Trim())
            : source.SeriesName.Trim();
        int? season = source.SeasonNumber is > 0 and <= int.MaxValue ? (int)source.SeasonNumber.Value : null;
        int? episode = source.EpisodeNumber is > 0 and <= int.MaxValue ? (int)source.EpisodeNumber.Value : null;
        var mergedHint = new MediaServerDanmakuHint(
            source.TmdbId ?? hint.TmdbId,
            season ?? hint.SeasonNumber,
            episode ?? hint.EpisodeNumber,
            series);
        var baseTitle = string.IsNullOrWhiteSpace(title) ? source.FileName : title;
        var fileName = MediaServerPlayableFactory.BuildDanmakuFileName(baseTitle, mergedHint) ?? source.FileName;
        return source with
        {
            FileName = fileName,
            TmdbId = mergedHint.TmdbId,
            SeasonNumber = mergedHint.SeasonNumber,
            EpisodeNumber = mergedHint.EpisodeNumber,
            SeriesName = mergedHint.SeriesName,
        };
    }

    private void ApplyFetchedMediaServerHint(DanmakuPlaybackSource source, MediaServerDanmakuHint hint)
    {
        _currentDanmakuSource = source;
        if (_currentPlayable?.MediaServerPlayback is not null && _currentPlayable.DanmakuHint is null)
        {
            _currentPlayable = _currentPlayable with
            {
                DanmakuHint = hint,
                DanmakuFileName = source.FileName,
            };
        }
    }

    /// <summary>媒体加载请求排队后启动弹幕自动匹配；仅当设置开启且凭证/代理可用时访问网络。</summary>
    private void StartDanmakuAutoLoad(string? file, PlayableMedia? playable, long generation)
    {
        CloseManualMatchDialog();
        CancelDanmakuLoading();
        _session?.ClearDanmaku();
        _manualDanmakuSelected = false;
        _currentDanmakuEntries = Array.Empty<DanmakuEntry>();
        _currentDanmakuSource = null;
        _hintFetchAttemptedGeneration = 0;
        _hintFetchInFlightGeneration = 0;
        _currentShowOverrideKey = playable?.ShowOverrideKey;
        _currentShowOverride = null;
        _localShowOverrideEdits = new ShowOverrideSettings();
        SyncDanmakuPanelUi();
        DanmakuPlaybackSource? source = null;
        if (playable is not null)
        {
            source = DanmakuPlaybackLoader.CreatePlaybackSource(playable);
        }
        else if (!string.IsNullOrWhiteSpace(file) &&
                 !file.StartsWith("av://", StringComparison.OrdinalIgnoreCase))
        {
            var localPath = IsHttpUrl(file) ? null : file;
            source = new DanmakuPlaybackSource(Path.GetFileName(file), file, localPath);
        }
        _currentDanmakuSource = source;
        ShowMatchSummary(source is null ? "请打开视频后匹配" : "尚未匹配");
        if (!AppPaths.Options.Smoke && _session is not null && !_ended &&
            generation > 0 && generation == _session.LoadGeneration &&
            !string.IsNullOrWhiteSpace(_currentShowOverrideKey))
        {
            _showOverrideLoadTask = LoadShowOverrideForMediaAsync(_currentShowOverrideKey!, generation);
            TrackDanmakuLoadTask(_showOverrideLoadTask);
        }
        if (AppPaths.Options.Smoke && !AppPaths.Options.DiagnosticMatchEnabled) return;
        if (_session is null || _ended || generation <= 0 || generation != _session.LoadGeneration) return;
        var settings = SettingsStore.Current.Danmaku.Clone();
        settings.Normalize();
        if (!DanmakuPlaybackLoader.ShouldAutoLoad(settings)) return;
        if (source is null || string.IsNullOrWhiteSpace(source.FileName)) return;
        StartDanmakuLoad(settings, source, generation);
    }

    private async Task LoadShowOverrideForMediaAsync(string key, long generation)
    {
        ShowOverrideSettings? loaded = null;
        var readSucceeded = false;
        try
        {
            loaded = await Task.Run(() => SourcesStore.GetShowOverride(key)).ConfigureAwait(false);
            readSucceeded = true;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"读取节目专属弹幕设置失败: {ex.GetType().Name}");
        }
        _uiQueue.TryEnqueue(() =>
        {
            if (_closed || _ended || _session is null || _session.LoadGeneration != generation) return;
            if (!string.Equals(_currentShowOverrideKey, key, StringComparison.Ordinal)) return;
            if (!readSucceeded) return;
            // 读取期间用户可能已调整面板：把尚未写入数据库的本地编辑叠加到读取结果上，避免丢失已保存或刚编辑的字段。
            var merged = ShowOverrideOperations.Overlay(loaded, _localShowOverrideEdits);
            _currentShowOverride = merged.IsEmpty() ? null : merged;
            SyncDanmakuPanelUi();
            ApplyPlayerDanmakuRuntimeConfig();
        });
    }

    private void QueueShowOverridePatch(string key, ShowOverridePatch patch)
    {
        lock (_showOverrideSaveLock)
        {
            // 按 (番剧键, 字段) 合并待写补丁：连续拖动只保留最新值，切番剧也不会覆盖上一部未写快照。
            _pendingShowOverridePatches[(key, patch.Field)] = patch;
            if (_showOverrideSaving) return;
            _showOverrideSaving = true;
            _showOverrideWriteTask = Task.Run(DrainShowOverrideSaves);
        }
    }

    private void DrainShowOverrideSaves()
    {
        while (true)
        {
            List<(string Key, List<ShowOverridePatch> Patches)> batch;
            lock (_showOverrideSaveLock)
            {
                if (_pendingShowOverridePatches.Count == 0)
                {
                    _showOverrideSaving = false;
                    return;
                }
                batch = _pendingShowOverridePatches
                    .GroupBy(pair => pair.Key.Key, StringComparer.Ordinal)
                    .Select(group => (
                        Key: group.Key,
                        Patches: group.Select(pair => pair.Value).ToList()))
                    .ToList();
                _pendingShowOverridePatches.Clear();
            }
            foreach (var (key, patches) in batch)
            {
                try
                {
                    SourcesStore.ApplyShowOverridePatches(
                        key,
                        patches,
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"保存节目专属弹幕设置失败: {ex.GetType().Name}");
                }
            }
        }
    }

    private void StartDanmakuLoad(DanmakuSettings settings, DanmakuPlaybackSource source, long generation)
    {
        CancelDanmakuLoading();
        MediaServerPlaybackBinding? hintBinding = null;
        if (_currentPlayable?.MediaServerPlayback is { } binding &&
            NeedsMediaServerDanmakuHint(source) &&
            _hintFetchAttemptedGeneration != generation)
        {
            // 同一媒体代次最多补取一次媒体服务器提示，失败/超时后不反复串行阻塞自动匹配。
            _hintFetchInFlightGeneration = generation;
            hintBinding = binding;
        }
        var mediaTitle = _currentPlayable?.Title ?? source.FileName;
        var showOverrideKey = _currentShowOverrideKey;
        var serial = ++_danmakuLoadSerial;
        var cts = new CancellationTokenSource();
        _danmakuLoadCts = cts;
        _automaticDanmakuSettings = settings;
        ShowMatchSummary("正在匹配剧集并读取弹幕…");
        var task = LoadDanmakuAsync(
            settings, source, hintBinding, mediaTitle, showOverrideKey, generation, serial, cts);
        _danmakuLoadTask = task;
        TrackDanmakuLoadTask(task);
    }

    private void TryAutoLoadDanmakuForCurrentSource()
    {
        if (AppPaths.Options.Smoke || _session is null || _ended) return;
        if (_manualDanmakuSelected) return;
        if (_danmakuLoadCts is not null) return;
        if (_currentDanmakuEntries.Count > 0) return;
        var source = _currentDanmakuSource;
        if (source is null || string.IsNullOrWhiteSpace(source.FileName)) return;
        var generation = _session.LoadGeneration;
        if (generation <= 0) return;
        var settings = SettingsStore.Current.Danmaku.Clone();
        settings.Normalize();
        if (!DanmakuPlaybackLoader.ShouldAutoLoad(settings)) return;
        StartDanmakuLoad(settings, source, generation);
    }

    private static bool IsHttpUrl(string path) =>
        Uri.TryCreate(path, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private async Task LoadDanmakuAsync(
        DanmakuSettings settings,
        DanmakuPlaybackSource source,
        MediaServerPlaybackBinding? hintBinding,
        string? mediaTitle,
        string? showOverrideKey,
        long generation,
        int serial,
        CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            // DPAPI 解密、缓存路径、本地文件哈希、手动匹配缓存、媒体服务器提示补取与网络请求均下沉后台线程。
            var (result, loadSource, fetchedHint, cachedEntry, fromManualCache, showOverride, showOverrideReadOk, hintAttempted) =
                await Task.Run(async () =>
            {
                var resolvedSource = source;
                MediaServerDanmakuHint? hint = null;
                ShowOverrideSettings? loadedOverride = null;
                var overrideReadOk = true;
                if (!string.IsNullOrWhiteSpace(showOverrideKey))
                {
                    try
                    {
                        loadedOverride = SourcesStore.GetShowOverride(showOverrideKey);
                    }
                    catch (Exception ex)
                    {
                        overrideReadOk = false;
                        AppLog.Warn($"读取节目专属弹幕设置失败: {ex.GetType().Name}");
                    }
                }
                var effectiveSettings = loadedOverride is null ? settings : loadedOverride.ApplyTo(settings);
                var loader = new DanmakuPlaybackLoader(AppPaths.DanmakuCacheDir);
                var (cacheKey, fingerprint) = await DanmakuPlaybackLoader
                    .ResolveManualMatchKeyAsync(source, token)
                    .ConfigureAwait(false);
                if (cacheKey is not null)
                {
                    var cache = new DanmakuManualMatchCache(
                        DanmakuManualMatchCache.GetPath(AppPaths.DataRoot));
                    var cached = cache.Load(cacheKey);
                    if (cached is not null)
                    {
                        var manualLoaded = await loader
                            .LoadManualAsync(effectiveSettings, cached.EpisodeId, token)
                            .ConfigureAwait(false);
                        if (manualLoaded.Failure is null && manualLoaded.Match is not null)
                        {
                            return (Result: manualLoaded, Source: source, Hint: (MediaServerDanmakuHint?)null,
                                CacheEntry: (DanmakuManualMatchCacheEntry?)cached, FromManualCache: true,
                                ShowOverride: loadedOverride, ShowOverrideReadOk: overrideReadOk, HintAttempted: false);
                        }
                        if (DanmakuManualMatchCache.IsPermanentFailure(manualLoaded.Failure?.StatusCode))
                        {
                            cache.Clear(cacheKey);
                        }
                        AppLog.Warn(
                            $"手动匹配缓存回退自动匹配: episode={cached.EpisodeId}, " +
                            $"status={manualLoaded.Failure?.StatusCode?.ToString() ?? "-"}");
                    }
                }
                var hintAttemptedHere = false;
                if (hintBinding is not null && NeedsMediaServerDanmakuHint(source))
                {
                    hintAttemptedHere = true;
                    hint = await FetchMediaServerDanmakuHintAsync(hintBinding, token).ConfigureAwait(false);
                    if (hint is not null)
                    {
                        resolvedSource = MergeMediaServerDanmakuHint(source, hint, mediaTitle);
                    }
                }
                var loaded = await loader
                    .LoadAsync(effectiveSettings, resolvedSource, token, fingerprint)
                    .ConfigureAwait(false);
                return (Result: loaded, Source: resolvedSource, Hint: hint,
                    CacheEntry: (DanmakuManualMatchCacheEntry?)null, FromManualCache: false,
                    ShowOverride: loadedOverride, ShowOverrideReadOk: overrideReadOk, HintAttempted: hintAttemptedHere);
            }, token);
            if (token.IsCancellationRequested ||
                serial != _danmakuLoadSerial ||
                _session is null ||
                _session.LoadGeneration != generation ||
                _ended)
            {
                return;
            }
            if (_hintFetchInFlightGeneration == generation) _hintFetchInFlightGeneration = 0;
            if (hintAttempted && _hintFetchAttemptedGeneration != generation)
            {
                _hintFetchAttemptedGeneration = generation;
            }
            if (fetchedHint is not null)
            {
                ApplyFetchedMediaServerHint(loadSource, fetchedHint);
                UpdateManualMatchKeywordFromHint(source, loadSource);
            }
            if (showOverrideReadOk)
            {
                var merged = ShowOverrideOperations.Overlay(showOverride, _localShowOverrideEdits);
                _currentShowOverride = merged.IsEmpty() ? null : merged;
                SyncDanmakuPanelUi();
                ApplyPlayerDanmakuRuntimeConfig();
            }
            // 加载期间用户可能已在播放器面板调整显示配置（含本节目覆盖），应用结果时以最新设置为准。
            var currentSettings = SnapshotDanmakuSettings();
            if (result.Failure is not null)
            {
                AppLog.Warn(
                    $"弹幕获取失败: status={result.Failure.StatusCode?.ToString() ?? "-"}, " +
                    $"message={result.Failure.Message}");
                _currentDanmakuEntries = Array.Empty<DanmakuEntry>();
                _session.ClearDanmaku();
                ShowMatchSummary("弹幕获取失败，请检查网络或凭证", retry: true);
                if (currentSettings.ShowMatchToast) StatusText.Text = MatchSummary.Text;
                return;
            }
            if (result.Entries.Count > 0)
            {
                _currentDanmakuEntries = result.Entries;
                if (fromManualCache) _manualDanmakuSelected = true;
                _session.SetDanmaku(result.Entries, currentSettings.ToRenderConfig());
            }
            else
            {
                _currentDanmakuEntries = Array.Empty<DanmakuEntry>();
                if (fromManualCache) _manualDanmakuSelected = true;
                _session.ClearDanmaku();
            }
            if (result.Match is not null)
            {
                ShowMatchedEpisode(result, cachedEntry?.AnimeTitle, cachedEntry?.EpisodeTitle, fromManualCache);
                var methodName = fromManualCache ? "ManualCache" : result.Match.MatchMethod.ToString();
                AppLog.Info(
                    $"弹幕加载完成: method={methodName}, episode={result.Match.EpisodeId}, " +
                    $"shift={result.Match.Shift}, count={result.Entries.Count}, cache={result.FromCache}");
                if (currentSettings.ShowMatchToast)
                {
                    if (fromManualCache)
                    {
                        var anime = string.IsNullOrWhiteSpace(cachedEntry?.AnimeTitle)
                            ? string.Empty
                            : $"（{cachedEntry!.AnimeTitle}）";
                        StatusText.Text = $"弹幕已匹配（手动匹配缓存{anime}，{result.Entries.Count} 条）";
                    }
                    else
                    {
                        var method = result.Match.MatchMethod switch
                        {
                            DanmakuMatchMethod.TmdbDatabase => "TMDB 数据库",
                            DanmakuMatchMethod.TmdbPath => "TMDB 路径",
                            DanmakuMatchMethod.Hash => "文件哈希",
                            DanmakuMatchMethod.FilenameSearch => "文件名搜索",
                            DanmakuMatchMethod.Manual => "手动匹配",
                            _ => "自动匹配",
                        };
                        StatusText.Text = $"弹幕已匹配（{method}，{result.Entries.Count} 条）";
                    }
                }
            }
            else
            {
                AppLog.Info("弹幕未匹配到条目");
                var disabled = currentSettings.MatchPriority.Length == 0;
                ShowMatchSummary(disabled ? "自动匹配已关闭，可手动选择剧集" : "未匹配到弹幕，可手动选择剧集", retry: !disabled);
                if (currentSettings.ShowMatchToast) StatusText.Text = MatchSummary.Text;
                if (!disabled && currentSettings is { AutoManualMatch: true, Enabled: true } && !AppPaths.Options.Smoke)
                {
                    OpenManualMatchDialog();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 切换媒体、关闭窗口或重新加载时取消。
        }
        catch (SecretProtectionException ex)
        {
            if (ReferenceEquals(_danmakuLoadCts, cts)) ShowMatchSummary("弹幕凭证无法解密", retry: true);
            AppLog.Warn($"弹幕凭证无法解密: {ex.GetType().Name}");
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_danmakuLoadCts, cts)) ShowMatchSummary("弹幕加载失败", retry: true);
            AppLog.Warn($"弹幕加载失败: {ex.GetType().Name}");
        }
        finally
        {
            if (ReferenceEquals(_danmakuLoadCts, cts))
            {
                _danmakuLoadCts = null;
                _automaticDanmakuSettings = null;
                if (_hintFetchInFlightGeneration == generation) _hintFetchInFlightGeneration = 0;
            }
            cts.Dispose();
        }
    }

    // ---------------- 播放器弹幕面板与手动匹配 ----------------

    private DanmakuSettings SnapshotDanmakuSettings()
    {
        var snapshot = SettingsStore.Current.Danmaku.Clone();
        if (_currentShowOverride is not null)
        {
            return _currentShowOverride.ApplyTo(snapshot);
        }
        snapshot.Normalize();
        return snapshot;
    }

    private void ConfigurePlayerDanmakuSliderRanges()
    {
        // 与设置页一致：滑块范围在代码中设置，避免 XAML 小数属性在 NativeAOT 下解析异常。
        var previous = _danmakuPanelSyncing;
        _danmakuPanelSyncing = true;
        try
        {
            PlayerDanmakuOpacitySlider.Minimum = 0.2;
            PlayerDanmakuOpacitySlider.Maximum = 1.0;
            PlayerDanmakuOpacitySlider.StepFrequency = 0.05;
            PlayerDanmakuFontSizeSlider.Minimum = 0;
            PlayerDanmakuFontSizeSlider.Maximum = 48;
            PlayerDanmakuFontSizeSlider.StepFrequency = 1;
            PlayerDanmakuSpeedSlider.Minimum = 0.5;
            PlayerDanmakuSpeedSlider.Maximum = 2.0;
            PlayerDanmakuSpeedSlider.StepFrequency = 0.05;
            PlayerDanmakuDisplayAreaSlider.Minimum = 0.3;
            PlayerDanmakuDisplayAreaSlider.Maximum = 1.0;
            PlayerDanmakuDisplayAreaSlider.StepFrequency = 0.05;
            PlayerDanmakuMaxOnScreenSlider.Minimum = 0;
            PlayerDanmakuMaxOnScreenSlider.Maximum = DanmakuRenderEngine.MaxOnScreenHardLimit;
            PlayerDanmakuMaxOnScreenSlider.StepFrequency = 1;
            PlayerDanmakuStrokeSlider.Minimum = 0;
            PlayerDanmakuStrokeSlider.Maximum = 6;
            PlayerDanmakuStrokeSlider.StepFrequency = 0.5;
            PlayerDanmakuTimeOffsetSlider.Minimum = -5;
            PlayerDanmakuTimeOffsetSlider.Maximum = 5;
            PlayerDanmakuTimeOffsetSlider.StepFrequency = 0.5;
        }
        finally
        {
            _danmakuPanelSyncing = previous;
        }
    }

    private void SyncDanmakuPanelUi()
    {
        var previous = _danmakuPanelSyncing;
        _danmakuPanelSyncing = true;
        try
        {
            var global = SettingsStore.Current.Danmaku;
            global.Normalize();
            var settings = SnapshotDanmakuSettings();
            PlayerDanmakuEnabledToggle.IsOn = global.Enabled;
            UpdateQuickDanmaku(global.Enabled);
            PlayerDanmakuAutoManualMatchToggle.IsOn = global.AutoManualMatch;
            PlayerDanmakuShowMatchToastToggle.IsOn = global.ShowMatchToast;
            PlayerDanmakuOpacitySlider.Value = settings.Opacity;
            PlayerDanmakuFontSizeSlider.Value = settings.FontSize;
            PlayerDanmakuSpeedSlider.Value = settings.SpeedMultiplier;
            PlayerDanmakuDisplayAreaSlider.Value = settings.DisplayArea;
            PlayerDanmakuMaxOnScreenSlider.Maximum = DanmakuSettings.DensitySliderLimit(settings.MaxOnScreen);
            PlayerDanmakuMaxOnScreenSlider.Value = Math.Clamp(
                settings.MaxOnScreen,
                0,
                DanmakuRenderEngine.MaxOnScreenHardLimit);
            PlayerDanmakuStrokeSlider.Value = settings.StrokeWidth;
            PlayerDanmakuTimeOffsetSlider.Value = settings.TimeOffsetSec;
            UpdatePlayerDanmakuValueTexts(settings);
        }
        finally
        {
            _danmakuPanelSyncing = previous;
        }
    }

    private void UpdatePlayerDanmakuValueTexts(DanmakuSettings settings)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        PlayerDanmakuOpacityValueText.Text = $"{Math.Round(settings.Opacity * 100):0}%";
        PlayerDanmakuFontSizeValueText.Text = settings.FontSize <= 0
            ? "随画面"
            : settings.FontSize.ToString("0", inv) + " DIP";
        PlayerDanmakuSpeedValueText.Text = settings.SpeedMultiplier.ToString("0.0#", inv) + "x";
        PlayerDanmakuDisplayAreaValueText.Text = $"{Math.Round(settings.DisplayArea * 100):0}%";
        PlayerDanmakuMaxOnScreenValueText.Text = settings.MaxOnScreen <= 0
            ? "自动（最多 5000）"
            : settings.MaxOnScreen.ToString(inv);
        PlayerDanmakuStrokeValueText.Text = settings.StrokeWidth <= 0
            ? "无描边"
            : settings.StrokeWidth.ToString("0.0", inv) + (settings.FontSize <= 0 ? "（随字号）" : " DIP");
        PlayerDanmakuTimeOffsetValueText.Text = settings.TimeOffsetSec switch
        {
            > 0 => "推迟 " + settings.TimeOffsetSec.ToString("0.0", inv) + " 秒",
            < 0 => "提前 " + (-settings.TimeOffsetSec).ToString("0.0", inv) + " 秒",
            _ => "同步",
        };
    }

    private void ApplyPlayerDanmakuRuntimeConfig()
    {
        var settings = SnapshotDanmakuSettings();
        _session?.UpdateDanmakuConfig(settings.ToRenderConfig());
    }
    private void DanmakuButton_Click(object sender, RoutedEventArgs e)
    {
        CloseEpisodeInfo();
        WakeControls();
        PlaybackOptions.Visibility = Visibility.Collapsed;
        if (DanmakuPanel.Visibility == Visibility.Visible)
        {
            ClosePanels();
            return;
        }
        RefreshDanmakuSettingsFromStore(allowAutoLoad: false);
        SyncDanmakuPanelUi();
        QueuePanel.Visibility = Visibility.Collapsed;
        DanmakuPanel.Visibility = Visibility.Visible;
    }

    private void DanmakuPanelClose_Click(object sender, RoutedEventArgs e)
    {
        ClosePanels();
    }

    private void PlayerDanmakuToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_danmakuPanelSyncing) return;
        var settings = SettingsStore.Current.Danmaku;
        if (ReferenceEquals(sender, PlayerDanmakuEnabledToggle))
        {
            settings.Enabled = PlayerDanmakuEnabledToggle.IsOn;
            UpdateQuickDanmaku(settings.Enabled);
        }
        else if (ReferenceEquals(sender, PlayerDanmakuAutoManualMatchToggle))
        {
            settings.AutoManualMatch = PlayerDanmakuAutoManualMatchToggle.IsOn;
        }
        else if (ReferenceEquals(sender, PlayerDanmakuShowMatchToastToggle))
        {
            settings.ShowMatchToast = PlayerDanmakuShowMatchToastToggle.IsOn;
        }
        else
        {
            return;
        }
        settings.Normalize();
        SettingsStore.RequestSave();
        ApplyPlayerDanmakuRuntimeConfig();
        if (ReferenceEquals(sender, PlayerDanmakuEnabledToggle))
        {
            AppLog.Info(settings.Enabled ? "已开启弹幕显示" : "已关闭弹幕显示");
            if (settings.Enabled) TryAutoLoadDanmakuForCurrentSource();
        }
    }

    private void PlayerDanmakuSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_danmakuPanelSyncing || sender is not Slider slider) return;
        if (!string.IsNullOrWhiteSpace(_currentShowOverrideKey))
        {
            // 正在播放带节目专属设置的番剧时，播放器面板调整只写本节目覆盖的对应字段而不是整段覆盖或全局设置。
            ShowOverridePatch? patch = slider.Name switch
            {
                nameof(PlayerDanmakuOpacitySlider) =>
                    new ShowOverridePatch(ShowOverrideField.Opacity, Number: Math.Round(e.NewValue, 2)),
                nameof(PlayerDanmakuFontSizeSlider) =>
                    new ShowOverridePatch(ShowOverrideField.FontSize, Number: Math.Round(e.NewValue, 0)),
                nameof(PlayerDanmakuSpeedSlider) =>
                    new ShowOverridePatch(ShowOverrideField.SpeedMultiplier, Number: Math.Round(e.NewValue, 2)),
                nameof(PlayerDanmakuDisplayAreaSlider) =>
                    new ShowOverridePatch(ShowOverrideField.DisplayArea, Number: Math.Round(e.NewValue, 2)),
                nameof(PlayerDanmakuMaxOnScreenSlider) =>
                    new ShowOverridePatch(
                        ShowOverrideField.MaxOnScreen,
                        Integer: (int)Math.Round(e.NewValue)),
                nameof(PlayerDanmakuStrokeSlider) =>
                    new ShowOverridePatch(ShowOverrideField.StrokeWidth, Number: Math.Round(e.NewValue, 1)),
                nameof(PlayerDanmakuTimeOffsetSlider) =>
                    new ShowOverridePatch(ShowOverrideField.TimeOffsetSec, Number: Math.Round(e.NewValue, 1)),
                _ => null,
            };
            if (patch is null) return;
            var patches = new[] { patch };
            _currentShowOverride = ShowOverrideOperations.ApplyPatches(
                _currentShowOverride ?? new ShowOverrideSettings(),
                patches);
            _localShowOverrideEdits = ShowOverrideOperations.ApplyPatches(_localShowOverrideEdits, patches);
            UpdatePlayerDanmakuValueTexts(SnapshotDanmakuSettings());
            QueueShowOverridePatch(_currentShowOverrideKey!, patch);
            ApplyPlayerDanmakuRuntimeConfig();
            return;
        }
        var settings = SettingsStore.Current.Danmaku;
        switch (slider.Name)
        {
            case nameof(PlayerDanmakuOpacitySlider):
                settings.Opacity = Math.Round(e.NewValue, 2);
                break;
            case nameof(PlayerDanmakuFontSizeSlider):
                settings.FontSize = Math.Round(e.NewValue, 0);
                break;
            case nameof(PlayerDanmakuSpeedSlider):
                settings.SpeedMultiplier = Math.Round(e.NewValue, 2);
                break;
            case nameof(PlayerDanmakuDisplayAreaSlider):
                settings.DisplayArea = Math.Round(e.NewValue, 2);
                break;
            case nameof(PlayerDanmakuMaxOnScreenSlider):
                settings.MaxOnScreen = (int)Math.Round(e.NewValue);
                break;
            case nameof(PlayerDanmakuStrokeSlider):
                settings.StrokeWidth = Math.Round(e.NewValue, 1);
                break;
            case nameof(PlayerDanmakuTimeOffsetSlider):
                settings.TimeOffsetSec = Math.Round(e.NewValue, 1);
                break;
            default:
                return;
        }
        settings.Normalize();
        UpdatePlayerDanmakuValueTexts(settings);
        SettingsStore.RequestSave();
        ApplyPlayerDanmakuRuntimeConfig();
    }

    private void PlayerManualMatchButton_Click(object sender, RoutedEventArgs e) => OpenManualMatchDialog();

    private void OpenManualMatchDialog()
    {
        if (_manualMatchOpen) return;
        if (_session is null || _ended || !HasCurrentMedia())
        {
            StatusText.Text = "请先打开视频再手动匹配弹幕";
            return;
        }
        var settings = SnapshotDanmakuSettings();
        if (!DanmakuAccess.IsConfigured(settings))
        {
            StatusText.Text = "请先在设置页配置弹弹play 凭证或启用内置代理";
            return;
        }
        ClosePanels();
        _manualMatchOpen = true;
        CancelManualMatchOperation();
        CancelKeywordHintLookup();
        ResetManualMatchUi();
        var keyword = DanmakuPlaybackLoader.ResolveManualSearchKeyword(_currentDanmakuSource);
        ManualMatchKeywordBox.Text = keyword;
        ManualMatchOverlay.Visibility = Visibility.Visible;
        ManualMatchKeywordBox.Focus(FocusState.Programmatic);
        ManualMatchKeywordBox.SelectAll();
        StartManualMatchHintRefreshIfNeeded(keyword);
        if (keyword.Length > 0)
        {
            StartManualMatchSearch(keyword);
        }
        else
        {
            ManualMatchStatusText.Text = "输入番剧名称后搜索";
        }
    }

    private void ResetManualMatchUi()
    {
        _manualMatchAnimeId = 0;
        _manualMatchAnimeTitle = string.Empty;
        _manualMatchSelectedEpisodeId = 0;
        _manualMatchSelectedEpisodeTitle = string.Empty;
        _manualMatchSearching = false;
        ManualMatchTitle.Text = "手动匹配弹幕";
        ManualMatchSearchPanel.Visibility = Visibility.Visible;
        ManualMatchEpisodesPanel.Visibility = Visibility.Collapsed;
        ManualMatchResultsPanel.Children.Clear();
        ManualMatchEpisodesListPanel.Children.Clear();
        ManualMatchAnimeText.Text = string.Empty;
        ManualMatchBackButton.Visibility = Visibility.Collapsed;
        ManualMatchConfirmButton.Visibility = Visibility.Collapsed;
        ManualMatchConfirmButton.IsEnabled = false;
        ManualMatchSearchButton.IsEnabled = true;
        ManualMatchKeywordBox.IsEnabled = true;
        ManualMatchStatusText.Text = string.Empty;
    }

    private void CancelManualMatchOperation()
    {
        _manualMatchSearching = false;
        _manualMatchSerial++;
        var cts = _manualMatchCts;
        _manualMatchCts = null;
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
            AppLog.Warn($"取消手动匹配请求失败: {ex.GetType().Name}");
        }
    }

    private void CancelKeywordHintLookup()
    {
        _manualMatchHintSerial++;
        var cts = _keywordHintCts;
        _keywordHintCts = null;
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
            AppLog.Warn($"取消媒体服务器弹幕提示补取失败: {ex.GetType().Name}");
        }
    }

    private void CloseManualMatchDialog()
    {
        if (!_manualMatchOpen && ManualMatchOverlay.Visibility == Visibility.Collapsed) return;
        _manualMatchOpen = false;
        _manualMatchSearching = false;
        CancelManualMatchOperation();
        CancelKeywordHintLookup();
        ManualMatchOverlay.Visibility = Visibility.Collapsed;
        WakeControls();
    }

    private void TrackManualMatchTask(Task task)
    {
        _manualMatchTasks.RemoveAll(t => t.IsCompleted);
        _manualMatchTasks.Add(task);
    }

    private bool IsManualMatchCurrent(int serial, CancellationToken token) =>
        !token.IsCancellationRequested && serial == _manualMatchSerial && _manualMatchOpen;

    private void ManualMatchClose_Click(object sender, RoutedEventArgs e)
    {
        CloseManualMatchDialog();
        Root.Focus(FocusState.Programmatic);
    }

    private void ManualMatchKeywordBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        StartManualMatchSearch(ManualMatchKeywordBox.Text);
    }

    private void ManualMatchSearchButton_Click(object sender, RoutedEventArgs e) =>
        StartManualMatchSearch(ManualMatchKeywordBox.Text);

    private void StartManualMatchSearch(string? rawKeyword)
    {
        if (!_manualMatchOpen || _manualMatchSearching) return;
        // 先取消旧搜索再校验；凭证/关键词失效时旧请求也必须作废，不能继续填充结果。
        CancelManualMatchOperation();
        ManualMatchSearchButton.IsEnabled = true;
        ManualMatchKeywordBox.IsEnabled = true;
        var keyword = (rawKeyword ?? string.Empty).Trim();
        if (keyword.Length == 0)
        {
            ManualMatchStatusText.Text = "请输入番剧名称";
            return;
        }
        var settings = SnapshotDanmakuSettings();
        if (!DanmakuAccess.IsConfigured(settings))
        {
            ManualMatchStatusText.Text = "请先配置弹弹play 凭证或启用内置代理模式";
            return;
        }
        _manualMatchSearching = true;
        var serial = _manualMatchSerial;
        var cts = new CancellationTokenSource();
        _manualMatchCts = cts;
        ManualMatchSearchPanel.Visibility = Visibility.Visible;
        ManualMatchEpisodesPanel.Visibility = Visibility.Collapsed;
        ManualMatchBackButton.Visibility = Visibility.Collapsed;
        ManualMatchConfirmButton.Visibility = Visibility.Collapsed;
        ManualMatchConfirmButton.IsEnabled = false;
        ManualMatchResultsPanel.Children.Clear();
        ManualMatchStatusText.Text = "正在搜索番剧…";
        ManualMatchSearchButton.IsEnabled = false;
        ManualMatchKeywordBox.IsEnabled = false;
        TrackManualMatchTask(SearchManualMatchAsync(keyword, settings, serial, cts));
    }

    private async Task SearchManualMatchAsync(
        string keyword,
        DanmakuSettings settings,
        int serial,
        CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            var response = await Task.Run(async () =>
            {
                using var client = DanmakuAccess.CreateClient(settings);
                if (client is null) return null;
                return await client.SearchAnimeAsync(keyword, token).ConfigureAwait(false);
            }, token);
            if (!IsManualMatchCurrent(serial, token)) return;
            if (!string.Equals((ManualMatchKeywordBox.Text ?? string.Empty).Trim(), keyword, StringComparison.Ordinal))
            {
                return;
            }
            if (response is null)
            {
                ManualMatchStatusText.Text = "请先配置弹弹play 凭证或启用内置代理模式";
                return;
            }
            PopulateManualMatchSearchResults(response.Animes);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SecretProtectionException ex)
        {
            if (IsManualMatchCurrent(serial, token)) ManualMatchStatusText.Text = ex.Message;
        }
        catch (DandanplayApiException ex)
        {
            if (IsManualMatchCurrent(serial, token)) ManualMatchStatusText.Text = $"搜索失败：{ex.Message}";
            AppLog.Warn($"手动匹配搜索失败: status={ex.StatusCode?.ToString() ?? "-"}");
        }
        catch (Exception ex)
        {
            if (IsManualMatchCurrent(serial, token))
            {
                ManualMatchStatusText.Text = "搜索失败，请检查网络或凭证";
            }
            AppLog.Warn($"手动匹配搜索异常: {ex.GetType().Name}");
        }
        finally
        {
            if (ReferenceEquals(_manualMatchCts, cts)) _manualMatchCts = null;
            if (serial == _manualMatchSerial && _manualMatchOpen)
            {
                _manualMatchSearching = false;
                ManualMatchSearchButton.IsEnabled = true;
                ManualMatchKeywordBox.IsEnabled = true;
            }
            cts.Dispose();
        }
    }

    private void PopulateManualMatchSearchResults(IReadOnlyList<DandanplayAnimeSummary> animes)
    {
        ManualMatchResultsPanel.Children.Clear();
        if (animes.Count == 0)
        {
            ManualMatchStatusText.Text = "未找到匹配的番剧";
            return;
        }
        var shownCount = 0;
        foreach (var anime in animes.Take(MaxManualMatchSearchResults))
        {
            var title = SanitizeManualMatchText(anime.AnimeTitle, 120);
            if (title.Length == 0) title = "未命名番剧";
            var details = new List<string>();
            var type = SanitizeManualMatchText(anime.TypeDescription ?? anime.Type, 48);
            if (type.Length > 0) details.Add(type);
            var startDate = ManualMatchLabels.Day(SanitizeManualMatchText(anime.StartDate, 32));
            if (startDate.Length > 0) details.Add(startDate);
            if (anime.EpisodeCount is int count) details.Add($"{count} 集");
            var label = title;
            if (details.Count > 0) label += $"（{string.Join(" · ", details)}）";
            var button = new Button
            {
                Content = new TextBlock
                {
                    Text = label,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = new SolidColorBrush(Colors.White),
                },
                Tag = anime,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(10, 6, 10, 6),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(0),
            };
            button.Click += ManualMatchAnime_Click;
            ManualMatchResultsPanel.Children.Add(button);
            shownCount++;
        }
        ManualMatchStatusText.Text = animes.Count > shownCount
            ? $"找到 {animes.Count} 部番剧，仅显示前 {shownCount} 部，请细化关键词"
            : $"找到 {shownCount} 部番剧，请选择";
    }

    private void UpdateManualMatchKeywordFromHint(
        DanmakuPlaybackSource oldSource,
        DanmakuPlaybackSource newSource)
    {
        if (!_manualMatchOpen || ManualMatchSearchPanel.Visibility != Visibility.Visible) return;
        var oldKeyword = DanmakuPlaybackLoader.ResolveManualSearchKeyword(oldSource);
        var newKeyword = DanmakuPlaybackLoader.ResolveManualSearchKeyword(newSource);
        if (newKeyword.Length == 0 || string.Equals(newKeyword, oldKeyword, StringComparison.Ordinal)) return;
        if (!string.Equals((ManualMatchKeywordBox.Text ?? string.Empty).Trim(), oldKeyword, StringComparison.Ordinal))
        {
            // 用户已自行修改关键词，不覆盖其输入。
            return;
        }
        ManualMatchKeywordBox.Text = newKeyword;
        CancelManualMatchOperation();
        StartManualMatchSearch(newKeyword);
    }

    private void StartManualMatchHintRefreshIfNeeded(string fallbackKeyword)
    {
        if (_currentPlayable?.MediaServerPlayback is not { } binding) return;
        if (_currentDanmakuSource is null || !NeedsMediaServerDanmakuHint(_currentDanmakuSource)) return;
        var generation = _session?.LoadGeneration ?? 0;
        if (_session is not null && _hintFetchAttemptedGeneration == generation) return;
        // 自动加载的提示补取仍在途时等待其完成后刷新已打开的手动匹配框，避免重复请求。
        if (_session is not null && _hintFetchInFlightGeneration == generation && _danmakuLoadCts is not null) return;
        CancelKeywordHintLookup();
        if (_session is not null) _hintFetchInFlightGeneration = generation;
        var serial = _manualMatchHintSerial;
        var cts = new CancellationTokenSource();
        _keywordHintCts = cts;
        TrackManualMatchTask(RefreshManualMatchHintAsync(binding, fallbackKeyword, generation, serial, cts));
    }

    private async Task RefreshManualMatchHintAsync(
        MediaServerPlaybackBinding binding,
        string fallbackKeyword,
        long generation,
        int serial,
        CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            var hint = await Task.Run(
                () => FetchMediaServerDanmakuHintAsync(binding, token),
                token);
            if (token.IsCancellationRequested || serial != _manualMatchHintSerial || !_manualMatchOpen)
            {
                if (_hintFetchInFlightGeneration == generation) _hintFetchInFlightGeneration = 0;
                return;
            }
            // 本次补取已完成（即使返回 null 视为该次失败/超时），避免重复串行等待；关闭/取消不消耗机会。
            _hintFetchAttemptedGeneration = generation;
            _hintFetchInFlightGeneration = 0;
            if (hint is null) return;
            var source = _currentDanmakuSource;
            if (source is null) return;
            if (NeedsMediaServerDanmakuHint(source))
            {
                var title = _currentPlayable?.Title ?? source.FileName;
                source = MergeMediaServerDanmakuHint(source, hint, title);
                ApplyFetchedMediaServerHint(source, hint);
                var newKeyword = DanmakuPlaybackLoader.ResolveManualSearchKeyword(source);
                if (newKeyword.Length == 0 ||
                    string.Equals(newKeyword, fallbackKeyword, StringComparison.Ordinal) ||
                    !string.Equals((ManualMatchKeywordBox.Text ?? string.Empty).Trim(), fallbackKeyword, StringComparison.Ordinal))
                {
                    return;
                }
                ManualMatchKeywordBox.Text = newKeyword;
                if (ManualMatchSearchPanel.Visibility != Visibility.Visible) return;
                CancelManualMatchOperation();
                StartManualMatchSearch(newKeyword);
            }
        }
        catch (OperationCanceledException)
        {
            if (_hintFetchInFlightGeneration == generation) _hintFetchInFlightGeneration = 0;
        }
        catch (Exception ex)
        {
            if (_hintFetchInFlightGeneration == generation) _hintFetchInFlightGeneration = 0;
            AppLog.Warn($"补取媒体服务器弹幕提示失败: {ex.GetType().Name}");
        }
        finally
        {
            if (ReferenceEquals(_keywordHintCts, cts)) _keywordHintCts = null;
            cts.Dispose();
        }
    }

    private static string SanitizeManualMatchText(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || maxLength <= 0) return string.Empty;
        var builder = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category == UnicodeCategory.Control || category == UnicodeCategory.Format) continue;
            builder.Append(rune.ToString());
        }
        var trimmed = builder.ToString().Trim();
        if (trimmed.Length == 0) return string.Empty;
        if (trimmed.Length <= maxLength) return trimmed;
        if (maxLength == 1) return "…";
        // 按 Rune 截断，确保不超过 UTF-16 长度上限且不拆分代理对。
        var limit = maxLength - 1;
        var truncated = new StringBuilder(limit);
        var used = 0;
        foreach (var rune in trimmed.EnumerateRunes())
        {
            var length = rune.Utf16SequenceLength;
            if (used + length > limit) break;
            truncated.Append(rune.ToString());
            used += length;
        }
        return truncated.Length == 0 ? "…" : truncated + "…";
    }

    private void ManualMatchAnime_Click(object sender, RoutedEventArgs e)
    {
        if (!_manualMatchOpen) return;
        if (sender is not Button { Tag: DandanplayAnimeSummary anime } || anime.AnimeId <= 0) return;
        StartManualMatchLoadEpisodes(anime);
    }

    private void StartManualMatchLoadEpisodes(DandanplayAnimeSummary anime)
    {
        if (!_manualMatchOpen) return;
        var settings = SnapshotDanmakuSettings();
        if (!DanmakuAccess.IsConfigured(settings))
        {
            ManualMatchStatusText.Text = "请先配置弹弹play 凭证或启用内置代理模式";
            return;
        }
        CancelManualMatchOperation();
        CancelKeywordHintLookup();
        var serial = _manualMatchSerial;
        var cts = new CancellationTokenSource();
        _manualMatchCts = cts;
        _manualMatchAnimeId = anime.AnimeId;
        var animeTitle = SanitizeManualMatchText(anime.AnimeTitle, 120);
        if (animeTitle.Length == 0) animeTitle = "未命名番剧";
        _manualMatchAnimeTitle = animeTitle;
        _manualMatchSelectedEpisodeId = 0;
        _manualMatchSelectedEpisodeTitle = string.Empty;
        ManualMatchTitle.Text = "选择剧集";
        ManualMatchSearchPanel.Visibility = Visibility.Collapsed;
        ManualMatchEpisodesPanel.Visibility = Visibility.Visible;
        ManualMatchEpisodesListPanel.Children.Clear();
        ManualMatchAnimeText.Text = $"正在加载 {animeTitle} 的剧集…";
        ManualMatchStatusText.Text = string.Empty;
        ManualMatchBackButton.Visibility = Visibility.Visible;
        ManualMatchConfirmButton.Visibility = Visibility.Visible;
        ManualMatchConfirmButton.IsEnabled = false;
        TrackManualMatchTask(LoadManualMatchEpisodesAsync(anime.AnimeId, animeTitle, settings, serial, cts));
    }

    private async Task LoadManualMatchEpisodesAsync(
        long animeId,
        string fallbackTitle,
        DanmakuSettings settings,
        int serial,
        CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            var response = await Task.Run(async () =>
            {
                using var client = DanmakuAccess.CreateClient(settings);
                if (client is null) return null;
                return await client.GetBangumiAsync(animeId, token).ConfigureAwait(false);
            }, token);
            if (!IsManualMatchCurrent(serial, token)) return;
            if (response is null)
            {
                ManualMatchAnimeText.Text = $"已选：{fallbackTitle}";
                ManualMatchStatusText.Text = "请先配置弹弹play 凭证或启用内置代理模式";
                return;
            }
            var bangumi = response.Bangumi;
            if (bangumi is null)
            {
                ManualMatchAnimeText.Text = $"已选：{fallbackTitle}";
                ManualMatchStatusText.Text = "未获取到该番剧的剧集";
                return;
            }
            var resolvedTitle = string.IsNullOrWhiteSpace(bangumi.AnimeTitle)
                ? fallbackTitle
                : SanitizeManualMatchText(bangumi.AnimeTitle, 120);
            if (resolvedTitle.Length == 0) resolvedTitle = fallbackTitle;
            _manualMatchAnimeTitle = resolvedTitle;
            ManualMatchAnimeText.Text = $"已选：{resolvedTitle}（{bangumi.Episodes.Count} 集）";
            PopulateManualMatchEpisodes(bangumi.Episodes);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SecretProtectionException ex)
        {
            if (IsManualMatchCurrent(serial, token))
            {
                ManualMatchAnimeText.Text = $"已选：{fallbackTitle}";
                ManualMatchStatusText.Text = ex.Message;
            }
        }
        catch (DandanplayApiException ex)
        {
            if (IsManualMatchCurrent(serial, token))
            {
                ManualMatchAnimeText.Text = $"已选：{fallbackTitle}";
                ManualMatchStatusText.Text = $"获取剧集失败：{ex.Message}";
            }
            AppLog.Warn($"手动匹配获取剧集失败: status={ex.StatusCode?.ToString() ?? "-"}");
        }
        catch (Exception ex)
        {
            if (IsManualMatchCurrent(serial, token))
            {
                ManualMatchAnimeText.Text = $"已选：{fallbackTitle}";
                ManualMatchStatusText.Text = "获取剧集失败，请检查网络或凭证";
            }
            AppLog.Warn($"手动匹配获取剧集异常: {ex.GetType().Name}");
        }
        finally
        {
            if (ReferenceEquals(_manualMatchCts, cts)) _manualMatchCts = null;
            cts.Dispose();
        }
    }

    private void PopulateManualMatchEpisodes(IReadOnlyList<DandanplayEpisode> episodes)
    {
        ManualMatchEpisodesListPanel.Children.Clear();
        _manualMatchSelectedEpisodeId = 0;
        _manualMatchSelectedEpisodeTitle = string.Empty;
        ManualMatchConfirmButton.IsEnabled = false;
        var validCount = 0;
        foreach (var episode in episodes)
        {
            if (episode.EpisodeId > 0) validCount++;
        }
        RadioButton? first = null;
        RadioButton? current = null;
        var shownCount = 0;
        foreach (var episode in episodes)
        {
            if (episode.EpisodeId <= 0) continue;
            if (shownCount >= MaxManualMatchEpisodeResults) break;
            var radio = new RadioButton
            {
                Content = new TextBlock
                {
                    Text = FormatManualMatchEpisode(episode),
                    TextWrapping = TextWrapping.Wrap,
                },
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Tag = episode,
                GroupName = "ManualMatchEpisode",
                IsChecked = first is null,
                Foreground = new SolidColorBrush(Colors.White),
            };
            if (episode.EpisodeId == _matchedEpisode?.EpisodeId) current = radio;
            radio.Checked += ManualMatchEpisode_Checked;
            ManualMatchEpisodesListPanel.Children.Add(radio);
            shownCount++;
            if (first is null)
            {
                first = radio;
                _manualMatchSelectedEpisodeId = episode.EpisodeId;
                _manualMatchSelectedEpisodeTitle = SanitizeManualMatchText(episode.EpisodeTitle, 120);
            }
        }
        if (first is null)
        {
            ManualMatchStatusText.Text = "该番剧没有可用剧集";
            return;
        }
        ManualMatchConfirmButton.IsEnabled = true;
        var selected = current ?? first;
        selected.IsChecked = true;
        selected.Loaded += InitialEpisodeLoaded;
        ManualMatchStatusText.Text = validCount > shownCount
            ? $"仅显示前 {shownCount} 集，共 {validCount} 集"
            : $"共 {shownCount} 集，请确认所选剧集";

        void InitialEpisodeLoaded(object sender, RoutedEventArgs args)
        {
            selected.Loaded -= InitialEpisodeLoaded;
            if (!_manualMatchOpen || selected.IsChecked != true) return;
            selected.Focus(FocusState.Programmatic);
            selected.StartBringIntoView();
        }
    }

    private static string FormatManualMatchEpisode(DandanplayEpisode episode)
    {
        var number = SanitizeManualMatchText(episode.EpisodeNumber, 32);
        var title = SanitizeManualMatchText(episode.EpisodeTitle, 120);
        return ManualMatchLabels.Episode(number, title, SanitizeManualMatchText(episode.AirDate, 32), episode.EpisodeId);
    }

    private void ManualMatchEpisode_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: DandanplayEpisode episode } && episode.EpisodeId > 0)
        {
            _manualMatchSelectedEpisodeId = episode.EpisodeId;
            _manualMatchSelectedEpisodeTitle = SanitizeManualMatchText(episode.EpisodeTitle, 120);
            ManualMatchConfirmButton.IsEnabled = true;
        }
    }

    private void ManualMatchBack_Click(object sender, RoutedEventArgs e)
    {
        CancelManualMatchOperation();
        _manualMatchAnimeId = 0;
        _manualMatchAnimeTitle = string.Empty;
        _manualMatchSelectedEpisodeId = 0;
        _manualMatchSelectedEpisodeTitle = string.Empty;
        ManualMatchTitle.Text = "手动匹配弹幕";
        ManualMatchEpisodesPanel.Visibility = Visibility.Collapsed;
        ManualMatchEpisodesListPanel.Children.Clear();
        ManualMatchSearchPanel.Visibility = Visibility.Visible;
        ManualMatchBackButton.Visibility = Visibility.Collapsed;
        ManualMatchConfirmButton.Visibility = Visibility.Collapsed;
        ManualMatchConfirmButton.IsEnabled = false;
        ManualMatchSearchButton.IsEnabled = true;
        ManualMatchKeywordBox.IsEnabled = true;
        ManualMatchStatusText.Text = ManualMatchResultsPanel.Children.Count > 0 ? "请选择番剧" : string.Empty;
        ManualMatchKeywordBox.Focus(FocusState.Programmatic);
    }

    private void ManualMatchConfirm_Click(object sender, RoutedEventArgs e)
    {
        if (!_manualMatchOpen || _manualMatchAnimeId <= 0) return;
        var episodeId = _manualMatchSelectedEpisodeId;
        if (episodeId <= 0)
        {
            ManualMatchStatusText.Text = "请先选择剧集";
            return;
        }
        var animeId = _manualMatchAnimeId;
        var animeTitle = _manualMatchAnimeTitle;
        var episodeTitle = _manualMatchSelectedEpisodeTitle;
        CloseManualMatchDialog();
        StatusText.Text = "正在加载手动匹配弹幕…";
        StartManualDanmakuLoad(episodeId, animeId, animeTitle, episodeTitle);
        Root.Focus(FocusState.Programmatic);
    }

    private void StartManualDanmakuLoad(long episodeId, long animeId, string animeTitle, string episodeTitle)
    {
        if (_session is null || _ended || !HasCurrentMedia() || episodeId <= 0) return;
        var settings = SnapshotDanmakuSettings();
        if (!DanmakuAccess.IsConfigured(settings))
        {
            StatusText.Text = "请先配置弹弹play 凭证或启用内置代理模式";
            return;
        }
        var generation = _session.LoadGeneration;
        if (generation <= 0) return;
        _manualDanmakuSelected = true;
        CancelDanmakuLoading();
        _session.ClearDanmaku();
        _currentDanmakuEntries = Array.Empty<DanmakuEntry>();
        var serial = ++_danmakuLoadSerial;
        var cts = new CancellationTokenSource();
        _danmakuLoadCts = cts;
        var source = _currentDanmakuSource;
        ShowMatchSummary("正在获取所选剧集的弹幕…");
        var task = LoadManualDanmakuAsync(
            settings, episodeId, animeId, animeTitle, episodeTitle, source, generation, serial, cts);
        _danmakuLoadTask = task;
        TrackDanmakuLoadTask(task);
    }

    private async Task LoadManualDanmakuAsync(
        DanmakuSettings settings,
        long episodeId,
        long animeId,
        string animeTitle,
        string episodeTitle,
        DanmakuPlaybackSource? source,
        long generation,
        int serial,
        CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            // DPAPI 解密、缓存读写、文件哈希与网络请求均在后台线程完成。
            var result = await Task.Run(async () =>
            {
                var loader = new DanmakuPlaybackLoader(AppPaths.DanmakuCacheDir);
                var loaded = await loader.LoadManualAsync(settings, episodeId, token).ConfigureAwait(false);
                if (loaded.Failure is null && loaded.Match is not null && source is not null)
                {
                    try
                    {
                        var (cacheKey, _) = await DanmakuPlaybackLoader
                            .ResolveManualMatchKeyAsync(source, token)
                            .ConfigureAwait(false);
                        if (cacheKey is not null)
                        {
                            new DanmakuManualMatchCache(DanmakuManualMatchCache.GetPath(AppPaths.DataRoot)).Save(
                                cacheKey,
                                new DanmakuManualMatchCacheEntry
                                {
                                    EpisodeId = episodeId,
                                    AnimeId = animeId,
                                    AnimeTitle = animeTitle,
                                    EpisodeTitle = episodeTitle,
                                    UpdatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                                    MatchMethod = "manual",
                                });
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warn($"保存手动匹配缓存失败: {ex.GetType().Name}");
                    }
                }
                return loaded;
            }, token);
            if (token.IsCancellationRequested ||
                serial != _danmakuLoadSerial ||
                _session is null ||
                _session.LoadGeneration != generation ||
                _ended)
            {
                return;
            }
            var currentSettings = SnapshotDanmakuSettings();
            if (result.Failure is not null)
            {
                _manualDanmakuSelected = false;
                _currentDanmakuEntries = Array.Empty<DanmakuEntry>();
                _session.ClearDanmaku();
                StatusText.Text = "手动匹配失败：弹幕获取失败，请检查网络或凭证";
                ShowMatchSummary(StatusText.Text);
                AppLog.Warn(
                    $"手动匹配弹幕获取失败: episode={episodeId}, " +
                    $"status={result.Failure.StatusCode?.ToString() ?? "-"}, message={result.Failure.Message}");
            }
            else if (result.Entries.Count > 0)
            {
                _currentDanmakuEntries = result.Entries;
                _session.SetDanmaku(result.Entries, currentSettings.ToRenderConfig());
                ShowMatchedEpisode(result, animeTitle, episodeTitle, true);
                StatusText.Text = currentSettings.Enabled
                    ? $"手动匹配成功（{result.Entries.Count} 条）"
                    : $"手动匹配成功（{result.Entries.Count} 条，弹幕显示当前关闭）";
                AppLog.Info(
                    $"手动匹配弹幕加载完成: episode={episodeId}, anime={animeTitle}, " +
                    $"count={result.Entries.Count}, cache={result.FromCache}");
            }
            else
            {
                _currentDanmakuEntries = Array.Empty<DanmakuEntry>();
                _session.ClearDanmaku();
                StatusText.Text = result.Match is null ? "手动匹配失败：未获取到弹幕" : "手动匹配成功但该条目没有弹幕";
                ShowMatchSummary(StatusText.Text);
                AppLog.Info($"手动匹配弹幕为空: episode={episodeId}, cache={result.FromCache}");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (SecretProtectionException ex)
        {
            if (!token.IsCancellationRequested && serial == _danmakuLoadSerial && !_ended)
            {
                _manualDanmakuSelected = false;
                StatusText.Text = "弹幕凭证无法解密";
                ShowMatchSummary(StatusText.Text);
            }
            AppLog.Warn($"手动匹配弹幕凭证无法解密: {ex.GetType().Name}");
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && serial == _danmakuLoadSerial && !_ended)
            {
                _manualDanmakuSelected = false;
                StatusText.Text = "手动匹配失败，请检查网络或凭证";
                ShowMatchSummary(StatusText.Text);
            }
            AppLog.Warn($"手动匹配弹幕加载失败: {ex.GetType().Name}");
        }
        finally
        {
            if (ReferenceEquals(_danmakuLoadCts, cts)) _danmakuLoadCts = null;
            cts.Dispose();
        }
    }

    private void LoadManualSubtitle(string path)
    {
        CancelSiblingSubtitleLoading();
        _session?.AddSubtitleFile(path, select: true);
    }

    private void OnFileLoaded(long generation)
    {
        if (_closed || _session is null || _ended || generation != _session.LoadGeneration) return;
        _mediaServerTrackGeneration = generation;
        UpdateMediaServerTracks(_session.CurrentTracks);
        _loading = false;
        UpdateBufferHint();
        UpdateTechnicalInfoSampling();
        TryStartSiblingSubtitleAutoLoad(generation);
        _siblingPickerGeneration = generation;
        SiblingPickerButton.Visibility = VisibleWhen(HasCurrentMedia() &&
            _currentPlayable?.SourceKind is null or MediaSourceKind.Local or MediaSourceKind.WebDav or MediaSourceKind.Smb);
    }

    /// <summary>当前媒体加载完成且没有字幕轨时按设置自动加载同目录同名外挂字幕（每代次最多一次）。</summary>
    private void TryStartSiblingSubtitleAutoLoad(long generation)
    {
        if (_session is null || _ended) return;
        if (generation <= 0 || generation != _session.LoadGeneration) return;
        if (_session.CurrentTracks.Any(track => track.Type == "sub")) return;
        var subtitleSettings = SettingsStore.Current.Subtitle;
        if (subtitleSettings is null || !subtitleSettings.AutoLoadSibling) return;
        if (_siblingSubtitleAttemptedGeneration == generation) return;
        var playable = _currentPlayable;
        var file = _currentFile;
        if (playable is null && string.IsNullOrWhiteSpace(file)) return;
        if (playable is null && file!.StartsWith("av://", StringComparison.OrdinalIgnoreCase)) return;
        _siblingSubtitleAttemptedGeneration = generation;
        CancelSiblingSubtitleLoading();
        var cts = new CancellationTokenSource();
        _siblingSubtitleCts = cts;
        _siblingSubtitleLoadTask = LoadSiblingSubtitleAsync(playable, file, generation, cts);
    }

    private async Task LoadSiblingSubtitleAsync(
        PlayableMedia? playable,
        string? file,
        long generation,
        CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            var languagePreference = SettingsStore.Current.Subtitle.LanguagePreference;
            var materialized = await Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                using var loader = playable is not null
                    ? await SiblingSubtitleLoader.CreateAsync(playable, token).ConfigureAwait(false)
                    : SiblingSubtitleLoader.CreateLocal(file ?? string.Empty);
                if (loader is null) return null;
                var candidates = await loader
                    .ListAutomaticCandidatesAsync(languagePreference, token)
                    .ConfigureAwait(false);
                // 首选候选失效/超限/下载失败时按排序继续尝试其余候选，直到成功或取消。
                foreach (var candidate in candidates)
                {
                    token.ThrowIfCancellationRequested();
                    var result = await loader.MaterializeAsync(candidate, token).ConfigureAwait(false);
                    if (result is not null) return result;
                }
                return null;
            });
            if (materialized is null) return;
            if (token.IsCancellationRequested ||
                !ReferenceEquals(_siblingSubtitleCts, cts) ||
                _session is null ||
                _session.LoadGeneration != generation ||
                _ended ||
                _session.CurrentTracks.Any(track => track.Type == "sub"))
            {
                QueueMaterializedSubtitleDeletion(materialized);
                return;
            }
            AddMaterializedSubtitle(_session, generation, materialized);
            StatusText.Text = $"已自动加载同目录字幕: {materialized.Title}";
            AppLog.Info($"同目录字幕自动加载: {Path.GetFileName(materialized.Path)} (temp={materialized.IsTemporary})");
        }
        catch (OperationCanceledException)
        {
            // 切换媒体、添加手动字幕或关闭窗口时取消。
        }
        catch (Exception ex)
        {
            AppLog.Warn($"自动加载同目录字幕失败: {ex.GetType().Name}");
        }
        finally
        {
            if (ReferenceEquals(_siblingSubtitleCts, cts))
            {
                _siblingSubtitleCts = null;
            }
            cts.Dispose();
        }
    }

    private void QueueMaterializedSubtitleDeletion(SiblingSubtitleMaterialized materialized)
    {
        if (!materialized.IsTemporary) return;
        var files = new List<string> { materialized.Path };
        if (!string.IsNullOrWhiteSpace(materialized.CompanionPath))
        {
            files.Add(materialized.CompanionPath!);
        }
        ScheduleSubtitleFileDeletion([.. files]);
    }

    private async Task LoadExternalSubtitlesAsync(
        IReadOnlyList<PlayableExternalSubtitle> subtitles,
        IReadOnlyDictionary<string, string>? headers,
        long generation,
        CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            foreach (var subtitle in subtitles)
            {
                token.ThrowIfCancellationRequested();
                string path;
                try
                {
                    path = await Task.Run(async () =>
                    {
                        var directory = AppPaths.EnsureSubtitleTempDir();
                        var loader = new MediaServerExternalSubtitleLoader(MediaServerHttpTransport.Shared);
                        return await loader.DownloadAsync(subtitle, headers, directory, token).ConfigureAwait(false);
                    }, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"加载媒体服务器外挂字幕失败: {ex.GetType().Name}");
                    continue;
                }
                if (token.IsCancellationRequested ||
                    !ReferenceEquals(_externalSubtitleCts, cts) ||
                    _session is null ||
                    _session.LoadGeneration != generation ||
                    _ended)
                {
                    ScheduleSubtitleFileDeletion([path]);
                    return;
                }
                _externalSubtitleFiles.Add((generation, path));
                _session.AddSubtitleFile(
                    path,
                    subtitle.Title,
                    subtitle.Language,
                    subtitle.IsDefault,
                    subtitle.ServerStreamIndex);
            }
        }
        catch (OperationCanceledException)
        {
            // 切换媒体或关闭窗口时取消。
        }
        finally
        {
            if (ReferenceEquals(_externalSubtitleCts, cts))
            {
                _externalSubtitleCts = null;
            }
            cts.Dispose();
        }
    }

    private void CleanupExternalSubtitleFilesExcept(long activeGeneration)
    {
        var obsolete = _externalSubtitleFiles
            .Where(item => item.Generation != activeGeneration)
            .Select(item => item.Path)
            .ToArray();
        if (obsolete.Length > 0)
        {
            _externalSubtitleFiles.RemoveAll(item => item.Generation != activeGeneration);
        }
        ScheduleSubtitleFileDeletion(obsolete);
    }

    private void CleanupExternalSubtitleFilesForGeneration(long generation)
    {
        var files = _externalSubtitleFiles
            .Where(item => item.Generation == generation)
            .Select(item => item.Path)
            .ToArray();
        if (files.Length > 0)
        {
            _externalSubtitleFiles.RemoveAll(item => item.Generation == generation);
        }
        ScheduleSubtitleFileDeletion(files);
    }

    private void ScheduleSubtitleFileDeletion(string[] files)
    {
        var pending = new List<string>(files);
        while (_failedSubtitleDeletions.TryDequeue(out var failed))
        {
            pending.Add(failed);
        }
        if (pending.Count == 0) return;
        var unique = pending.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        lock (_subtitleDeletionLock)
        {
            _subtitleDeletionChain = _subtitleDeletionChain.ContinueWith(
                _ => DeleteSubtitleFilesBackground(unique),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
        }
    }

    private void DeleteSubtitleFilesBackground(string[] unique)
    {
        foreach (var file in unique)
        {
            if (!TryDeleteFile(file))
            {
                _failedSubtitleDeletions.Enqueue(file);
            }
        }
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private Task BuildCloseCleanup(Task? sessionCleanup)
    {
        CloseManualMatchDialog();
        CancelQueueOperations();
        CancelExternalSubtitleLoading();
        CancelSiblingSubtitleLoading();
        CancelDanmakuLoading();
        var files = new List<string>();
        foreach (var item in _externalSubtitleFiles) files.Add(item.Path);
        _externalSubtitleFiles.Clear();
        var pendingLoads = new List<Task>();
        void AddPending(Task? task)
        {
            if (task is not null && !task.IsCompleted && !pendingLoads.Contains(task)) pendingLoads.Add(task);
        }
        AddPending(_externalSubtitleLoadTask);
        AddPending(_siblingSubtitleLoadTask);
        foreach (var task in _siblingPickerTasks) AddPending(task);
        _siblingPickerTasks.Clear();
        AddPending(_danmakuLoadTask);
        AddPending(_showOverrideLoadTask);
        AddPending(_queueTransitionTask);
        foreach (var task in _queueTransitionTasks) AddPending(task);
        _queueTransitionTasks.Clear();
        lock (_showOverrideSaveLock) AddPending(_showOverrideWriteTask);
        foreach (var task in _danmakuLoadTasks) AddPending(task);
        _danmakuLoadTasks.Clear();
        foreach (var task in _manualMatchTasks) AddPending(task);
        _manualMatchTasks.Clear();
        return CleanupExternalSubtitlesAsync(sessionCleanup, files.ToArray(), pendingLoads.ToArray());
    }

    private Task CleanupExternalSubtitlesAsync(
        Task? sessionCleanup,
        string[] files,
        Task[] pendingLoads)
    {
        return CleanupExternalSubtitlesCoreAsync(sessionCleanup, files, pendingLoads);
    }

    private async Task CleanupExternalSubtitlesCoreAsync(
        Task? sessionCleanup,
        string[] files,
        Task[] pendingLoads)
    {
        if (sessionCleanup is not null)
        {
            try
            {
                await sessionCleanup.ConfigureAwait(false);
            }
            catch
            {
                // 会话清理失败也继续清理临时字幕文件。
            }
        }
        var activeLoads = pendingLoads.Where(task => !task.IsCompleted).ToArray();
        if (activeLoads.Length > 0)
        {
            // 等待在途字幕/弹幕加载与手动匹配请求收尾；有界避免退出被网络拖延。
            try
            {
                await Task.WhenAny(Task.WhenAll(activeLoads), Task.Delay(5000)).ConfigureAwait(false);
            }
            catch
            {
                // 加载任务异常不影响清理。
            }
        }
        Task deletionChain;
        lock (_subtitleDeletionLock)
        {
            deletionChain = _subtitleDeletionChain;
        }
        if (!deletionChain.IsCompleted)
        {
            try
            {
                await Task.WhenAny(deletionChain, Task.Delay(5000)).ConfigureAwait(false);
            }
            catch
            {
                // 后台删除任务异常不影响清理。
            }
        }
        var allFiles = new List<string>(files);
        while (_failedSubtitleDeletions.TryDequeue(out var failed))
        {
            allFiles.Add(failed);
        }
        var uniqueFiles = allFiles.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (uniqueFiles.Length > 0)
        {
            await Task.Run(() =>
            {
                foreach (var file in uniqueFiles) TryDeleteFile(file);
            }).ConfigureAwait(false);
        }
    }

    private void BeginMediaServerReporting(MediaServerPlaybackBinding? binding)
    {
        _mediaServerTracker = null;
        _mediaServerTrackGeneration = 0;
        _mediaServerTracks = default;
        _mediaServerStartRequested = false;
        _lastMediaServerProgressTicks = 0;
        if (binding is null) return;
        try
        {
            _mediaServerService ??= new MediaServerConnectionService(
                new SourcesStoreMediaServerConnectionStore(),
                MediaServerClientIdentityProvider.GetOrCreate);
            var service = _mediaServerService;
            _mediaServerTracker = new MediaServerPlaybackTracker(
                binding,
                ct => service.CreateSessionAsync(binding.ConnectionId, ct));
        }
        catch (Exception ex)
        {
            AppLog.Warn($"无法初始化媒体服务器播放上报: {ex.Message}");
        }
    }

    private void UpdateMediaServerTracks(IReadOnlyList<PlayerTrackInfo> tracks)
    {
        if (_mediaServerTracker?.Binding.TrackMap is not { } map || _mediaServerTrackGeneration <= 0 ||
            _session?.LoadGeneration != _mediaServerTrackGeneration || tracks.Count == 0) return;
        var selected = map.Resolve(tracks);
        if (selected == _mediaServerTracks) return;
        _mediaServerTracks = selected;
        ReportMediaServerProgress(force: true);
    }

    private void StartMediaServerReporting()
    {
        var tracker = _mediaServerTracker;
        if (tracker is null || _mediaServerStartRequested) return;
        _mediaServerStartRequested = true;
        if (_playbackQueue is { CompleteSeasonAsync: { } complete } current && _session is { } session)
        {
            _queueTransitionTasks.RemoveAll(task => task.IsCompleted);
            _queueTransitionTasks.Add(CompleteServerSeasonAsync(current, complete, session.LoadGeneration));
        }
        _lastMediaServerProgressTicks = Environment.TickCount64;
        _ = tracker.StartAsync(tracker.Binding.CreateState(
            PlaybackHistoryStore.ToMilliseconds(_lastPosition),
            isPaused: _session?.UserPaused ?? !_running,
            isMuted: _muted, selected: _mediaServerTracks));
    }

    private void ReportMediaServerProgress(bool force)
    {
        var tracker = _mediaServerTracker;
        if (tracker is null || !_mediaServerStartRequested) return;
        var now = Environment.TickCount64;
        if (!force)
        {
            if (!_running || now - _lastMediaServerProgressTicks < 10_000) return;
        }
        _lastMediaServerProgressTicks = now;
        _ = tracker.ReportProgressAsync(tracker.Binding.CreateState(
            PlaybackHistoryStore.ToMilliseconds(_lastPosition),
            isPaused: !_running,
            isMuted: _muted, selected: _mediaServerTracks));
    }

    private Task StopMediaServerReporting(bool failed)
    {
        var tracker = _mediaServerTracker;
        _mediaServerTracker = null;
        _mediaServerStartRequested = false;
        _lastMediaServerProgressTicks = 0;
        if (tracker is null) return Task.CompletedTask;
        Task task;
        try
        {
            task = tracker.StopAsync(
                tracker.Binding.CreateState(
                    PlaybackHistoryStore.ToMilliseconds(_lastPosition),
                    isPaused: false,
                    isMuted: _muted, selected: _mediaServerTracks),
                failed);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"停止媒体服务器播放上报失败: {ex.Message}");
            return Task.CompletedTask;
        }
        TrackMediaServerStop(task);
        return task;
    }

    private void TrackMediaServerStop(Task task)
    {
        PruneCompletedMediaServerStops();
        if (task.IsCompleted) return;
        if (_pendingMediaServerStops.Count >= MaxTrackedMediaServerStops)
        {
            // 极端网络下服务端可能长期不可达，限制跟踪数量避免无限增长；任务本身仍会继续执行。
            _pendingMediaServerStops.RemoveAt(0);
            AppLog.Warn($"媒体服务器停止上报任务积压，已超过跟踪上限 {MaxTrackedMediaServerStops}");
        }
        _pendingMediaServerStops.Add(task);
    }

    private void PruneCompletedMediaServerStops() =>
        _pendingMediaServerStops.RemoveAll(task => task.IsCompleted);

    private static bool TryResolveMediaServerKey(PlayableMedia playable, out string mediaKey)
    {
        mediaKey = string.Empty;
        if (playable.SourceKind is not (MediaSourceKind.Jellyfin or MediaSourceKind.Emby)) return false;
        var candidate = playable.MediaKey;
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        var parsed = MediaServerHistoryKeys.Parse(candidate);
        if (parsed is null || parsed.StableConnectionKey is null || parsed.SourceKind != playable.SourceKind) return false;
        mediaKey = candidate;
        return true;
    }

    private void OnStatusChanged(string status, long generation)
    {
        if (generation != 0 && _session is not null && generation != _session.LoadGeneration) return;
        StatusText.Text = status.StartsWith("播放中 · ", StringComparison.Ordinal) ? string.Empty : status;
        TitleText.Text = _currentTitle;
        if (PlayerReportingPolicy.ShouldStartFromStatus(status, generation, _session?.LoadGeneration ?? 0))
        {
            CleanupExternalSubtitleFilesExcept(generation);
            StartMediaServerReporting();
        }
    }

    private void OnErrorOccurred(string message, long generation, PlayerErrorKind kind)
    {
        if (_closed) return;
        if (generation != 0 && _session is not null && generation != _session.LoadGeneration) return;
        CancelPendingAutoNext();
        StatusText.Text = message;
        Root.SetHidden(false);
        if (kind == PlayerErrorKind.Fatal)
        {
            CancelRightArrow();
            if (_session is { IsStopping: true })
            {
                CancelQueueOperations();
                CancelDanmakuLoading();
                _running = false;
                StatusText.Text = $"{message}。请关闭播放窗口后重新打开视频。";
            }
            _taskbarSuppressed = true;
            WakeControls();
            UpdateBufferHint();
            UpdateTechnicalInfoSampling();
            UpdateTransportIndicators();
        }
        if (PlayerReportingPolicy.ShouldStopOnError(kind))
        {
            CancelExternalSubtitleLoading();
            CancelSiblingSubtitleLoading();
            var currentGeneration = _session?.LoadGeneration ?? 0;
            if (currentGeneration != 0) CleanupExternalSubtitleFilesForGeneration(currentGeneration);
            CleanupExternalSubtitleFilesExcept(currentGeneration);
            StopMediaServerReporting(failed: true);
        }
        if (message.StartsWith("播放器网络选项设置失败", StringComparison.Ordinal))
        {
            // fail-closed 已停止 mpv，清空当前媒体避免残留新标题/旧进度。
            CancelQueueOperations();
            CloseEpisodeInfo();
            _currentPlayable = null;
            _currentFile = null;
            _playbackQueue = null;
            _queueIndex = -1;
            SyncQueueUi();
            _currentTitle = "UnU-Player";
            _lastPosition = 0;
            _lastKnownDuration = 0;
            _duration = 0;
            _lastTimeText = string.Empty;
            _running = false;
            _ended = true;
            CloseManualMatchDialog();
            CancelDanmakuLoading();
            _currentDanmakuEntries = Array.Empty<DanmakuEntry>();
            _currentDanmakuSource = null;
            _manualDanmakuSelected = false;
            _currentShowOverrideKey = null;
            _currentShowOverride = null;
            _localShowOverrideEdits = new ShowOverrideSettings();
            _session?.ClearDanmaku();
            TitleText.Text = _currentTitle;
            TimeText.Text = string.Empty;
            UpdateTransportIndicators();
            return;
        }
        if (message.StartsWith("loadfile 失败", StringComparison.Ordinal) ||
            message.StartsWith("测试图案加载失败", StringComparison.Ordinal))
        {
            _endReason = "ERROR";
            StatusText.Text = $"{message}，按空格重试";
            _running = false;
            _ended = true;
            CloseManualMatchDialog();
            CancelDanmakuLoading();
            _currentDanmakuEntries = Array.Empty<DanmakuEntry>();
            _currentDanmakuSource = null;
            _manualDanmakuSelected = false;
            _currentShowOverrideKey = null;
            _currentShowOverride = null;
            _localShowOverrideEdits = new ShowOverrideSettings();
            _session?.ClearDanmaku();
            UpdateTransportIndicators();
        }
    }

    private void OnFileEnded(string reason, long generation)
    {
        if (_closed) return;
        if (_session is not null && generation != _session.LoadGeneration) return;
        CancelRightArrow();
        CancelPendingAutoNext();
        _endReason = reason;
        _running = false;
        _ended = true;
        StatusText.Text = PlaybackEndedStatusText();
        if (reason == "EOF" && _lastKnownDuration > 0)
        {
            _lastPosition = _lastKnownDuration;
        }
        UpdateTransportIndicators();
        SaveHistory();
        CancelExternalSubtitleLoading();
        CancelSiblingSubtitleLoading();
        CloseManualMatchDialog();
        CancelDanmakuLoading();
        _currentDanmakuEntries = Array.Empty<DanmakuEntry>();
        _currentDanmakuSource = null;
        _manualDanmakuSelected = false;
        _currentShowOverrideKey = null;
        _currentShowOverride = null;
        _localShowOverrideEdits = new ShowOverrideSettings();
        _session?.ClearDanmaku();
        CleanupExternalSubtitleFilesForGeneration(generation);
        StopMediaServerReporting(failed: reason.StartsWith("ERROR", StringComparison.Ordinal));
        var nextIndex = PlaybackQueueAutoAdvance.ResolveNextIndex(
            reason,
            _playbackQueue,
            _queueIndex,
            SettingsStore.Current.Playback.EndBehavior,
            HasQueueTransitionInFlight);
        if (nextIndex is int targetIndex)
        {
            ScheduleAutoNext(generation, targetIndex);
        }
    }

    private void OnPauseChanged(bool paused, long generation)
    {
        if (_session is not null && generation != _session.LoadGeneration) return;
        // 文件已结束（含加载失败）后，门控解除/取消排队产生的晚到 pause 事件不得把按钮改回“暂停”。
        if (_ended) return;
        if (paused) CancelRightArrow();
        _running = !paused;
        UpdateTransportIndicators();
        if (paused) SaveHistory();
        ReportMediaServerProgress(force: true);
    }

    private void OnTimeChanged(double position, double duration, long generation)
    {
        if (_session is not null && generation != _session.LoadGeneration) return;
        // 结束事件之后的迟到 time-pos 不得回写片尾位置或把 Stopped 时间线拉回。
        if (_ended) return;
        _lastPosition = position;
        if (double.IsFinite(duration) && duration > 0)
        {
            _duration = duration;
            _lastKnownDuration = duration;
        }
        if (Environment.TickCount64 - _lastHistorySaveTicks >= 15000)
        {
            SaveHistory();
        }
        UpdateCurrentChapterSelection(position);
        UpdateTransportIndicators();
        ReportMediaServerProgress(force: false);
    }

    private void UpdateTransportIndicators()
    {
        UpdatePlaybackControls();
        UpdateTaskbarProgress();
        UpdateSystemMediaControls();
        // 暂停、结束或错误改变播放状态后，即使控制栏仍隐藏也要恢复光标。
        RefreshCursorVisibility();
    }

    private void UpdateTaskbarProgress()
    {
        if (_taskbarProgress is null) return;
        if (_taskbarSuppressed)
        {
            _taskbarProgress.Apply(new TaskbarProgressSnapshot(TaskbarProgressState.NoProgress, 0, 0));
            return;
        }
        _taskbarProgress.Apply(TaskbarProgressPolicy.Resolve(_ended, !_running, _lastPosition, _duration));
    }

    private void UpdateSystemMediaControls()
    {
        if (_closed) return;
        var hasMedia = HasCurrentMedia() && !_taskbarSuppressed;
        _systemMediaControls.Apply(new MediaControlSnapshot(
            hasMedia,
            _currentTitle,
            _ended,
            !_running,
            _lastPosition,
            _duration,
            hasMedia && _playbackQueue?.HasPrevious == true,
            hasMedia && _playbackQueue?.HasNext == true));
    }

    private void OnMediaControlButtonPressed(MediaControlCommand command)
    {
        _uiQueue.TryEnqueue(() =>
        {
            if (_closed || _taskbarSuppressed || _session is null) return;
            switch (command)
            {
                case MediaControlCommand.Play:
                    if (_ended)
                    {
                        TogglePlayback();
                        return;
                    }
                    if (_session is { UserPaused: true } playSession) playSession.SetPaused(false);
                    break;
                case MediaControlCommand.Pause:
                    if (!_ended && _session is { UserPaused: false } pauseSession) pauseSession.SetPaused(true);
                    break;
                case MediaControlCommand.Previous:
                    SelectRelativeQueue(-1);
                    break;
                case MediaControlCommand.Next:
                    SelectRelativeQueue(1);
                    break;
            }
        });
    }

    private void OnMediaControlPositionRequested(double seconds)
    {
        _uiQueue.TryEnqueue(() =>
        {
            if (!_ended && HasCurrentMedia()) SeekTo(seconds);
        });
    }

    private void OnChaptersChanged(IReadOnlyList<PlayerChapterInfo> chapters)
    {
        if (_closed) return;
        _chapters = chapters;
        _currentChapterPosition = -1;
        _pendingChapterIndex = -1;
        _syncingUi = true;
        try
        {
            ChapterCombo.Items.Clear();
            foreach (var chapter in chapters)
            {
                ChapterCombo.Items.Add(new ComboBoxItem { Content = chapter.DisplayLabel, Tag = chapter.Index });
            }
            ChapterCombo.Visibility = chapters.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (chapters.Count > 0)
            {
                var current = PlayerChapterListParser.FindCurrentPosition(chapters, _lastPosition);
                _currentChapterPosition = current;
                ChapterCombo.SelectedIndex = current;
            }
            else
            {
                ChapterCombo.SelectedIndex = -1;
            }
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private void UpdateCurrentChapterSelection(double position)
    {
        if (_chapters.Count == 0) return;
        if (_pendingChapterIndex >= 0)
        {
            if (Environment.TickCount64 < _pendingChapterUntilTicks) return;
            _pendingChapterIndex = -1;
        }
        var current = PlayerChapterListParser.FindCurrentPosition(_chapters, position);
        if (current == _currentChapterPosition) return;
        _currentChapterPosition = current;
        _syncingUi = true;
        try
        {
            ChapterCombo.SelectedIndex = current;
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private void ChapterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi || _session is null) return;
        if (ChapterCombo.SelectedItem is not ComboBoxItem { Tag: int chapterIndex }) return;
        _pendingChapterIndex = chapterIndex;
        _pendingChapterUntilTicks = Environment.TickCount64 + 1500;
        _session.SelectChapter(chapterIndex);
    }

    private void OnTracksChanged(IReadOnlyList<PlayerTrackInfo> tracks)
    {
        UpdateMediaServerTracks(tracks);
        _syncingUi = true;
        try
        {
            AudioCombo.Items.Clear();
            AudioCombo.Items.Add(new ComboBoxItem { Content = "自动选择音轨", Tag = null });
            var audioIndex = 0;
            foreach (var track in tracks.Where(t => t.Type == "audio" && !t.IsAlbumArt))
            {
                AudioCombo.Items.Add(new ComboBoxItem { Content = track.DisplayLabel, Tag = track.Id });
                if (track.IsSelected) audioIndex = AudioCombo.Items.Count - 1;
            }
            AudioCombo.SelectedIndex = audioIndex;

            SubtitleCombo.Items.Clear();
            SubtitleCombo.Items.Add(new ComboBoxItem { Content = "关闭字幕", Tag = null });
            var subIndex = 0;
            foreach (var track in tracks.Where(t => t.Type == "sub"))
            {
                SubtitleCombo.Items.Add(new ComboBoxItem { Content = track.DisplayLabel, Tag = track.Id });
                if (track.IsSelected) subIndex = SubtitleCombo.Items.Count - 1;
            }
            SubtitleCombo.SelectedIndex = subIndex;
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private void OnVolumeChanged(double volume)
    {
        _volume = volume;
        _syncingUi = true;
        try
        {
            VolumeSlider.Value = CompactVolume.Value = Math.Clamp(volume, 0, 100);
            UpdateVolumeIcon();
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private void OnMuteChanged(bool muted)
    {
        _muted = muted;
        UpdateVolumeIcon();
        ReportMediaServerProgress(force: true);
    }

    private void OnSpeedChanged(double speed)
    {
        // 临时倍速不改变手动切换倍率的起点。
        if (!_rightArrow.RestoreSpeed.HasValue) _speed = speed;
        SpeedButton.Content = CompactSpeed.Content = $"{speed:0.##}×";
    }

    private static long? SelectedTrackId(ComboBox combo) =>
        combo.SelectedItem is ComboBoxItem { Tag: long id } ? id : null;

    private static string FormatTime(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0) seconds = 0;
        return PlaybackTimelineState.FormatTime((long)seconds);
    }

    private static bool IsSubtitleFile(string path) =>
        SubtitleExtensions.Contains(Path.GetExtension(path));

    private void TogglePlayback()
    {
        if (_session is null) return;
        if (_ended)
        {
            var retryAt = PlaybackViewPolicy.RetryPosition(_endReason, _lastPosition);
            // 网络队列重试必须重新执行来源准备步骤，避免复用已失效的临时地址。
            if (retryAt.HasValue && _playbackQueue?.PrepareItemAsync is not null)
                StartQueueIndexSelection(_queueIndex, automatic: false, retryAt: retryAt);
            else ReplayFrom(retryAt ?? 0);
            return;
        }
        _session.TogglePause();
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        TogglePlayback();
        Root.Focus(FocusState.Programmatic);
    }

    private async void OpenFile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var generation = _session?.LoadGeneration;
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
            var file = await picker.PickSingleFileAsync();
            if (file is not null && !_closed)
            {
                if (IsSubtitleFile(file.Path))
                {
                    if (_ended || generation != _session?.LoadGeneration) return;
                    if (HasCurrentMedia())
                    {
                        LoadManualSubtitle(file.Path);
                        StatusText.Text = $"正在加载字幕: {file.Name}";
                    }
                    else
                    {
                        StatusText.Text = "请先打开视频文件，再选择外挂字幕";
                    }
                }
                else
                {
                    App.Instance.CancelPendingRecentWebDavOpen();
                    LoadPath(file.Path);
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("播放器打开文件失败", ex);
        }
    }

    private async void OpenSubtitle_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var generation = _session?.LoadGeneration;
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            foreach (var ext in SubtitleExtensions)
            {
                picker.FileTypeFilter.Add(ext);
            }
            WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
            var file = await picker.PickSingleFileAsync();
            if (file is not null && !_closed && !_ended && generation == _session?.LoadGeneration)
            {
                LoadManualSubtitle(file.Path);
                StatusText.Text = $"正在加载字幕: {file.Name}";
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("打开字幕文件失败", ex);
        }
    }

    private void AudioCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi || _session is null) return;
        _session.SelectAudioTrack(SelectedTrackId(AudioCombo));
    }

    private void SubtitleCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi || _session is null) return;
        CancelSiblingSubtitleLoading();
        _session.SelectSubtitleTrack(SelectedTrackId(SubtitleCombo));
    }

    private void VolumeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingUi || _session is null) return;
        _session.SetVolume(e.NewValue);
    }

    private void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        _session?.ToggleMute();
        Root.Focus(FocusState.Programmatic);
    }

    private void StepSpeed(int direction)
    {
        if (_session is null) return;
        CancelRightArrow();
        var index = Array.FindIndex(SpeedPresets, p => Math.Abs(p - _speed) < 0.05);
        if (index < 0) index = 2;
        var next = Math.Clamp(index + direction, 0, SpeedPresets.Length - 1);
        _session.SetSpeed(SpeedPresets[next]);
    }

    private async void CaptureScreenshot()
    {
        if (_session is null) return;
        try
        {
            var dir = Path.Combine(AppPaths.DataRoot, "screenshots");
            var path = Path.Combine(dir, $"UnU-{DateTime.Now:yyyyMMdd-HHmmss-fff}.png");
            await Task.Run(() => Directory.CreateDirectory(dir));
            _session.Screenshot(path);
            StatusText.Text = $"截图已保存: {path}";
        }
        catch (Exception ex)
        {
            AppLog.Error("截图失败", ex);
            StatusText.Text = $"截图失败: {ex.Message}";
        }
    }

    private void Screenshot_Click(object sender, RoutedEventArgs e)
    {
        CaptureScreenshot();
        Root.Focus(FocusState.Programmatic);
    }

    private void ToggleFullscreen()
    {
        try
        {
            if (_isFullscreen)
            {
                _appWindow.SetPresenter(AppWindowPresenterKind.Default);
                _isFullscreen = false;
            }
            else
            {
                _isFullscreen = true;
                _appWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            }
            UpdateFullscreenButton();
        }
        catch (Exception ex)
        {
            _isFullscreen = _appWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
            AppLog.Warn($"切换全屏失败: {ex.Message}");
        }
    }

    private void Fullscreen_Click(object sender, RoutedEventArgs e)
    {
        ToggleFullscreen();
        Root.Focus(FocusState.Programmatic);
    }

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = e.DataView.Contains(StandardDataFormats.StorageItems)
            ? DataPackageOperation.Copy
            : DataPackageOperation.None;
    }

    private async void Root_Drop(object sender, DragEventArgs e)
    {
        try
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            var generation = _session?.LoadGeneration;
            var items = await e.DataView.GetStorageItemsAsync();
            if (_closed) return;
            foreach (var item in items)
            {
                if (item is not StorageFile file) continue;
                if (IsSubtitleFile(file.Path))
                {
                    if (_ended || generation != _session?.LoadGeneration) return;
                    LoadManualSubtitle(file.Path);
                    StatusText.Text = $"正在加载字幕: {file.Name}";
                }
                else
                {
                    App.Instance.CancelPendingRecentWebDavOpen();
                    LoadPath(file.Path);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("播放器拖放文件失败", ex);
        }
    }

    private void Root_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        const VirtualKey oemPlus = (VirtualKey)187;
        const VirtualKey oemMinus = (VirtualKey)189;
        if (_manualMatchOpen)
        {
            if (e.Key == VirtualKey.Escape)
            {
                CloseManualMatchDialog();
                Root.Focus(FocusState.Programmatic);
                e.Handled = true;
            }
            // 手动匹配窗口打开期间屏蔽播放器全局快捷键，保证输入与列表框操作不受干扰。
            return;
        }
        // 面板内方向键、空格和翻页键留给选项卡、下拉列表和滑块。
        if ((PlaybackOptions.Visibility == Visibility.Visible || EpisodeInfoPanel.Visibility == Visibility.Visible) &&
            e.Key is VirtualKey.Up or VirtualKey.Down or VirtualKey.Space or VirtualKey.PageUp or VirtualKey.PageDown)
            return;
        switch (e.Key)
        {
            case VirtualKey.D when !AnyPanelOpen:
                if (!e.KeyStatus.WasKeyDown) ToggleDanmaku();
                e.Handled = true;
                break;
            case VirtualKey.Add or oemPlus when !AnyPanelOpen:
                AdjustZoom(10);
                e.Handled = true;
                break;
            case VirtualKey.Subtract or oemMinus when !AnyPanelOpen:
                AdjustZoom(-10);
                e.Handled = true;
                break;
            case VirtualKey.Number0 or VirtualKey.NumberPad0 when !AnyPanelOpen:
                AdjustZoom(0);
                e.Handled = true;
                break;
            case VirtualKey.Space:
                if (!e.KeyStatus.WasKeyDown) TogglePlayback();
                e.Handled = true;
                break;
            case VirtualKey.Left:
                if (!CanUsePlaybackArrows()) return;
                SeekBySeconds(-SettingsStore.Current.Playback.SeekStepSeconds);
                e.Handled = true;
                break;
            case VirtualKey.Right:
                if (!CanUsePlaybackArrows()) return;
                BeginRightArrow(e.KeyStatus.WasKeyDown);
                e.Handled = true;
                break;
            case VirtualKey.PageUp:
                SelectRelativeQueue(-1);
                e.Handled = true;
                break;
            case VirtualKey.PageDown:
                SelectRelativeQueue(1);
                e.Handled = true;
                break;
            case VirtualKey.Up:
                _session?.SetVolume(Math.Clamp(_volume + 5, 0, 100));
                e.Handled = true;
                break;
            case VirtualKey.Down:
                _session?.SetVolume(Math.Clamp(_volume - 5, 0, 100));
                e.Handled = true;
                break;
            case VirtualKey.M:
                _session?.ToggleMute();
                e.Handled = true;
                break;
            case VirtualKey.S:
                CaptureScreenshot();
                e.Handled = true;
                break;
            case VirtualKey.F:
            case VirtualKey.F11:
                ToggleFullscreen();
                e.Handled = true;
                break;
            case VirtualKey.Escape:
                if (Timeline.IsSeeking)
                {
                    Timeline.CancelScrub();
                }
                else if (AnyPanelOpen)
                {
                    ClosePanels();
                }
                else if (_isFullscreen)
                {
                    ToggleFullscreen();
                }
                else
                {
                    Close();
                }
                e.Handled = true;
                break;
            default:
                if (e.Key == (VirtualKey)219)
                {
                    StepSpeed(-1);
                    e.Handled = true;
                }
                else if (e.Key == (VirtualKey)221)
                {
                    StepSpeed(1);
                    e.Handled = true;
                }
                break;
        }
    }

    private void Root_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        LayoutControls(e.NewSize.Width, e.NewSize.Height);
        if (_sessionReady && PerformanceToggle.IsOn) UpdateTechnicalInfoSampling();
        _session?.UpdatePanelSize();
    }

    private void VideoPanel_SizeChanged(object sender, SizeChangedEventArgs e) => _session?.UpdatePanelSize();

    private void VideoPanel_CompositionScaleChanged(Microsoft.UI.Xaml.Controls.SwapChainPanel sender, object args) =>
        _session?.UpdatePanelSize();

    // ---------------- smoke ----------------

    private async Task RunSmokeAsync()
    {
        if (_smokeStarted) return;
        _smokeStarted = true;
        try
        {
            await RunSmokeCoreAsync();
        }
        catch (Exception ex)
        {
            AppLog.Error("smoke 执行异常", ex);
            await TryWriteSmokeErrorAsync(ex);
        }
        finally
        {
            App.Instance.ExitApplication();
        }
    }

    private async Task TryWriteSmokeErrorAsync(Exception ex)
    {
        try
        {
            var resultPath = Path.Combine(AppPaths.DataRoot, "smoke-result.json");
            var json = "{\n" +
                $"  \"renderer\": \"{Escape(_session?.ActiveRenderer ?? string.Empty)}\",\n" +
                $"  \"lastError\": \"{Escape("smoke 异常: " + ex.Message)}\"\n" +
                "}\n";
            await Task.Run(() =>
            {
                if (File.Exists(resultPath)) return;
                Directory.CreateDirectory(AppPaths.DataRoot);
                File.WriteAllText(resultPath, json, new UTF8Encoding(false));
            });
        }
        catch (Exception writeEx)
        {
            AppLog.Warn($"写 smoke 异常结果失败: {writeEx.Message}");
        }
    }

    private async Task RunSmokeCoreAsync()
    {
        var invForThreads = System.Globalization.CultureInfo.InvariantCulture;
        var measureMs = Math.Max(1000, AppPaths.Options.SmokeMs);
        const int warmupMs = 1800;
        AppLog.Info($"smoke 模式开始: 预热 {warmupMs} ms，稳态采样 {measureMs} ms");
        await Task.Delay(warmupMs);

        var session = _session;
        var proc = Process.GetCurrentProcess();
        proc.Refresh();
        var cpuStart = proc.TotalProcessorTime.TotalMilliseconds;
        var threadCpuStart = new Dictionary<int, double>();
        try
        {
            foreach (ProcessThread t in proc.Threads)
            {
                try { threadCpuStart[t.Id] = t.TotalProcessorTime.TotalMilliseconds; } catch { }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"smoke 记录线程起始 CPU 失败: {ex.Message}");
        }
        var overlayAtStart = session?.DanmakuOverlayFrames ?? 0;
        var videoAtStart = (session?.DirectVideoFrames ?? 0) + (session?.CompositedVideoFrames ?? 0);
        var presentStart = session?.PresentCount ?? 0;
        var copiesStart = session?.VideoCopyCount ?? 0;
        var dropsStart = session?.DroppedFrames ?? 0;
        var wallStart = Environment.TickCount64;
        var samples = new List<(long Sec, long Ws, long Priv, int Threads, int Drops, long Presents)>();
        var remaining = measureMs;
        var nextSampleAt = 30000;
        while (remaining > 0)
        {
            var chunk = Math.Min(30000, remaining);
            await Task.Delay(chunk);
            remaining -= chunk;
            var elapsed = Environment.TickCount64 - wallStart;
            try
            {
                proc.Refresh();
                if (elapsed >= nextSampleAt || remaining <= 0)
                {
                    samples.Add((elapsed / 1000, proc.WorkingSet64, proc.PrivateMemorySize64, proc.Threads.Count,
                        session?.DroppedFrames ?? 0, session?.PresentCount ?? 0));
                    nextSampleAt = (int)(elapsed + 30000);
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn($"smoke 采样异常: {ex.Message}");
            }
        }

        var wallMs = Environment.TickCount64 - wallStart;
        proc.Refresh();
        var cpuMs = proc.TotalProcessorTime.TotalMilliseconds - cpuStart;
        var presentDelta = (session?.PresentCount ?? 0) - presentStart;
        var copiesDelta = (session?.VideoCopyCount ?? 0) - copiesStart;
        var dropsDelta = (session?.DroppedFrames ?? 0) - dropsStart;
        var workingSet = proc.WorkingSet64;
        // 与工作集同一时刻采样，避免在测量时强制回收或裁剪工作集。
        var managedBytes = GC.GetTotalMemory(forceFullCollection: false);
        var videoDelta = (session?.DirectVideoFrames ?? 0) + (session?.CompositedVideoFrames ?? 0) - videoAtStart;
        var overlayDelta = (session?.DanmakuOverlayFrames ?? 0) - overlayAtStart;
        var entryCount = _currentDanmakuEntries.Count;
        var privateBytes = proc.PrivateMemorySize64;
        var peakWorkingSet = proc.PeakWorkingSet64;
        var cpuPercent = wallMs > 0 ? cpuMs / wallMs * 100.0 : 0;
        var threadDeltas = new List<(int Id, double Ms)>();
        try
        {
            foreach (ProcessThread t in proc.Threads)
            {
                try
                {
                    if (threadCpuStart.TryGetValue(t.Id, out var before))
                    {
                        var delta = t.TotalProcessorTime.TotalMilliseconds - before;
                        if (delta > 1) threadDeltas.Add((t.Id, delta));
                    }
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"smoke 收集线程 CPU 失败: {ex.Message}");
        }
        threadDeltas.Sort((a, b) => b.Ms.CompareTo(a.Ms));
        var threadSummary = string.Join(", ", threadDeltas.Take(12).Select(x =>
        {
            var name = NativeMethods.GetThreadName((uint)x.Id);
            if (x.Id == _uiThreadNativeId) name = "ui";
            else if (x.Id == session?.RenderThreadNativeId) name = "render";
            else if (x.Id == session?.EventThreadNativeId) name = "events";
            return string.IsNullOrEmpty(name)
                ? $"{x.Id}:{x.Ms.ToString("0", invForThreads)}ms"
                : $"{x.Id}:{x.Ms.ToString("0", invForThreads)}ms({name})";
        }));

        if (AppPaths.Options.SmokeExercise)
        {
            await RunSmokeExerciseAsync(session);
        }

        // 暂停态空闲验证：暂停后不应再有周期 Present。
        session?.SetPaused(true);
        await Task.Delay(600);
        var pausedPresentStart = session?.PresentCount ?? 0;
        await Task.Delay(1500);
        var pausedPresentDelta = (session?.PresentCount ?? 0) - pausedPresentStart;

        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var info = new StringBuilder();
        info.AppendLine("{");
        info.AppendLine($"  \"renderer\": \"{Escape(session?.ActiveRenderer ?? string.Empty)}\",");
        info.AppendLine($"  \"hwdec\": \"{Escape(session?.CurrentHwdec ?? string.Empty)}\",");
        info.AppendLine($"  \"codec\": \"{Escape(session?.CurrentCodec ?? string.Empty)}\",");
        info.AppendLine($"  \"firstPresentMs\": {session?.FirstPresentMs ?? -1},");
        info.AppendLine($"  \"firstPresentAfterLoadMs\": {session?.FirstPresentAfterLoadMs ?? -1},");
        info.AppendLine($"  \"firstUpdateFrameMs\": {session?.FirstUpdateFrameMs ?? -1},");
        info.AppendLine($"  \"dropsAtFirstPresent\": {session?.DropsAtFirstPresent ?? -1},");
        info.AppendLine($"  \"firstFrameStats\": \"{Escape(session?.FirstFrameStats ?? string.Empty)}\",");
        info.AppendLine($"  \"presentTotal\": {session?.PresentCount ?? 0},");
        info.AppendLine($"  \"directVideoFrames\": {session?.DirectVideoFrames ?? 0},");
        info.AppendLine($"  \"compositedVideoFrames\": {session?.CompositedVideoFrames ?? 0},");
        info.AppendLine($"  \"videoCopiesDuringSample\": {copiesDelta},");
        info.AppendLine($"  \"exercisePausedOverlayFrames\": {_pausedOverlayFrames},");
        info.AppendLine($"  \"exerciseHiddenPresentDelta\": {_hiddenPresentDelta},");
        info.AppendLine($"  \"exerciseHiddenPositionDelta\": {_hiddenPositionDelta.ToString("0.###", inv)},");
        info.AppendLine($"  \"exerciseHiddenDropDelta\": {_hiddenDropDelta},");
        info.AppendLine($"  \"exerciseHiddenRestartPosition\": {_hiddenRestartPosition.ToString("0.###", inv)},");
        info.AppendLine($"  \"exerciseHiddenRestartPresents\": {_hiddenRestartPresents},");
        info.AppendLine($"  \"presentDelta\": {presentDelta},");
        info.AppendLine($"  \"measureWindowMs\": {wallMs},");
        info.AppendLine($"  \"fps\": {(presentDelta * 1000.0 / Math.Max(1, wallMs)).ToString("0.00", inv)},");
        info.AppendLine($"  \"dropsAtStart\": {dropsStart},");
        info.AppendLine($"  \"dropsDelta\": {dropsDelta},");
        info.AppendLine($"  \"cpuMsDelta\": {cpuMs.ToString("0", inv)},");
        info.AppendLine($"  \"cpuPercentSingleCore\": {cpuPercent.ToString("0.00", inv)},");
        info.AppendLine($"  \"workingSetBytes\": {workingSet},");
        info.AppendLine($"  \"managedBytes\": {managedBytes},");
        info.AppendLine($"  \"videoFps\": {(videoDelta * 1000.0 / Math.Max(1, wallMs)).ToString("0.00", inv)},");
        info.AppendLine($"  \"liveOverlayFps\": {(overlayDelta * 1000.0 / Math.Max(1, wallMs)).ToString("0.00", inv)},");
        info.AppendLine($"  \"loadedEntries\": {entryCount},");
        info.AppendLine($"  \"privateBytes\": {privateBytes},");
        info.AppendLine($"  \"peakWorkingSetBytes\": {peakWorkingSet},");
        info.AppendLine($"  \"threads\": {proc.Threads.Count},");
        info.AppendLine($"  \"threadCpuDelta\": \"{Escape(threadSummary)}\",");
        info.AppendLine($"  \"pausedPresentDelta\": {pausedPresentDelta},");
        info.AppendLine($"  \"lastPositionSeconds\": {_lastPosition.ToString("0.###", inv)},");
        info.AppendLine($"  \"volume\": {session?.CurrentVolume.ToString("0.##", inv) ?? "-1"},");
        info.AppendLine($"  \"muted\": {(session?.CurrentMuted == true ? "true" : "false")},");
        info.AppendLine($"  \"speed\": {session?.CurrentSpeed.ToString("0.##", inv) ?? "-1"},");
        info.AppendLine($"  \"trackCount\": {session?.CurrentTracks.Count ?? 0},");
        info.AppendLine($"  \"exerciseVolume\": {_exerciseVolume.ToString("0.##", inv)},");
        info.AppendLine($"  \"exerciseMuted\": {(_exerciseMuted ? "true" : "false")},");
        info.AppendLine($"  \"exerciseUnmuted\": {(_exerciseUnmuted ? "true" : "false")},");
        info.AppendLine($"  \"exerciseSpeed\": {_exerciseSpeed.ToString("0.##", inv)},");
        info.AppendLine($"  \"exerciseRightHoldOriginal\": {_exerciseRightHoldOriginal.ToString("0.##", inv)},");
        info.AppendLine($"  \"exerciseRightHoldSpeed\": {_exerciseRightHoldSpeed.ToString("0.##", inv)},");
        info.AppendLine($"  \"exerciseRightHoldMs\": {_exerciseRightHoldMs},");
        info.AppendLine($"  \"exerciseRightHoldRestored\": {_exerciseRightHoldRestored.ToString("0.##", inv)},");
        info.AppendLine($"  \"exerciseRightHoldPassed\": {(_exerciseRightHoldPassed ? "true" : "false")},");
        info.AppendLine($"  \"exerciseSubtitleTracks\": {_exerciseSubtitleTracks},");
        info.AppendLine($"  \"exerciseSubtitleSelected\": {(_exerciseSubtitleSelected ? "true" : "false")},");
        info.AppendLine($"  \"exerciseScreenshotExists\": {(_exerciseScreenshotExists ? "true" : "false")},");
        info.AppendLine($"  \"exerciseSeekPosition\": {_exerciseSeekPosition.ToString("0.###", inv)},");
        info.AppendLine($"  \"overlaySampleMs\": {_overlaySampleMs},");
        info.AppendLine($"  \"overlayFps\": {(Math.Max(0, _exerciseDanmakuFrames) * 1000.0 / Math.Max(1, _overlaySampleMs)).ToString("0.00", inv)},");
        info.AppendLine($"  \"exerciseDanmakuFrames\": {_exerciseDanmakuFrames},");
        info.AppendLine($"  \"lastError\": \"{Escape(session?.LastError ?? string.Empty)}\",");
        info.AppendLine($"  \"initTotalMs\": {Environment.TickCount64 - _sessionStartTicks},");
        info.AppendLine("  \"samples\": [");
        for (var i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            info.AppendLine($"    {{ \"sec\": {s.Sec}, \"wsMB\": {(s.Ws / 1048576.0).ToString("0.0", inv)}, \"privMB\": {(s.Priv / 1048576.0).ToString("0.0", inv)}, \"threads\": {s.Threads}, \"drops\": {s.Drops}, \"presents\": {s.Presents} }}{(i < samples.Count - 1 ? "," : string.Empty)}");
        }
        info.AppendLine("  ]");
        info.AppendLine("}");
        var resultPath = Path.Combine(AppPaths.DataRoot, "smoke-result.json");
        try
        {
            var text = info.ToString();
            await Task.Run(() =>
            {
                Directory.CreateDirectory(AppPaths.DataRoot);
                File.WriteAllText(resultPath, text, new UTF8Encoding(false));
            });
        }
        catch (Exception ex)
        {
            AppLog.Warn($"写 smoke-result 失败: {ex.Message}");
        }
        AppLog.Info($"smoke 结果:\n{info}");
    }

    private async Task RunSmokeExerciseAsync(PlayerSession? session)
    {
        if (session is null) return;
        try
        {
            WakeControls();
            QueuePanel.Visibility = Visibility.Visible;
            await Task.Delay(200);
            var left = QueuePanel.TransformToVisual(Root).TransformPoint(default).X;
            var right = Root.ActualWidth - left - QueuePanel.ActualWidth;
            QueuePanel.Visibility = Visibility.Collapsed;
            if (QueuePanel.ActualWidth > Root.ActualWidth || left < 0 || right is < -1 or > 26)
                throw new InvalidOperationException($"选集面板位置异常，右侧间距 {right:F1}");
            AppLog.Info($"选集面板左距 {left:F1}，右距 {right:F1}");
            QueuePanel.Visibility = Visibility.Visible;
            await ToggleEpisodeInfoAsync();
            await Task.Delay(150);
            var infoLeft = EpisodeInfoPanel.TransformToVisual(Root).TransformPoint(default).X;
            var infoRight = Root.ActualWidth - infoLeft - EpisodeInfoPanel.ActualWidth;
            if (EpisodeInfoPanel.Visibility != Visibility.Visible || QueuePanel.Visibility != Visibility.Collapsed ||
                EpisodeInfoPanel.ActualWidth <= 0 || infoLeft < 0 || infoRight is < -1 or > 26 ||
                !EpisodeCommentStatus.IsLoaded || string.IsNullOrWhiteSpace(EpisodeCommentStatus.Text))
                throw new InvalidOperationException("本集简介面板位置、互斥状态或提示未通过检查");
            await ToggleEpisodeInfoAsync();
            if (AnyPanelOpen || _episodeRequest is not null || EpisodeComments.ItemsSource is not null)
                throw new InvalidOperationException("本集简介面板关闭后仍有请求或数据");
            AppLog.Info($"本集简介面板右距 {infoRight:F1}，已验证面板互斥及关闭");
            session.SetVolume(35);
            await Task.Delay(150);
            _exerciseVolume = session.CurrentVolume;
            session.ToggleMute();
            await Task.Delay(150);
            _exerciseMuted = session.CurrentMuted;
            session.ToggleMute();
            await Task.Delay(100);
            _exerciseUnmuted = !session.CurrentMuted;
            session.SetSpeed(1.25);
            await Task.Delay(150);
            _exerciseSpeed = session.CurrentSpeed;
            await ExerciseRightArrowAsync(session);
            session.SetSpeed(1.0);
            await Task.Delay(100);

            var subPath = Path.Combine(AppPaths.TempDir, "smoke-sub.srt");
            await Task.Run(() =>
            {
                Directory.CreateDirectory(AppPaths.TempDir);
                File.WriteAllText(subPath, "1\n00:00:00,000 --> 00:00:04,000\nUnU-Player smoke subtitle\n", new UTF8Encoding(false));
            });
            session.AddSubtitleFile(subPath, "UnU-Player smoke", "chi", select: true);
            await Task.Delay(350);
            _exerciseSubtitleTracks = session.CurrentTracks.Count(t => t.Type == "sub");
            var subTrack = session.CurrentTracks.FirstOrDefault(t => t.Type == "sub");
            if (subTrack is not null)
            {
                session.SelectSubtitleTrack(subTrack.Id);
                await Task.Delay(200);
                _exerciseSubtitleSelected = session.CurrentTracks.Any(t => t.Type == "sub" && t.IsSelected);
                session.SelectSubtitleTrack(null);
                await Task.Delay(150);
            }

            session.SeekAbsolute(1.5);
            var seekDeadline = Environment.TickCount64 + 1500;
            while (Environment.TickCount64 < seekDeadline && Math.Abs(_lastPosition - 1.5) > 1.5)
            {
                await Task.Delay(80);
            }
            _exerciseSeekPosition = _lastPosition;

            var shotDir = Path.Combine(AppPaths.DataRoot, "screenshots");
            var shotPath = Path.Combine(shotDir, "smoke-shot.png");
            await Task.Run(() =>
            {
                Directory.CreateDirectory(shotDir);
                if (File.Exists(shotPath)) File.Delete(shotPath);
            });
            session.Screenshot(shotPath);
            var shotDeadline = Environment.TickCount64 + 1000;
            while (Environment.TickCount64 < shotDeadline)
            {
                if (await Task.Run(() => File.Exists(shotPath))) break;
                await Task.Delay(80);
            }
            _exerciseScreenshotExists = await Task.Run(() => File.Exists(shotPath));

            var basePos = Math.Max(0, _lastPosition);
            var danmakuEntries = new List<DanmakuEntry>
            {
                new(basePos + 0.05, DanmakuMode.Scroll, 0xFFFFFF, "UnU-Player 弹幕渲染测试", DanmakuSource.Dandanplay),
                new(basePos + 0.1, DanmakuMode.Top, 0xFFD166, "顶部弹幕", DanmakuSource.Dandanplay),
                new(basePos + 0.15, DanmakuMode.Bottom, 0x8ECAE6, "底部弹幕", DanmakuSource.Dandanplay),
            };
            var dense = AppPaths.Options.SmokeDense;
            for (var i = 0; i < (dense ? 720 : 48); i++)
                danmakuEntries.Add(new(basePos + 0.2 + i * (dense ? 0.005 : 0.075), DanmakuMode.Scroll,
                    0xE3EEFF, $"弹幕流畅度采样 {i + 1}", DanmakuSource.Dandanplay));
            session.SetDanmaku(danmakuEntries, new DanmakuRenderConfig());
            // 排除图集初始化和首条弹幕出现前的空白时间。
            await Task.Delay(500);
            var overlayBefore = session.DanmakuOverlayFrames;
            var overlayDrops = session.DroppedFrames;
            var overlayStart = Stopwatch.GetTimestamp();
            await Task.Delay(3000);
            _overlaySampleMs = (long)Stopwatch.GetElapsedTime(overlayStart).TotalMilliseconds;
            _exerciseDanmakuFrames = session.DanmakuOverlayFrames - overlayBefore;
            AppLog.Info($"弹幕采样结束，输入条数 {danmakuEntries.Count}，视频新增掉帧 {session.DroppedFrames - overlayDrops}");
            session.ClearDanmaku();
            await Task.Delay(300);
            session.SetPresentationVisible(false);
            try
            {
                await Task.Delay(150);
                var before = session.PresentCount;
                var position = _lastPosition;
                var drops = session.DroppedFrames;
                await Task.Delay(700);
                _hiddenPresentDelta = session.PresentCount - before;
                _hiddenPositionDelta = _lastPosition - position;
                _hiddenDropDelta = session.DroppedFrames - drops;
                if (AppPaths.Options.Files.Count == 0)
                {
                    // 只用内置图案模拟后台换集。在门控超时前应已呈现首帧并恢复媒体时钟。
                    before = session.PresentCount;
                    LoadTestPattern();
                    await Task.Delay(1000);
                    _hiddenRestartPosition = _lastPosition;
                    _hiddenRestartPresents = session.PresentCount - before;
                }
            }
            finally { session.SetPresentationVisible(true); }
            await Task.Delay(350);
            session.SetPaused(true);
            await Task.Delay(400);
            var pausedBefore = session.DanmakuOverlayFrames;
            // 单行物理宽度超过 2048 像素，必须仍能重绘，不能因图集单页宽度而整条丢失。
            session.SetDanmaku([new DanmakuEntry(Math.Max(0, _lastPosition - 0.25), DanmakuMode.Top,
                0xFFFFFF, "暂停重绘" + new string('宽', 68), DanmakuSource.Dandanplay)],
                new DanmakuRenderConfig(FontSize: 32f));
            await Task.Delay(400);
            _pausedOverlayFrames = session.DanmakuOverlayFrames - pausedBefore;
            session.ClearDanmaku();
            AppLog.Info($"smoke 弹幕叠层验证: overlayFrames={_exerciseDanmakuFrames}");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"smoke 交互验证异常: {ex.Message}");
        }
    }

    private static string Escape(string value)
    {
        var builder = new StringBuilder(value.Length + 8);
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '\\': builder.Append("\\\\"); break;
                case '"': builder.Append("\\\""); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                default:
                    if (ch < 0x20) builder.Append($"\\u{(int)ch:x4}");
                    else builder.Append(ch);
                    break;
            }
        }
        return builder.ToString();
    }

    private void PlayerWindow_AppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        _windowPlacement?.CaptureNow();
    }

    private void PlayerWindow_Closed(object sender, WindowEventArgs args)
    {
        CancelRightArrow();
        Root.KeyUp -= Root_KeyUp;
        Root.LostFocus -= Root_LostFocus;
        _closed = true;
        CloseEpisodeInfo();
        StopTechnicalInfoSampling();
        PlaybackOptions.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, _optionsVisibilityToken);
        StopControls();
        _appWindow.Changed -= PresentationChanged;
        _appWindow.Closing -= PlayerWindow_AppWindowClosing;
        _taskbarProgress?.Dispose();
        _systemMediaControls.Dispose();
        SettingsStore.SettingsChanged -= OnSettingsStoreChanged;
        SettingsStore.SubtitleStyleChanged -= OnSubtitleStyleChanged;
        Activated -= PlayerWindow_Activated;
        _windowPlacement?.Dispose();
        _windowPlacement = null;
        if (!App.Instance.IsExiting) _ = SettingsStore.SaveNowAsync();
        App.Instance.CancelPendingRecentWebDavOpen();
        if (!_suppressSaveOnClose) SaveHistory();
        StopMediaServerReporting(failed: false);
        var stopTasks = TakePendingMediaServerStopTasks();
        CancelDanmakuLoading();
        var session = _session;
        _session = null;
        session?.Dispose();
        var cleanupTask = BuildCloseCleanup(session?.CleanupCompletion);
        _closeCleanupTask = cleanupTask;
        App.Instance.OnPlayerClosed(this, cleanupTask, stopTasks);
    }
}
