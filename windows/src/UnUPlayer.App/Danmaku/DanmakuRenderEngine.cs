namespace UnUPlayer.App.Danmaku;

/// <summary>活跃弹幕运行时状态；只由渲染线程推进与读取。</summary>
public sealed class ActiveDanmaku
{
    public ActiveDanmaku(DanmakuEntry entry, int lane, float width, float initialX)
    {
        Entry = entry;
        Lane = lane;
        Width = width;
        X = initialX;
    }

    public DanmakuEntry Entry { get; }
    public int Lane { get; }
    public float Width { get; }
    public float X { get; set; }
}

/// <summary>
/// 弹幕时间轴与布局引擎（纯逻辑，无绘制依赖）。运动模型与 Android 端一致：
/// 滚动使用墙钟增量 × 倍速推进，time-pos 只用于激活时机与 seek 检测；
/// 暂停/seek 帧冻结；时间偏移约定为“弹幕钟 = 视频时间 − timeOffsetSec”（正=推迟）。
/// 渲染线程独占实例，不跨线程共享。
/// </summary>
public sealed class DanmakuRenderEngine
{
    public const double BaseScrollDuration = 8.0;
    public const double FixedDuration = 5.0;
    public const float DefaultFontSp = 16f;
    public const float LineHeightFactor = 1.5f;
    public const int MaxOnScreenHardLimit = 5_000;
    internal const int MaxActivationCandidatesPerFrame = 256;
    internal const int MaxRasterMissesPerFrame = 12;
    public const double SeekThreshold = 1.0;
    public const float MaxWallDelta = 0.1f;
    // 低于 long.MaxValue 的安全调度上限；超出视为异常输入，不参与唤醒调度，避免 double→long 溢出为负值。
    private const double MaxScheduleWakeMs = 9_000_000_000_000_000_000d;

    private readonly List<ActiveDanmaku> _active = [];
    private IReadOnlyList<DanmakuEntry> _entries = Array.Empty<DanmakuEntry>();
    private DanmakuRenderConfig _config = new();
    private ScrollLaneAllocator _scrollAllocator = new(0);
    private FixedLaneAllocator _topAllocator = new(0);
    private FixedLaneAllocator _bottomAllocator = new(0);
    private int _cursor;
    private int _wakeSearchStart;
    private float _pxPerSp = 1f;
    private bool _paused;
    private bool _ignoreNextWallDelta;
    private bool _forceRedraw = true;
    private bool _forcePausedRebuild;
    private float _playbackRate = 1f;
    private float _laneHeight;
    private int _laneCount;
    private float _lastScreenWidth;
    private float _lastScreenHeight;
    private long _lastFontKey;
    private double _lastPosSec = double.NaN;

    public DanmakuRenderConfig Config => _config;
    public IReadOnlyList<ActiveDanmaku> Active => _active;
    public float LaneHeight => _laneHeight;
    public int LaneCount => _laneCount;
    public bool Paused => _paused;
    internal bool ActivationDeferred { get; private set; }
    public float PlaybackRate => _playbackRate;

    /// <summary>当前是否存在需要按动画帧持续推进的滚动弹幕；仅固定弹幕时可由视频帧驱动。</summary>
    public bool HasActiveScroll
    {
        get
        {
            foreach (var item in _active)
            {
                if (item.Entry.Mode == DanmakuMode.Scroll) return true;
            }
            return false;
        }
    }

    public void Load(IReadOnlyList<DanmakuEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        _entries = entries;
        ClearActive();
        _cursor = BinarySearchCursor(_lastPosSec);
        ResetAllocators();
        _lastPosSec = double.NaN;
        _ignoreNextWallDelta = false;
        _forcePausedRebuild = false;
        // 新媒体重新加载后旧的视口/字体缩放记录失效，避免跨文件 DPI 变化在首帧门控前触发暂停态重建。
        _lastScreenWidth = 0f;
        _lastScreenHeight = 0f;
        _lastFontKey = 0;
        _forceRedraw = true;
    }

    public void Clear()
    {
        _entries = Array.Empty<DanmakuEntry>();
        ClearActive();
        _cursor = 0;
        ResetAllocators();
        _ignoreNextWallDelta = false;
        _forcePausedRebuild = false;
        _forceRedraw = true;
    }

    public void SetConfig(DanmakuRenderConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var old = _config;
        if (old == config) return;
        _config = config;
        // 任何配置变化都可能影响绘制（含透明度和同屏上限），暂停态也必须触发一次事件驱动重绘。
        _forceRedraw = true;
        if (!NeedsActiveRebuild(old, config)) return;
        ClearActive();
        ResetAllocators();
        if (_lastScreenHeight > 0f) RecomputeLanes(_lastScreenHeight);
        var cursorBase = old.TimeOffsetSec != config.TimeOffsetSec && !double.IsNaN(_lastPosSec)
            ? _lastPosSec + old.TimeOffsetSec - config.TimeOffsetSec
            : _lastPosSec;
        _cursor = BinarySearchCursor(cursorBase);
        _lastPosSec = double.NaN;
        // 布局类配置变化后即使暂停，也允许下一次 Advance 以当前视频位置重建活跃项并重绘冻结帧；
        // 首帧尚未记录屏幕尺寸时不置位，避免绕过首帧门控提前测量/初始化图集。
        if (_lastScreenHeight > 0f) _forcePausedRebuild = true;
    }

    public void SetPaused(bool paused)
    {
        if (_paused == paused) return;
        if (_paused && !paused)
        {
            // 暂停恢复首帧的墙钟间隔跨暂停无效，忽略该帧 delta，位置由视频时钟对账。
            _ignoreNextWallDelta = true;
        }
        _paused = paused;
        _forceRedraw = true;
    }

    public void SetRate(float rate)
    {
        _playbackRate = float.IsFinite(rate) ? Math.Max(0.1f, rate) : 1f;
    }

    // 自动字号按 16:9 可视范围折算，超宽屏和竖窗均取较短的约束边。
    // 小窗不低于默认字号，手动指定的字号只跟随 DPI，不修改持久设置。
    internal void SetViewportScale(int width, int height, float dpi)
    {
        var scale = dpi;
        if (_config.FontSize <= 0f)
        {
            var referenceHeight = Math.Min(height, width * (9f / 16f));
            var fontPx = Math.Clamp(MathF.Round(referenceHeight / 36f), DefaultFontSp * dpi, 48f * dpi);
            scale = fontPx / DefaultFontSp;
        }
        SetFontScalePx(scale);
    }

    // 轨道、测量、图集查找及最终绘制共用同一套物理像素尺寸。
    internal float FontPx => EffectiveFontSp() * _pxPerSp;
    internal float StrokePx => Math.Max(0f, _config.StrokeWidth) * _pxPerSp;

    public void SetFontScalePx(float pxPerSp)
    {
        if (!(pxPerSp > 0f) || !float.IsFinite(pxPerSp) || pxPerSp == _pxPerSp) return;
        _pxPerSp = pxPerSp;
        ClearActive();
        ResetAllocators();
        _lastPosSec = double.NaN;
        // 首次采集 DPI 缩放发生在首帧门控期间时不能启用暂停态重建；已有视口后的缩放变化可立即重建。
        if (_lastScreenHeight > 0f) _forcePausedRebuild = true;
        _forceRedraw = true;
    }

    public void OnSeek(double positionMs, bool rebuildPaused = false)
    {
        var posSec = positionMs / 1000.0 - _config.TimeOffsetSec;
        ClearActive();
        ResetAllocators();
        _lastPosSec = posSec;
        _cursor = BinarySearchCursor(posSec);
        // 已有画面时手动换弹幕应立即重建冻结帧，首次加载仍须等首帧门控释放。
        _forcePausedRebuild = rebuildPaused;
        _forceRedraw = true;
    }

    /// <summary>
    /// 推进一帧：按视频位置激活到期弹幕、按墙钟增量移动并回收过期项。
    /// 返回 true 表示需要重绘（配置/seek/尺寸变化或播放中有活跃弹幕）。
    /// </summary>
    public bool Advance(
        double positionMs,
        float screenWidth,
        float screenHeight,
        float deltaSec,
        Func<DanmakuEntry, float> measureWidth,
        Func<DanmakuEntry, bool>? isCached = null)
    {
        ArgumentNullException.ThrowIfNull(measureWidth);
        ActivationDeferred = false;
        if (!(screenWidth > 0f) || !(screenHeight > 0f)) return false;
        var posSec = positionMs / 1000.0 - _config.TimeOffsetSec;
        if (!_config.Enabled || AllModesHidden)
        {
            var hadActive = _active.Count > 0 || _forceRedraw;
            _lastScreenWidth = screenWidth;
            _lastScreenHeight = screenHeight;
            _lastFontKey = CurrentFontKey();
            ClearActive();
            ResetAllocators();
            _lastPosSec = posSec;
            // 重新启用或切换过滤时 SetConfig 会按最新位置重新定位。
            _cursor = 0;
            _forcePausedRebuild = false;
            _forceRedraw = false;
            return hadActive;
        }

        var fontKey = CurrentFontKey();
        if (screenWidth != _lastScreenWidth ||
            screenHeight != _lastScreenHeight ||
            fontKey != _lastFontKey)
        {
            if (_paused && _active.Count > 0) _forcePausedRebuild = true;
            _lastScreenWidth = screenWidth;
            _lastScreenHeight = screenHeight;
            _lastFontKey = fontKey;
            ClearActive();
            RecomputeLanes(screenHeight);
            _cursor = BinarySearchCursor(posSec);
            _forceRedraw = true;
        }

        var rawDelta = double.IsNaN(_lastPosSec) ? 0.0 : posSec - _lastPosSec;
        _lastPosSec = posSec;
        var seekDetected = rawDelta > SeekThreshold || rawDelta < -SeekThreshold;
        if (seekDetected)
        {
            ClearActive();
            ResetAllocators();
            _cursor = BinarySearchCursor(posSec);
            _forceRedraw = true;
        }

        var wallDelta = _paused || seekDetected || _ignoreNextWallDelta
            ? 0f
            : float.IsFinite(deltaSec) ? Math.Clamp(deltaSec, 0f, MaxWallDelta) : 0f;
        if (!_paused) _ignoreNextWallDelta = false;
        var baseSpeed = ScrollSpeed(screenWidth);
        var advanceSpeed = baseSpeed * _playbackRate;
        var scrollDuration = BaseScrollDuration / Math.Max(0.01f, _config.SpeedMultiplier);
        var maxOnScreen = EffectiveMaxOnScreen();
        var existingCount = _active.Count;
        var activated = false;
        var candidates = 0;
        var misses = 0;
        if (!_paused || _forcePausedRebuild)
        {
            // 暂停/首帧门控期间不激活、不测量新弹幕，避免首帧 Present 前初始化图集与着色器；
            // 但配置/字体缩放导致的布局重建需要在不推进墙钟的前提下从当前位置重建冻结帧的活跃项。
            while (_cursor < _entries.Count)
            {
                var entry = _entries[_cursor];
                if (entry.TimeSec > posSec) break;
                if (candidates++ >= MaxActivationCandidatesPerFrame)
                {
                    ActivationDeferred = true;
                    break;
                }
                var age = posSec - entry.TimeSec;
                var duration = entry.Mode == DanmakuMode.Scroll ? scrollDuration : FixedDuration;
                if (age >= duration)
                {
                    _cursor++;
                    continue;
                }
                if (IsHidden(entry.Mode) || entry.Mode is not (DanmakuMode.Scroll or DanmakuMode.Top or DanmakuMode.Bottom))
                {
                    _cursor++;
                    continue;
                }
                if (_active.Count >= maxOnScreen)
                {
                    _cursor++;
                    continue;
                }
                // 无空轨、超上限和隐藏项不消耗栅格预算。预算不足时不移动游标，也不占轨。
                var lane = entry.Mode switch
                {
                    DanmakuMode.Scroll => _scrollAllocator.FindAvailableLane(entry.TimeSec, baseSpeed),
                    DanmakuMode.Top => _topAllocator.FindAvailableLane(entry.TimeSec),
                    DanmakuMode.Bottom => _bottomAllocator.FindAvailableLane(entry.TimeSec),
                    _ => -1,
                };
                if (lane >= 0)
                {
                    if (isCached?.Invoke(entry) != true && misses++ >= MaxRasterMissesPerFrame)
                    {
                        ActivationDeferred = true;
                        break;
                    }
                    var width = measureWidth(entry);
                    if (float.IsFinite(width) && width > 0f)
                    {
                        Activate(entry, lane, width, posSec, screenWidth, baseSpeed);
                        activated = true;
                    }
                }
                _cursor++;
            }
        }
        _forcePausedRebuild = ActivationDeferred;

        var hadScrollActive = HasActiveScroll;
        var recycled = false;
        for (var i = _active.Count - 1; i >= 0; i--)
        {
            var item = _active[i];
            switch (item.Entry.Mode)
            {
                case DanmakuMode.Scroll:
                    // 新入轨项的初始位置已经按本帧时间补偿，不能再扣一次帧间位移。
                    if (i < existingCount) item.X -= advanceSpeed * wallDelta;
                    if (item.X < -item.Width)
                    {
                        _active.RemoveAt(i);
                        recycled = true;
                    }
                    break;
                case DanmakuMode.Top:
                case DanmakuMode.Bottom:
                    if (posSec > item.Entry.TimeSec + FixedDuration)
                    {
                        _active.RemoveAt(i);
                        recycled = true;
                    }
                    break;
                default:
                    _active.RemoveAt(i);
                    recycled = true;
                    break;
            }
        }

        var dirty = _forceRedraw ||
            activated ||
            recycled ||
            (!_paused && wallDelta > 0f && hadScrollActive);
        if (_paused && ActivationDeferred)
        {
            // 暂停重建只在最后一批提交一次完整画面，不显示中间的半张弹幕层。
            _forceRedraw = dirty;
            return false;
        }
        _forceRedraw = false;
        return dirty;
    }

    /// <summary>
    /// 下一次时间轴需要唤醒的视频位置（毫秒）：下一待激活弹幕或活跃固定弹幕到期点，无则 null；
    /// 待激活条目会跳过隐藏与不支持的弹幕类型。调用方挂起前仍必须先检查 <see cref="HasActiveScroll"/> 与
    /// <see cref="Paused"/>：滚动弹幕需按帧唤醒，暂停时不应调度。
    /// </summary>
    public long? NextWakePositionMs
    {
        get
        {
            if (!_config.Enabled || AllModesHidden) return null;
            long? fixedExpiry = null;
            foreach (var item in _active)
            {
                if (item.Entry.Mode is not (DanmakuMode.Top or DanmakuMode.Bottom)) continue;
                // 固定弹幕回收条件是 posSec > entry.TimeSec + FixedDuration，+1ms 确保唤醒时已满足严格大于。
                var expire = Math.Ceiling(
                    (item.Entry.TimeSec + FixedDuration + _config.TimeOffsetSec) * 1000.0) + 1.0;
                if (!TryWakeMilliseconds(expire, out var expireMs)) continue;
                if (fixedExpiry is null || expireMs < fixedExpiry.Value) fixedExpiry = expireMs;
            }

            long? nextActivation = null;
            var speed = Math.Max(0.01, _config.SpeedMultiplier);
            var lookBack = Math.Max(BaseScrollDuration / speed, FixedDuration);
            // 游标在同一段播放中只会前进。跳过的隐藏条目不会重新变为候选，末尾也可缓存。
            var i = Math.Max(_cursor, _wakeSearchStart);
            for (; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                if (IsHidden(entry.Mode)) continue;
                if (entry.Mode is not (DanmakuMode.Scroll or DanmakuMode.Top or DanmakuMode.Bottom)) continue;
                if (!double.IsNaN(_lastPosSec) && entry.TimeSec + lookBack < _lastPosSec) continue;
                var wake = Math.Ceiling((entry.TimeSec + _config.TimeOffsetSec) * 1000.0);
                if (!TryWakeMilliseconds(wake, out var wakeMs)) continue;
                nextActivation = wakeMs;
                break;
            }
            _wakeSearchStart = i;

            if (fixedExpiry is null) return nextActivation;
            if (nextActivation is null) return fixedExpiry;
            return Math.Min(fixedExpiry.Value, nextActivation.Value);
        }
    }

    private static bool TryWakeMilliseconds(double value, out long milliseconds)
    {
        milliseconds = 0;
        if (double.IsNaN(value) || double.IsInfinity(value)) return false;
        if (value <= 0)
        {
            milliseconds = 0;
            return true;
        }
        if (value >= MaxScheduleWakeMs) return false;
        milliseconds = (long)value;
        return true;
    }

    public float LaneY(DanmakuMode mode, int lane, float screenHeight)
    {
        return mode == DanmakuMode.Bottom
            ? screenHeight - (lane + 1) * _laneHeight
            : lane * _laneHeight;
    }

    public float EffectiveFontSp() => _config.FontSize > 0f ? _config.FontSize : DefaultFontSp;

    private void Activate(DanmakuEntry entry, int lane, float width, double posSec, float screenWidth, float baseSpeed)
    {
        switch (entry.Mode)
        {
            case DanmakuMode.Scroll:
            {
                // 轨道占用与命中间隔按弹幕自身时间而非当前播放位置计算，保证 seek/卡顿迟激活时位置与剩余寿命正确。
                var initialX = (float)(screenWidth - (posSec - entry.TimeSec) * baseSpeed);
                if (!float.IsFinite(initialX)) return;
                _scrollAllocator.Occupy(lane, entry.TimeSec, width);
                _active.Add(new ActiveDanmaku(entry, lane, width, initialX));
                return;
            }
            case DanmakuMode.Top:
            {
                _topAllocator.Occupy(lane, entry.TimeSec, FixedDuration);
                _active.Add(new ActiveDanmaku(entry, lane, width, (screenWidth - width) * 0.5f));
                return;
            }
            case DanmakuMode.Bottom:
            {
                _bottomAllocator.Occupy(lane, entry.TimeSec, FixedDuration);
                _active.Add(new ActiveDanmaku(entry, lane, width, (screenWidth - width) * 0.5f));
                return;
            }
        }
    }

    private void ClearActive()
    {
        // 换数据、跳转、视口重建或过滤方式变化时，允许从新游标重新查找。
        _wakeSearchStart = 0;
        ActivationDeferred = false;
        _active.Clear();
    }

    private void ResetAllocators()
    {
        _scrollAllocator.Reset();
        _topAllocator.Reset();
        _bottomAllocator.Reset();
    }

    private void RecomputeLanes(float screenHeight)
    {
        _laneHeight = FontPx * LineHeightFactor;
        var usable = screenHeight * _config.DisplayArea;
        _laneCount = Math.Max(1, (int)(usable / _laneHeight));
        _scrollAllocator = new ScrollLaneAllocator(_laneCount);
        _topAllocator = new FixedLaneAllocator(_laneCount);
        _bottomAllocator = new FixedLaneAllocator(_laneCount);
    }

    private bool AllModesHidden => _config.HideScroll && _config.HideTop && _config.HideBottom;

    private bool IsHidden(DanmakuMode mode) => mode switch
    {
        DanmakuMode.Scroll => _config.HideScroll,
        DanmakuMode.Top => _config.HideTop,
        DanmakuMode.Bottom => _config.HideBottom,
        _ => true,
    };

    private float ScrollSpeed(float screenWidth) =>
        (float)(screenWidth * Math.Max(0.01, _config.SpeedMultiplier) / BaseScrollDuration);

    private int EffectiveMaxOnScreen() =>
        _config.MaxOnScreen <= 0
            ? MaxOnScreenHardLimit
            : Math.Min(_config.MaxOnScreen, MaxOnScreenHardLimit);

    private long CurrentFontKey()
    {
        var fontBits = (uint)BitConverter.SingleToInt32Bits(EffectiveFontSp());
        var scaleBits = (uint)BitConverter.SingleToInt32Bits(_pxPerSp);
        return ((long)fontBits << 32) | scaleBits;
    }

    private int BinarySearchCursor(double posSec)
    {
        var speed = Math.Max(0.01, _config.SpeedMultiplier);
        var lookBackDuration = Math.Max(BaseScrollDuration / speed, FixedDuration);
        var target = posSec - lookBackDuration;
        var lo = 0;
        var hi = _entries.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (_entries[mid].TimeSec < target) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    private static bool NeedsActiveRebuild(DanmakuRenderConfig old, DanmakuRenderConfig config) =>
        old.Enabled != config.Enabled ||
        old.FontSize != config.FontSize ||
        old.DisplayArea != config.DisplayArea ||
        old.SpeedMultiplier != config.SpeedMultiplier ||
        old.StrokeWidth != config.StrokeWidth ||
        old.HideScroll != config.HideScroll ||
        old.HideTop != config.HideTop ||
        old.HideBottom != config.HideBottom ||
        old.TimeOffsetSec != config.TimeOffsetSec ||
        old.MaxOnScreen != config.MaxOnScreen;
}
