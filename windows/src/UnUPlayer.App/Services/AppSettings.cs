using System.Text.Json.Serialization;
using UnUPlayer.App.AniRss;
using UnUPlayer.App.Danmaku;
using UnUPlayer.App.Library;
using UnUPlayer.App.Player;
using UnUPlayer.App.Schedule;

namespace UnUPlayer.App.Services;

public sealed class AppSettings
{
    public int Version { get; set; } = 1;
    public bool DisclaimerAccepted { get; set; }
    public ThemeSettings Theme { get; set; } = new();
    public GeneralSettings General { get; set; } = new();
    public NetworkSettings Network { get; set; } = new();
    public WindowSettings Window { get; set; } = new();
    public WindowSettings PlayerWindow { get; set; } = new() { Height = 720 };
    public SubtitleSettings Subtitle { get; set; } = new();
    public LibrarySettings Library { get; set; } = new();
    public DanmakuSettings Danmaku { get; set; } = new();
    public PlaybackSettings Playback { get; set; } = new();
    public ScheduleSettings Schedule { get; set; } = new();
    public AniRssSettings AniRss { get; set; } = new();
    public GatewaySettings Gateway { get; set; } = new();
    public BangumiSourceSettings BangumiSource { get; set; } = new();

    public void Normalize()
    {
        Theme ??= new ThemeSettings();
        General ??= new GeneralSettings();
        General.MediaServerDeviceId = (General.MediaServerDeviceId ?? string.Empty).Trim();
        General.LogLevel = AppLogLevels.Normalize(General.LogLevel);
        General.MpvLogLevel = MpvLogLevels.Normalize(General.MpvLogLevel);
        General.StartupPage = General.StartupPage switch
        {
            "library" or "schedule" or "recent" => General.StartupPage,
            _ => "sources",
        };
        General.BrowserSort = General.BrowserSort switch
        {
            "name_asc" or "name_desc" or "modified_asc" or "modified_desc" or "size_asc" or "size_desc" => General.BrowserSort,
            _ => "default",
        };
        Network ??= new NetworkSettings();
        if (Network.WebDavSeasonFolderPattern is null or { Length: > 128 } ||
            Network.WebDavSeasonFolderPattern.Any(char.IsControl))
        {
            Network.WebDavAutoEnterSeasonFolder = false;
            Network.WebDavSeasonFolderPattern = NetworkSettings.DefaultSeasonFolderPattern;
        }
        Network.Normalize();
        Window ??= new WindowSettings();
        PlayerWindow ??= new WindowSettings { Height = 720 };
        Window.Normalize();
        PlayerWindow.Normalize();
        Subtitle ??= new SubtitleSettings();
        Library ??= new LibrarySettings();
        Danmaku ??= new DanmakuSettings();
        Playback ??= new PlaybackSettings();
        Schedule ??= new ScheduleSettings();
        AniRss ??= new AniRssSettings();
        Gateway ??= new GatewaySettings();
        BangumiSource ??= new BangumiSourceSettings();
        Theme.Normalize();
        Library.Normalize();
        Subtitle.Normalize();
        Danmaku.Normalize();
        Playback.Normalize();
        AniRss.Normalize();
        Gateway.Normalize();
        BangumiSource.Normalize();
    }
}

/// <summary>播放结束行为：仅存在下一项且允许自动下一集时由自然播完（EOF）触发切换。</summary>
public static class PlaybackEndBehaviors
{
    public const string AutoNext = "autoNext";
    public const string Pause = "pause";

    public static string Normalize(string? value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Equals(AutoNext, StringComparison.OrdinalIgnoreCase)) return AutoNext;
        if (trimmed.Equals(Pause, StringComparison.OrdinalIgnoreCase)) return Pause;
        return AutoNext;
    }

    public static bool IsAutoNext(string? value) =>
        string.Equals(Normalize(value), AutoNext, StringComparison.Ordinal);

    public static string Label(string? value) =>
        IsAutoNext(value) ? "自动下一集" : "播完暂停";
}

public sealed class PlaybackSettings
{
    internal static IReadOnlyList<int> SeekSteps { get; } = [3, 5, 10, 15, 30, 60];
    internal static IReadOnlyList<int> HoldSpeedsPercent { get; } = [150, 200, 250, 300, 350, 400];
    internal const int DefaultSeekStepSeconds = 5;
    internal const int DefaultHoldSpeedPercent = 200;

    [JsonConverter(typeof(TolerantInt32JsonConverter))]
    public int SeekStepSeconds { get; set; } = DefaultSeekStepSeconds;

    [JsonConverter(typeof(TolerantInt32JsonConverter))]
    public int HoldSpeedPercent { get; set; } = DefaultHoldSpeedPercent;

    [JsonConverter(typeof(TolerantStringJsonConverter))]
    public string EndBehavior { get; set; } = PlaybackEndBehaviors.AutoNext;

    /// <summary>mpv hwdec 解码模式：auto-safe/d3d11va/d3d11va-copy/no（旧值 auto 归一为 auto-safe）。</summary>
    [JsonConverter(typeof(TolerantStringJsonConverter))]
    public string Hwdec { get; set; } = PlaybackOptions.DefaultHwdec;

    /// <summary>mpv ao 音频后端：空=自动，wasapi=Windows WASAPI。</summary>
    [JsonConverter(typeof(TolerantStringJsonConverter))]
    public string AudioOutput { get; set; } = PlaybackOptions.DefaultAudioOutput;

    /// <summary>mpv audio-device 设备名：空=自动；修改在关闭并重新打开播放器窗口后生效。</summary>
    [JsonConverter(typeof(TolerantStringJsonConverter))]
    public string AudioDevice { get; set; } = PlaybackOptions.DefaultAudioDevice;

    /// <summary>内存缓存总预算（MiB），不写盘；前向 3/4 + 回缓存 1/4；下一次打开播放器窗口生效。</summary>
    [JsonConverter(typeof(TolerantInt32JsonConverter))]
    public int CacheSizeMiB { get; set; } = PlaybackOptions.DefaultCacheSizeMiB;

    /// <summary>缓存时长（秒）；下一次打开播放器窗口生效。</summary>
    [JsonConverter(typeof(TolerantInt32JsonConverter))]
    public int CacheSecs { get; set; } = PlaybackOptions.DefaultCacheSecs;

    public bool ReduceLocalReadAhead { get; set; } = true;

    public void Normalize()
    {
        if (!SeekSteps.Contains(SeekStepSeconds)) SeekStepSeconds = DefaultSeekStepSeconds;
        if (!HoldSpeedsPercent.Contains(HoldSpeedPercent)) HoldSpeedPercent = DefaultHoldSpeedPercent;
        EndBehavior = PlaybackEndBehaviors.Normalize(EndBehavior);
        Hwdec = PlaybackOptions.NormalizeHwdec(Hwdec);
        AudioOutput = PlaybackOptions.NormalizeAudioOutput(AudioOutput);
        AudioDevice = PlaybackOptions.NormalizeAudioDeviceForOutput(AudioOutput, AudioDevice);
        CacheSizeMiB = PlaybackOptions.NormalizeCacheSize(CacheSizeMiB);
        CacheSecs = PlaybackOptions.NormalizeCacheSecs(CacheSecs);
    }
}

/// <summary>时间表设置：历史季度浏览时隐藏剧场版电影（默认显示全部动画）。</summary>
public sealed class ScheduleSettings
{
    public bool HideTheatrical { get; set; }
}

public sealed class ThemeSettings
{
    public string PresetId { get; set; } = "starry";
    public string Mode { get; set; } = "dark";
    public string Background { get; set; } = "#0B0D12";
    public string Accent { get; set; } = "#6E8BFF";
    public string Accent2 { get; set; } = "#56D6FF";
    public string Material { get; set; } = "mica";
    public int Glass { get; set; } = 62;
    public double Radius { get; set; } = 12;
    public string Density { get; set; } = "standard";
    public string Nav { get; set; } = "sidebar";
    public string Font { get; set; } = "modern";
    public string Card { get; set; } = "soft";
    public string Motion { get; set; } = "standard";
    public string Player { get; set; } = "gradient";

    public void Normalize()
    {
        if (Mode is not ("dark" or "light" or "system")) Mode = "dark";
        if (Material is not ("mica" or "acrylic" or "solid" or "gradient")) Material = "mica";
        if (Density is not ("compact" or "standard" or "relaxed")) Density = "standard";
        if (Nav is not ("sidebar" or "top")) Nav = "sidebar";
        if (Font is not ("modern" or "rounded" or "editorial")) Font = "modern";
        if (Card is not ("soft" or "outline" or "glass")) Card = "soft";
        if (Motion is not ("subtle" or "standard" or "expressive")) Motion = "standard";
        if (Player is not ("gradient" or "glass" or "minimal")) Player = "gradient";
        if (!ThemePresets.IsHex(Background)) Background = "#0B0D12";
        if (!ThemePresets.IsHex(Accent)) Accent = "#6E8BFF";
        if (!ThemePresets.IsHex(Accent2)) Accent2 = "#56D6FF";
        Glass = Math.Clamp(Glass, 0, 100);
        Radius = Math.Clamp(Radius, 0, 24);
    }
}

public sealed class GeneralSettings
{
    [JsonConverter(typeof(TolerantStringJsonConverter))]
    public string StartupPage { get; set; } = "sources";
    [JsonConverter(typeof(TolerantStringJsonConverter))]
    public string BrowserSort { get; set; } = "default";
    public bool ShowBreadcrumbs { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public bool EnableLogs { get; set; }
    /// <summary>程序日志级别：error/warn/info/debug/trace，默认 info。</summary>
    [JsonConverter(typeof(TolerantStringJsonConverter))]
    public string LogLevel { get; set; } = AppLogLevels.Info;
    /// <summary>mpv 内核日志级别：error/warn/info/v/debug/trace，默认 info；开启应用日志或 --mpv-log 时写 mpv.log。</summary>
    [JsonConverter(typeof(TolerantStringJsonConverter))]
    public string MpvLogLevel { get; set; } = MpvLogLevels.Info;
    public string MediaServerDeviceId { get; set; } = string.Empty;
}

public sealed class NetworkSettings
{
    public const string DefaultSeasonFolderPattern = "Season*";
    public const string DefaultWebDavSearchScope = "current_with_depth";
    public const int DefaultWebDavSearchDepthLimit = 3;
    public const int DefaultWebDavSearchTimeoutSeconds = 30;
    public const int DefaultWebDavSearchRequestIntervalMs = 100;
    public const int DefaultWebDavSearchMaxResults = 500;

    public bool WebDavAutoEnterSeasonFolder { get; set; }
    public string WebDavSeasonFolderPattern { get; set; } = DefaultSeasonFolderPattern;

    public bool WebDavEnableSearch { get; set; } = true;
    [JsonConverter(typeof(TolerantStringJsonConverter))]
    public string WebDavSearchScope { get; set; } = DefaultWebDavSearchScope;
    [JsonConverter(typeof(TolerantInt32JsonConverter))]
    public int WebDavSearchDepthLimit { get; set; } = DefaultWebDavSearchDepthLimit;
    public bool WebDavSearchIncludeFolders { get; set; } = true;
    public bool WebDavSearchIncludeVideos { get; set; } = true;
    [JsonConverter(typeof(TolerantInt32JsonConverter))]
    public int WebDavSearchTimeoutSeconds { get; set; } = DefaultWebDavSearchTimeoutSeconds;
    [JsonConverter(typeof(TolerantInt32JsonConverter))]
    public int WebDavSearchRequestIntervalMs { get; set; } = DefaultWebDavSearchRequestIntervalMs;
    [JsonConverter(typeof(TolerantInt32JsonConverter))]
    public int WebDavSearchMaxResults { get; set; } = DefaultWebDavSearchMaxResults;

    /// <summary>允许 TLS 校验降级（自签证书等）；默认关闭，开启后播放内核与 HTTP 客户端共享语义。</summary>
    public bool AllowTlsInsecure { get; set; }

    public void Normalize()
    {
        if (WebDavSearchScope is not ("current_directory" or "current_with_depth" or "global"))
            WebDavSearchScope = DefaultWebDavSearchScope;
        if (WebDavSearchDepthLimit is < 1 or > 10)
            WebDavSearchDepthLimit = DefaultWebDavSearchDepthLimit;
        if (WebDavSearchTimeoutSeconds is not (0 or 10 or 30 or 60))
            WebDavSearchTimeoutSeconds = DefaultWebDavSearchTimeoutSeconds;
        WebDavSearchRequestIntervalMs = Math.Clamp(WebDavSearchRequestIntervalMs, 0, 1000);
        if (WebDavSearchMaxResults is < 50 or > 2000)
            WebDavSearchMaxResults = DefaultWebDavSearchMaxResults;
        if (!WebDavSearchIncludeFolders && !WebDavSearchIncludeVideos)
        {
            WebDavSearchIncludeFolders = true;
            WebDavSearchIncludeVideos = true;
        }
    }
}

public sealed class WindowSettings
{
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; } = 1280;
    public int Height { get; set; } = 800;
    public bool HasPosition { get; set; }
    public bool Maximized { get; set; }

    public void Normalize()
    {
        X = Math.Clamp(X, -1_000_000, 1_000_000);
        Y = Math.Clamp(Y, -1_000_000, 1_000_000);
        Width = Math.Clamp(Width, 0, 1_000_000);
        Height = Math.Clamp(Height, 0, 1_000_000);
    }
}

public sealed class SubtitleSettings
{
    /// <summary>无内嵌字幕时自动加载同目录同名外挂字幕（本地/WebDAV/SMB）。</summary>
    public bool AutoLoadSibling { get; set; } = true;

    /// <summary>同目录字幕语言偏好：sc=简中优先 / tc=繁中优先 / none=严格同名。</summary>
    public string LanguagePreference { get; set; } = "sc";

    /// <summary>内嵌字幕样式：sub-font，空字符串使用 mpv 默认字体。</summary>
    public string Font { get; set; } = string.Empty;

    /// <summary>是否启用数据根 fonts/ 下导入的字幕字体（sub-fonts-dir）。</summary>
    public bool UseImportedFonts { get; set; }

    /// <summary>内嵌字幕样式：sub-scale，范围 0.5..4.0。</summary>
    public double Scale { get; set; } = SubtitleStyle.DefaultScale;

    /// <summary>内嵌字幕样式：sub-color，格式 #AARRGGBB。</summary>
    public string Color { get; set; } = SubtitleStyle.DefaultColor;

    /// <summary>内嵌字幕样式：sub-border-size，范围 0..6。</summary>
    public double BorderSize { get; set; } = SubtitleStyle.DefaultBorderSize;

    /// <summary>内嵌字幕样式：sub-bold。</summary>
    public bool Bold { get; set; }

    /// <summary>内嵌字幕样式：sub-ass-override，取值 no/yes/force/scale。</summary>
    public string StyleOverride { get; set; } = SubtitleStyle.DefaultStyleOverride;

    /// <summary>默认字幕轨匹配正则；空字符串表示不自动选轨。</summary>
    public string DefaultSubtitleTrackPattern { get; set; } = PlayerTrackPattern.DefaultSubtitlePattern;

    /// <summary>默认音轨匹配正则；空字符串表示不自动选轨。</summary>
    public string DefaultAudioTrackPattern { get; set; } = PlayerTrackPattern.DefaultAudioPattern;

    public void Normalize()
    {
        if (LanguagePreference is not ("sc" or "tc" or "none")) LanguagePreference = "sc";
        Font = SubtitleStyle.NormalizeFont(Font);
        Scale = SubtitleStyle.NormalizeScale(Scale);
        Color = SubtitleStyle.NormalizeColor(Color);
        BorderSize = SubtitleStyle.NormalizeBorderSize(BorderSize);
        StyleOverride = SubtitleStyle.NormalizeStyleOverride(StyleOverride);
        DefaultSubtitleTrackPattern = NormalizePattern(DefaultSubtitleTrackPattern, PlayerTrackPattern.DefaultSubtitlePattern);
        DefaultAudioTrackPattern = NormalizePattern(DefaultAudioTrackPattern, PlayerTrackPattern.DefaultAudioPattern);
    }

    private const int MaxStoredPatternLength = PlayerTrackPattern.MaxPatternLength;

    private static string NormalizePattern(string? value, string fallback)
    {
        var pattern = (value ?? fallback).Trim();
        return pattern.Length > MaxStoredPatternLength ? pattern[..MaxStoredPatternLength] : pattern;
    }
}

public sealed class LibrarySettings
{
    internal const int DefaultPosterCacheMiB = 256;
    private int _posterCacheMiB = DefaultPosterCacheMiB;

    /// <summary>所有海报下载器在发布新文件时读取同一预算，旧设置沿用 256 MiB。</summary>
    [JsonConverter(typeof(TolerantInt32JsonConverter))]
    public int PosterCacheMiB
    {
        get => Volatile.Read(ref _posterCacheMiB);
        set => Volatile.Write(ref _posterCacheMiB, value is >= 50 and <= 2000 ? value : DefaultPosterCacheMiB);
    }

    /// <summary>在线功能总开关，控制时间表和主动匹配。单独开启不会触发扫描后的批量联网。</summary>
    public bool RecognizeAnime { get; set; } = true;

    /// <summary>旧版二进制开关；保留用于读取旧设置，并与 ScrapeTriggerMode 同步。</summary>
    public bool ScrapeAnchorsAfterScan { get; set; }

    /// <summary>在线刮削触发模式：LAZY 详情页 / SCAN_ALL 扫描后全面补 / SCAN_ANCHOR_ONLY 扫描后基础补。</summary>
    [JsonConverter(typeof(TolerantStringJsonConverter))]
    public string ScrapeTriggerMode { get; set; } = string.Empty;

    /// <summary>扫描后批量刮削并发（1–4）；详情页单部恒为 1。</summary>
    [JsonConverter(typeof(TolerantInt32JsonConverter))]
    public int ScrapeConcurrency { get; set; } = 1;

    /// <summary>搜索结果唯一且年份相符时直接应用，即使标题不完全相同。</summary>
    public bool ScrapeUniqueAutoApply { get; set; } = true;

    // Windows 沿用原有的四路单集读取、十六层目录和十分钟限时，默认不主动延迟请求。
    [JsonConverter(typeof(TolerantInt32JsonConverter))]
    public int ScanConcurrency { get; set; } = 4;
    [JsonConverter(typeof(TolerantInt32JsonConverter))]
    public int ScanDepth { get; set; } = 16;
    [JsonConverter(typeof(TolerantInt32JsonConverter))]
    public int ScanTimeoutSeconds { get; set; } = 600;
    [JsonConverter(typeof(TolerantInt32JsonConverter))]
    public int ScanRequestIntervalMs { get; set; }

    // 仅记录刮削库标识，不将目录和凭据写入设置。
    [JsonConverter(typeof(TolerantStringJsonConverter))]
    public string DefaultLibraryId { get; set; } = "";

    /// <summary>时间表主动搜索最近关键词（最多 12 条）。</summary>
    public List<string> ScheduleSearchHistory { get; set; } = [];

    /// <summary>本地番剧详情剧集列表是否显示本地集照。</summary>
    public bool ShowEpisodeThumbnails { get; set; } = true;

    public bool PreferSeasonPoster { get; set; } = true;
    public bool BadgeShowSeason1 { get; set; } = true;

    /// <summary>打开本地番剧详情或切换季后自动生成缺失的本地集照（默认关闭）。</summary>
    public bool AutoGenerateEpisodeThumbnails { get; set; }

    /// <summary>番剧库扫描成功后自动执行 WAL 截断，避免日志文件持续增长。</summary>
    public bool WalAutoCheckpoint { get; set; } = true;

    /// <summary>本地集照抽帧位置模式：percent（时长百分比）或 seconds（固定秒数）。</summary>
    [JsonConverter(typeof(TolerantStringJsonConverter))]
    public string EpisodeThumbnailPositionMode { get; set; } = EpisodeThumbnailPolicy.ModePercent;

    /// <summary>本地集照百分比抽帧位置（0..50，默认 10）。</summary>
    [JsonConverter(typeof(TolerantInt32JsonConverter))]
    public int EpisodeThumbnailPercent { get; set; } = EpisodeThumbnailPolicy.DefaultPercent;

    /// <summary>本地集照固定秒数抽帧位置（1..3600，默认 30；短视频回落 10%）。</summary>
    [JsonConverter(typeof(TolerantInt32JsonConverter))]
    public int EpisodeThumbnailSeconds { get; set; } = EpisodeThumbnailPolicy.DefaultSeconds;

    public void Normalize()
    {
        DefaultLibraryId = Guid.TryParseExact(DefaultLibraryId, "N", out var root) ? root.ToString("N") : "";
        if (ScanConcurrency is < 1 or > 8) ScanConcurrency = 4;
        if (ScanDepth is < 1 or > 32) ScanDepth = 16;
        if (ScanTimeoutSeconds is < 60 or > 1800) ScanTimeoutSeconds = 600;
        ScanRequestIntervalMs = Math.Clamp(ScanRequestIntervalMs, 0, 2000);
        var scrapeMode = LibraryScrapeTrigger.Normalize(ScrapeTriggerMode, ScrapeAnchorsAfterScan);
        ScrapeTriggerMode = scrapeMode;
        ScrapeAnchorsAfterScan = LibraryScrapeTrigger.RunsAfterScan(scrapeMode);
        if (ScrapeConcurrency is < 1 or > 4) ScrapeConcurrency = 1;
        ScheduleSearchHistory = ScheduleSearchHistoryPolicy
            .Normalize(ScheduleSearchHistory, ScheduleSearchHistoryPolicy.DefaultLimit)
            .ToList();
        EpisodeThumbnailPositionMode = EpisodeThumbnailPolicy.NormalizeMode(EpisodeThumbnailPositionMode);
        EpisodeThumbnailPercent = EpisodeThumbnailPolicy.NormalizePercent(EpisodeThumbnailPercent);
        EpisodeThumbnailSeconds = EpisodeThumbnailPolicy.NormalizeSeconds(EpisodeThumbnailSeconds);
    }
}

/// <summary>
/// 弹幕显示与弹弹play 接入设置。AppSecret 只保存平台密文（unu-sec:v2:），
/// 明文不进入设置 JSON、日志或界面回显；字段语义与 Android 端 SettingsState 对齐。
/// </summary>
public sealed class DanmakuSettings
{
    public const string AppSecretPurpose = "dandanplay:app-secret";

    public bool Enabled { get; set; } = true;
    public bool UseProxy { get; set; } = true;
    public string AppId { get; set; } = string.Empty;
    public string AppSecretProtected { get; set; } = string.Empty;
    public bool ShowMatchToast { get; set; }
    public bool AutoManualMatch { get; set; } = true;
    public double Opacity { get; set; } = 1.0;
    public double FontSize { get; set; } = 0.0;
    public double DisplayArea { get; set; } = 1.0;
    public double SpeedMultiplier { get; set; } = 1.0;
    public int MaxOnScreen { get; set; } = 0;

    // 与 Android 相同，常用密度可逐条调节。旧版较大的手动值也保留可见和可调。
    internal static int DensitySliderLimit(int stored) =>
        Math.Clamp(stored, 300, DanmakuRenderEngine.MaxOnScreenHardLimit);
    public double StrokeWidth { get; set; } = 2.0;
    public double TimeOffsetSec { get; set; } = 0.0;
    public bool HideScroll { get; set; }
    public bool HideTop { get; set; }
    public bool HideBottom { get; set; }
    // 旧版本的 HASH 只允许本地文件。远程来源需额外开启，节目覆盖也不能绕过。
    public bool AllowRemoteHash { get; set; }
    // 旧授权仅覆盖 WebDAV 和 SMB，不能默认扩展到媒体服务器。
    public bool AllowMediaServerHash { get; set; }
    public string MatchPriority { get; set; } = DanmakuMatcher.DefaultMatchOrderText;
    public string TmdbIdPattern { get; set; } = DanmakuMatcher.DefaultTmdbIdPattern;

    public void Normalize()
    {
        AppId = SanitizeText(AppId, 256);
        var protectedSecret = SanitizeText(AppSecretProtected, 8192);
        // 只接受平台密文；旧版本或手写 JSON 中的明文密钥一律丢弃，等待用户重新输入。
        AppSecretProtected = SecretVault.IsProtected(protectedSecret) ? protectedSecret : string.Empty;
        Opacity = ClampFinite(Opacity, 0.2, 1.0, 1.0);
        FontSize = ClampFinite(FontSize, 0.0, 48.0, 0.0);
        DisplayArea = ClampFinite(DisplayArea, 0.3, 1.0, 1.0);
        SpeedMultiplier = ClampFinite(SpeedMultiplier, 0.5, 2.0, 1.0);
        MaxOnScreen = Math.Clamp(MaxOnScreen, 0, DanmakuRenderEngine.MaxOnScreenHardLimit);
        StrokeWidth = ClampFinite(StrokeWidth, 0.0, 6.0, 2.0);
        TimeOffsetSec = ClampFinite(TimeOffsetSec, -5.0, 5.0, 0.0);
        MatchPriority = NormalizeMatchPriority(MatchPriority);
        var pattern = (TmdbIdPattern ?? string.Empty).Trim();
        TmdbIdPattern = DanmakuMatcher.IsValidTmdbMatchPattern(pattern)
            ? pattern
            : DanmakuMatcher.DefaultTmdbIdPattern;
    }

    public DanmakuRenderConfig ToRenderConfig() => new(
        Enabled,
        (float)Opacity,
        (float)FontSize,
        (float)DisplayArea,
        (float)SpeedMultiplier,
        (float)StrokeWidth,
        HideScroll,
        HideTop,
        HideBottom,
        TimeOffsetSec,
        MaxOnScreen);

    public DanmakuMatchConfig ToMatchConfig() => new(
        DanmakuMatcher.ParseMatchOrder(MatchPriority),
        TmdbIdPattern);

    public DanmakuSettings Clone() => (DanmakuSettings)MemberwiseClone();

    private static double ClampFinite(double value, double min, double max, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    private static string SanitizeText(string? value, int maxLength)
    {
        var text = value ?? string.Empty;
        if (text.Any(char.IsControl))
        {
            text = new string(text.Where(ch => !char.IsControl(ch)).ToArray());
        }
        text = text.Trim();
        return text.Length > maxLength ? text[..maxLength] : text;
    }

    private static string NormalizeMatchPriority(string? value)
    {
        // 字段缺失时由属性初值迁移。显式空串表示用户关闭所有自动匹配方式。
        if (value is null) return DanmakuMatcher.DefaultMatchOrderText;
        var raw = value.Trim();
        if (raw.Length == 0) return string.Empty;
        var parsed = DanmakuMatcher.ParseMatchOrder(raw);
        if (parsed.Count == 0)
        {
            parsed = DanmakuMatcher.ParseMatchOrder(DanmakuMatcher.DefaultMatchOrderText);
        }
        return string.Join(",", parsed.Select(method => method switch
        {
            DanmakuMatchMethod.TmdbDatabase => "TMDB_DATABASE",
            DanmakuMatchMethod.TmdbPath => "TMDB_PATH",
            DanmakuMatchMethod.Hash => "HASH",
            DanmakuMatchMethod.FilenameSearch => "FILENAME_SEARCH",
            _ => method.ToString().ToUpperInvariant(),
        }));
    }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AppSettings))]
internal partial class SettingsJsonContext : JsonSerializerContext
{
}
