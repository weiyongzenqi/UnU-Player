package io.github.weiyongzenqi.unuplayer.domain

import kotlinx.coroutines.flow.StateFlow
import io.github.weiyongzenqi.unuplayer.core.player.HdrMode
import io.github.weiyongzenqi.unuplayer.danmaku.model.DanmakuConfig
import io.github.weiyongzenqi.unuplayer.danmaku.model.toSupportedDanmakuEngineType
import io.github.weiyongzenqi.unuplayer.danmaku.source.DanmakuMatchMethod
import io.github.weiyongzenqi.unuplayer.library.EpisodeThumbPositionMode
import io.github.weiyongzenqi.unuplayer.library.PosterWallSort
import io.github.weiyongzenqi.unuplayer.bangumi.BangumiEndpointConfig
import io.github.weiyongzenqi.unuplayer.bangumi.BangumiSourcePreset
import io.github.weiyongzenqi.unuplayer.bangumi.resolveBangumiEndpoints

/**
 * 设置状态。持久化到 Storage, UI 双向绑定。
 *
 * recognizeAnime(番剧识别开关, P1-7)是 UnU-Player 新增设计:
 * - 开: 视频加载后尝试匹配番剧(P2 接 Bangumi/弹弹play)
 * - 关: 纯播放器模式, 不发任何番剧相关网络请求
 * 是弹幕/评论/元数据模块的上游总闸(见 DESIGN.md §11.7)。
 */

/** 番剧识别关闭时统一提示文案：纯播放器模式，不发起任何番剧在线请求。 */
const val RECOGNIZE_ANIME_DISABLED_MESSAGE = "番剧识别已关闭，请先在设置中开启"

/** 默认音轨/字幕匹配正则(自动选轨)。空 pattern = 不自动选; 匹配轨道的 title+lang。 */
internal const val DEFAULT_AUDIO_TRACK_PATTERN = "ja-Jpan-JP|Japanese|日本語|日语|日文|\\bja\\b|\\bjpn\\b"
internal const val DEFAULT_SUBTITLE_TRACK_PATTERN =
    "zh-Hans-cn|zh-Hans|Simplified Chinese|简体|简中|中文字幕|\\bchs\\b|\\bsc\\b|zh_CN|zho|chi"
const val DESKTOP_GPU_RENDERING_KEY = "desktopGpuRendering"

/** 弹幕匹配方式默认优先级(启用的方式按尝试顺序, 未列出=禁用)。 */
val DEFAULT_DANMAKU_MATCH_PRIORITY: List<String> = listOf(
    DanmakuMatchMethod.TMDB_DATABASE.name,
    DanmakuMatchMethod.TMDB_PATH.name,
    DanmakuMatchMethod.HASH.name,
)

/** 桌面端主导航布局(仅桌面端生效; Android 固定底部导航)。 */
enum class DesktopLayout { SIDEBAR, TOP_TABS }

/** 应用完成启动后的默认内容首页。 */
enum class StartupHome { MEDIA_SOURCE, SCHEDULE, ANIME, RECENT }

/** 播放到文件末尾时的会话策略。 */
enum class PlaybackEndBehavior(val label: String) {
    AUTO_NEXT("自动下一集"),
    PAUSE("播完暂停"),
}

/** 在线刮削触发模式(设置项 scrapeTriggerMode)。 */
enum class ScrapeTriggerMode(val label: String) {
    /** 打开详情页自动尝试刮该部缺项(默认; 单部恒并发 1)。 */
    LAZY("详情页"),
    /** 锚点库扫描后补缺，包含只有简介或 TMDB 身份缺失的番剧。 */
    SCAN_ALL("扫描后全面补"),
    /** 锚点库扫描后批量补基础信息，保留旧名称兼容持久化设置。 */
    SCAN_ANCHOR_ONLY("扫描后基础补"),
}

data class BangumiDataSourceSettings(
    val preset: BangumiSourcePreset = BangumiSourcePreset.GATEWAY,
    val customSiteBaseUrl: String = "https://bgm.tv",
    val customApiBaseUrl: String = "https://api.bgm.tv",
    val customNextApiBaseUrl: String = "https://next.bgm.tv/p1",
    val customImageBaseUrl: String = "https://lain.bgm.tv",
    /** 已确认风险的完整端点 identity；切换镜像或修改任一端点后必须重新确认。 */
    val thirdPartyDisclaimerAcceptedFor: String = "",
)

data class SettingsState(
    // === 番剧识别 ===
    val recognizeAnime: Boolean = true,
    val gatewayPreferredIps: String = "",
    val gatewayIpv6Enabled: Boolean = false,
    /** 自定义网关基础地址（HTTPS origin + 可选路径前缀）；空串=内置网关。需重启生效。 */
    val gatewayBaseUrl: String = "",
    val gatewayApiKey: String = "",
    val bangumiDataSource: BangumiDataSourceSettings = BangumiDataSourceSettings(),

    // === 在线刮削(无锚点/缺元数据番剧补全, 见 .claude/plans/online-scraping-2026-08-06.md) ===
    val scrapeTriggerMode: String = ScrapeTriggerMode.LAZY.name,
    // LAZY=打开详情页自动刮该部缺项(默认); SCAN_ALL=扫描完成后批量补缺元数据番剧;
    // SCAN_ANCHOR_ONLY=仅 ANCHOR 模式番剧批量补。命中即应用(唯一候选/hash), 模糊进手动。
    val scrapeConcurrency: Int = 1,  // 全局刮削并发(1~4, 批量生效; 懒触发单部恒 1)
    /**
     * 唯一结果自动应用(2026-08-14): 搜索结果唯一且年份相符时直接应用, 即使标题与文件夹名
     * 不完全相同({tmdb=} 残余/罗马音 vs 日文); 关闭则仅精确匹配自动应用, 其余弹候选确认。
     */
    val scrapeUniqueAutoApply: Boolean = true,

    // === 播放 ===
    val hwdec: String = defaultHwdec(),
    val audioOutput: String = defaultAudioOutput(),
    val hdrMode: HdrMode = HdrMode.AUTO,
    val cacheSize: Int = 32,            // MiB(默认 32, 内存-only, 不写盘)
    val cacheSecs: Int = 20,

    // === 性能监测 overlay(默认关; 开启后播放器左上角常驻 FPS/帧耗时/内存/CPU 监测, 用于排查掉帧) ===
    val perfMonitorOverlay: Boolean = false,

    // === 倍速 ===
    val speedPresets: List<Float> = listOf(0.5f, 0.75f, 1f, 1.25f, 1.5f, 2f, 3f, 4f),
    val longPressSpeed: Float = 2f,     // 长按临时倍速

    // === 字幕(默认值, 播放时也可临时调) ===
    val subtitleFont: String = "",              // sub-font, 空=mpv 默认字体
    val subtitleFontDir: String? = null,        // sub-fonts-dir(SAF 导入字体目录绝对路径); null=未导入
    val subtitleScale: Float = 1.0f,            // sub-scale, 字幕缩放
    val subtitleColor: String = "#FFFFFFFF",    // sub-color(ARGB hex)
    val subtitleBorderSize: Float = 2.0f,       // sub-border-size, 描边粗细
    val subtitleBold: Boolean = false,          // sub-bold
    val subtitleStyleOverride: String = "force",// sub-ass-override: no/yes/force/scale
    val autoLoadSiblingSubtitle: Boolean = true,    // 无内封字幕时自动加载同目录同名外挂字幕(.ass/.srt 等)
    val subtitleLanguagePreference: String = "sc",  // 同目录字幕语言偏好: sc=简中优先 / tc=繁中优先 / none=不限(严格同名)
    val defaultSubtitleTrackPattern: String = DEFAULT_SUBTITLE_TRACK_PATTERN,  // 默认字幕轨匹配正则, 自动选轨用; 空=不自动选
    val defaultAudioTrackPattern: String = DEFAULT_AUDIO_TRACK_PATTERN,        // 默认音轨匹配正则, 自动选轨用; 空=不自动选

    // === 界面 ===
    val predictiveBack: Boolean = true, // 播放器预测性返回跟手缩放动画(Android 14+)
    val animePortraitPlaybackEnabled: Boolean = true, // Android 海报墙剧集使用竖屏详情与本集评论
    val animePortraitCommentsHiddenByDefault: Boolean = false, // Android 竖屏播放详情进入时默认收起本集评论列表
    val playbackEndBehavior: PlaybackEndBehavior = PlaybackEndBehavior.AUTO_NEXT,
    val dynamicColor: Boolean = true,   // Android 12+ 动态取色
    val darkTheme: Boolean = true,
    val desktopLayout: DesktopLayout = DesktopLayout.SIDEBAR,  // 桌面端导航布局(仅桌面生效): 侧边栏/顶部 tab
    val startupHome: StartupHome = StartupHome.MEDIA_SOURCE,
    val desktopRunInBackground: Boolean = false, // Windows: 关闭主窗口时最小化，继续播放/扫描
    val desktopClosePrompt: Boolean = true,      // Windows: 关闭主窗口前询问，可在设置中重新开启
    val desktopGpuRendering: Boolean = false,    // 旧 WGL 开关兼容存储；生产路径不再消费

    // === 日志(默认关闭; 开启后输出到用户选定目录, 防默认开启产生大量日志文件) ===
    val enableLogs: Boolean = false,    // 总开关
    val logLevel: String = "info",      // mpv log-level: error/warn/info/v/debug/trace
    val appLogLevel: String = "info",   // 程序日志级别(控制 unu-app 文件过滤): error/warn/info/v/debug/trace
    val logDirUri: String? = null,      // SAF tree URI(用户选定输出目录); null=未选

    // === 安全 ===
    // 允许 TLS 降级(HTTPS 证书不验证)。默认关: 系统 CA 不可用时宁可播放失败也不偷偷不验证。
    // 仅当遇到自签证书/特殊 WebDAV 服务器无法正常播放时才打开, 后果是 HTTPS 连接不再验证服务端
    // 身份, 中间人攻击可窃听/篡改流量(账号密码、视频内容)。需重新进播放器生效。
    val allowTlsInsecure: Boolean = false,

    // === WebDAV 浏览 ===
    val webdavDefaultConnectionId: String? = null,   // 默认连接 id(空=不自动选)
    val webdavDefaultDirectory: String = "/",        // 默认目录
    val webdavSortPreset: WebDavSortPreset = WebDavSortPreset.DEFAULT,
    val webdavShowBreadcrumb: Boolean = true,
    val webdavAutoEnterSeasonFolder: Boolean = false,
    val webdavSeasonFolderPattern: String = "Season*",

    // === 播放记录同步(P2 WebDAV) ===
    val playbackSyncEnabled: Boolean = false,           // 同步总开关(默认关: 隐私, 用户显式开启才上传观看记录)
    val playbackSyncConnectionId: String? = null,       // 同步用 WebDAV 连接 id(空=未选; 须选一个连接作为同步目标)
    val playbackAutoSync: Boolean = true,      // 自动同步(启动拉取+退出推送)开关; false=仅手动同步按钮。总开关 playbackSyncEnabled 关时此项无意义

    // === 弹幕(弹弹play) ===
    // 直连凭证(可选, 用户手动填写, 见 DESIGN.md §12.1.2): 关闭代理模式时走 appId/secret 直连弹弹。
    // 明文存 Storage(对齐 WebDAV 密码现状, Keystore 加密后续与 WebDAV 密码一起做)。空 = 未配置直连。
    val dandanplayAppId: String = "",
    val dandanplayAppSecret: String = "",
    // 代理缓存模式: 开启后弹幕请求走自建代理(端点 + API Key 内置于 DandanplayProxyConfig, 不暴露明文),
    // 弹弹签名下沉服务端。默认开(官方部署的公共代理); 关闭则用上面 appId/secret 直连。
    val dandanplayUseProxy: Boolean = true,
    // === Ani-RSS 快捷订阅 ===
    val aniRssBaseUrl: String = "",
    val aniRssCleartextConfirmed: Boolean = false,
    val scheduleSearchHistory: List<String> = emptyList(),
    // 时间表历史季度: 隐藏剧场版电影(Bangumi type=2 大类混有国漫/剧场, 默认不过滤全显示)。
    val scheduleHideTheatrical: Boolean = false,
    /**
     * 弹幕匹配方式优先级(2026-08-14): 启用的方式按尝试顺序存枚举名, 未列出=禁用。
     * 可排序/禁用的方式: TMDB_DATABASE / TMDB_PATH / HASH(播放记录与手动缓存不参与)。
     * 旧键迁移: tmdbIdQuickMatch=false → 剔除 TMDB_PATH; danmakuHashFallback=false → 剔除 HASH。
     */
    val danmakuMatchPriority: List<String> = DEFAULT_DANMAKU_MATCH_PRIORITY,
    val danmakuEnabled: Boolean = true,        // 弹幕渲染总开关
    val danmakuEngine: String = "ATLAS",      // 渲染内核: ATLAS(atlas 批渲染, 默认) / COMPOSE(Canvas drawText) / BITMAP(位图缓存)
    val danmakuShowMatchToast: Boolean = false,// 每次匹配到弹幕时弹 2s 气泡提示匹配方式(tmdb/哈希/文件名)
    val danmakuAutoManualMatch: Boolean = true,  // 基础匹配失败时自动拉起手动匹配弹窗; 关后需手动点按钮
    val danmakuOpacity: Float = 1.0f,          // 不透明度 0..1
    val danmakuFontSize: Float = 0f,           // 字号 px; 0=平台默认
    val danmakuDisplayArea: Float = 1.0f,      // 显示区域 0..1(屏幕高度利用率)
    val danmakuSpeedMultiplier: Float = 1.0f,  // 滚动速度倍率
    val danmakuMaxOnScreen: Int = 0,           // 同屏弹幕上限(0=自动使用 5000 条硬上限; 2026-08-26 用户决策默认自动)
    val danmakuStrokeWidth: Float = 2.0f,        // 弹幕描边宽度 px; 0=无描边
    val danmakuTimeOffsetSec: Double = 0.0,      // 弹幕时间偏移秒; 正=推迟(比画面晚出现), 负=提前

    // === 弹幕匹配 tmdbId 路径正则(仅 TMDB_PATH 匹配启用时有效；被匹配优先级开关控制) ===
    val tmdbIdMatchPattern: String = "tmdb(id)?[=-](\\d+)",

    // === WebDAV 搜索 ===
    val webdavEnableSearch: Boolean = true,
    val webdavSearchScope: WebDavSearchScope = WebDavSearchScope.CURRENT_WITH_DEPTH,
    val webdavSearchDepthLimit: Int = 3,
    val webdavSearchTargets: Set<WebDavSearchTarget> = WebDavSearchTarget.DEFAULT,
    val webdavSearchTimeout: WebDavSearchTimeout = WebDavSearchTimeout.SECONDS_30,
    val webdavSearchRequestInterval: Int = 100,
    val webdavSearchMaxResults: Int = 500,

    // === 海报墙 ===
    val posterWallEnabled: Boolean = true,
    val posterWallDefaultLibraryId: Long? = null,        // 默认刮削库 id(进 tab 直达); null=不自动选
    val posterWallScanRequestIntervalMs: Int = 100,      // 扫描请求间隔(ms), 限流; 0=不限
    val posterWallScanConcurrency: Int = 2,              // 扫描并发线程数(1-8)
    val posterWallScanDepth: Int = 6,                    // 最大递归深度
    val posterWallScanTimeoutSeconds: Int = 600,
    val posterWallPosterColumnsPortrait: Int = 3,        // 竖屏海报列数
    val posterWallPosterColumnsLandscape: Int = 5,
    val posterWallGroupByQuarter: Boolean = true,
    val posterWallSortBy: PosterWallSort = PosterWallSort.QUARTER,
    val posterWallShowEpisodeThumb: Boolean = true,     // 展示层: 剧集列表是否渲染缩略图(关闭省流量)
    // 生成层: 详情页是否对无刮削集照的剧集本地抽帧生成。与展示开关解耦:
    // 关生成开展示 = 已生成的照常显示、缺图不补; 开生成关展示 = 静默生成不显示。
    val posterWallAutoEpisodeThumb: Boolean = false,
    // 集照本地生成抽帧位置(仅无刮削集照的剧集生效): 模式 + 数值, 详情页懒加载时构造 EpisodeThumbPosition。
    val posterWallEpisodeThumbPositionMode: EpisodeThumbPositionMode = EpisodeThumbPositionMode.PERCENT,
    val posterWallEpisodeThumbAtPercent: Int = 10,        // 百分比模式(0..50, 默认10, 避开片头片尾黑屏)
    val posterWallEpisodeThumbAtSeconds: Int = 30,        // 秒数模式(默认30s; 短视频自动回落10%)
    val posterWallDetailUseSeasonPoster: Boolean = true,   // 详情页头部海报改用当前季 seasonXX-poster.jpg(2026-08-26 用户决策默认开启)
    val posterWallBadgeShowSeason1: Boolean = true,    // 季徽章是否显示第1季(false=仅第2季起显示, 减少干扰)
    val posterWallImageCacheSizeMb: Int = 200,
    val posterWallWalAutoCheckpoint: Boolean = true,

    // === 首次启动免责声明 ===
    // 首次启动强制阅读 3 秒并同意后置 true, 之后不再弹出。默认 false(首次启动必弹)。
    // 闸门: App() 仅在 SettingsLoadState.Loaded 后据此判断, 避免回访用户看到声明一闪。
    val disclaimerAccepted: Boolean = false,
) {
    /** 两个密钥字段不得随整体插值进入日志/异常/崩溃报告。 */
    override fun toString(): String = "SettingsState(logicalFields=${hashCode()})"
}

fun SettingsState.bangumiEndpoints(): BangumiEndpointConfig {
    val safe = bangumiDataSource.normalizedForUse()
    return resolveBangumiEndpoints(
        preset = safe.preset,
        customSiteBaseUrl = safe.customSiteBaseUrl,
        customApiBaseUrl = safe.customApiBaseUrl,
        customNextApiBaseUrl = safe.customNextApiBaseUrl,
        customImageBaseUrl = safe.customImageBaseUrl,
    )
}

/** 阻止损坏配置或未确认的第三方 identity 进入任何网络调用。
 *  OFFICIAL 与 GATEWAY 是第一方来源(免第三方免责确认); CUSTOM 镜像仍须确认。 */
fun BangumiDataSourceSettings.normalizedForUse(): BangumiDataSourceSettings {
    if (preset == BangumiSourcePreset.OFFICIAL || preset == BangumiSourcePreset.GATEWAY) return this
    val endpoints = runCatching {
        resolveBangumiEndpoints(
            preset = preset,
            customSiteBaseUrl = customSiteBaseUrl,
            customApiBaseUrl = customApiBaseUrl,
            customNextApiBaseUrl = customNextApiBaseUrl,
            customImageBaseUrl = customImageBaseUrl,
        )
    }.getOrNull()
    return if (endpoints == null || thirdPartyDisclaimerAcceptedFor != endpoints.identity) {
        copy(preset = BangumiSourcePreset.GATEWAY)
    } else {
        this
    }
}

/** 全局弹幕配置映射(详情页本部覆盖叠加基准 / 调用方穿参用)。字段与播放器内联构造一致。
 *  hide* 三项不在 SettingsState(默认 false), 仅播放器内弹幕面板维护, 此处不映射。 */
fun SettingsState.toDanmakuConfig(): DanmakuConfig = DanmakuConfig(
    enabled = danmakuEnabled,
    opacity = danmakuOpacity,
    fontSize = danmakuFontSize,
    displayArea = danmakuDisplayArea,
    speedMultiplier = danmakuSpeedMultiplier,
    strokeWidth = danmakuStrokeWidth,
    timeOffsetSec = danmakuTimeOffsetSec,
    engineType = danmakuEngine.toSupportedDanmakuEngineType(),
    maxOnScreen = danmakuMaxOnScreen,
)

/** 设置首次读取及显式重试的状态。 */
sealed interface SettingsLoadState {
    data object Loading : SettingsLoadState
    data object Loaded : SettingsLoadState
    data class Failed(val message: String) : SettingsLoadState
}

/** 最近一次设置写入失败；只暴露异常类型，不携带路径、密文或平台错误正文。 */
data class SettingsWriteFailure(
    val message: String,
    val retryAvailable: Boolean,
)

/** 设置仓库抽象, 持久化 + 响应式。实现在 platformMain。 */
interface SettingsRepository {
    val state: StateFlow<SettingsState>
    val loadState: StateFlow<SettingsLoadState>
    val writeFailure: StateFlow<SettingsWriteFailure?>
    suspend fun update(transform: (SettingsState) -> SettingsState)
    suspend fun retryLastUpdate()
    suspend fun dismissWriteFailure()
    suspend fun retryLoad()
    suspend fun useDefaultsAfterLoadFailure()

    /**
     * 等待首次从 Storage 的读取尝试结束。
     *
     * 首次尝试无论成功或普通读取失败都会结束。调用方等待后仍必须检查 [loadState]：
     * [SettingsLoadState.Failed] 时 [state] 只是用于错误页的默认值，不能直接用它执行
     * init-only 决策（如 PlayerEngine 的 hdrMode），否则会按默认 AUTO 初始化且无法撤回。
     */
    suspend fun awaitLoaded()

    /**
     * 在仓库持有的应用级作用域提交写入（不随设置页离开组合而取消）。
     * 用于防抖文本设置在离页/失焦时的最后一次提交；测试替身可保留默认空实现。
     */
    fun updateInBackground(transform: (SettingsState) -> SettingsState) {}
}
