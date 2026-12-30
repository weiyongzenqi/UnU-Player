using System.Diagnostics;
using System.IO;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using UnUPlayer.App.Data;
using UnUPlayer.App.Media;
using UnUPlayer.App.MediaServer;
using UnUPlayer.App.Network;
using UnUPlayer.App.Services;
using UnUPlayer.App.Smb;
using UnUPlayer.App.WebDav;

namespace UnUPlayer.App;

public partial class App : Application
{
    public static App Instance => (App)Application.Current;
    public static SingleInstanceManager? PrimaryInstance { get; set; }

    public bool IsExiting { get; private set; }

    private const int MaxTrackedMediaServerStops = 64;
    private readonly DispatcherQueue _dispatcher;
    private readonly List<Task> _trackedPlayerCleanups = [];
    private readonly List<Task> _trackedMediaServerStops = [];
    private MainWindow? _mainWindow;
    private PlayerWindow? _playerWindow;
    private bool _startupActionsPending;
    private string? _pendingActivationFile;

    public App()
    {
        InitializeComponent();
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        if (AppPaths.Options.SmokePackage)
        {
            UnhandledException += (_, e) =>
            {
                AppLog.Error($"包验证界面异常，{e.Message}", e.Exception);
                Environment.ExitCode = 1;
                e.Handled = true;
                ExitApplication();
            };
        }
    }

    private static void LoadStartupData()
    {
        if (!AppPaths.ValidatePackageSmoke(out var error)) throw new InvalidOperationException(error);
        AppPaths.EnsureCreated();
        if (AppPaths.Options.SmokePackage &&
            ((File.GetAttributes(AppPaths.DataRoot) & FileAttributes.ReparsePoint) != 0 ||
             Directory.EnumerateFileSystemEntries(AppPaths.DataRoot).Any()))
            throw new InvalidOperationException("包验证目录在初始化期间发生变化。");
        SourcesStore.Configure(AppPaths.DataRoot);
        AppLog.Initialize();
        SettingsStore.Load();
        AppLog.ApplySettings(SettingsStore.Current.General.EnableLogs, SettingsStore.Current.General.LogLevel);
        var gatewayState = GatewayConnectionService.ApplyFromSettings(SettingsStore.Current.Gateway);
        if (gatewayState.ErrorMessage is not null)
        {
            AppLog.Warn($"网关连接配置未生效: {gatewayState.ErrorMessage}");
        }
        PlaybackHistoryStore.Load();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        // 提前退出（包括初始化失败和人工关闭窗口）不得误报通过。
        if (AppPaths.Options.SmokePackage) Environment.ExitCode = 1;
        // 首窗、单实例唤起和播放都必须看到同一份启动快照，文件读取和凭据解密不占用 UI 线程。
        try
        {
            await Task.Run(LoadStartupData);
        }
        catch (Exception ex)
        {
            if (AppPaths.Options.SmokePackage && !AppLog.IsEnabled)
                Trace.TraceError($"包验证启动失败（{ex.GetType().Name}）");
            AppLog.Error($"初始化应用数据失败: {ex.GetType().Name}");
            await AppLog.ShutdownAsync();
            Exit();
            return;
        }
        if (IsExiting) return;
        _ = Task.Run(() =>
        {
            try
            {
                var removed = MediaServerExternalSubtitleLoader.CleanupStaleFiles(
                    AppPaths.SubtitleTempDir,
                    DateTime.UtcNow.AddDays(-1));
                if (removed > 0) AppLog.Info($"已清理陈旧字幕临时文件: {removed}");
            }
            catch (Exception ex)
            {
                AppLog.Warn($"清理陈旧字幕临时文件失败: {ex.Message}");
            }
            try
            {
                var removedImages = MediaServerImageCache.CleanupAtStartup(
                    AppPaths.CacheDir,
                    DateTime.UtcNow.AddHours(-1));
                if (removedImages > 0) AppLog.Info($"已清理媒体服务器图片缓存文件: {removedImages}");
            }
            catch (Exception ex)
            {
                AppLog.Warn($"清理媒体服务器图片缓存失败: {ex.Message}");
            }
        });
        AppLog.Info($"应用启动: dataRoot={AppPaths.DataRoot}, log={AppLog.IsEnabled}, args={string.Join(' ', Environment.GetCommandLineArgs().Skip(1))}");

        try
        {
            var launch = AppPaths.Options;
            _mainWindow = new MainWindow(launch.SmokePackage ||
                launch.ShouldDeferShell(SettingsStore.Current.DisclaimerAccepted));
        }
        catch (Exception ex)
        {
            AppLog.Error("主窗口创建失败", ex);
            throw;
        }
        if (!_mainWindow.ShellDeferred) _mainWindow.Activate();
        if (AppPaths.Options.SmokePackage)
        {
            try
            {
                _mainWindow.ShowFromBackground();
                await _mainWindow.ExercisePackageAsync();
                if (!IsExiting)
                {
                    AppLog.Info("离线包验证完成");
                    Environment.ExitCode = 0;
                }
            }
            catch (Exception ex) { AppLog.Error("离线包验证失败", ex); }
            finally { ExitApplication(); }
            return;
        }
        if (AppPaths.Options.DiagnosticScheduleEnabled)
        {
            try { await _mainWindow.MeasureScheduleAsync(); }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                AppLog.Error("时间表加载测量未通过", ex);
            }
            finally { ExitApplication(); }
            return;
        }
        if (AppPaths.Options.Smoke && AppPaths.Options.SmokeLibrary)
        {
            try
            {
                await _mainWindow.ExerciseLibraryAsync();
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                AppLog.Error("番剧库虚拟化验证失败", ex);
            }
            finally { ExitApplication(); }
            return;
        }
        PrimaryInstance?.StartServer(OnActivationReceived);

        if (SettingsStore.Current.DisclaimerAccepted || AppPaths.Options.Smoke)
        {
            RunStartupActions();
        }
        else
        {
            _startupActionsPending = true;
        }
    }

    /// <summary>首次免责声明同意后继续执行启动参数中的打开文件/冒烟/最小化动作。</summary>
    public void OnDisclaimerAccepted()
    {
        var pending = _pendingActivationFile;
        _pendingActivationFile = null;
        if (_startupActionsPending)
        {
            _startupActionsPending = false;
            RunStartupActions(pending is { Length: > 0 } ? pending : null);
            return;
        }
        if (pending is { Length: > 0 })
        {
            OpenPlayer(pending);
        }
    }

    private void RunStartupActions(string? fileOverride = null)
    {
        if (fileOverride is { Length: > 0 })
        {
            OpenPlayer(fileOverride);
        }
        else if (AppPaths.Options.Files.Count > 0)
        {
            OpenPlayer(AppPaths.Options.Files[0]);
        }
        else if (AppPaths.Options.Smoke)
        {
            OpenPlayer(null);
        }
        if (AppPaths.Options.Minimized)
        {
            _mainWindow?.HideToTray();
        }
    }

    private void OnActivationReceived(string[] args)
    {
        // 已经显示过的主窗口可立即唤起。直接播放期间，等路径解析完成再决定是否需要加载主界面。
        _dispatcher.TryEnqueue(() =>
        {
            if (IsExiting) return;
            if (_mainWindow is { ShellDeferred: false } window) window.ShowFromBackground();
        });
        _ = Task.Run(() =>
        {
            if (IsExiting) return;
            var start = Environment.TickCount64;
            string? file = null;
            foreach (var arg in args)
            {
                if (!arg.StartsWith("--", StringComparison.Ordinal) && File.Exists(arg))
                {
                    file = arg;
                    break;
                }
            }
            _dispatcher.TryEnqueue(() =>
            {
                if (IsExiting) return;
                if (file is not null && !SettingsStore.Current.DisclaimerAccepted && !AppPaths.Options.Smoke)
                {
                    // 首次免责声明未同意前不打开播放器，待同意后继续处理该文件。
                    _pendingActivationFile = file;
                    _mainWindow?.ShowFromBackground();
                    AppLog.Info($"免责声明未同意，暂缓打开外部文件（{Environment.TickCount64 - start} ms）");
                    return;
                }
                if (file is not null)
                {
                    OpenPlayer(file);
                }
                else if (_mainWindow is { ShellDeferred: true } window)
                {
                    window.ShowFromBackground();
                }
                AppLog.Info($"处理外部唤起（{Environment.TickCount64 - start} ms，file={file ?? "无"}）");
            });
        });
    }

    public void OpenPlayer(string? file)
    {
        CancelPendingRecentWebDavOpen();
        OpenPlayerWindow(file, null);
    }

    public void OpenPlayable(PlayableMedia playable)
    {
        ArgumentNullException.ThrowIfNull(playable);
        CancelPendingRecentWebDavOpen();
        OpenPlayerWindow(null, playable);
    }

    public void CancelPendingRecentWebDavOpen() => _mainWindow?.CancelPendingRecentWebDavOpen();

    private void OpenPlayerWindow(string? file, PlayableMedia? playable)
    {
        if (IsExiting) return;
        var start = Environment.TickCount64;
        if (_playerWindow is null)
        {
            _playerWindow = new PlayerWindow(file, playable);
            _playerWindow.Activate();
            AppLog.Info($"创建播放器窗口（{Environment.TickCount64 - start} ms）");
        }
        else
        {
            _playerWindow.Activate();
            if (playable is not null)
            {
                _playerWindow.LoadPlayableFromOutside(playable);
            }
            else if (!string.IsNullOrEmpty(file))
            {
                _playerWindow.LoadFileFromOutside(file);
            }
            else
            {
                _playerWindow.LoadTestPatternFromOutside();
            }
            AppLog.Info($"复用播放器窗口（{Environment.TickCount64 - start} ms）");
        }
    }

    public void NotifyThemeChanged()
    {
        _dispatcher.TryEnqueue(() => _playerWindow?.ApplyThemeFromSettings());
    }

    public void OnPlayerClosed(
        PlayerWindow window,
        Task? sessionCleanup = null,
        IReadOnlyList<Task>? mediaServerStops = null)
    {
        if (ReferenceEquals(_playerWindow, window))
        {
            _playerWindow = null;
        }
        if (sessionCleanup is not null && !IsExiting)
        {
            _trackedPlayerCleanups.RemoveAll(task => task.IsCompleted);
            if (!sessionCleanup.IsCompleted)
            {
                _trackedPlayerCleanups.Add(sessionCleanup);
            }
        }
        if (mediaServerStops is not null)
        {
            TrackMediaServerStops(mediaServerStops);
        }
        AppLog.Info("播放器窗口已关闭");
        if (!IsExiting && _playerWindow is null && !AppPaths.Options.Minimized && !AppPaths.Options.Smoke &&
            _mainWindow is { ShellDeferred: true } shell)
        {
            shell.ShowFromBackground();
        }
        _mainWindow?.RefreshRecentIfVisible();
        if (_mainWindow is null && !IsExiting)
        {
            ExitApplication();
        }
    }

    private void TrackMediaServerStops(IEnumerable<Task> tasks)
    {
        _trackedMediaServerStops.RemoveAll(task => task.IsCompleted);
        foreach (var task in tasks)
        {
            if (task.IsCompleted || _trackedMediaServerStops.Contains(task)) continue;
            if (_trackedMediaServerStops.Count >= MaxTrackedMediaServerStops)
            {
                _trackedMediaServerStops.RemoveAt(0);
                AppLog.Warn($"媒体服务器停止上报任务积压，退出等待跟踪上限为 {MaxTrackedMediaServerStops}");
            }
            _trackedMediaServerStops.Add(task);
        }
    }

    public async void ExitApplication()
    {
        if (IsExiting) return;
        IsExiting = true;
        AppLog.Info("应用退出");
        var player = _playerWindow;
        _playerWindow = null;
        Task playerCleanup = Task.CompletedTask;
        Task thumbnailCleanup = Task.CompletedTask;
        // 先记录最终进度并关闭播放器（抑制 Closed 重复保存），再在 UI 线程抓取设置/历史快照，
        // 后台线程只负责序列化与原子写盘；保存期间隐藏主窗口避免继续交互产生新状态。
        try
        {
            _mainWindow?.BeginExit();
            thumbnailCleanup = _mainWindow?.StopEpisodeThumbnailGenerationForExitAsync() ?? Task.CompletedTask;
            player?.FlushHistoryForExit();
            if (player is not null)
            {
                playerCleanup = player.CloseForExit();
                // Close 异常时 Closed 可能未触发，兜底收集尚未完成的停止上报任务。
                TrackMediaServerStops(player.TakePendingMediaServerStopTasks());
            }
            _mainWindow?.HideToTray();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"退出前关闭播放器/隐藏主窗口失败: {ex.Message}");
        }
        try
        {
            await Task.WhenAll(SettingsStore.SaveNowAsync(), PlaybackHistoryStore.SaveNowAsync());
        }
        catch (Exception ex)
        {
            AppLog.Warn($"退出保存失败: {ex.Message}");
        }
        // 等待当前播放器与先前已关闭播放器的后台清理日志归集（有界，不阻塞 UI 线程）。
        try
        {
            const int playerCleanupWaitMs = 8000;
            var cleanupTasks = new List<Task>();
            foreach (var tracked in _trackedPlayerCleanups)
            {
                if (!tracked.IsCompleted) cleanupTasks.Add(tracked);
            }
            cleanupTasks.Add(playerCleanup);
            if (!thumbnailCleanup.IsCompleted) cleanupTasks.Add(thumbnailCleanup);
            if (_mainWindow?.LibraryScanCompletion is { IsCompleted: false } scan) cleanupTasks.Add(scan);
            _trackedPlayerCleanups.Clear();
            var allCleanup = Task.WhenAll(cleanupTasks);
            if (!allCleanup.IsCompleted)
            {
                var completed = await Task.WhenAny(allCleanup, Task.Delay(playerCleanupWaitMs));
                if (!ReferenceEquals(completed, allCleanup))
                {
                    AppLog.Warn($"播放器、扫描或集照后台清理未在 {playerCleanupWaitMs} ms 内完成，继续退出");
                }
            }
            if (allCleanup.IsFaulted)
            {
                AppLog.Warn($"播放器或集照后台清理失败: {allCleanup.Exception?.GetBaseException().Message}");
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"等待播放器或集照后台清理异常: {ex.Message}");
        }
        // 在关闭共享媒体服务器传输前有界等待停止上报，尽量让服务器收到 Stopped 而非被截断。
        try
        {
            const int mediaServerStopWaitMs = 3000;
            _trackedMediaServerStops.RemoveAll(task => task.IsCompleted);
            var stopTasks = _trackedMediaServerStops.ToArray();
            _trackedMediaServerStops.Clear();
            if (stopTasks.Length > 0)
            {
                var allStops = Task.WhenAll(stopTasks);
                if (!allStops.IsCompleted)
                {
                    var completed = await Task.WhenAny(allStops, Task.Delay(mediaServerStopWaitMs));
                    if (!ReferenceEquals(completed, allStops))
                    {
                        AppLog.Warn($"媒体服务器停止上报未在 {mediaServerStopWaitMs} ms 内完成，继续退出");
                    }
                }
                if (allStops.IsFaulted)
                {
                    AppLog.Warn($"媒体服务器停止上报失败: {allStops.Exception?.GetBaseException().Message}");
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"等待媒体服务器停止上报异常: {ex.Message}");
        }
        // 退出阶段取消本进程建立的 SMB 临时连接（有界等待，失败不影响退出）。
        try
        {
            var smbShutdown = SmbConnectionManager.ShutdownAsync();
            if (!smbShutdown.IsCompleted)
            {
                var completed = await Task.WhenAny(smbShutdown, Task.Delay(1500));
                if (!ReferenceEquals(completed, smbShutdown))
                {
                    AppLog.Warn("取消 SMB 临时连接未在 1500 ms 内完成，继续退出");
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"取消 SMB 临时连接异常: {ex.Message}");
        }
        // 退出阶段的窗口/托盘/单实例清理与错误日志必须在日志收尾之前完成。
        try
        {
            PrimaryInstance?.Dispose();
            PrimaryInstance = null;
            _mainWindow?.DisposeTray();
            _mainWindow?.Close();
            _mainWindow = null;
            WebDavHttpTransport.ShutdownShared();
            MediaServerHttpTransport.ShutdownShared();
        }
        catch (Exception ex)
        {
            AppLog.Error("退出清理窗口失败", ex);
        }
        try
        {
            await AppLog.ShutdownAsync();
        }
        catch (Exception ex)
        {
            // 日志通道已关闭，此处无法再持久化；仅保留调试器可见输出。
            Debug.WriteLine($"日志收尾失败: {ex.Message}");
        }
        try
        {
            Application.Current.Exit();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"退出应用失败: {ex}");
        }
    }
}
