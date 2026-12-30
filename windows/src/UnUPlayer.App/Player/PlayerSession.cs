using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Microsoft.UI.Dispatching;
using SharpGen.Runtime;
using Microsoft.UI.Xaml.Controls;
using UnUPlayer.App.Danmaku;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using WinRT;

namespace UnUPlayer.App.Player;

/// <summary>
/// libmpv 直接渲染到 D3D11 交换链，弹幕合成或隐藏保帧时按需保留独立视频纹理。
/// 事件线程负责 mpv 核心初始化、命令与事件，等待渲染上下文释放后再销毁核心。
/// </summary>
public sealed partial class PlayerSession : IDisposable
{
    private readonly SwapChainPanel _panel;
    private readonly DispatcherQueue _ui;
    private readonly PlayerStartup _startup = new();
    private readonly SwapChainUiBinding _binding;
    private readonly TaskCompletionSource _cleanupTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly AutoResetEvent _eventWake = new(false);
    private readonly AutoResetEvent _renderWake = new(false);
    private readonly ManualResetEvent _stopEvent = new(false);
    private readonly ManualResetEvent _renderContextFreed = new(false);
    private readonly ManualResetEventSlim _renderThreadDone = new(false);
    private readonly ManualResetEventSlim _eventThreadDone = new(false);
    private readonly ConcurrentQueue<Action<IntPtr>> _commands = new();
    private readonly MpvNative.MpvWakeupFn _wakeupCallback;
    private readonly MpvNative.MpvRenderUpdateFn _renderUpdateCallback;
    private readonly Thread _eventThread;
    private readonly Thread _renderThread;

    private IntPtr _mpv;
    private IntPtr _renderContext;
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGISwapChain1? _swapChain;
    private SwapChainFlags _swapChainFlags;
    private WaitHandle[]? _compositionWait;
    private ID3D11Texture2D? _backBuffer;
    private VideoPanelLayout _targetLayout = new(1280, 720, 1f);
    private VideoPanelLayout? _transformedLayout;
    private float _appliedCompositionScale = 1f;
    private int _appliedWidth;
    private int _appliedHeight;
    private int _disposed;
    private bool _attached;
    private long _presentCount;
    private string _activeRenderer = "gpu-next";
    private int _lastDropCount;
    private readonly PlaybackProgressState _progress = new();
    private bool _reduceLocalReadAhead;
    private string _hwdecCurrent = string.Empty;
    private string _videoCodec = string.Empty;
    private long _initializeTicks;
    private long _loadRequestTicks;
    private long _firstUpdateFrameMs = -1;
    private long _firstPresentMs = -1;
    private long _firstPresentAfterLoadMs = -1;
    private int _dropsAtFirstPresent = -1;
    private int _slowRenderLogCount;
    private RenderLoopMeter? _renderMeter;
    private int _renderErrorReported;
    private long _loadGeneration;
    private long _pendingLoadGeneration;
    private long _awaitingEntryGeneration;
    private long _lastStartFileGeneration;
    private long _activeEntryId;
    private PlayerHttpOptions? _lastAppliedHttpOptions;
    private readonly Dictionary<long, long> _entryGenerations = new();
    private readonly PauseGate _pauseGate = new();
    private string _firstFrameStats = string.Empty;
    private uint _eventThreadNativeId;
    private uint _renderThreadNativeId;

    // 弹幕层：UI/事件线程只更新不可变快照与时间锚点，渲染线程独占引擎/图集/D3D 资源。
    private readonly object _danmakuLock = new();
    private DanmakuPending? _pendingDanmaku;
    private DanmakuRenderConfig? _pendingDanmakuConfigOnly;
    private bool _danmakuPending;
    private bool _presentedOverlay;
    private DanmakuRenderConfig _danmakuConfig = new();
    private DanmakuRenderEngine? _danmakuEngine;
    private DanmakuOverlayRenderer? _danmakuOverlay;
    private Func<DanmakuEntry, float>? _measureDanmaku;
    private Func<DanmakuEntry, bool>? _isDanmakuCached;
    private float _danmakuFontPx;
    private float _danmakuStrokePx;
    private ID3D11Texture2D? _videoTexture;
    private ID3D11RenderTargetView? _backBufferRtv;
    private VideoFrameSource _frameSource;
    private bool _canReadPrevious;
    private int _presentationVisible = 1;
    private long _directVideoFrames;
    private long _compositedVideoFrames;
    private long _videoCopyCount;
    private string? _mpvDefaultSubtitleFont;
    private bool _subtitleFontApplied;
    private string _mpvDefaultSubtitleFontsDir = string.Empty;
    private bool _subtitleFontsDirApplied;
    private SubtitleStyleSnapshot? _lastAppliedSubtitleStyle;
    private long _lastDanmakuFrameTicks;
    private long _danmakuPosBits;
    private long _danmakuPosTicks;
    private long _danmakuDurationBits;
    private long _danmakuSpeedBits = BitConverter.DoubleToInt64Bits(1.0);
    private int _danmakuPaused = 1;
    private int _danmakuCachePaused;
    private int _danmakuSeeking;
    private int _danmakuCoreIdle;
    private int _danmakuEnded;
    private int _danmakuOverlayFailed;
    private int _videoTextureResetPending;
    private bool _danmakuEnginePaused = true;
    private int _danmakuRenderWaitMs = Timeout.Infinite;
    private long _danmakuOverlayFrames;

    public Task ReadyTask => _startup.ReadyTask;
    internal bool IsStopping => _startup.IsStopping;
    /// <summary>Dispose 触发的后台清理完成信号，供退出流程有界等待日志归集。</summary>
    public Task CleanupCompletion => _cleanupTcs.Task;
    public string ActiveRenderer => _activeRenderer;
    public long PresentCount => Interlocked.Read(ref _presentCount);
    public long DirectVideoFrames => Interlocked.Read(ref _directVideoFrames);
    public long CompositedVideoFrames => Interlocked.Read(ref _compositedVideoFrames);
    public long VideoCopyCount => Interlocked.Read(ref _videoCopyCount);
    public long LoadGeneration => Interlocked.Read(ref _loadGeneration);
    public long FirstPresentMs => Interlocked.Read(ref _firstPresentMs);
    public long FirstPresentAfterLoadMs => Interlocked.Read(ref _firstPresentAfterLoadMs);
    public long FirstUpdateFrameMs => Interlocked.Read(ref _firstUpdateFrameMs);
    public int DropsAtFirstPresent => Volatile.Read(ref _dropsAtFirstPresent);
    public string FirstFrameStats => Volatile.Read(ref _firstFrameStats) ?? string.Empty;
    public string CurrentHwdec => _hwdecCurrent;
    public string CurrentCodec => _videoCodec;
    public bool UserPaused => _pauseGate.UserPaused;
    public int DroppedFrames => Volatile.Read(ref _lastDropCount);
    public uint EventThreadNativeId => _eventThreadNativeId;
    public uint RenderThreadNativeId => _renderThreadNativeId;
    public string LastError { get; private set; } = string.Empty;

    public event Action<string, long>? StatusChanged;
    public event Action<string, long, PlayerErrorKind>? ErrorOccurred;
    public event Action<string, long>? FileEnded;
    public event Action<long>? FileLoaded;
    public event Action<bool, long>? PauseChanged;
    public event Action<double, double, long>? TimeChanged;

    public PlayerSession(SwapChainPanel panel)
    {
        _panel = panel;
        _ui = panel.DispatcherQueue;
        _binding = new SwapChainUiBinding(
            action => _ui.TryEnqueue(() => action()),
            pointer =>
            {
                if (SetSwapChainInterop(_panel, pointer, out var error) < 0)
                    throw new InvalidOperationException($"切换 SwapChainPanel 交换链失败: {error}");
            },
            pointer => Marshal.AddRef(pointer),
            pointer => Marshal.Release(pointer),
            ex => AppLog.Warn($"恢复交换链挂载失败: {ex.Message}"));
        _wakeupCallback = OnMpvWakeup;
        _renderUpdateCallback = OnMpvRenderUpdate;

        _eventThread = new Thread(EventThreadMain)
        {
            IsBackground = true,
            Name = "UnU.Player.Events",
        };
        _renderThread = new Thread(RenderThreadMain)
        {
            IsBackground = true,
            Name = "UnU.Player.Render",
        };
    }

    public void Initialize()
    {
        try
        {
            _startup.StartThreads(() =>
            {
                _initializeTicks = Environment.TickCount64;
                Volatile.Write(ref _targetLayout, MeasurePanel());
                _eventThread.Start();
            }, _renderThread.Start);
        }
        catch (Exception ex)
        {
            Fail($"启动播放线程失败: {ex.Message}");
        }
    }

    public void SetPresentationVisible(bool visible)
    {
        var value = visible ? 1 : 0;
        if (Interlocked.Exchange(ref _presentationVisible, value) != value) SignalRender();
    }

    public void UpdatePanelSize()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var previous = Volatile.Read(ref _targetLayout);
        var layout = MeasurePanel() with { RequestedAtMs = previous.RequestedAtMs };
        if (layout == previous) return;
        Volatile.Write(ref _targetLayout, layout with { RequestedAtMs = Environment.TickCount64 });
        try { _renderWake.Set(); } catch (ObjectDisposedException) { }
    }

    private VideoPanelLayout MeasurePanel()
    {
        var scale = (float)_panel.CompositionScaleX;
        if (!float.IsFinite(scale) || scale <= 0) scale = 1f;
        var w = (int)Math.Round(_panel.ActualWidth * _panel.CompositionScaleX);
        var h = (int)Math.Round(_panel.ActualHeight * _panel.CompositionScaleY);
        if (w < 2) w = 1280;
        if (h < 2) h = 720;
        var reduction = Math.Min(1d, Math.Min(7680d / w, 4320d / h));
        return new(Math.Max(16, (int)Math.Round(w * reduction)), Math.Max(16, (int)Math.Round(h * reduction)), scale)
        {
            PanelWidth = w,
            PanelHeight = h,
        };
    }

    public long LoadFile(string path) =>
        RequestLoad(path, 0, testPattern: false, BuildDefaultHttpOptions());

    public long LoadPlayable(PlayableMedia playable, double startSeconds)
    {
        ArgumentNullException.ThrowIfNull(playable);
        var allowTlsInsecure = SettingsStore.Current.Network.AllowTlsInsecure;
        var options = IsHttpUrl(playable.Url)
            ? PlayerHttpOptions.Build(playable.Headers, playable.FollowRedirects, allowTlsInsecure)
            : PlayerHttpOptions.BuildDefault(allowTlsInsecure);
        return RequestLoad(playable.Url, startSeconds, testPattern: false, options, playable.PreferredSubtitleStreamIndex,
            localFile: playable.SourceKind == MediaSourceKind.Local);
    }

    public long LoadTestPattern()
    {
        const string pattern = "av://lavfi:testsrc2=size=1280x720:rate=30:duration=3600";
        return RequestLoad(pattern, 0, testPattern: true, BuildDefaultHttpOptions());
    }

    /// <summary>设置当前文件的弹幕条目与显示配置；可在任意线程调用，快照在渲染线程应用。</summary>
    public void SetDanmaku(IReadOnlyList<DanmakuEntry> entries, DanmakuRenderConfig config)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(config);
        var copy = entries.ToArray();
        lock (_danmakuLock)
        {
            _danmakuConfig = config;
            _pendingDanmakuConfigOnly = null;
            _pendingDanmaku = new DanmakuPending(copy, config);
            _danmakuPending = true;
        }
        SignalRender();
    }

    /// <summary>
    /// 仅更新弹幕显示配置，不重新加载条目；透明度调整保留当前活跃项，
    /// 同屏上限与布局类字段按当前播放位置重建活跃项；暂停态在视口就绪后触发一次事件驱动重绘。
    /// </summary>
    public void UpdateDanmakuConfig(DanmakuRenderConfig config)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        ArgumentNullException.ThrowIfNull(config);
        lock (_danmakuLock)
        {
            _danmakuConfig = config;
            if (_pendingDanmaku is not null)
            {
                _pendingDanmaku = _pendingDanmaku with { Config = config };
            }
            else
            {
                _pendingDanmakuConfigOnly = config;
            }
            _danmakuPending = true;
        }
        SignalRender();
    }

    /// <summary>清空当前弹幕（保留显示配置），用于切换媒体或关闭弹幕源。</summary>
    public void ClearDanmaku()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        lock (_danmakuLock)
        {
            _pendingDanmakuConfigOnly = null;
            _pendingDanmaku = new DanmakuPending(Array.Empty<DanmakuEntry>(), _danmakuConfig);
            _danmakuPending = true;
        }
        SignalRender();
    }

    public long DanmakuOverlayFrames => Interlocked.Read(ref _danmakuOverlayFrames);

    private static PlayerHttpOptions BuildDefaultHttpOptions() =>
        PlayerHttpOptions.BuildDefault(SettingsStore.Current.Network.AllowTlsInsecure);

    /// <summary>返回本次成功入队的加载代次。零表示未接受，窗口必须保留原有媒体状态。</summary>
    private long RequestLoad(
        string path,
        double startSeconds,
        bool testPattern,
        PlayerHttpOptions? httpOptions,
        int? preferredSubtitleStreamIndex = null,
        bool localFile = true)
    {
        long generation = 0;
        var subtitleSettings = SettingsStore.Current.Subtitle;
        var audioTrackPattern = subtitleSettings.DefaultAudioTrackPattern ?? string.Empty;
        var subtitleTrackPattern = subtitleSettings.DefaultSubtitleTrackPattern ?? string.Empty;
        var subtitleStyle = SubtitleStyle.FromSettings(
            subtitleSettings,
            SubtitleFontStore.ResolveMpvDirectory(subtitleSettings));
        var accepted = _startup.TryQueueLoad(() =>
        {
            generation = Interlocked.Increment(ref _loadGeneration);
            Interlocked.Exchange(ref _pendingLoadGeneration, generation);
            Interlocked.Exchange(ref _loadRequestTicks, Environment.TickCount64);
            ResetDanmakuForLoad(startSeconds);
            _commands.Enqueue(ExecuteLoad);
            _eventWake.Set();
        });
        return accepted ? generation : 0;

        void ExecuteLoad(IntPtr mpv)
        {
            // 更新请求已取代本次加载：直接跳过，避免旧 loadfile 产生无谓事件。
            if (generation != Interlocked.Read(ref _loadGeneration)) return;
            Interlocked.Exchange(ref _renderErrorReported, 0);
            _lastStartFileGeneration = 0;
            _progress.Reset(generation, startSeconds);
            // 旧属性回调可能与请求线程的弹幕复位重叠，在事件线程再次对齐时间锚点。
            UpdateDanmakuPosition(_progress.Position);
            Volatile.Write(ref _danmakuDurationBits, 0);
            _lastTrackSignature = string.Empty;
            ResetServerSubtitleTracking();
            _preferredSubtitleStreamIndex = preferredSubtitleStreamIndex;
            _defaultAudioPattern = audioTrackPattern;
            _defaultSubtitlePattern = subtitleTrackPattern;
            Interlocked.Exchange(ref _preferredSubtitleHandledGeneration, 0);
            Interlocked.Exchange(ref _defaultSubtitleHandledGeneration, 0);
            Interlocked.Exchange(ref _defaultAudioHandledGeneration, 0);
            ArmPauseUntilFirstFrame(mpv, generation);
            MpvNative.mpv_set_property_string(mpv, "video-zoom", "0");
            MpvNative.mpv_set_property_string(mpv, "brightness", "0");
            if (httpOptions is not null)
            {
                // 这些选项按文件设置：本地/测试图案也会显式重置认证头与重定向参数，避免残留上一文件状态。
                var optionsApplied = ApplyHttpOptions(mpv, httpOptions);
                if (!optionsApplied)
                {
                    RestoreLastHttpOptions(mpv);
                    if (httpOptions.ContainsCredentials || (!testPattern && IsHttpUrl(path)))
                    {
                        // 携带认证头或播放 HTTP(S) 地址时 fail-closed：停止当前播放并清空，避免旧流/选项状态错乱。
                        ClearPendingLoad(generation);
                        CancelGate(mpv, restorePlaying: false, generation);
                        ResetChaptersForNewLoad();
                        var stopResult = MpvNative.mpv_command_string(mpv, "stop");
                        if (stopResult < 0)
                        {
                            AppLog.Warn($"停止播放失败: {MpvNative.ErrorString(stopResult)}");
                        }
                        const string message = "播放器网络选项设置失败，已停止播放";
                        RaiseError(message, generation);
                        return;
                    }
                }
                else
                {
                    _lastAppliedHttpOptions = httpOptions;
                }
            }
            _lastAppliedSubtitleStyle =
                ApplySubtitleStyleToMpv(mpv, subtitleStyle) ? subtitleStyle : null;
            var startText = startSeconds > 0.5
                ? $" (start={startSeconds.ToString("0.###", CultureInfo.InvariantCulture)}s)"
                : string.Empty;
            if (testPattern)
            {
                AppLog.Info($"mpv 播放测试图案: {path}");
            }
            else
            {
                AppLog.Info($"mpv loadfile: {path}{startText} (gen={generation})");
            }
            int result;
            var option = testPattern ? null : PlaybackOptions.FileOptions(startSeconds,
                localFile && _reduceLocalReadAhead && PlaybackOptions.IsFixedLocalFile(path));
            if (option is not null)
            {
                result = MpvNative.Command(mpv, "loadfile", path, "replace", "-1", option);
            }
            else
            {
                result = MpvNative.Command(mpv, "loadfile", path);
            }
            if (result < 0)
            {
                ClearPendingLoad(generation);
                CancelGate(mpv, restorePlaying: true, generation);
                ResetChaptersForNewLoad();
                var message = testPattern
                    ? $"测试图案加载失败: {MpvNative.ErrorString(result)}"
                    : $"loadfile 失败: {MpvNative.ErrorString(result)}";
                LastError = message;
                RaiseError(message, generation);
                return;
            }
            var entryId = QueryCurrentPlaylistEntryId(mpv);
            if (entryId != 0)
            {
                _entryGenerations[entryId] = generation;
                _activeEntryId = entryId;
                _awaitingEntryGeneration = 0;
                AppLog.Info($"mpv load 代次 {generation} -> playlist_entry_id={entryId}");
            }
            else
            {
                _awaitingEntryGeneration = generation;
                AppLog.Warn($"loadfile 成功但未读取到 playlist entry id (gen={generation})，等待 START_FILE 关联");
            }
            ScheduleGateTimeout(generation);
        }
    }

    /// <summary>热更新内嵌字幕样式属性；由事件线程顺序执行，设置变更后可立即作用于当前播放。</summary>
    public void ApplySubtitleStyle(SubtitleStyleSnapshot style)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        QueueCommand(mpv =>
        {
            // 事件线程内按上次成功应用快照去重；失败不缓存，后续激活或设置保存可重试。
            if (style == _lastAppliedSubtitleStyle) return;
            _lastAppliedSubtitleStyle =
                ApplySubtitleStyleToMpv(mpv, style) ? style : null;
        });
    }

    private bool ApplySubtitleStyleToMpv(IntPtr mpv, SubtitleStyleSnapshot style)
    {
        var customFontSetSucceeded = false;
        var customFontsDirSetSucceeded = false;
        var allSucceeded = true;
        foreach (var property in SubtitleStyle.BuildMpvProperties(style))
        {
            var result = MpvNative.mpv_set_property_string(mpv, property.Key, property.Value);
            if (result < 0)
            {
                allSucceeded = false;
                AppLog.Warn($"设置字幕样式属性失败: {property.Key} ({MpvNative.ErrorString(result)})");
            }
            else if (property.Key == "sub-font")
            {
                customFontSetSucceeded = true;
            }
            else if (property.Key == "sub-fonts-dir")
            {
                customFontsDirSetSucceeded = true;
            }
        }
        var customFont = SubtitleStyle.NormalizeFont(style.Font);
        var customFontsDir = SubtitleStyle.NormalizeFontsDirectory(style.FontsDirectory);
        if (customFontsDir.Length > 0)
        {
            _subtitleFontsDirApplied = SubtitleStyle.NextFontsDirectoryAppliedAfterSet(
                _subtitleFontsDirApplied,
                customFontsDirSetSucceeded);
        }
        else if (SubtitleStyle.ShouldRestoreDefaultFontsDirectory(style.FontsDirectory, _subtitleFontsDirApplied))
        {
            var restoreResult = MpvNative.mpv_set_property_string(
                mpv,
                "sub-fonts-dir",
                _mpvDefaultSubtitleFontsDir);
            if (restoreResult < 0)
            {
                allSucceeded = false;
                AppLog.Warn($"恢复默认字幕字体目录失败: {MpvNative.ErrorString(restoreResult)}");
            }
            _subtitleFontsDirApplied = SubtitleStyle.NextFontsDirectoryAppliedAfterRestore(
                _subtitleFontsDirApplied,
                restoreResult >= 0);
        }
        if (customFont.Length > 0)
        {
            _subtitleFontApplied = SubtitleStyle.NextFontAppliedAfterCustomSet(
                _subtitleFontApplied,
                customFontSetSucceeded);
            return allSucceeded;
        }
        if (!SubtitleStyle.ShouldRestoreDefaultFont(style.Font, _subtitleFontApplied)) return allSucceeded;
        var fallbackFont = string.IsNullOrEmpty(_mpvDefaultSubtitleFont)
            ? SubtitleStyle.FallbackMpvFont
            : _mpvDefaultSubtitleFont;
        var restoreFontResult = MpvNative.mpv_set_property_string(mpv, "sub-font", fallbackFont);
        if (restoreFontResult < 0)
        {
            allSucceeded = false;
            AppLog.Warn($"恢复默认字幕字体失败: {MpvNative.ErrorString(restoreFontResult)}");
        }
        _subtitleFontApplied = SubtitleStyle.NextFontAppliedAfterRestore(
            _subtitleFontApplied,
            restoreFontResult >= 0);
        return allSucceeded;
    }

    /// <summary>读取 mpv playlist 节点中当前/最新条目的 playlist_entry_id；失败返回 0。</summary>
    private long QueryCurrentPlaylistEntryId(IntPtr mpv)
    {
        var playlist = MpvNodeReader.GetProperty(mpv, "playlist");
        if (playlist is not List<object?> items) return 0;
        long lastId = 0;
        foreach (var item in items)
        {
            if (item is not Dictionary<string, object?> map) continue;
            long id = 0;
            if (map.TryGetValue("id", out var idValue))
            {
                try { id = Convert.ToInt64(idValue, CultureInfo.InvariantCulture); } catch { id = 0; }
            }
            if (map.TryGetValue("current", out var currentValue) &&
                currentValue is bool current && current && id != 0)
            {
                return id;
            }
            if (id != 0) lastId = id;
        }
        return lastId;
    }

    /// <summary>
    /// 加载/切换文件时先暂停，等当前加载代次的首帧 Present 后再恢复播放。
    /// 首次渲染需要编译着色器（冷缓存可达数百毫秒），若音频时钟同时前进会被 mpv 判定为滞后并丢帧。
    /// 用显式的用户暂停意图区分门控暂停与真实用户暂停，避免用 mpv pause 属性反推导致状态锁死。
    /// </summary>
    private void ArmPauseUntilFirstFrame(IntPtr mpv, long generation)
    {
        if (!_pauseGate.BeginLoad(generation)) return;
        var result = MpvNative.mpv_set_property_string(mpv, "pause", "yes");
        if (result < 0)
        {
            _pauseGate.ArmFailed();
            AppLog.Warn($"设置首帧前暂停失败: {MpvNative.ErrorString(result)}");
        }
    }

    /// <summary>取消首帧暂停门控；restorePlaying 为真且用户未暂停时恢复播放。</summary>
    private void CancelGate(IntPtr mpv, bool restorePlaying, long? generation = null)
    {
        bool restore;
        if (generation.HasValue)
        {
            if (Interlocked.Read(ref _loadGeneration) != generation.Value) return;
            restore = _pauseGate.CancelForGeneration(generation.Value);
        }
        else
        {
            restore = _pauseGate.Cancel();
        }
        if (restore && restorePlaying)
        {
            MpvNative.mpv_set_property_string(mpv, "pause", "no");
        }
    }

    /// <summary>兜底：无视频帧（音频文件/异常）或长时间没有首帧时释放门控，避免永久暂停。</summary>
    private void ScheduleGateTimeout(long generation)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(2500).ConfigureAwait(false);
            if (Volatile.Read(ref _disposed) != 0) return;
            QueueCommand(mpv =>
            {
                if (Interlocked.Read(ref _loadGeneration) != generation) return;
                if (!_pauseGate.IsActive || _pauseGate.PendingGeneration != generation) return;
                AppLog.Warn($"等待首帧门控超时（load 代次 {generation}），恢复播放");
                ClearPendingLoad(generation);
                _awaitingEntryGeneration = 0;
                if (_pauseGate.CancelForGeneration(generation))
                {
                    MpvNative.mpv_set_property_string(mpv, "pause", "no");
                }
            });
        });
    }

    private void RequestPauseOnEventThread(IntPtr mpv, bool paused)
    {
        var wasGate = _pauseGate.RequestPause(paused);
        if (wasGate && paused)
        {
            // mpv 已被门控置为 pause=yes，保持暂停并把真实用户暂停状态同步给 UI。
            MpvNative.mpv_set_property_string(mpv, "pause", "yes");
            var generation = CurrentEventGeneration();
            RaiseOnUi(() => PauseChanged?.Invoke(true, generation));
            return;
        }
        var result = MpvNative.mpv_set_property_string(mpv, "pause", paused ? "yes" : "no");
        if (result < 0)
        {
            RaiseError($"切换暂停失败: {MpvNative.ErrorString(result)}", kind: PlayerErrorKind.NonFatal);
        }
    }

    public void TogglePause()
    {
        QueueCommand(mpv => RequestPauseOnEventThread(mpv, !_pauseGate.UserPaused));
    }

    public void SetPaused(bool paused)
    {
        QueueCommand(mpv => RequestPauseOnEventThread(mpv, paused));
    }

    public void SeekRelative(double seconds)
    {
        QueueCommand(mpv =>
        {
            var result = MpvNative.Command(mpv, "seek", seconds.ToString("0.###", CultureInfo.InvariantCulture));
            if (result < 0) AppLog.Warn($"seek 失败: {MpvNative.ErrorString(result)}");
        });
    }

    public void Stop()
    {
        var stopGeneration = Interlocked.Read(ref _loadGeneration);
        QueueCommand(mpv =>
        {
            ClearPendingLoad(stopGeneration);
            _awaitingEntryGeneration = 0;
            CancelGate(mpv, restorePlaying: true);
            ResetChaptersForNewLoad();
            MpvNative.mpv_command_string(mpv, "stop");
        });
    }

    /// <summary>仅当挂起加载仍属于指定代次时清除，避免旧事件覆盖新请求的挂起状态。</summary>
    private void ClearPendingLoad(long generation)
    {
        Interlocked.CompareExchange(ref _pendingLoadGeneration, 0, generation);
    }

    private bool HasPendingLoad => Interlocked.Read(ref _pendingLoadGeneration) != 0;

    /// <summary>事件线程上当前事件所属加载代次；新加载挂起中优先归属挂起代次，否则用最近 START_FILE 代次。</summary>
    private long CurrentEventGeneration()
    {
        var pending = Interlocked.Read(ref _pendingLoadGeneration);
        if (pending != 0) return pending;
        var generation = _lastStartFileGeneration;
        return generation != 0 ? generation : Interlocked.Read(ref _loadGeneration);
    }

    private void QueueCommand(Action<IntPtr> command)
    {
        if (_startup.IsStopping || Volatile.Read(ref _disposed) != 0) return;
        _commands.Enqueue(command);
        try { _eventWake.Set(); } catch (ObjectDisposedException) { }
    }

    // ---------------- 事件线程 ----------------

    private void EventThreadMain()
    {
        _eventThreadNativeId = NativeMethods.GetCurrentThreadId();
        try
        {
            if (_startup.IsStopping) return;
            _mpv = MpvNative.mpv_create();
            if (_mpv == IntPtr.Zero)
            {
                Fail("mpv_create 返回空");
                return;
            }

            SetMpvOption(_mpv, "vo", "libmpv");
            // render.h：让核心依音频时钟到点再通知，避免提前进入 render 后阻塞滚动弹幕。
            // 仍保留 mpv 的目标时间校验；没有新视频帧时只重用上次的纯视频纹理。
            SetMpvOption(_mpv, "video-timing-offset", "0");
            var playback = SettingsStore.Current.Playback;
            _reduceLocalReadAhead = PlaybackOptions.CanReduceLocalReadAhead(playback) &&
                !AppPaths.Options.MpvOptions.Any(item => item.StartsWith("cache", StringComparison.OrdinalIgnoreCase)
                    || item.StartsWith("demuxer-", StringComparison.OrdinalIgnoreCase));
            foreach (var option in PlaybackOptions.BuildMpvInitOptions(playback))
            {
                SetMpvOption(_mpv, option.Key, option.Value);
            }
            SetMpvOption(_mpv, "vd-lavc-dr", "no");
            // chroma 上采样用 bilinear：去掉 960x1080 中间纹理与整套 Lanczos chroma pass，省 GPU/带宽，
            // luma 缩放仍走默认 dscale=hermite（GPU 着色器插值）；画质差异主要在色度边缘，肉眼很小。
            SetMpvOption(_mpv, "cscale", "bilinear");
            // 硬件解码帧线程：默认 4，1080p/4K 硬解 2 线程足够，减少线程与调度开销。
            SetMpvOption(_mpv, "hwdec-threads", "2");
            // 不接入 youtube-dl，禁用其内置 Lua 钩子脚本，减少启动与常驻开销。
            SetMpvOption(_mpv, "ytdl", "no");
            // 同目录外挂字幕由应用统一加载（支持本地/WebDAV/SMB、语言偏好与开关），禁止 mpv 再自动加载造成重复轨道。
            SetMpvOption(_mpv, "sub-auto", "no");
            SetMpvOption(_mpv, "terminal", "no");
            SetMpvOption(_mpv, "idle", "yes");
            // 着色器/ICC 缓存必须落在应用自有数据根，避免 mpv 在 Windows 上回落到配置目录写 C 盘。
            var mpvCacheDir = AppPaths.EnsureMpvCacheDir();
            SetMpvOption(_mpv, "gpu-shader-cache", "yes");
            SetMpvOption(_mpv, "gpu-shader-cache-dir", mpvCacheDir);
            SetMpvOption(_mpv, "icc-cache-dir", mpvCacheDir);
            var generalSettings = SettingsStore.Current.General;
            if (AppPaths.Options.MpvLog || generalSettings.EnableLogs)
            {
                var mpvLog = Path.Combine(AppPaths.EnsureLogsDir(), "mpv.log");
                var mpvLogLevel = AppPaths.Options.MpvLog
                    ? MpvLogLevels.Verbose
                    : MpvLogLevels.Normalize(generalSettings.MpvLogLevel);
                SetMpvOption(_mpv, "log-file", mpvLog);
                SetMpvOption(_mpv, "msg-level", $"all={mpvLogLevel}");
                AppLog.Info($"mpv 日志已启用: {mpvLog} (级别 {mpvLogLevel})");
            }
            else
            {
                SetMpvOption(_mpv, "msg-level", "all=no");
            }
            AppLog.Info($"mpv 着色器缓存目录: {mpvCacheDir}");
            // 应用自有界面已接管控制与快捷键，禁用用不到的内置脚本以减少启动开销与常驻内存。
            SetMpvOption(_mpv, "load-stats-overlay", "no");
            SetMpvOption(_mpv, "load-console", "no");
            SetMpvOption(_mpv, "load-commands", "no");
            SetMpvOption(_mpv, "load-select", "no");
            SetMpvOption(_mpv, "load-context-menu", "no");
            SetMpvOption(_mpv, "load-positioning", "no");
            SetMpvOption(_mpv, "load-auto-profiles", "no");
            foreach (var option in AppPaths.Options.MpvOptions)
            {
                var eq = option.IndexOf('=');
                if (eq > 0) SetMpvOption(_mpv, option[..eq], option[(eq + 1)..]);
            }

            if (_startup.IsStopping) return;
            var initResult = MpvNative.mpv_initialize(_mpv);
            if (initResult < 0)
            {
                Fail($"mpv_initialize 失败: {MpvNative.ErrorString(initResult)}");
                return;
            }
            if (_startup.IsStopping) return;
            _mpvDefaultSubtitleFont = MpvNative.GetPropertyString(_mpv, "sub-font");
            if (string.IsNullOrEmpty(_mpvDefaultSubtitleFont))
            {
                _mpvDefaultSubtitleFont = SubtitleStyle.FallbackMpvFont;
            }
            if (MpvNative.TryGetPropertyString(_mpv, "sub-fonts-dir", out var defaultFontsDir))
            {
                _mpvDefaultSubtitleFontsDir = defaultFontsDir;
            }
            else
            {
                _mpvDefaultSubtitleFontsDir = SubtitleStyle.FallbackMpvFontsDir;
                AppLog.Warn("读取默认字幕字体目录失败，使用回落值");
            }

            MpvNative.mpv_set_wakeup_callback(_mpv, _wakeupCallback, IntPtr.Zero);
            MpvNative.mpv_observe_property(_mpv, 0, "pause", MpvNative.MPV_FORMAT_FLAG);
            MpvNative.mpv_observe_property(_mpv, PositionObserverId, "time-pos", MpvNative.MPV_FORMAT_DOUBLE);
            MpvNative.mpv_observe_property(_mpv, 0, "duration", MpvNative.MPV_FORMAT_DOUBLE);
            MpvNative.mpv_observe_property(_mpv, 0, "hwdec-current", MpvNative.MPV_FORMAT_STRING);
            MpvNative.mpv_observe_property(_mpv, 0, "video-codec", MpvNative.MPV_FORMAT_STRING);
            MpvNative.mpv_observe_property(_mpv, 0, "frame-drop-count", MpvNative.MPV_FORMAT_INT64);
            MpvNative.mpv_observe_property(_mpv, 0, "volume", MpvNative.MPV_FORMAT_DOUBLE);
            MpvNative.mpv_observe_property(_mpv, 0, "mute", MpvNative.MPV_FORMAT_FLAG);
            MpvNative.mpv_observe_property(_mpv, 0, "speed", MpvNative.MPV_FORMAT_DOUBLE);
            MpvNative.mpv_observe_property(_mpv, 0, "paused-for-cache", MpvNative.MPV_FORMAT_FLAG);
            MpvNative.mpv_observe_property(_mpv, 0, "seeking", MpvNative.MPV_FORMAT_FLAG);
            MpvNative.mpv_observe_property(_mpv, 0, "core-idle", MpvNative.MPV_FORMAT_FLAG);
            MpvNative.mpv_observe_property(_mpv, 0, "track-list", MpvNative.MPV_FORMAT_NONE);
            MpvNative.mpv_observe_property(_mpv, 0, "chapter-list", MpvNative.MPV_FORMAT_NONE);

            AppLog.Info($"mpv core 初始化完成 @{ElapsedMs()}ms");
            if (!_startup.CoreInitialized()) return;

            var waitHandles = new WaitHandle[] { _stopEvent, _eventWake };
            while (!_startup.IsStopping)
            {
                var signaled = WaitHandle.WaitAny(waitHandles);
                if (signaled == 0) break;

                while (!_startup.IsStopping && _commands.TryDequeue(out var command))
                {
                    try
                    {
                        command(_mpv);
                    }
                    catch (Exception ex)
                    {
                        AppLog.Error("执行 mpv 命令异常", ex);
                    }
                }
                DrainEvents();
            }
        }
        catch (Exception ex)
        {
            Fail($"事件线程异常: {ex.Message}");
        }
        finally
        {
            var renderFreed = _renderContextFreed.WaitOne(5000);
            if (!renderFreed)
            {
                // 渲染线程仍可能在使用 mpv/render context，先终止 mpv 会违反释放顺序并造成并发访问；
                // 交由清理任务在 render/event 线程都退出后再补做 mpv_terminate_destroy。
                AppLog.Error("等待 render context 释放超时，延后销毁 mpv core");
            }
            else
            {
                TerminateMpvCore();
            }
            _eventThreadDone.Set();
            AppLog.Info("事件线程已退出");
        }
    }

    private void DrainEvents()
    {
        while (!_startup.IsStopping && _mpv != IntPtr.Zero)
        {
            var ptr = MpvNative.mpv_wait_event(_mpv, 0);
            if (ptr == IntPtr.Zero) break;
            var ev = Marshal.PtrToStructure<MpvNative.MpvEvent>(ptr);
            if (ev.EventId == MpvNative.MPV_EVENT_NONE) break;

            switch (ev.EventId)
            {
                case MpvNative.MPV_EVENT_START_FILE:
                {
                    var entryId = ev.Data != IntPtr.Zero ? Marshal.ReadInt64(ev.Data) : 0;
                    AppLog.Info($"[timeline] mpv START_FILE id={entryId} @{ElapsedMs()}ms");
                    var latest = Interlocked.Read(ref _loadGeneration);
                    long startGeneration = 0;
                    if (entryId != 0 && _entryGenerations.TryGetValue(entryId, out var mappedStart))
                    {
                        startGeneration = mappedStart;
                    }
                    else
                    {
                        var pendingOrGate = HasPendingLoad || _pauseGate.IsActive;
                        var currentEntryId = entryId != 0 ? QueryCurrentPlaylistEntryId(_mpv) : 0;
                        startGeneration = PlaybackEventPolicy.ResolveStartGeneration(
                            entryId,
                            _awaitingEntryGeneration,
                            latest,
                            _activeEntryId,
                            pendingOrGate,
                            currentEntryId);
                        if (startGeneration != 0)
                        {
                            if (entryId != 0) _entryGenerations[entryId] = startGeneration;
                            _awaitingEntryGeneration = 0;
                        }
                    }
                    if (startGeneration == 0)
                    {
                        AppLog.Info($"忽略无法归属的 START_FILE id={entryId}");
                        break;
                    }
                    _lastStartFileGeneration = startGeneration;
                    if (startGeneration != latest)
                    {
                        AppLog.Info($"忽略旧加载代次 START_FILE: id={entryId} gen={startGeneration} current={latest}");
                        break;
                    }
                    _activeEntryId = entryId;
                    _pauseGate.OnFileStarted(startGeneration);
                    ResetChaptersForNewLoad();
                    break;
                }
                case MpvNative.MPV_EVENT_FILE_LOADED:
                {
                    var loadedGeneration = _lastStartFileGeneration;
                    var latest = Interlocked.Read(ref _loadGeneration);
                    if (loadedGeneration == 0 || loadedGeneration != latest)
                    {
                        AppLog.Info($"忽略旧加载代次 FILE_LOADED: gen={loadedGeneration} current={latest}");
                        break;
                    }
                    AppLog.Info($"[timeline] mpv FILE_LOADED (gen={loadedGeneration}) @{ElapsedMs()}ms");
                    ClearPendingLoad(loadedGeneration);
                    if (_progress.RefreshDurationOnLoad(MpvNative.GetPropertyString(_mpv, "duration")))
                        PublishDuration(loadedGeneration);
                    LogVideoInfo(loadedGeneration);
                    RefreshTracksAndInfo();
                    RefreshChaptersAndInfo();
                    var hasVideoTrack = _tracks.Any(t => t.Type == "video" && !t.IsAlbumArt);
                    if (_pauseGate.OnFileLoaded(loadedGeneration, hasVideoTrack))
                    {
                        AppLog.Info("当前文件无视频轨，取消首帧暂停门控");
                        MpvNative.mpv_set_property_string(_mpv, "pause", "no");
                    }
                    RaiseOnUi(() => FileLoaded?.Invoke(loadedGeneration));
                    break;
                }
                case MpvNative.MPV_EVENT_VIDEO_RECONFIG:
                    AppLog.Info($"[timeline] mpv VIDEO_RECONFIG @{ElapsedMs()}ms");
                    break;
                case MpvNative.MPV_EVENT_AUDIO_RECONFIG:
                    AppLog.Info($"[timeline] mpv AUDIO_RECONFIG @{ElapsedMs()}ms");
                    break;
                case MpvNative.MPV_EVENT_SEEK:
                    AppLog.Info($"[timeline] mpv SEEK @{ElapsedMs()}ms");
                    SignalRender();
                    break;
                case MpvNative.MPV_EVENT_PLAYBACK_RESTART:
                    if (!_progress.IsCurrent(_lastStartFileGeneration, LoadGeneration)) break;
                    AppLog.Info($"[timeline] mpv PLAYBACK_RESTART @{ElapsedMs()}ms");
                    UpdateDanmakuPosition(_progress.Position);
                    SignalRender();
                    break;
                case MpvNative.MPV_EVENT_END_FILE:
                    if (ev.Data != IntPtr.Zero)
                    {
                        var end = Marshal.PtrToStructure<MpvNative.MpvEventEndFile>(ev.Data);
                        var desc = end.Reason switch
                        {
                            MpvNative.MPV_END_FILE_REASON_EOF => "EOF",
                            MpvNative.MPV_END_FILE_REASON_STOP => "STOP",
                            MpvNative.MPV_END_FILE_REASON_QUIT => "QUIT",
                            MpvNative.MPV_END_FILE_REASON_ERROR => $"ERROR: {MpvNative.ErrorString(end.Error)}",
                            MpvNative.MPV_END_FILE_REASON_REDIRECT => "REDIRECT",
                            _ => $"REASON {end.Reason}",
                        };
                        var newest = Interlocked.Read(ref _loadGeneration);
                        var entryId = end.PlaylistEntryId;
                        long endGeneration = 0;
                        if (entryId != 0)
                        {
                            if (_entryGenerations.TryGetValue(entryId, out var mapped)) endGeneration = mapped;
                            _entryGenerations.Remove(entryId);
                            if (entryId == _activeEntryId) _activeEntryId = 0;
                        }
                        var pendingOrGate = HasPendingLoad || _pauseGate.IsActive;
                        var disposition = PlaybackEventPolicy.ClassifyEndFile(
                            end.Reason == MpvNative.MPV_END_FILE_REASON_REDIRECT,
                            endGeneration,
                            newest,
                            entryId,
                            pendingOrGate,
                            out var resolvedGeneration);
                        if (disposition == EndFileDisposition.Redirect)
                        {
                            // 重定向/列表展开：旧 entry 结束但同一加载代次即将开始新 entry，
                            // 保留 _loadPending 与首帧门控，不上报 FileEnded。
                            AppLog.Info($"文件重定向中: id={entryId} gen={endGeneration} current={newest}");
                            break;
                        }
                        if (disposition == EndFileDisposition.Ignore)
                        {
                            AppLog.Info($"忽略未归属或旧加载代次 END_FILE: id={entryId} gen={endGeneration} current={newest} reason={desc}");
                            break;
                        }
                        endGeneration = resolvedGeneration;
                        if (end.Reason == MpvNative.MPV_END_FILE_REASON_ERROR ||
                            end.Reason == MpvNative.MPV_END_FILE_REASON_EOF ||
                            end.Reason == MpvNative.MPV_END_FILE_REASON_STOP)
                        {
                            ClearPendingLoad(endGeneration);
                        }
                        AppLog.Info($"文件播放结束: {desc} (id={entryId}, gen={endGeneration})");
                        // 结束态 mpv 时钟停止，冻结并停止弹幕推进，避免固定弹幕永不回收导致结束态持续 Present。
                        MarkDanmakuEnded();
                        CancelGate(_mpv, restorePlaying: true, endGeneration);
                        RaiseOnUi(() => FileEnded?.Invoke(desc, endGeneration));
                    }
                    break;
                case MpvNative.MPV_EVENT_PROPERTY_CHANGE:
                    if (ev.Data != IntPtr.Zero)
                    {
                        HandlePropertyChange(ev.ReplyUserData, Marshal.PtrToStructure<MpvNative.MpvEventProperty>(ev.Data));
                    }
                    break;
            }
        }
    }

    // 高频位置事件直接按观察者编号识别，避免每次都把原生属性名转换为托管字符串。
    private const ulong PositionObserverId = 1;

    private void HandlePropertyChange(ulong observerId, MpvNative.MpvEventProperty property)
    {
        var name = observerId == PositionObserverId ? "time-pos" : Marshal.PtrToStringUTF8(property.Name) ?? string.Empty;
        if (TryHandleControlProperty(name, property)) return;
        switch (name)
        {
            case "pause":
                if (property.Format == MpvNative.MPV_FORMAT_FLAG && property.Data != IntPtr.Zero)
                {
                    var paused = Marshal.ReadInt32(property.Data) != 0;
                    UpdateDanmakuPause(paused);
                    // 门控暂停与用户意图不一致，不上报 UI；只有与用户意图一致的 pause 变化才驱动界面。
                    if (_pauseGate.ShouldPublishPause(paused))
                    {
                        var generation = CurrentEventGeneration();
                        RaiseOnUi(() => PauseChanged?.Invoke(paused, generation));
                    }
                    else
                    {
                        AppLog.Info($"忽略内部暂停状态变化: paused={paused}");
                    }
                }
                break;
            case "time-pos":
                if (!_progress.IsCurrent(_lastStartFileGeneration, LoadGeneration)) break;
                if (property.Format == MpvNative.MPV_FORMAT_DOUBLE && property.Data != IntPtr.Zero)
                {
                    var position = Marshal.PtrToStructure<double>(property.Data);
                    if (!double.IsFinite(position) || position < 0) break;
                    var publish = _progress.UpdatePosition(position, Environment.TickCount64);
                    UpdateDanmakuPosition(position);
                    if (IsDanmakuPaused()) SignalRender();
                    if (publish)
                    {
                        var pos = _progress.Position;
                        var dur = _progress.Duration;
                        var gen = _lastStartFileGeneration;
                        RaiseOnUi(() => TimeChanged?.Invoke(pos, dur, gen));
                    }
                }
                break;
            case "duration":
                if (!_progress.IsCurrent(_lastStartFileGeneration, LoadGeneration)) break;
                if (property.Format == MpvNative.MPV_FORMAT_DOUBLE && property.Data != IntPtr.Zero)
                {
                    _progress.UpdateDuration(Marshal.PtrToStructure<double>(property.Data));
                    PublishDuration(_lastStartFileGeneration);
                }
                break;
            case "hwdec-current":
            case "video-codec":
                if (property.Format == MpvNative.MPV_FORMAT_STRING && property.Data != IntPtr.Zero)
                {
                    var strPtr = Marshal.ReadIntPtr(property.Data);
                    var value = strPtr == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUTF8(strPtr) ?? string.Empty;
                    if (name == "hwdec-current")
                    {
                        _hwdecCurrent = value;
                        AppLog.Info($"mpv hwdec-current = {value}");
                    }
                    else
                    {
                        _videoCodec = value;
                        AppLog.Info($"mpv video-codec = {value}");
                    }
                }
                break;
            case "frame-drop-count":
                if (property.Format == MpvNative.MPV_FORMAT_INT64 && property.Data != IntPtr.Zero)
                {
                    var drops = (int)Marshal.ReadInt64(property.Data);
                    Volatile.Write(ref _lastDropCount, drops);
                    AppLog.Info($"mpv frame-drop-count = {drops}");
                }
                break;
            case "paused-for-cache":
            case "seeking":
            case "core-idle":
                if (property.Format == MpvNative.MPV_FORMAT_FLAG && property.Data != IntPtr.Zero)
                {
                    var flag = Marshal.ReadInt32(property.Data) != 0;
                    if (name == "paused-for-cache")
                    {
                        UpdateDanmakuStateFlag(ref _danmakuCachePaused, flag);
                        var bufferingGeneration = _lastStartFileGeneration;
                        if (bufferingGeneration > 0 && bufferingGeneration == LoadGeneration)
                            RaiseOnUi(() => BufferingChanged?.Invoke(flag, bufferingGeneration));
                    }
                    else if (name == "seeking")
                    {
                        UpdateDanmakuStateFlag(ref _danmakuSeeking, flag);
                    }
                    else
                    {
                        UpdateDanmakuStateFlag(ref _danmakuCoreIdle, flag);
                    }
                }
                break;
        }
    }

    private void LogVideoInfo(long generation)
    {
        var hwdec = MpvNative.GetPropertyString(_mpv, "hwdec-current");
        var codec = MpvNative.GetPropertyString(_mpv, "video-codec");
        var width = MpvNative.GetPropertyString(_mpv, "width");
        var height = MpvNative.GetPropertyString(_mpv, "height");
        _hwdecCurrent = hwdec;
        _videoCodec = codec;
        var info = $"codec={codec} hwdec={hwdec} size={width}x{height}";
        AppLog.Info($"视频已加载: {info} renderer={_activeRenderer}");
        if (AppPaths.Options.Smoke)
        {
            var ahead = MpvNative.GetPropertyString(_mpv, "options/demuxer-max-bytes");
            var back = MpvNative.GetPropertyString(_mpv, "options/demuxer-max-back-bytes");
            var seconds = MpvNative.GetPropertyString(_mpv, "options/cache-secs");
            AppLog.Info($"本项缓存上限 前向={ahead} 回退={back} 时长={seconds}");
        }
        RaiseOnUi(() => StatusChanged?.Invoke($"播放中 · {info}", generation));
    }

    private void PublishDuration(long generation)
    {
        if (!_progress.IsCurrent(generation, LoadGeneration)) return;
        var pos = _progress.Position;
        var dur = _progress.Duration;
        Volatile.Write(ref _danmakuDurationBits, BitConverter.DoubleToInt64Bits(dur));
        RaiseOnUi(() => TimeChanged?.Invoke(pos, dur, generation));
    }

    // ---------------- 渲染线程 ----------------

    private void RenderThreadMain()
    {
        _renderThreadNativeId = NativeMethods.GetCurrentThreadId();
        try
        {
            if (!_startup.WaitForCore(5000)) return;

            CreateDevice();
            if (_startup.IsStopping) return;
            AppLog.Info($"[timeline] D3D11 设备完成 @{ElapsedMs()}ms");
            var initialLayout = Volatile.Read(ref _targetLayout);
            CreateSwapChain(initialLayout.Width, initialLayout.Height);
            ApplyPanelTransform(initialLayout);
            _appliedCompositionScale = initialLayout.OverlayScale;
            AppLog.Info($"[timeline] 组合交换链完成 @{ElapsedMs()}ms");
            AttachSwapChainOnUi(_swapChain!);
            if (_startup.IsStopping) return;
            CreateMpvRenderContext();
            AppLog.Info($"[timeline] render context 完成 @{ElapsedMs()}ms");

            if (!_startup.RendererInitialized()) return;
            RaiseStatus("就绪");

            var waitHandles = new WaitHandle[] { _stopEvent, _renderWake };
            if (AppPaths.Options.Smoke) _renderMeter = new RenderLoopMeter();
            VideoFrameRequest? pendingVideo = null;
            while (!_startup.IsStopping)
            {
                var waitMs = Volatile.Read(ref _danmakuRenderWaitMs);
                var frameWait = waitMs == DanmakuFrameClock.FollowDisplay ? _compositionWait : null;
                var waitStart = _renderMeter is null ? 0 : Stopwatch.GetTimestamp();
                var signaled = frameWait is null
                    ? WaitHandle.WaitAny(waitHandles, waitMs == DanmakuFrameClock.FollowDisplay ? 1 : waitMs)
                    : WaitHandle.WaitAny(frameWait, DanmakuFrameClock.RemainingWaitMs(
                        Stopwatch.GetElapsedTime(_lastDanmakuFrameTicks).TotalMilliseconds));
                _renderMeter?.RecordWait(waitStart, signaled, frameWait is not null);
                if (signaled == 0 || _startup.IsStopping) break;

                ApplyPendingDanmaku();

                var generation = LoadGeneration;
                if (pendingVideo is { } waiting && !waiting.CanReuse(generation, _frameSource))
                    pendingVideo = null;
                var flags = MpvNative.mpv_render_context_update(_renderContext);
                var newFrame = (flags & MpvNative.MPV_RENDER_UPDATE_FRAME) != 0;
                if (newFrame) pendingVideo = new VideoFrameRequest(generation, _pauseGate.CaptureFrameToken());
                if (newFrame && Interlocked.CompareExchange(ref _firstUpdateFrameMs, ElapsedMs(), -1) == -1)
                {
                    AppLog.Info($"[timeline] mpv 首个 FRAME 更新 @{ElapsedMs()}ms");
                }
                // 合成矩阵随 Present 提交。暂停期间只在几何变化时重放一帧，下一帧再重建后缓冲。
                var layoutChanged = false;
                if (Volatile.Read(ref _presentationVisible) != 0)
                {
                    var layout = Volatile.Read(ref _targetLayout);
                    if (newFrame && layout.ReadyToResize(Environment.TickCount64))
                    {
                        ApplyPendingResize(layout.Width, layout.Height);
                        _appliedCompositionScale = layout.ScaleFor(_appliedWidth, _appliedHeight, _appliedCompositionScale);
                    }
                    layoutChanged = ApplyPanelTransform(layout);
                }
                if (_startup.IsStopping) break;
                if (_backBuffer is null) throw new InvalidOperationException("交换链后缓冲区不可用");
                // 先消费 FRAME，只延后合成和翻转。旧集的待呈现纹理可随换集释放，
                // 不会把一次尚未消费的 render 带到新集并误取它的首帧。
                if (frameWait is not null && signaled == 2 && !layoutChanged &&
                    _frameSource == VideoFrameSource.Cached && _videoTexture is not null &&
                    DanmakuFrameClock.CanCoalesce(Volatile.Read(ref _danmakuRenderWaitMs),
                        Volatile.Read(ref _presentationVisible) != 0, IsDanmakuPaused(), HasPendingLoad,
                        Stopwatch.GetElapsedTime(_lastDanmakuFrameTicks).TotalMilliseconds))
                {
                    if (pendingVideo is { Prepared: false } request)
                    {
                        if (!RenderVideo(_videoTexture))
                        {
                            pendingVideo = null;
                            _frameSource = VideoFrameSource.Empty;
                            UpdateDanmakuWait();
                            continue;
                        }
                        pendingVideo = request with { Prepared = true };
                    }
                    continue;
                }
                RenderFrame(pendingVideo, layoutChanged, signaled == 1 ? frameWait?[1] : null,
                    frameWait is not null && signaled == WaitHandle.WaitTimeout);
                pendingVideo = null;
                UpdateDanmakuWait();
            }
        }
        catch (OperationCanceledException) when (_startup.IsStopping)
        {
            // 关闭时取消仍在等待 UI 线程挂载的交换链。
        }
        catch (Exception ex)
        {
            Fail($"渲染线程异常: {ex.Message}");
            AppLog.Error("渲染线程异常", ex);
        }
        finally
        {
            try
            {
                if (_renderContext != IntPtr.Zero)
                {
                    MpvNative.mpv_render_context_free(_renderContext);
                    _renderContext = IntPtr.Zero;
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("释放 mpv render context 异常", ex);
            }
            _renderContextFreed.Set();
            DisposeD3D();
            _renderThreadDone.Set();
            _renderMeter?.Report();
            AppLog.Info($"渲染线程已退出，累计 Present={PresentCount}");
        }
    }

    private void CreateDevice()
    {
        var flags = DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport;
        var levels = new[]
        {
            FeatureLevel.Level_11_1,
            FeatureLevel.Level_11_0,
            FeatureLevel.Level_10_1,
            FeatureLevel.Level_10_0,
        };
        Result result = default;
        FeatureLevel featureLevel = FeatureLevel.Level_11_0;
        var needFallback = false;
        try
        {
            result = D3D11.D3D11CreateDevice(
                IntPtr.Zero,
                DriverType.Hardware,
                flags,
                levels,
                out _device,
                out featureLevel,
                out _context);
            needFallback = result.Failure || _device is null || _context is null;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"硬件 D3D11 设备创建异常，回退 WARP: {ex.Message}");
            needFallback = true;
        }
        if (needFallback)
        {
            _context?.Dispose();
            _context = null;
            _device?.Dispose();
            _device = null;
            AppLog.Warn($"硬件 D3D11 设备不可用({result})，回退 WARP");
            try
            {
                result = D3D11.D3D11CreateDevice(
                    IntPtr.Zero,
                    DriverType.Warp,
                    flags,
                    levels,
                    out _device,
                    out featureLevel,
                    out _context);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"WARP D3D11 设备创建异常: {ex.Message}", ex);
            }
        }

        if (result.Failure || _device is null || _context is null)
        {
            throw new InvalidOperationException($"D3D11CreateDevice 失败: {result}");
        }
        AppLog.Info($"D3D11 设备已创建: featureLevel={featureLevel}");
    }

    private void CreateSwapChain(int width, int height)
    {
        var swapChain = CreateSwapChainResources(width, height, out var backBuffer, out var flags);
        _swapChain = swapChain;
        _backBuffer = backBuffer;
        BindCompositionClock(swapChain, flags);
        _canReadPrevious = CanReadPreviousBuffer(swapChain);
        _appliedWidth = width;
        _appliedHeight = height;
        AppLog.Info($"组合交换链已创建: {width}x{height}, format=BGRA8, buffers=2");
    }

    private ID3D11Texture2D CreateVideoTexture(int width, int height)
    {
        var description = new Texture2DDescription
        {
            Width = (uint)Math.Max(1, width),
            Height = (uint)Math.Max(1, height),
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None,
        };
        return _device!.CreateTexture2D(description);
    }

    private static bool CanReadPreviousBuffer(IDXGISwapChain1 swapChain)
    {
        try
        {
            // FlipSequential 双缓冲中索引 1 只作为上一页的复制源，绝不向它绘制。
            using var previous = swapChain.GetBuffer<ID3D11Texture2D>(1);
            return previous is not null;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"无法读取交换链上一页，保留独立视频纹理: {ex.Message}");
            return false;
        }
    }

    private void ReleaseOverlayTargets()
    {
        _backBufferRtv?.Dispose();
        _backBufferRtv = null;
        _videoTexture?.Dispose();
        _videoTexture = null;
        _frameSource = VideoFrameSource.Empty;
        _presentedOverlay = false;
    }

    private sealed class FrameReadyHandle : WaitHandle
    {
        internal FrameReadyHandle(IntPtr handle) => SafeWaitHandle = new SafeWaitHandle(handle, ownsHandle: true);
    }

    private void BindCompositionClock(IDXGISwapChain1 swapChain, SwapChainFlags flags)
    {
        _compositionWait?[1].Dispose();
        _compositionWait = null;
        _swapChainFlags = flags;
        if (flags == SwapChainFlags.None) return;
        try
        {
            using var swapChain2 = swapChain.QueryInterface<IDXGISwapChain2>();
            swapChain2.MaximumFrameLatency = 1;
            var ready = swapChain2.FrameLatencyWaitableObject;
            if (ready == IntPtr.Zero || ready == new IntPtr(-1)) throw new InvalidOperationException();
            _compositionWait = [_stopEvent, new FrameReadyHandle(ready), _renderWake];
            AppLog.Info("滚动弹幕已接入 DXGI 显示时钟");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"交换链帧等待不可用，回退定时唤醒：{ex.GetType().Name}");
        }
    }

    private IDXGISwapChain1 CreateSwapChainResources(int width, int height, out ID3D11Texture2D backBuffer,
        out SwapChainFlags flags)
    {
        using var dxgiDevice = _device!.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();
        var description = new SwapChainDescription1
        {
            Width = (uint)width,
            Height = (uint)height,
            Format = Format.B8G8R8A8_UNorm,
            Stereo = false,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipSequential,
            AlphaMode = AlphaMode.Premultiplied,
            Flags = AppPaths.Options.PresentNoWait ? SwapChainFlags.None : SwapChainFlags.FrameLatencyWaitableObject,
        };
        IDXGISwapChain1 swapChain;
        try
        {
            swapChain = factory.CreateSwapChainForComposition(_device!, description, null);
        }
        catch (Exception ex) when (description.Flags != SwapChainFlags.None)
        {
            AppLog.Warn($"创建可等待交换链失败，改用普通交换链：{ex.GetType().Name}");
            description.Flags = SwapChainFlags.None;
            swapChain = factory.CreateSwapChainForComposition(_device!, description, null);
        }
        flags = description.Flags;
        try
        {
            backBuffer = swapChain.GetBuffer<ID3D11Texture2D>(0);
            return swapChain;
        }
        catch
        {
            swapChain.Dispose();
            throw;
        }
    }

    private void AttachSwapChainOnUi(IDXGISwapChain1 swapChain)
    {
        _binding.Apply(swapChain.NativePointer, _attached ? _swapChain!.NativePointer : 0, 5000, _startup.StopToken);
        _attached = true;
    }

    /// <summary>
    /// 通过 IWinRTObject.NativeObject + QueryInterface + 原生 vtable 调用 ISwapChainPanelNative.SetSwapChain。
    /// 不依赖 classic COM Interop，NativeAOT 下同样可用。
    /// </summary>
    private static unsafe int SetSwapChainInterop(SwapChainPanel panel, IntPtr swapChain, out string error)
    {
        error = string.Empty;
        try
        {
            var nativeObject = ((IWinRTObject)panel).NativeObject;
            var iid = new Guid("63aad0b8-7c24-40ff-85a8-640d944cc325");
            var hr = nativeObject.TryAs(iid, out var panelNative);
            if (hr < 0 || panelNative == IntPtr.Zero)
            {
                error = $"QueryInterface(ISwapChainPanelNative) HRESULT=0x{hr:X8}";
                return hr < 0 ? hr : unchecked((int)0x80004002);
            }
            try
            {
                var vtbl = *(IntPtr**)panelNative;
                var setSwapChain = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vtbl[3];
                var result = setSwapChain(panelNative, swapChain);
                if (result < 0)
                {
                    error = $"SetSwapChain HRESULT=0x{result:X8}";
                }
                return result;
            }
            finally
            {
                var vtbl = *(IntPtr**)panelNative;
                var release = (delegate* unmanaged[Stdcall]<IntPtr, uint>)vtbl[2];
                release(panelNative);
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return unchecked((int)0x80004005);
        }
    }

    private void CreateMpvRenderContext()
    {
        var overrideRenderer = AppPaths.Options.Renderer;
        var renderers = string.IsNullOrWhiteSpace(overrideRenderer)
            ? new[] { "gpu-next", "gpu" }
            : new[] { overrideRenderer };
        foreach (var renderer in renderers)
        {
            var result = MpvNative.CreateRenderContext(out _renderContext, _mpv, _device!.NativePointer, renderer);
            if (result >= 0 && _renderContext != IntPtr.Zero)
            {
                _activeRenderer = renderer;
                AppLog.Info($"mpv render context 创建成功: api=d3d11 renderer={renderer} advanced_control=1");
                MpvNative.mpv_render_context_set_update_callback(_renderContext, _renderUpdateCallback, IntPtr.Zero);
                return;
            }
            AppLog.Warn($"mpv render context 创建失败({renderer}): {MpvNative.ErrorString(result)}");
            if (_renderContext != IntPtr.Zero)
            {
                MpvNative.mpv_render_context_free(_renderContext);
                _renderContext = IntPtr.Zero;
            }
        }
        throw new InvalidOperationException($"无法创建 mpv D3D11 render context（尝试 renderer: {string.Join(", ", renderers)} 均失败）");
    }

    private bool ApplyPanelTransform(VideoPanelLayout layout)
    {
        if (_swapChain is null || _transformedLayout == layout) return false;
        using var composition = _swapChain.QueryInterface<IDXGISwapChain2>();
        composition.MatrixTransform = layout.TransformFor(_appliedWidth, _appliedHeight);
        _transformedLayout = layout;
        return true;
    }

    private void ApplyPendingResize(int targetW, int targetH)
    {
        if (targetW == _appliedWidth && targetH == _appliedHeight) return;
        if (_swapChain is null || _device is null || _context is null) return;
        _transformedLayout = null;

        try
        {
            ReleaseOverlayTargets();
            _backBuffer?.Dispose();
            _backBuffer = null;
            _context.ClearState();

            var resizeResult = _swapChain.ResizeBuffers(2, (uint)targetW, (uint)targetH, Format.B8G8R8A8_UNorm, _swapChainFlags);
            if (resizeResult.Failure)
            {
                AppLog.Error($"交换链 ResizeBuffers 失败: {resizeResult}");
                RecreateSwapChain(targetW, targetH);
                return;
            }
            _backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
            _appliedWidth = targetW;
            _appliedHeight = targetH;
            AppLog.Info($"交换链已调整尺寸: {targetW}x{targetH}");
        }
        catch (Exception ex)
        {
            AppLog.Error("调整交换链尺寸失败，尝试重建交换链", ex);
            RecreateSwapChain(targetW, targetH);
        }
    }

    private void RecreateSwapChain(int width, int height)
    {
        IDXGISwapChain1? newSwapChain = null;
        ID3D11Texture2D? newBackBuffer = null;
        try
        {
            _context?.ClearState();
            newSwapChain = CreateSwapChainResources(width, height, out newBackBuffer, out var flags);
            var canReadPrevious = CanReadPreviousBuffer(newSwapChain);
            AttachSwapChainOnUi(newSwapChain);
            var oldSwapChain = _swapChain;
            var oldBackBuffer = _backBuffer;
            ReleaseOverlayTargets();
            _swapChain = newSwapChain;
            _backBuffer = newBackBuffer;
            BindCompositionClock(newSwapChain, flags);
            _canReadPrevious = canReadPrevious;
            _appliedWidth = width;
            _appliedHeight = height;
            oldBackBuffer?.Dispose();
            oldSwapChain?.Dispose();
            AppLog.Info($"交换链已重建: {width}x{height}");
        }
        catch (Exception ex)
        {
            newBackBuffer?.Dispose();
            newSwapChain?.Dispose();
            AppLog.Error("重建交换链失败，保留旧交换链", ex);
            // ResizeBuffers 失败路径可能已释放 backbuffer；尽量从旧交换链重新取回以继续渲染。
            if (_swapChain is not null && _backBuffer is null)
            {
                try
                {
                    _backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
                    _appliedWidth = (int)_backBuffer.Description.Width;
                    _appliedHeight = (int)_backBuffer.Description.Height;
                }
                catch (Exception restoreEx)
                {
                    AppLog.Error("恢复旧交换链 backbuffer 失败", restoreEx);
                }
            }
        }
    }

    private unsafe bool RenderVideo(ID3D11Texture2D targetTexture)
    {
        var fbo = new MpvNative.MpvD3D11Fbo { Texture = targetTexture.NativePointer };
        var p0 = new MpvNative.MpvRenderParam
        {
            Type = MpvNative.MPV_RENDER_PARAM_D3D11_FBO,
            Data = (IntPtr)(&fbo),
        };
        var p1 = new MpvNative.MpvRenderParam
        {
            Type = MpvNative.MPV_RENDER_PARAM_INVALID,
            Data = IntPtr.Zero,
        };
        MpvNative.MpvRenderParam* parameters = stackalloc MpvNative.MpvRenderParam[2];
        parameters[0] = p0;
        parameters[1] = p1;

        var videoStart = _renderMeter is null ? 0 : Stopwatch.GetTimestamp();
        var renderResult = MpvNative.mpv_render_context_render(_renderContext, parameters);
        _renderMeter?.RecordVideo(videoStart);
        if (renderResult >= 0) return true;
        if (Interlocked.Exchange(ref _renderErrorReported, 1) == 0)
            RaiseError($"mpv_render_context_render 失败: {MpvNative.ErrorString(renderResult)}");
        return false;
    }

    private void RenderFrame(VideoFrameRequest? request, bool layoutChanged, WaitHandle? acquired, bool timedOut)
    {
        var frameStart = Stopwatch.GetTimestamp();
        if (_backBuffer is null || _context is null || _swapChain is null) return;
        var generation = request?.Generation ?? LoadGeneration;
        var hasVideoFrame = request.HasValue;
        var prepared = request is { Prepared: true };
        if (prepared && (generation != LoadGeneration || _videoTexture is null)) return;
        var visible = Volatile.Read(ref _presentationVisible) != 0;
        if (!hasVideoFrame && (!visible || _frameSource == VideoFrameSource.Empty)) return;
        if (visible && _frameSource == VideoFrameSource.Hidden)
        {
            // 隐藏期间没有推进弹幕墙钟，恢复后直接按最新位置重排。
            _danmakuEngine?.OnSeek(ComputeDanmakuPositionMs(frameStart), rebuildPaused: !_pauseGate.IsActive);
            _lastDanmakuFrameTicks = frameStart;
        }
        var dirty = visible && (_danmakuEngine is { } engine ? AdvanceDanmakuFrame(engine) : _presentedOverlay);
        var overlay = visible && Volatile.Read(ref _danmakuOverlayFailed) == 0 &&
            _danmakuEngine is { Config.Enabled: true, Config.Opacity: > 0f, Active.Count: > 0 };
        var gateToken = request?.Token ?? default;
        var present = visible || (hasVideoFrame && VideoFramePolicy.NeedsFirstPresent(gateToken, generation));
        // 已渲染到独立纹理的帧即使恰好移除了末条弹幕，也要从该纹理提交一次。
        var action = VideoFramePolicy.Select(_frameSource, hasVideoFrame, present, overlay, dirty,
            _canReadPrevious && !prepared, layoutChanged);
        if (action == VideoFrameAction.Idle) return;

        var direct = action is VideoFrameAction.Direct or VideoFrameAction.RefreshPresented;
        var targetTexture = direct ? _backBuffer : (_videoTexture ??= CreateVideoTexture(_appliedWidth, _appliedHeight));
        if (hasVideoFrame)
        {
            _frameSource = VideoFrameSource.Empty;
            if (!prepared && !RenderVideo(targetTexture)) return;
        }
        var renderDone = Stopwatch.GetTimestamp();
        if (_startup.IsStopping || generation != LoadGeneration || Volatile.Read(ref _videoTextureResetPending) != 0 ||
            (HasPendingLoad && generation != Volatile.Read(ref _lastStartFileGeneration)))
            return;

        if (action == VideoFrameAction.CacheHidden)
        {
            // 隐藏时将完成的离屏帧交给缓存，正常反馈视频时钟，避免 mpv 等待翻转超时。
            // 恢复只重放最新缓存，不重复反馈，不以离屏渲染解除首帧门控。
            _frameSource = VideoFrameSource.Hidden;
            MpvNative.mpv_render_context_report_swap(_renderContext);
            return;
        }
        if (action == VideoFrameAction.RefreshPresented)
        {
            UnbindRenderTargetsAndShaderResources();
            using var previous = _swapChain.GetBuffer<ID3D11Texture2D>(1);
            _context.CopyResource(_backBuffer, previous);
            Interlocked.Increment(ref _videoCopyCount);
        }
        else if (!direct)
        {
            UnbindRenderTargetsAndShaderResources();
            if (action == VideoFrameAction.CapturePresented)
            {
                // 暂停或低帧率空隙中首次出现弹幕，此时当前后缓冲区已轮换，不能从索引 0 取图。
                using var previous = _swapChain.GetBuffer<ID3D11Texture2D>(1);
                _context.CopyResource(targetTexture, previous);
                Interlocked.Increment(ref _videoCopyCount);
            }
            _context.CopyResource(_backBuffer, targetTexture);
            Interlocked.Increment(ref _videoCopyCount);
            if (overlay) DrawDanmakuOverlay(_danmakuEngine!);
        }
        // 首帧像素采样需要把整张 GPU 纹理回读到 CPU，仅在显式诊断时执行。
        if (AppPaths.Options.Smoke && Volatile.Read(ref _presentCount) == 0)
        {
            if (direct) UnbindRenderTargetsAndShaderResources();
            Volatile.Write(ref _firstFrameStats, SampleTextureStats(targetTexture));
        }
        if (_startup.IsStopping || generation != LoadGeneration) return;
        DanmakuFrameClock.ConsumeReadySignal(_compositionWait?[1], acquired, timedOut);
        if (_startup.IsStopping || generation != LoadGeneration) return;
        var presentStart = Stopwatch.GetTimestamp();
        var syncInterval = AppPaths.Options.PresentNoWait ? 0u : 1u;
        var presentResult = _swapChain.Present(syncInterval, PresentFlags.None);
        var presentDone = Stopwatch.GetTimestamp();
        _renderMeter?.RecordPresent(presentStart, presentDone);
        if (presentResult.Failure)
        {
            AppLog.Error($"交换链 Present 失败: {presentResult}");
            if (IsDeviceLostResult(presentResult))
            {
                var message = $"D3D11 设备丢失或重置: {presentResult}";
                LastError = message;
                RaiseError(message);
                throw new InvalidOperationException(message);
            }
            return;
        }
        _presentedOverlay = overlay;
        if (overlay || !_canReadPrevious)
        {
            _frameSource = VideoFrameSource.Cached;
        }
        else
        {
            ReleaseOverlayTargets();
            _frameSource = VideoFrameSource.Presented;
        }

        var count = Interlocked.Increment(ref _presentCount);
        // 弹幕重绘与恢复时的缓存重放均不消费新视频帧。
        if (!hasVideoFrame) return;
        MpvNative.mpv_render_context_report_swap(_renderContext);
        TryReleasePauseGate(gateToken);
        if (direct) Interlocked.Increment(ref _directVideoFrames);
        else Interlocked.Increment(ref _compositedVideoFrames);
        var frameMs = Stopwatch.GetElapsedTime(frameStart).TotalMilliseconds;
        if (count == 1)
        {
            Interlocked.Exchange(ref _firstPresentMs, Environment.TickCount64 - _initializeTicks);
            var loadTicks = Interlocked.Read(ref _loadRequestTicks);
            var afterLoad = loadTicks > 0 ? Environment.TickCount64 - loadTicks : -1;
            Interlocked.Exchange(ref _firstPresentAfterLoadMs, afterLoad);
            Volatile.Write(ref _dropsAtFirstPresent, Volatile.Read(ref _lastDropCount));
            var renderMs = Stopwatch.GetElapsedTime(frameStart, renderDone).TotalMilliseconds;
            var presentMs = Stopwatch.GetElapsedTime(presentStart, presentDone).TotalMilliseconds;
            AppLog.Info($"[timeline] 首个 Present @{ElapsedMs()}ms (load 后 {afterLoad}ms): render {renderMs:0.0}ms, present {presentMs:0.0}ms, 整帧 {frameMs:0.0}ms, fbo={(direct ? "backBuffer" : "videoTexture")}, pixels=[{Volatile.Read(ref _firstFrameStats)}]");
        }
        else if (frameMs > 40 && Volatile.Read(ref _slowRenderLogCount) < 12)
        {
            Interlocked.Increment(ref _slowRenderLogCount);
            var renderMs = Stopwatch.GetElapsedTime(frameStart, renderDone).TotalMilliseconds;
            var presentMs = Stopwatch.GetElapsedTime(presentStart, presentDone).TotalMilliseconds;
            AppLog.Warn($"[timeline] 慢帧 #{count} @{ElapsedMs()}ms: render {renderMs:0.0}ms, present {presentMs:0.0}ms, 整帧 {frameMs:0.0}ms");
        }
    }

    private void SignalRender()
    {
        try
        {
            _renderWake.Set();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>解除当前管线上的 RTV/SRV 绑定，避免 CopyResource 与已绑定资源冲突。</summary>
    private void UnbindRenderTargetsAndShaderResources()
    {
        if (_context is null) return;
        _context.OMSetRenderTargets(0, Array.Empty<ID3D11RenderTargetView>(), null!);
        _context.PSSetShaderResource(0, null!);
    }

    private void ResetDanmakuForLoad(double startSeconds)
    {
        lock (_danmakuLock)
        {
            Interlocked.Exchange(ref _videoTextureResetPending, 1);
            _pendingDanmakuConfigOnly = null;
            _pendingDanmaku = new DanmakuPending(Array.Empty<DanmakuEntry>(), _danmakuConfig);
            _danmakuPending = true;
        }
        var start = double.IsFinite(startSeconds) && startSeconds > 0 ? startSeconds : 0;
        Volatile.Write(ref _danmakuPosBits, BitConverter.DoubleToInt64Bits(start));
        Volatile.Write(ref _danmakuPosTicks, Stopwatch.GetTimestamp());
        Volatile.Write(ref _danmakuDurationBits, 0);
        Volatile.Write(ref _danmakuPaused, 1);
        // 新加载重置派生暂停标志与设备状态：旧文件的 EOF/缓冲/寻址标志不能污染新文件；
        // 视频纹理复位交由渲染线程处理，避免跨线程修改帧来源。
        Volatile.Write(ref _danmakuCachePaused, 0);
        Volatile.Write(ref _danmakuSeeking, 0);
        Volatile.Write(ref _danmakuCoreIdle, 0);
        Volatile.Write(ref _danmakuEnded, 0);
        Volatile.Write(ref _danmakuOverlayFailed, 0);
        Volatile.Write(ref _danmakuRenderWaitMs, Timeout.Infinite);
        SignalRender();
    }

    private void ApplyPendingDanmaku()
    {
        DanmakuPending? pending;
        DanmakuRenderConfig? configOnly;
        bool resetVideo;
        lock (_danmakuLock)
        {
            if (!_danmakuPending) return;
            resetVideo = Interlocked.Exchange(ref _videoTextureResetPending, 0) != 0;
            pending = _pendingDanmaku;
            configOnly = _pendingDanmakuConfigOnly;
            _pendingDanmaku = null;
            _pendingDanmakuConfigOnly = null;
            _danmakuPending = false;
        }
        if (resetVideo)
        {
            // 切集时废弃上一文件的画面，单独清空弹幕时仍要保留纯视频供暂停重绘。
            ReleaseOverlayTargets();
            _danmakuEnginePaused = true;
            _lastDanmakuFrameTicks = 0;
        }
        var config = pending?.Config ?? configOnly;
        if (config is null) return;
        if (pending is not null || !config.Enabled || (config.HideScroll && config.HideTop && config.HideBottom))
        {
            _danmakuOverlay?.ReleaseAtlas();
        }
        if (pending is { Entries.Count: 0 })
        {
            // 无弹幕时不创建或逐帧推进空引擎。暂停时只需擦除最后一帧的旧叠层。
            _danmakuEngine = null;
        }
        else if (pending is null)
        {
            _danmakuEngine?.SetConfig(config);
        }
        else
        {
            _danmakuEngine ??= new DanmakuRenderEngine();
            _danmakuEngine.SetConfig(config);
            _danmakuEngine.Load(pending.Entries);
            _danmakuEngine.OnSeek(ComputeDanmakuPositionMs(Stopwatch.GetTimestamp()),
                rebuildPaused: _frameSource != VideoFrameSource.Empty && !_pauseGate.IsActive);
            _lastDanmakuFrameTicks = Stopwatch.GetTimestamp();
        }
        UpdateDanmakuWait();
    }

    private void MarkDanmakuEnded()
    {
        var now = Stopwatch.GetTimestamp();
        var positionMs = ComputeDanmakuPositionMs(now);
        Volatile.Write(ref _danmakuPosBits, BitConverter.DoubleToInt64Bits(positionMs / 1000.0));
        Volatile.Write(ref _danmakuPosTicks, now);
        Volatile.Write(ref _danmakuEnded, 1);
        SignalRender();
    }

    private void UpdateDanmakuPause(bool paused)
    {
        var now = Stopwatch.GetTimestamp();
        var positionMs = ComputeDanmakuPositionMs(now);
        Volatile.Write(ref _danmakuPosBits, BitConverter.DoubleToInt64Bits(positionMs / 1000.0));
        Volatile.Write(ref _danmakuPosTicks, now);
        Volatile.Write(ref _danmakuPaused, paused ? 1 : 0);
        SignalRender();
    }

    /// <summary>更新缓冲/寻址/空闲派生暂停标志；切换边界先重新锚定弹幕时钟，防止外推跳变。</summary>
    private void UpdateDanmakuStateFlag(ref int field, bool value)
    {
        var now = Stopwatch.GetTimestamp();
        var positionMs = ComputeDanmakuPositionMs(now);
        Volatile.Write(ref _danmakuPosBits, BitConverter.DoubleToInt64Bits(positionMs / 1000.0));
        Volatile.Write(ref _danmakuPosTicks, now);
        Volatile.Write(ref field, value ? 1 : 0);
        SignalRender();
    }

    private void UpdateDanmakuSpeed(double speed)
    {
        var now = Stopwatch.GetTimestamp();
        var positionMs = ComputeDanmakuPositionMs(now);
        Volatile.Write(ref _danmakuPosBits, BitConverter.DoubleToInt64Bits(positionMs / 1000.0));
        Volatile.Write(ref _danmakuPosTicks, now);
        Volatile.Write(ref _danmakuSpeedBits, BitConverter.DoubleToInt64Bits(
            double.IsFinite(speed) && speed > 0.01 ? speed : 1.0));
        SignalRender();
    }

    private void UpdateDanmakuPosition(double positionSeconds)
    {
        if (!double.IsFinite(positionSeconds) || positionSeconds < 0) return;
        Volatile.Write(ref _danmakuPosBits, BitConverter.DoubleToInt64Bits(positionSeconds));
        Volatile.Write(ref _danmakuPosTicks, Stopwatch.GetTimestamp());
    }

    private double ReadDanmakuSpeed()
    {
        var speed = BitConverter.Int64BitsToDouble(Volatile.Read(ref _danmakuSpeedBits));
        return double.IsFinite(speed) && speed > 0.01 ? speed : 1.0;
    }

    private bool IsDanmakuPaused() =>
        Volatile.Read(ref _danmakuPaused) != 0 ||
        Volatile.Read(ref _danmakuCachePaused) != 0 ||
        Volatile.Read(ref _danmakuSeeking) != 0 ||
        Volatile.Read(ref _danmakuCoreIdle) != 0 ||
        Volatile.Read(ref _danmakuEnded) != 0;

    private double ComputeDanmakuPositionMs(long nowTicks)
    {
        var position = BitConverter.Int64BitsToDouble(Volatile.Read(ref _danmakuPosBits));
        if (!IsDanmakuPaused())
        {
            var anchor = Volatile.Read(ref _danmakuPosTicks);
            if (anchor > 0)
            {
                var elapsed = Stopwatch.GetElapsedTime(anchor, nowTicks).TotalSeconds;
                position += Math.Clamp(elapsed, 0, 2.0) * ReadDanmakuSpeed();
            }
        }
        var duration = BitConverter.Int64BitsToDouble(Volatile.Read(ref _danmakuDurationBits));
        if (duration > 0 && position > duration) position = duration;
        if (!double.IsFinite(position) || position < 0) position = 0;
        return position * 1000.0;
    }

    private bool AdvanceDanmakuFrame(DanmakuRenderEngine engine)
    {
        var now = Stopwatch.GetTimestamp();
        var paused = IsDanmakuPaused();
        // 暂停/卡顿/结束边界后首帧不使用跨暂停的陈旧帧间隔，且引擎在恢复首帧也忽略 delta。
        var delta = 0f;
        if (!paused && !_danmakuEnginePaused && _lastDanmakuFrameTicks > 0)
        {
            delta = (float)Math.Clamp(Stopwatch.GetElapsedTime(_lastDanmakuFrameTicks, now).TotalSeconds, 0, 1);
        }
        _lastDanmakuFrameTicks = now;
        _danmakuEnginePaused = paused;
        engine.SetPaused(paused);
        engine.SetRate((float)ReadDanmakuSpeed());
        var width = _appliedWidth;
        var height = _appliedHeight;
        engine.SetViewportScale(width, height, _appliedCompositionScale);
        var positionMs = ComputeDanmakuPositionMs(now);
        _danmakuStrokePx = engine.StrokePx;
        if (AppPaths.Options.Smoke && _danmakuFontPx != engine.FontPx)
            AppLog.Info($"弹幕尺寸 {width}×{height}，字号 {engine.FontPx:0.##} px，描边 {engine.StrokePx:0.##} px");
        _danmakuFontPx = engine.FontPx;
        try
        {
            _danmakuOverlay?.BeginPinnedFrame(engine.Active, _danmakuFontPx, _danmakuStrokePx);
        }
        catch (Exception ex)
        {
            DisableDanmakuOverlay(ex);
        }
        return engine.Advance(positionMs, width, height, delta,
            _measureDanmaku ??= MeasureDanmaku, _isDanmakuCached ??= IsDanmakuCached);
    }

    private bool IsDanmakuCached(DanmakuEntry entry) =>
        _danmakuOverlay?.IsCached(entry.Text, _danmakuFontPx, _danmakuStrokePx) == true;

    private float MeasureDanmaku(DanmakuEntry entry)
    {
        if (Volatile.Read(ref _danmakuOverlayFailed) != 0) return 0f;
        try
        {
            _danmakuOverlay ??= new DanmakuOverlayRenderer(_device!, _context!);
            var width = _danmakuOverlay.MeasureAndRasterize(entry.Text, _danmakuFontPx, _danmakuStrokePx);
            if (_danmakuOverlay.Failed)
            {
                DisableDanmakuOverlay(_danmakuOverlay.Failure ?? new InvalidOperationException("弹幕渲染器初始化失败"));
                return 0f;
            }
            return width;
        }
        catch (Exception ex)
        {
            DisableDanmakuOverlay(ex);
            return 0f;
        }
    }

    private void DisableDanmakuOverlay(Exception ex)
    {
        if (Interlocked.Exchange(ref _danmakuOverlayFailed, 1) == 0)
        {
            AppLog.Warn($"弹幕叠层渲染失败，已禁用弹幕层（视频播放不受影响）: {ex.GetType().Name}: {ex.Message}");
        }
        try
        {
            _danmakuOverlay?.Dispose();
        }
        catch (Exception disposeEx)
        {
            AppLog.Warn($"释放失败弹幕渲染器异常: {disposeEx.Message}");
        }
        _danmakuOverlay = null;
    }

    private void DrawDanmakuOverlay(DanmakuRenderEngine engine)
    {
        if (_backBuffer is null || _device is null || _context is null) return;
        if (Volatile.Read(ref _danmakuOverlayFailed) != 0) return;
        try
        {
            _backBufferRtv ??= _device.CreateRenderTargetView(_backBuffer);
            _danmakuOverlay ??= new DanmakuOverlayRenderer(_device, _context);
            if (_danmakuOverlay.TryRender(engine.Active, engine, _appliedWidth, _appliedHeight, _backBufferRtv))
            {
                Interlocked.Increment(ref _danmakuOverlayFrames);
            }
            if (_danmakuOverlay.Failed)
            {
                throw _danmakuOverlay.Failure ?? new InvalidOperationException("弹幕渲染器运行失败");
            }
        }
        catch (Exception ex)
        {
            DisableDanmakuOverlay(ex);
        }
    }

    private void UpdateDanmakuWait()
    {
        var engine = _danmakuEngine;
        if (Volatile.Read(ref _disposed) != 0 ||
            engine is null ||
            !engine.Config.Enabled ||
            engine.Config.Opacity <= 0f ||
            Volatile.Read(ref _danmakuOverlayFailed) != 0 ||
            Volatile.Read(ref _presentationVisible) == 0 ||
            _frameSource is VideoFrameSource.Empty or VideoFrameSource.Hidden)
        {
            Volatile.Write(ref _danmakuRenderWaitMs, Timeout.Infinite);
            return;
        }
        var paused = IsDanmakuPaused();
        if (engine.ActivationDeferred && (paused || !engine.HasActiveScroll))
        {
            // 暂停重建或只有静态条目时，没有下一次翻转可等待。仅在仍有到期工作时继续。
            Volatile.Write(ref _danmakuRenderWaitMs, 4);
            return;
        }
        if (paused)
        {
            Volatile.Write(ref _danmakuRenderWaitMs, Timeout.Infinite);
            return;
        }
        if (engine.HasActiveScroll)
        {
            Volatile.Write(ref _danmakuRenderWaitMs, _compositionWait is not null
                ? DanmakuFrameClock.FollowDisplay
                : DanmakuFrameClock.FallbackDelay(Stopwatch.GetElapsedTime(_lastDanmakuFrameTicks).TotalMilliseconds));
            return;
        }
        var next = engine.NextWakePositionMs;
        if (next is null)
        {
            Volatile.Write(ref _danmakuRenderWaitMs, Timeout.Infinite);
            return;
        }
        var durationMs = BitConverter.Int64BitsToDouble(Volatile.Read(ref _danmakuDurationBits)) * 1000.0;
        if (durationMs > 0 && next.Value > durationMs)
        {
            // 弹幕时间轴不会超过片长，片尾之后的条目无需调度唤醒。
            Volatile.Write(ref _danmakuRenderWaitMs, Timeout.Infinite);
            return;
        }
        var nowMs = ComputeDanmakuPositionMs(Stopwatch.GetTimestamp());
        var deltaVideoMs = Math.Max(0, next.Value - nowMs);
        var speed = ReadDanmakuSpeed();
        var waitMs = deltaVideoMs / speed;
        Volatile.Write(ref _danmakuRenderWaitMs, (int)Math.Clamp(Math.Ceiling(waitMs), 1, 1500));
    }

    private sealed record DanmakuPending(
        IReadOnlyList<DanmakuEntry> Entries,
        DanmakuRenderConfig Config);

    /// <summary>首帧 Present 成功后，仅释放与当前加载代次及帧令牌匹配的门控。</summary>
    private void TryReleasePauseGate(PauseGate.FrameToken frameToken)
    {
        var generation = _pauseGate.TryReleaseOnPresent(Interlocked.Read(ref _loadGeneration), frameToken);
        if (generation == 0) return;
        QueueCommand(mpv =>
        {
            // 命令真正执行时再次确认：没有新的加载代次，也没有用户暂停意图。
            if (Interlocked.Read(ref _loadGeneration) != generation) return;
            if (_pauseGate.IsActive || _pauseGate.UserPaused) return;
            MpvNative.mpv_set_property_string(mpv, "pause", "no");
        });
    }

    private static bool IsDeviceLostResult(Result result)
    {
        var code = result.Code;
        return code == unchecked((int)0x887A0005)   // DXGI_ERROR_DEVICE_REMOVED
            || code == unchecked((int)0x887A0007)   // DXGI_ERROR_DEVICE_RESET
            || code == unchecked((int)0x887A0020);  // DXGI_ERROR_DRIVER_INTERNAL_ERROR
    }

    private string SampleTextureStats(ID3D11Texture2D source)
    {
        try
        {
            var desc = source.Description;
            var width = (int)desc.Width;
            var height = (int)desc.Height;
            if (width <= 0 || height <= 0) return "empty";
            var stagingDesc = new Texture2DDescription
            {
                Width = desc.Width,
                Height = desc.Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = desc.Format,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
                MiscFlags = ResourceOptionFlags.None,
            };
            using var staging = _device!.CreateTexture2D(stagingDesc);
            _context!.CopyResource(staging, source);
            var mapped = _context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                long sumR = 0, sumG = 0, sumB = 0;
                int count = 0, nonBlack = 0, maxValue = 0;
                var stepX = Math.Max(1, width / 16);
                var stepY = Math.Max(1, height / 16);
                unsafe
                {
                    var basePtr = (byte*)mapped.DataPointer;
                    for (var y = stepY / 2; y < height; y += stepY)
                    {
                        var row = basePtr + y * mapped.RowPitch;
                        for (var x = stepX / 2; x < width; x += stepX)
                        {
                            var px = row + x * 4;
                            var b = px[0];
                            var g = px[1];
                            var r = px[2];
                            sumB += b;
                            sumG += g;
                            sumR += r;
                            var lum = (r + g + b) / 3;
                            if (lum > 12) nonBlack++;
                            if (lum > maxValue) maxValue = lum;
                            count++;
                        }
                    }
                }
                if (count == 0) return "no-samples";
                return $"avgRgb={sumR / count},{sumG / count},{sumB / count} nonBlack={nonBlack}/{count} max={maxValue}";
            }
            finally
            {
                _context.Unmap(staging, 0);
            }
        }
        catch (Exception ex)
        {
            return "sample-error:" + ex.Message;
        }
    }

    private void DisposeD3D()
    {
        _compositionWait?[1].Dispose();
        _compositionWait = null;
        _danmakuEngine = null;
        try
        {
            _danmakuOverlay?.Dispose();
            _danmakuOverlay = null;
            ReleaseOverlayTargets();
            lock (_danmakuLock)
            {
                _pendingDanmaku = null;
                _pendingDanmakuConfigOnly = null;
                _danmakuPending = false;
            }
            _backBuffer?.Dispose();
            if (_swapChain is not null)
            {
                if (_attached)
                {
                    try
                    {
                        _binding.Apply(0, 0, 500, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warn($"解挂交换链失败: {ex.Message}");
                    }
                }
                _swapChain.Dispose();
            }
            _context?.Dispose();
            _device?.Dispose();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"释放 D3D 资源异常: {ex.Message}");
        }
        _backBuffer = null;
        _swapChain = null;
        _context = null;
        _device = null;
    }

    // ---------------- 回调与收尾 ----------------

    private long ElapsedMs() => Environment.TickCount64 - _initializeTicks;

    private static void SetMpvOption(IntPtr mpv, string name, string value)
    {
        var result = MpvNative.mpv_set_option_string(mpv, name, value);
        if (result < 0)
        {
            AppLog.Warn($"mpv 选项设置失败: {name}={value} ({MpvNative.ErrorString(result)})");
        }
    }

    private static bool ApplyHttpOptions(IntPtr mpv, PlayerHttpOptions options)
    {
        var headersApplied = SetMpvRuntimeOption(mpv, "http-header-fields", options.HeaderFields);
        var redirectsApplied = SetMpvRuntimeOption(mpv, "stream-lavf-o", options.StreamLavfOptions);
        var tlsApplied = SetMpvRuntimeOption(mpv, "tls-verify", options.TlsVerify);
        return headersApplied && redirectsApplied && tlsApplied;
    }

    /// <summary>选项应用失败或加载被拒绝时恢复上一次成功应用的网络选项，默认回到空请求头/默认重定向。</summary>
    private void RestoreLastHttpOptions(IntPtr mpv)
    {
        var restore = _lastAppliedHttpOptions ??
            PlayerHttpOptions.BuildDefault(SettingsStore.Current.Network.AllowTlsInsecure);
        if (ApplyHttpOptions(mpv, restore))
        {
            _lastAppliedHttpOptions = restore;
        }
        else
        {
            AppLog.Warn("mpv 恢复先前网络选项失败");
        }
    }

    private static bool IsHttpUrl(string path) =>
        path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private static bool SetMpvRuntimeOption(IntPtr mpv, string name, string value)
    {
        // 日志只记录选项名，避免 http-header-fields 等可能含凭据的值落盘。
        var result = MpvNative.mpv_set_property_string(mpv, "options/" + name, value);
        if (result < 0)
        {
            AppLog.Warn($"mpv 运行选项设置失败: {name} ({MpvNative.ErrorString(result)})");
            return false;
        }
        return true;
    }

    private void OnMpvWakeup(IntPtr ctx)
    {
        try
        {
            _eventWake.Set();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void OnMpvRenderUpdate(IntPtr ctx)
    {
        try
        {
            _renderWake.Set();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void RaiseOnUi(Action action)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _ui.TryEnqueue(() =>
        {
            if (Volatile.Read(ref _disposed) == 0) action();
        });
    }

    private void RaiseStatus(string status, long generation = 0) =>
        RaiseOnUi(() => StatusChanged?.Invoke(status, generation));

    private void RaiseError(
        string message,
        long? generation = null,
        PlayerErrorKind kind = PlayerErrorKind.Fatal)
    {
        if (kind == PlayerErrorKind.Fatal)
        {
            LastError = message;
            AppLog.Error(message);
        }
        else
        {
            AppLog.Warn(message);
        }
        var gen = generation ?? CurrentEventGeneration();
        RaiseOnUi(() => ErrorOccurred?.Invoke(message, gen, kind));
    }

    private void Fail(string message)
    {
        if (!_startup.TryStop(new InvalidOperationException(message))) return;
        BeginCleanup();
        LastError = message;
        AppLog.Error(message);
        RaiseOnUi(() => ErrorOccurred?.Invoke(message, 0, PlayerErrorKind.Fatal));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_startup.TryStop(null)) BeginCleanup();
    }

    private void BeginCleanup()
    {
        // 初始化可能在测量窗口或启动任一线程时失败，未启动的线程不会执行自己的 finally。
        if (!_startup.RenderThreadStarted)
        {
            _renderContextFreed.Set();
            _renderThreadDone.Set();
        }
        if (!_startup.EventThreadStarted) _eventThreadDone.Set();
        _stopEvent.Set();
        // 不在 UI 线程阻塞等待 native 清理；后台线程各自完成释放。
        _ = Task.Run(async () =>
        {
            try
            {
                // 并行等待渲染/事件线程退出（共享 6s 截止时间），确保首次状态日志在退出等待窗口内产出。
                var waitDeadline = Environment.TickCount64 + 6000;
                while (Environment.TickCount64 < waitDeadline &&
                       !(_renderThreadDone.IsSet && _eventThreadDone.IsSet))
                {
                    await Task.Delay(50).ConfigureAwait(false);
                }
                var renderDone = _renderThreadDone.IsSet;
                var eventDone = _eventThreadDone.IsSet;
                AppLog.Info($"播放会话清理完成 (render={renderDone}, event={eventDone})");
                if (renderDone && eventDone)
                {
                    TerminateMpvCore();
                    DisposeSyncHandles();
                    return;
                }
                AppLog.Warn("播放会话清理超时，后台有界等待线程退出后再补做销毁与句柄释放");
                var deadline = Environment.TickCount64 + 60000;
                while (Environment.TickCount64 < deadline &&
                       !(_renderThreadDone.IsSet && _eventThreadDone.IsSet))
                {
                    await Task.Delay(250).ConfigureAwait(false);
                }
                if (_renderThreadDone.IsSet && _eventThreadDone.IsSet)
                {
                    TerminateMpvCore();
                    DisposeSyncHandles();
                }
                else
                {
                    AppLog.Error("播放会话线程未在限期内退出，保留 mpv core 与同步句柄以避免并发释放");
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn($"播放会话清理任务异常: {ex.Message}");
            }
            finally
            {
                _cleanupTcs.TrySetResult();
            }
        });
    }

    /// <summary>仅在线程不再访问 mpv 时销毁 core；对同一 mpv 指针只执行一次。</summary>
    private void TerminateMpvCore()
    {
        var mpv = Interlocked.Exchange(ref _mpv, IntPtr.Zero);
        if (mpv == IntPtr.Zero) return;
        try
        {
            MpvNative.mpv_terminate_destroy(mpv);
        }
        catch (Exception ex)
        {
            AppLog.Error("销毁 mpv core 异常", ex);
        }
    }

    private void DisposeSyncHandles()
    {
        try
        {
            _eventWake.Dispose();
            _renderWake.Dispose();
            _stopEvent.Dispose();
            _renderContextFreed.Dispose();
            _renderThreadDone.Dispose();
            _eventThreadDone.Dispose();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"释放播放会话同步句柄异常: {ex.Message}");
        }
    }
}
