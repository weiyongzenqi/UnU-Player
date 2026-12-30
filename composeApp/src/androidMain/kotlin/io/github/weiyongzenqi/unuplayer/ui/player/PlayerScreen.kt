package io.github.weiyongzenqi.unuplayer.ui.player

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.ActivityInfo
import android.media.AudioManager
import android.os.Build
import android.provider.Settings
import android.view.SurfaceView
import androidx.activity.compose.BackHandler
import androidx.activity.compose.PredictiveBackHandler
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.basicMarquee
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.gestures.calculateZoom
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.safeDrawing
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.Brightness6
import androidx.compose.material.icons.filled.Check
import androidx.compose.material.icons.filled.ErrorOutline
import androidx.compose.material.icons.filled.ExpandLess
import androidx.compose.material.icons.filled.ExpandMore
import androidx.compose.material.icons.filled.Fullscreen
import androidx.compose.material.icons.filled.FullscreenExit
import androidx.compose.material.icons.filled.Info
import androidx.compose.material.icons.filled.Pause
import androidx.compose.material.icons.filled.PlayArrow
import androidx.compose.material.icons.filled.PhotoCamera
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material.icons.filled.Search
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material.icons.filled.Subtitles
import androidx.compose.material.icons.automirrored.filled.VolumeUp
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.RadioButton
import androidx.compose.material3.Slider
import androidx.compose.material3.SliderDefaults
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.rememberModalBottomSheetState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableLongStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshotFlow
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.input.pointer.PointerEventPass
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.collect
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import io.github.weiyongzenqi.unuplayer.core.player.AudioFocusController
import io.github.weiyongzenqi.unuplayer.core.media.AnimePlaybackContext
import io.github.weiyongzenqi.unuplayer.core.media.PlaybackQueue
import io.github.weiyongzenqi.unuplayer.core.media.copyExternalSubtitleTo
import io.github.weiyongzenqi.unuplayer.core.media.resolveDanmakuEpisodeHint
import io.github.weiyongzenqi.unuplayer.core.media.resolveDanmakuSeasonHint
import io.github.weiyongzenqi.unuplayer.library.isOffsetIgnoredEpisode
import io.github.weiyongzenqi.unuplayer.library.resolveManualDanmakuSearchKeyword
import io.github.weiyongzenqi.unuplayer.bangumi.BangumiEndpointConfig
import io.github.weiyongzenqi.unuplayer.bangumi.OFFICIAL_BANGUMI_ENDPOINTS
import io.github.weiyongzenqi.unuplayer.bangumi.comment.BangumiCommentApi
import io.github.weiyongzenqi.unuplayer.bangumi.gatewayEndpointOrNull
import io.github.weiyongzenqi.unuplayer.bangumi.comment.BangumiCommentProvider
import io.github.weiyongzenqi.unuplayer.ui.posterwall.BangumiCommentMode
import io.github.weiyongzenqi.unuplayer.ui.posterwall.BangumiEpisodeCommentPanel
import io.github.weiyongzenqi.unuplayer.ui.posterwall.LocalCommentEpisode
import io.github.weiyongzenqi.unuplayer.ui.posterwall.rememberBangumiCommentUiState
import io.github.weiyongzenqi.unuplayer.core.player.MpvPlayerEngine
import io.github.weiyongzenqi.unuplayer.smb.SmbConnectionRepositoryProvider
import io.github.weiyongzenqi.unuplayer.smb.SmbProxyFileDescriptorAccess
import io.github.weiyongzenqi.unuplayer.smb.calculateSmbDanmakuHash
import io.github.weiyongzenqi.unuplayer.smb.smbDanmakuMatchPath
import io.github.weiyongzenqi.unuplayer.core.player.shouldKeepScreenOn
import io.github.weiyongzenqi.unuplayer.core.player.AndroidPlayerLifecycleTasks
import io.github.weiyongzenqi.unuplayer.core.player.AndroidPlayerSessionCloseLease
import io.github.weiyongzenqi.unuplayer.core.coroutines.runSuspendCatching
import io.github.weiyongzenqi.unuplayer.ui.debug.PerfMonitorOverlay
import io.github.weiyongzenqi.unuplayer.playback.PlaybackRecord
import io.github.weiyongzenqi.unuplayer.playback.PlaybackRecordRepositoryImpl
import io.github.weiyongzenqi.unuplayer.playback.nextPlaybackWriteTimestamp
import io.github.weiyongzenqi.unuplayer.util.formatTimeMs
import io.github.weiyongzenqi.unuplayer.danmaku.model.DanmakuConfig
import io.github.weiyongzenqi.unuplayer.danmaku.model.DanmakuEntry
import io.github.weiyongzenqi.unuplayer.danmaku.render.DanmakuLayer
import io.github.weiyongzenqi.unuplayer.danmaku.source.DanmakuMatchConfig
import io.github.weiyongzenqi.unuplayer.danmaku.source.DanmakuMatchMethod
import io.github.weiyongzenqi.unuplayer.danmaku.source.DanmakuMatcher
import io.github.weiyongzenqi.unuplayer.danmaku.source.parseDanmakuMatchOrder
import io.github.weiyongzenqi.unuplayer.danmaku.source.DandanplayApi
import io.github.weiyongzenqi.unuplayer.danmaku.source.DandanplayProxyConfig
import io.github.weiyongzenqi.unuplayer.danmaku.source.DandanplaySourceProvider
import io.github.weiyongzenqi.unuplayer.danmaku.source.ManualMatchCacheEntry
import io.github.weiyongzenqi.unuplayer.danmaku.source.danmakuManualCacheKey
import io.github.weiyongzenqi.unuplayer.danmaku.source.isDanmakuShortcutCompatible
import io.github.weiyongzenqi.unuplayer.danmaku.source.shiftedDanmakuEpisodeNumber
import io.github.weiyongzenqi.unuplayer.core.platform.platformTimeMillis
import io.github.weiyongzenqi.unuplayer.danmaku.source.calcDanmakuHash
import io.github.weiyongzenqi.unuplayer.danmaku.source.calcDanmakuHashFromContentUri
import io.github.weiyongzenqi.unuplayer.danmaku.source.remoteHashForMediaServer
import io.github.weiyongzenqi.unuplayer.danmaku.source.remoteHashForUrl
import io.github.weiyongzenqi.unuplayer.domain.EpisodeNumberExtractor
import io.github.weiyongzenqi.unuplayer.domain.PlaybackEndBehavior
import io.github.weiyongzenqi.unuplayer.core.player.PlayerConfig
import io.github.weiyongzenqi.unuplayer.core.player.PlayerNotice
import io.github.weiyongzenqi.unuplayer.core.player.PlaybackStatus
import io.github.weiyongzenqi.unuplayer.core.player.isTerminalPlaybackState
import io.github.weiyongzenqi.unuplayer.core.player.shouldPersistPeriodicPlayback
import io.github.weiyongzenqi.unuplayer.core.player.HdrMode
import io.github.weiyongzenqi.unuplayer.core.player.HttpRedirectPolicy
import io.github.weiyongzenqi.unuplayer.core.media.MediaSourceKind
import io.github.weiyongzenqi.unuplayer.mediaserver.MediaServerPlaybackReportCoordinator
import io.github.weiyongzenqi.unuplayer.mediaserver.MediaServerPlaybackState
import io.github.weiyongzenqi.unuplayer.mediaserver.MediaServerPreparedPlayback
import io.github.weiyongzenqi.unuplayer.mediaserver.historyMediaKey
import io.github.weiyongzenqi.unuplayer.domain.DEFAULT_AUDIO_TRACK_PATTERN
import io.github.weiyongzenqi.unuplayer.domain.DEFAULT_DANMAKU_MATCH_PRIORITY
import io.github.weiyongzenqi.unuplayer.domain.DEFAULT_SUBTITLE_TRACK_PATTERN
import io.github.weiyongzenqi.unuplayer.platform.AndroidPlatformInfo
import io.github.weiyongzenqi.unuplayer.platform.LogLevel
import kotlin.math.abs

/**
 * 播放器页。
 *
 * 管理 MpvPlayerEngine 生命周期(create/init/destroy) + SurfaceView + 控制层。
 *
 * engine 生命周期(见 DESIGN.md §7.6):
 * - create + init: 首次进入时一次性完成
 * - destroy: 离开页面时在 IO 协程调用(阻塞)
 *
 * @param recognizeAnime 番剧识别开关(P1-7): false=纯播放器模式, 不触发任何番剧相关逻辑。
 *        P2 实现番剧元数据/弹幕时, 在此分支控制是否发起 Bangumi/弹弹play 请求。
 * @param hdrMode HDR 模式设置。用于动态切换 Activity window colorMode:
 *        HDR_PASSTHROUGH(或 AUTO 且设备支持 HDR)时, 检测到 PQ/HLG 片源把 window 切 COLOR_MODE_HDR,
 *        让 SurfaceFlinger 按 HDR 合成; SDR 片源或非直通模式保持 DEFAULT。
 *        注意: libmpv-android native 层未调 ANativeWindow_setBuffersDataSpace,
 *        setColorMode 是第一步补偿(零成本), 不够再升级自建 JNI .so(见 DESIGN.md §11.3)。
 */
@Composable
fun PlayerScreen(
    playUrl: String,
    /** 稳定资源地址；WebDAV 30x 的临时签名 URL 只用于 [playUrl]，不得持久化。 */
    recordUrl: String = playUrl,
    playTitle: String = "",
    /** 原始 content://(引擎内每次 load 转 fdclose://, 此处用 ContentResolver 读前 16MB 算弹幕哈希)。非 content 为 null。 */
    contentUri: String? = null,
    /** 播放记录稳定 key(source 层 fill=导航位置 webdav/local; 外部拉起 null 时 fallback url/contentUri)。 */
    mediaKey: String? = null,
    /** 本地记录的来源类型；媒体服务器不能因 URL 为 HTTP 而误记为 WebDAV。 */
    playSourceKind: MediaSourceKind = MediaSourceKind.EXTERNAL,
    /** TMDB ID(刮削番剧跨库续播锚点)。非刮削路径为 null。 */
    tmdbId: Long? = null,
    /** 季号(刮削番剧跨库续播锚点)。非刮削路径为 null。 */
    seasonNumber: Long? = null,
    /** 集号(刮削番剧跨库续播锚点)。非刮削路径为 null。 */
    episodeNumber: Long? = null,
    /** 海报墙剧集上下文；存在时 Android 默认使用竖屏视频详情布局。 */
    animeContext: AnimePlaybackContext? = null,
    playbackQueue: PlaybackQueue? = null,
    playbackEndBehavior: PlaybackEndBehavior = PlaybackEndBehavior.AUTO_NEXT,
    onPlaybackEndBehaviorChange: (PlaybackEndBehavior) -> Unit = {},
    onSelectQueueIndex: (Int) -> Unit = {},
    bangumiEndpoints: BangumiEndpointConfig = OFFICIAL_BANGUMI_ENDPOINTS,
    /** 无本地记录时使用的远端续播位置。 */
    initialPositionMs: Long = 0L,
    /** 仅在播放器进程内持有的媒体服务器计划/报告器，不进入 Intent 或 SavedState。 */
    mediaServerPlayback: MediaServerPreparedPlayback? = null,
    /** 从已登记的稳定地址独立取样，不得改用临时播放地址。 */
    webDavHash: (suspend () -> Pair<Long, String>?)? = null,
    recognizeAnime: Boolean = true,
    animePortraitPlaybackEnabled: Boolean = true,
    animePortraitCommentsHiddenByDefault: Boolean = false,
    hdrMode: HdrMode = HdrMode.AUTO,
    longPressSpeed: Float = 2f,
    hwdec: String = "auto-copy",
    audioOutput: String = "audiotrack",
    cacheSize: Int = 32,
    cacheSecs: Int = 20,
    /** 允许 TLS 降级(系统 CA 不可用时回退 tls-verify=no)。init-only, 改了需重进播放器。 */
    allowTlsInsecure: Boolean = false,
    /** 播放用 HTTP 头(WebDAV basic auth 的 Authorization), init 前设 http-header-fields。 */
    playHeaders: Map<String, String> = emptyMap(),
    /** 媒体服务器 token 头必须传 DENY；FFmpeg 自动重定向不会执行同源校验。 */
    httpRedirectPolicy: HttpRedirectPolicy = HttpRedirectPolicy.FOLLOW,
    /** 日志器(可选, 设置开启时传入; engine init 时设 log-level + 注入 LogObserver)。 */
    appLogger: io.github.weiyongzenqi.unuplayer.platform.AppLogger? = null,
    logLevel: String = "info",
    // 字幕默认设置(来自 SettingsState, 播放时应用; 字幕面板可临时覆盖)
    subtitleFont: String = "",
    subtitleFontDir: String? = null,
    subtitleScale: Float = 1.0f,
    subtitleColor: String = "#FFFFFFFF",
    subtitleBorderSize: Float = 2.0f,
    subtitleBold: Boolean = false,
    subtitleStyleOverride: String = "force",
    defaultSubtitleTrackPattern: String = DEFAULT_SUBTITLE_TRACK_PATTERN,
    defaultAudioTrackPattern: String = DEFAULT_AUDIO_TRACK_PATTERN,
    // 倍速预设档(播放设置弹层倍速页用), 来自 SettingsState.speedPresets
    speedPresets: List<Float> = listOf(0.5f, 0.75f, 1f, 1.25f, 1.5f, 2f, 3f, 4f),
    // 预测性返回跟手动画开关(Android 14+), 关则用普通 BackHandler
    predictiveBack: Boolean = true,
    // 弹幕(凭证 + 匹配配置 + 渲染配置)
    danmakuConfig: DanmakuConfig = DanmakuConfig(),
    onDanmakuConfigChange: (DanmakuConfig) -> Unit = {},
    danmakuShowMatchToast: Boolean = false,
    onDanmakuMatchToastChange: (Boolean) -> Unit = {},
    perfMonitorOverlay: Boolean = false,
    dandanplayAppId: String = "",
    dandanplayAppSecret: String = "",
    dandanplayUseProxy: Boolean = false,
    // 默认值从权威默认派生(与设置页展示一致), 不手写第二套口径; 实际调用方都显式传参。
    danmakuMatchConfig: DanmakuMatchConfig = DanmakuMatchConfig(
        tmdbIdMatchPattern = "tmdb(id)?[=-](\\d+)",
        matchOrder = parseDanmakuMatchOrder(DEFAULT_DANMAKU_MATCH_PRIORITY),
    ),
    // 手动匹配 per-file 记忆缓存(可选; null=不缓存, 每次都弹手动)
    onLoadManualMatch: (suspend (String) -> ManualMatchCacheEntry?)? = null,
    onSaveManualMatch: (suspend (String, ManualMatchCacheEntry) -> Unit)? = null,
    // 同目录外挂字幕加载器(可选; null=不支持, 如外部拉起无 mediaKey/contentUri 场景)
    siblingSubtitleLoader: io.github.weiyongzenqi.unuplayer.core.media.SiblingSubtitleLoader? = null,
    // 无内封字幕时自动加载同目录同名字幕开关
    autoLoadSiblingSubtitle: Boolean = true,
    // 同目录字幕语言偏好: sc=简中优先 / tc=繁中优先 / none=不限(严格同名)
    subtitleLanguagePreference: String = "sc",
    // 基础匹配失败时自动拉起手动匹配弹窗开关(关后需用户手动点按钮)
    danmakuAutoManualMatch: Boolean = true,
    /** 远程播放重试时重新获取签名地址，并重建 init-only HTTP 选项。 */
    onReloadPlayback: (() -> Unit)? = null,
    onBack: () -> Unit,
) {
    require(initialPositionMs >= 0L) { "初始播放位置不能为负数" }
    mediaServerPlayback?.let { playback ->
        val plan = playback.plan
        val stream = playback.stream
        require(stream.redirectPolicy == httpRedirectPolicy &&
            stream.url == playUrl && stream.headers == playHeaders) { "媒体服务器播放参数与计划不一致" }
        require(plan.vendor.sourceKind == playSourceKind) { "媒体服务器来源类型与计划不一致" }
        require(mediaKey == plan.historyMediaKey) {
            "媒体服务器播放必须使用稳定媒体键"
        }
    }
    val context = LocalContext.current
    val activity = context as? android.app.Activity
    val configuration = LocalConfiguration.current
    val scope = rememberCoroutineScope()
    val tempFileSession = remember { PlaybackTempFileSession(context.cacheDir) }
    val recordWriteGate = remember { PlaybackRecordWriteGate() }
    val sessionCloseLease = remember { mutableStateOf<AndroidPlayerSessionCloseLease?>(null) }
    val recognizeAnimeState = rememberUpdatedState(recognizeAnime)
    val commentProvider = remember(bangumiEndpoints.identity) {
        BangumiCommentProvider(
            api = BangumiCommentApi(
                officialBaseUrl = bangumiEndpoints.apiBaseUrl,
                nextBaseUrl = bangumiEndpoints.nextApiBaseUrl,
                gateway = bangumiEndpoints.gatewayEndpointOrNull(),
            ),
            isEnabled = { recognizeAnimeState.value },
            allowedAvatarHosts = bangumiEndpoints.allowedAvatarHosts,
            imageBaseUrl = bangumiEndpoints.imageBaseUrl,
        )
    }
    LaunchedEffect(recognizeAnime, commentProvider) {
        if (!recognizeAnime) commentProvider.clear()
    }
    // 播放记录的 episodeNumber 是 TMDB 坐标（合并季可能为 E24）；Bangumi 评论只使用
    // AnimePlaybackContext 保存的本地季内集号，在当前 subject 内按 ep 解析 episode ID。
    val commentEpisodeNumber = resolveDanmakuEpisodeHint(animeContext, episodeNumber)?.toLong()
    val hasAnimeDetail = animePortraitPlaybackEnabled && animeContext != null && commentEpisodeNumber != null
    val episodeCommentState = rememberBangumiCommentUiState(commentProvider)
    val episodeCommentListState = rememberLazyListState()
    val commentSubjectId = animeContext?.bangumiSubjectId
    var episodeCommentsRevealed by remember {
        mutableStateOf(!animePortraitCommentsHiddenByDefault)
    }
    val shouldPrepareEpisodeCommentsForSession = shouldPrepareEpisodeComments(
        recognizeAnime = recognizeAnime,
        hasAnimeDetail = hasAnimeDetail,
    )
    val shouldExpandEpisodeCommentsForSession = shouldExpandEpisodeComments(
        recognizeAnime = recognizeAnime,
        hasAnimeDetail = hasAnimeDetail,
        commentsRevealed = episodeCommentsRevealed,
    )
    var episodeCommentConfigured by remember(
        commentProvider,
        shouldPrepareEpisodeCommentsForSession,
        commentSubjectId,
        commentEpisodeNumber,
    ) { mutableStateOf(false) }
    LaunchedEffect(
        commentProvider,
        shouldPrepareEpisodeCommentsForSession,
        commentSubjectId,
        commentEpisodeNumber,
    ) {
        if (!shouldPrepareEpisodeCommentsForSession || commentEpisodeNumber == null || animeContext == null) {
            episodeCommentState.deactivate()
            episodeCommentConfigured = false
            return@LaunchedEffect
        }
        appLogger?.appEvent(
            "comment",
            "竖屏评论配置 subject=$commentSubjectId number=$commentEpisodeNumber " +
                "localSeason=${animeContext.localSeasonNumber} localEpisode=${animeContext.localEpisodeNumber} " +
                "tmdbEpisode=$episodeNumber offset=${animeContext.bangumiEpisodeOffset}",
            LogLevel.INFO,
        )
        val localEpisode = LocalCommentEpisode(
            id = commentEpisodeNumber,
            number = commentEpisodeNumber,
            title = null,
        )
        episodeCommentState.configure(
            key = commentEpisodeNumber,
            subject = commentSubjectId,
            episodes = listOf(localEpisode),
            // 隐藏模式也在播放器会话内预加载；CommentProvider/UiState 只使用内存缓存，不写盘。
            active = true,
            initialMode = BangumiCommentMode.EPISODE,
            preferredEpisodeId = localEpisode.id,
            bangumiEpisodeOffset = animeContext.bangumiEpisodeOffset,
        )
        episodeCommentConfigured = true
    }
    var animeFullscreen by remember(hasAnimeDetail) { mutableStateOf(false) }
    val isPortraitOrientation =
        configuration.orientation == android.content.res.Configuration.ORIENTATION_PORTRAIT
    val playerPresentation = resolveAnimePlayerPresentation(
        hasAnimeDetail = hasAnimeDetail,
        fullscreenRequested = animeFullscreen,
        isPortraitOrientation = isPortraitOrientation,
    )
    val isPortraitAnimeDetail = playerPresentation == AnimePlayerPresentation.PORTRAIT_DETAIL
    val handleBack: () -> Unit = {
        if (hasAnimeDetail && animeFullscreen) {
            animeFullscreen = false
            activity?.requestedOrientation = ActivityInfo.SCREEN_ORIENTATION_SENSOR_PORTRAIT
        } else {
            onBack()
        }
    }

    // 弹弹play API 实例(凭证/代理配置变了才重建): 自动匹配 + 手动匹配共用, 避免每次 LaunchedEffect new。
    // 代理模式: 经代理转发(端点 + API Key 内置于 DandanplayProxyConfig 且混淆存储, 签名在服务端)。
    // 直连模式: appId/secret 签名直连弹弹。两者皆未配置返回 null, 弹幕模块短路。
    val dandanplayApi = remember(dandanplayAppId, dandanplayAppSecret, dandanplayUseProxy) {
        if (dandanplayUseProxy) {
            DandanplayProxyConfig.createApi()
        } else if (dandanplayAppId.isNotBlank()) {
            DandanplayApi(dandanplayAppId, dandanplayAppSecret)
        } else null
    }

    // 当前剧集标题(匹配/缓存命中时设置, 顶栏主标题右侧小字显示)
    var currentEpisodeTitle by remember { mutableStateOf("") }

    val smbRepository = remember(playSourceKind) {
        if (playSourceKind == MediaSourceKind.SMB) {
            SmbConnectionRepositoryProvider.get(context.applicationContext)
        } else {
            null
        }
    }

    // 算文件前 16MB MD5 + fileSize(弹幕哈希)。抽出来复用: LaunchedEffect 查缓存 + 哈希回落,
    // 手动匹配 onConfirm 存缓存, 都用同一份 hash, 避免重复算。
    // 缓存 key 用 hash(文件指纹稳定); 本地 playUrl 保持 content://, 由引擎内部临时转 fdclose://。
    suspend fun computeHash(): Pair<Long, String>? = withContext(Dispatchers.IO) {
        // 从原站重新签发独立的 Range 请求，不把播放认证头拼到临时 CDN 地址上。
        mediaServerPlayback?.let { playback ->
            return@withContext remoteHashForMediaServer(
                playback.plan.url,
                playback.plan.headers,
                allowCredentials = playback.resourcePolicy::allowCredentials,
                guard = playback.resourcePolicy::guard,
            )
        }
        webDavHash?.let { return@withContext runSuspendCatching { it() }.getOrNull() }
        val authHeader = playHeaders["Authorization"] ?: ""
        when {
            playSourceKind == MediaSourceKind.SMB && smbRepository != null ->
                calculateSmbDanmakuHash(playUrl, smbRepository)
            playUrl.startsWith("http", ignoreCase = true) -> remoteHashForUrl(playUrl, authHeader)
            (playUrl.startsWith("content://", ignoreCase = true) || playUrl.startsWith("fd://")) &&
                !contentUri.isNullOrBlank() ->
                calcDanmakuHashFromContentUri(context.contentResolver, android.net.Uri.parse(contentUri))
            else -> {
                val path = playUrl.removePrefix("file://")
                val file = java.io.File(path)
                if (file.exists()) Pair(file.length(), calcDanmakuHash(path)) else null
            }
        }
    }

    // 平台信息(查 HDR 能力, 用于 hdrMode=AUTO 决策)
    val platformInfo = remember { AndroidPlatformInfo(context.applicationContext) }

    // SMB 播放只在 Android 引擎边界打开 proxy fd；普通 URL 不创建 SMB 会话。
    val smbFdAccess = remember(smbRepository) {
        smbRepository?.let { repository ->
            SmbProxyFileDescriptorAccess(context.applicationContext, repository)
        }
    }

    // engine 单例, 跨重组保持
    val engine = remember {
        MpvPlayerEngine(
            context = context.applicationContext,
            platformInfo = platformInfo,
            mainDispatcher = Dispatchers.Main,
            logger = appLogger,
            remoteFdAccess = smbFdAccess,
        )
    }
    val lifecycleOwner = androidx.lifecycle.compose.LocalLifecycleOwner.current
    val playbackStartGate = remember(lifecycleOwner) {
        PlaybackStartGate(
            initialForeground = lifecycleOwner.lifecycle.currentState
                .isAtLeast(androidx.lifecycle.Lifecycle.State.STARTED),
        )
    }
    var pausedByLifecycle by remember { mutableStateOf(false) }
    var playbackLoadGeneration by remember { mutableIntStateOf(0) }
    var resumeReady by remember { mutableStateOf(false) }
    var resolvedStartPositionMs by remember { mutableLongStateOf(0L) }
    var playRetrySignal by remember { mutableIntStateOf(0) }
    var resumeAttemptGeneration by remember { mutableIntStateOf(0) }
    // B-03: 音频焦点。engine 是 commonMain 接口不碰 Android API, 在 Screen 生命周期层接入:
    // 播放状态驱动 request/abandon(见下方 LaunchedEffect(state.paused, state.status));
    // 焦点回调走与用户点暂停/播放同一条路径(engine.pause/play), 保证 UI 状态一致。
    val audioFocusController = remember {
        AudioFocusController(
            context = context.applicationContext,
            logger = appLogger,
            onRequestPause = {
                playbackStartGate.setPlayRequested(false)
                engine.pause()
            },
            onRequestResume = {
                playbackStartGate.setPlayRequested(true)
                if (resumeReady) engine.play() else playRetrySignal++
            },
        )
    }
    val mediaServerReportCoordinator = remember(mediaServerPlayback) {
        mediaServerPlayback?.let { MediaServerPlaybackReportCoordinator(it.reporter) }
    }
    var mediaServerSeekReportGeneration by remember { mutableIntStateOf(0) }

    // EOF 后 mpv 卸载文件, time-pos/duration 观察值归零(真机 Jellyfin 直放实测);
    // 快照最后有效值, 供播放结束后的即时上报、远端 Stopped 与本地最终写还原真实进度。
    var lastValidPositionMs by remember { mutableLongStateOf(0L) }
    var lastValidDurationMs by remember { mutableLongStateOf(0L) }
    LaunchedEffect(Unit) {
        engine.position.collect { positionMs -> if (positionMs > 0L) lastValidPositionMs = positionMs }
    }
    LaunchedEffect(Unit) {
        engine.state.collect { current -> if (current.durationMs > 0L) lastValidDurationMs = current.durationMs }
    }

    /** 引擎归零(EOF/卸载)后回退到快照; 播放结束用时长收尾, 语义为"看完"。 */
    fun effectiveReportPositionMs(): Long {
        val raw = engine.position.value
        if (raw > 0L) return raw
        val current = engine.state.value
        return if (current.eof || current.status == PlaybackStatus.ENDED) {
            lastValidDurationMs.takeIf { it > 0L } ?: lastValidPositionMs
        } else {
            raw
        }
    }

    fun currentMediaServerPlaybackState(positionMs: Long = effectiveReportPositionMs()): MediaServerPlaybackState {
        val plan = requireNotNull(mediaServerPlayback).plan
        val current = engine.state.value
        return MediaServerPlaybackState(
            itemId = plan.itemId,
            mediaSourceId = plan.mediaSourceId,
            playSessionId = plan.playSessionId,
            playMethod = plan.playMethod,
            positionMs = positionMs.coerceAtLeast(0L),
            audioStreamIndex = null,
            subtitleStreamIndex = null,
            // ERROR/READY 等非播放态也必须阻止周期 Progress；错误页重试成功后同一调度协程可继续。
            isPaused = current.paused || current.status != PlaybackStatus.PLAYING,
            isMuted = current.muted,
        )
    }

    fun logMediaServerReportFailure(error: Throwable) {
        appLogger?.appEvent(
            "media-server",
            "播放状态上报失败: ${error.javaClass.simpleName}",
            LogLevel.WARN,
        )
    }

    // 续播 seek 完成标记(声明于此: init 协程需在 play 前等续播 seek, 见下; 节流协程也用它协调)
    // 初始化 + 加载 URL；字幕样式随 PlayerConfig 在 native init 后、load 前可靠应用，并随 HDR reinit 重放。
    // 其余设置使用 hwdec/ao/cacheSize/hdrMode + 播放头构造 PlayerConfig(非默认!)
    // 整段切到 IO: applyOptions 会同步生成系统 CA bundle(遍历上百张证书 + Base64 + 写文件),
    // 且 MPVLib.create/init 是阻塞 native 初始化, 在主线程跑会卡顿/ANR。
    // load/play 只是把命令入队, 切到 IO 不影响时序; attachSurface 仍由 SurfaceView 回调触发,
    // engine 内 pendingSurface 兜底 init 前就绪的 surface。
    LaunchedEffect(Unit) {
        // 三类最终任务先取得固定容量许可；等待可取消，且许可到位前绝不创建 native。
        sessionCloseLease.value = AndroidPlayerLifecycleTasks.acquireSessionCloseLease()
        withContext(Dispatchers.IO) {
            engine.init(PlayerConfig(
                hwdec = hwdec,
                audioOutput = audioOutput,
                cacheSize = cacheSize,
                cacheSecs = cacheSecs,
                hdrMode = hdrMode,
                allowTlsInsecure = allowTlsInsecure,
                httpHeaders = playHeaders,
                httpRedirectPolicy = httpRedirectPolicy,
                logLevel = logLevel,
                subtitleFont = subtitleFont,
                subtitleFontDir = subtitleFontDir,
                subtitleScale = subtitleScale,
                subtitleColor = subtitleColor,
                subtitleBorderSize = subtitleBorderSize,
                subtitleBold = subtitleBold,
                subtitleStyleOverride = subtitleStyleOverride,
            ))
            appLogger?.appEvent("player", "load title=$playTitle")
            engine.load(playUrl)
            // READY 等待、续播决策以及 seek+play 原子提交统一由 resumeSeekFromRecord 负责。
            // 初始化协程不再独立 play，避免它越过排队中的 seek。
        }
    }

    LaunchedEffect(mediaServerReportCoordinator, playbackLoadGeneration) {
        val coordinator = mediaServerReportCoordinator ?: return@LaunchedEffect
        // 首次加载失败不能永久终止报告生命周期；错误页重试进入 PLAYING 后再发送 Started。
        engine.state.first { it.status == PlaybackStatus.PLAYING }
        coordinator.runPeriodic(
            currentState = ::currentMediaServerPlaybackState,
            onFailure = ::logMediaServerReportFailure,
            // seekTo 只向 mpv 入队；首次 PLAYING 时 position flow 可能尚未反映续播目标。
            startedState = { currentMediaServerPlaybackState(resolvedStartPositionMs) },
            shouldStop = {
                val current = engine.state.value
                current.eof || current.status == PlaybackStatus.ERROR || current.status == PlaybackStatus.ENDED
            },
        )
    }

    LaunchedEffect(mediaServerPlayback, playbackLoadGeneration) {
        val playback = mediaServerPlayback ?: return@LaunchedEffect
        if (playback.plan.externalSubtitles.isEmpty()) return@LaunchedEffect
        // U-5: 谓词补 ERROR 并早退(与桌面 DesktopPlayerScreen 同款): 首次 load 即失败且
        // 用户不点重试时, 旧谓词永不满足, 本 effect 挂起至 dispose。
        engine.state.first {
            it.status == PlaybackStatus.READY || it.status == PlaybackStatus.PAUSED ||
                it.status == PlaybackStatus.PLAYING || it.status == PlaybackStatus.ERROR
        }
        if (engine.state.value.status == PlaybackStatus.ERROR) return@LaunchedEffect
        playback.loadServerSubtitles(tempFileSession, engine::addExternalSubtitle)
    }

    // === 播放记录: 续播 + 进度节流写入(3b) ===
    val recordRepo = remember { PlaybackRecordRepositoryImpl.get(context) }
    val isWebDavMedia = playSourceKind == MediaSourceKind.WEBDAV
    val mediaIdentityUrl = mediaServerPlayback?.plan?.url?.substringBefore('?') ?: if (isWebDavMedia) recordUrl else playUrl
    // recordKey: 优先用 source 层算的"导航位置"key(webdav:{connId}:{path} / local:{contentUri});
    // 外部 Intent 拉起无导航上下文 -> mediaKey=null, fallback 用 url/contentUri(仍可记, 仅与浏览进入的记录不互通)
    val recordKey = mediaKey ?: if (isWebDavMedia) mediaIdentityUrl else (contentUri ?: playUrl)
    // resumeReady 已于上方 init 前声明(init 协程协调 play 时机用); 节流协程也等它置 true 再建记录,
    // 避免抢在续播 seek 前用 position=0 覆盖已有记录。

    // 构造播放记录条目(整行 upsert 用)。
    // existing 非空时弹幕字段从其带回, 避免节流首次整行 upsert 覆盖 3c 存的弹幕匹配信息。
    fun buildRecord(pos: Long, dur: Long, completed: Long, existing: PlaybackRecord? = null): PlaybackRecord {
        val progress = if (dur > 0) (pos.toDouble() / dur).coerceIn(0.0, 1.0) else 0.0
        return PlaybackRecord(
            id = 0, media_key = recordKey,
            source_kind = playSourceKind.name,
            // 媒体服务器 URL 含 PlaySessionId，只保留稳定 mediaKey；历史点击会在播放器内重建计划。
            url = if (mediaServerPlayback == null) mediaIdentityUrl else "", content_uri = contentUri,
            title = resolvePlaybackRecordTitle(
                playTitle = playTitle,
                playUrl = mediaIdentityUrl,
                mediaServerItemId = mediaServerPlayback?.plan?.itemId,
            ),
            position_ms = pos, duration_ms = dur, watch_progress = progress, is_completed = completed,
            // 三元组(刮削番剧跨库续播锚点): 从入参取值(刮削路径)或 null(外部 Intent)
            tmdb_id = tmdbId, season_number = seasonNumber, episode_number = episodeNumber,
            danmaku_episode_id = existing?.danmaku_episode_id,
            danmaku_anime_id = existing?.danmaku_anime_id,
            danmaku_anime_title = existing?.danmaku_anime_title,
            danmaku_episode_title = existing?.danmaku_episode_title ?: currentEpisodeTitle.ifBlank { null },
            danmaku_match_method = existing?.danmaku_match_method,
            danmaku_sync_version = existing?.danmaku_sync_version ?: 0,
            danmaku_updated_at = existing?.danmaku_updated_at ?: 0,
            last_played_at = nextPlaybackWriteTimestamp(existing?.last_played_at ?: Long.MIN_VALUE),
            // sync_status 透传已有值; sync_version 由 upsertEntry 在 SQL 侧事务内原子 +1(B-1),
            // 此处传值不再使用——快照读-算-写在事务外有 Lamport 回退窗口(pull 合并高版本后
            // 旧快照 v+1 会把高版本回退)。平手回落 last_played_at 语义不变。
            sync_status = existing?.sync_status ?: 0,
            sync_version = 0,
        )
    }

    // 续播: 查记录, 就绪后 seek 到上次位置(未完成且进度>5s 才续)。seek 完成(或确定无记录)置 resumeReady。
    // 抽成可复调用函数(P3②): 首次进入由 LaunchedEffect(playUrl) 驱动; 错误页 onRetry 时 key 未变
    // LaunchedEffect 不重跑, 手动复用本函数续播, 否则重试 load 把 position 归 0 从头播。
    // 首次进入行为与分块 review 逻辑不变(原样抽出)。
    // P1b-B1: 两级续播(本文件优先 → 三元组语义进度比例换算 → 初始位置)
    suspend fun resumeSeekFromRecord() {
        val resumeAttempt = ++resumeAttemptGeneration
        resumeReady = false
        val startToken = playbackStartGate.capture(playbackLoadGeneration)
        val readyState = kotlinx.coroutines.withTimeoutOrNull(LOAD_WAIT_TIMEOUT_MS) {
            engine.awaitCurrentLoadTerminal()
        }
        if (readyState == null) {
            appLogger?.appEvent(
                "player",
                "加载等待就绪超时(${LOAD_WAIT_TIMEOUT_MS}ms), 判定失败",
                LogLevel.WARN,
            )
            engine.forceError("加载超时")
            return
        }
        if (readyState == PlaybackStatus.ERROR) return

        // B-09: 记录读失败(runSerialized admission 满抛 RejectedExecutionException / SQLite 异常)降级为无续播记录继续播。
        // 不包则异常直达 LaunchedEffect -> Recomposer 崩溃。runSuspendCatching 正确重抛 CancellationException, 不误吞取消。
        val record = runSuspendCatching {
            AndroidPlayerLifecycleTasks.runSerialized(appLogger, "读取续播记录") {
                recordRepo.getByMediaKey(recordKey)
            }
        }.getOrElse { error ->
            appLogger?.appEvent("player", "读取续播记录失败, 视为无记录: ${error.javaClass.simpleName}: ${error.message}", LogLevel.WARN)
            null
        }

        // 续播决策(跨库双向跟随): 本文件绝对位置 vs 三元组语义进度, 取 last_played_at 较新者为真相。
        // 同设备 upsert 同事务写 PlaybackRecord + EpisodeProgress(时间戳同源); 跨设备同步后
        // EpisodeProgress.last_played_at 反映他设备最新播放(epoch 毫秒可比)。本文件较新→绝对位置(精确);
        // 跨库较新→比例换算跟随他库(修"跨库进度不双向"缺陷)。
        val ownResume = record?.takeIf { it.is_completed == 0L && it.position_ms > 5_000L }?.position_ms
        val crossLib = if (tmdbId != null && seasonNumber != null && episodeNumber != null && episodeNumber > 0L) {
            runSuspendCatching {
                AndroidPlayerLifecycleTasks.runSerialized(appLogger, "读取跨库续播") {
                    recordRepo.getEpisodeProgressByTriple(tmdbId, seasonNumber, episodeNumber)
                }
            }.getOrElse { e ->
                appLogger?.appEvent("player", "跨库续播读取失败, 视为无: ${e.javaClass.simpleName}: ${e.message}", LogLevel.WARN)
                null
            }
        } else null
        // 跨库进度是否比本文件更新(本文件无记录时, crossLib 只要存在即视为更新)
        val crossLibIsNewer = crossLib != null && (record == null || crossLib.last_played_at > record.last_played_at)

        val resumePosition = ownResume ?: initialPositionMs.takeIf { it > 5_000L }

        // 实际 seek 决策
        // 进度真相选择: 本文件较新用绝对位置; 跨库较新用跨库(完成态从头/进行中比例换算);
        // 跨库较新但无可用进度(他库刚起 position=0)时回退本文件位置。
        val useCrossCompleted = crossLib?.is_completed == 1L && crossLibIsNewer
        val useCrossProgress = crossLib != null && crossLib.is_completed == 0L && crossLib.watch_progress > 0.0 && crossLibIsNewer
        val useOwnPosition = ownResume != null && (!crossLibIsNewer || (!useCrossCompleted && !useCrossProgress))
        var startPositionMs: Long? = null
        if (useOwnPosition) {
            // 本文件有可用位置 → 绝对位置 seek(现状不变)
            // polling 等就绪(参考 nipaplay): duration>0 且 video 已 reconfig(width>0)再 seek,
            // 避免冷启动 demux/video 未完成时 seek 撞上失效(已踩坑: seek 延迟数秒 + 视频崩 0x0)。
            // FILE_LOADED 时 demux/video reconfig 尚未完成, 那时 seek 会与初始 reconfig 冲突。
            // 纯音频(无 video 轨, width 恒 0): 3s 后降级为 duration>0 即 seek, 不死等 width。
            var attempts = 0
            while (engine.state.value.status != PlaybackStatus.ERROR && attempts < 150) {
                val mi = engine.mediaInfo.value
                val durOk = engine.state.value.durationMs > 0
                if (durOk && mi != null && mi.width > 0) break
                if (durOk && attempts >= 30) break  // 3s 降级: 纯音频/慢 reconfig
                delay(100)
                attempts++
            }
            if (engine.state.value.status != PlaybackStatus.ERROR) {
                startPositionMs = ownResume
                appLogger?.appEvent("player", "续播 seek=${ownResume}ms", LogLevel.INFO)
            }
        } else if (useCrossCompleted) {
            // 跨库已看完 → 不 seek, 从头播(重播语义)
            appLogger?.appEvent("player", "跨库已看完标记, 从头播", LogLevel.INFO)
        } else if (useCrossProgress) {
            // 跨库语义进度 → 比例换算 seek
            // polling 等就绪(需 duration>0 才能换算)
            var attempts = 0
            while (engine.state.value.status != PlaybackStatus.ERROR && attempts < 150) {
                val mi = engine.mediaInfo.value
                val durOk = engine.state.value.durationMs > 0
                if (durOk && mi != null && mi.width > 0) break
                if (durOk && attempts >= 30) break  // 3s 降级: 纯音频/慢 reconfig
                delay(100)
                attempts++
            }
            if (engine.state.value.status != PlaybackStatus.ERROR) {
                val dur = engine.state.value.durationMs
                if (dur > 0) {
                    // 比例换算: position = duration * watch_progress, 防止 seek 到末尾(留 5s 余量)
                    val pos = (dur * crossLib.watch_progress).toLong().coerceIn(0L, (dur - 5_000L).coerceAtLeast(0L))
                    if (pos > 0) {
                        startPositionMs = pos
                        appLogger?.appEvent("player", "跨库比例续播 seek=${pos}ms progress=${crossLib.watch_progress}", LogLevel.INFO)
                    }
                }
            }
        } else if (resumePosition != null) {
            // 无本文件记录、无跨库可用进度 → 使用初始位置(媒体服务器远端/外部)
            var attempts = 0
            while (engine.state.value.status != PlaybackStatus.ERROR && attempts < 150) {
                val mi = engine.mediaInfo.value
                val durOk = engine.state.value.durationMs > 0
                if (durOk && mi != null && mi.width > 0) break
                if (durOk && attempts >= 30) break  // 3s 降级: 纯音频/慢 reconfig
                delay(100)
                attempts++
            }
            if (engine.state.value.status != PlaybackStatus.ERROR) {
                startPositionMs = resumePosition
                appLogger?.appEvent("player", "初始位置续播 seek=${resumePosition}ms", LogLevel.INFO)
            }
        }
        if (engine.state.value.status == PlaybackStatus.ERROR) return
        resolvedStartPositionMs = startPositionMs ?: 0L
        if (resumeAttempt != resumeAttemptGeneration || resumeReady) return
        if (!playbackStartGate.permits(startToken, playbackLoadGeneration)) return
        val started = withContext(Dispatchers.IO) { engine.startPlaybackAt(startPositionMs) }
        if (!started) {
            engine.forceError("播放内核不可用")
            return
        }
        // native start 期间可能发生 STOP、用户暂停或新 load；旧决策必须立即补偿。
        if (!playbackStartGate.permits(startToken, playbackLoadGeneration)) {
            engine.pause()
            // 同一 load 已完成 seek/start，只是当前不允许播放；前台/用户恢复可直接 play。
            if (playbackStartGate.matchesLoad(startToken, playbackLoadGeneration)) {
                resumeReady = true
                val currentToken = playbackStartGate.capture(playbackLoadGeneration)
                if (playbackStartGate.permits(currentToken, playbackLoadGeneration)) engine.play()
            }
            return
        }
        resumeReady = true
    }

    fun requestPlay() {
        playbackStartGate.setPlayRequested(true)
        if (resumeReady) engine.play() else playRetrySignal++
    }

    fun requestPause() {
        playbackStartGate.setPlayRequested(false)
        engine.pause()
    }

    LaunchedEffect(playUrl) { resumeSeekFromRecord() }
    LaunchedEffect(playRetrySignal) {
        if (playRetrySignal > 0 && !resumeReady) resumeSeekFromRecord()
    }

    // 进度节流写入: 就绪后 + 续播 seek 完成后, upsert 建记录(含 duration/title), 之后每 10s updatePosition(单行轻写);
    // 退出 onDispose 用 finishPlayback 存位置+完成态(不碰弹幕字段)。
    LaunchedEffect(playUrl, playbackLoadGeneration) {
        engine.state.first {
            it.status == PlaybackStatus.READY || it.status == PlaybackStatus.PAUSED || it.status == PlaybackStatus.PLAYING || it.status == PlaybackStatus.ERROR
        }
        if (engine.state.value.status == PlaybackStatus.ERROR) return@LaunchedEffect
        // 等续播 seek 完成: 无记录时续促很快置 true; 有记录 seek 完置 true。
        // 不等的话节流 upsert(position=0) 抢在续播前覆盖已有记录 -> 从头播(本 bug 根因, 已修)。
        if (!resumeReady) snapshotFlow { resumeReady }.first { it }
        // 重查记录：有则保留 position 与弹幕匹配；确实不存在才建新记录。
        // B-09：读取失败不能当作“无记录”，否则随后的 upsert 会用初始快照覆盖旧数据。
        val existingResult = runSuspendCatching {
            AndroidPlayerLifecycleTasks.runSerialized(appLogger, "读取播放记录") {
                recordRepo.getByMediaKey(recordKey)
            }
        }
        val readError = existingResult.exceptionOrNull()
        if (readError != null) {
            appLogger?.appEvent(
                "player",
                "读取播放记录失败, 跳过本会话初始化写: ${readError.javaClass.simpleName}: ${readError.message}",
                LogLevel.WARN,
            )
            return@LaunchedEffect
        }
        val existing = existingResult.getOrNull()
        val initPos = existing
            ?.takeIf { it.is_completed == 0L }
            ?.position_ms
            ?: engine.position.value
        val initialRecord = buildRecord(initPos, engine.state.value.durationMs, 0L, existing)
        // B-09: 初始化写失败(队列满/SQLite)放弃本次写继续播; 播放不因记录子系统故障中断。
        // B-1: 入口写走 upsertEntry, sync_version 由 SQL 原子 +1。
        runSuspendCatching {
            AndroidPlayerLifecycleTasks.runSerialized(appLogger, "初始化播放记录") {
                recordRepo.upsertEntry(initialRecord)
            }
        }.onFailure { error ->
            appLogger?.appEvent("player", "初始化播放记录失败: ${error.javaClass.simpleName}: ${error.message}", LogLevel.WARN)
        }
        var lastPersistedPositionMs = initPos
        while (true) {
            delay(10_000)
            val currentState = engine.state.value
            if (currentState.isTerminalPlaybackState()) return@LaunchedEffect
            val pos = engine.position.value
            val dur = currentState.durationMs
            if (currentState.shouldPersistPeriodicPlayback(pos, lastPersistedPositionMs)) {
                val recordedAt = nextPlaybackWriteTimestamp()
                val submitted = recordWriteGate.submitIfOpen {
                    val progress = (pos.toDouble() / dur).coerceIn(0.0, 1.0)
                    // B-08 豁免说明(非 CR-070 背压放大器): submitRecord 的 task 签名是 `() -> Unit`(非 suspend),
                    // 在专用 record worker 单线程上跑(LifecycleRunnable.run), 此处 runBlocking 只阻塞该 worker,
                    // 不阻主线程/EDT。改 suspend 需重构 native/record/cleanup 三类 Runnable 队列架构, 面太大不做。
                    // 有界性保证: ①10s 周期写, 频率天然有界; ②recordWriteGate 释放即关(submitIfOpen 返回 false 退出循环);
                    // ③runCatching 包裹, SQLite 失败/RejectedExecution 只记 WARN 不上抛。故此处 runBlocking 安全。
                    AndroidPlayerLifecycleTasks.submitRecord(appLogger, "播放进度") {
                        runCatching {
                            runBlocking {
                                recordRepo.updatePosition(recordKey, pos, progress, recordedAt)
                            }
                        }.onFailure { error ->
                            appLogger?.appEvent(
                                "player",
                                "保存播放进度失败: ${error.javaClass.simpleName}: ${error.message}",
                                LogLevel.WARN,
                            )
                        }
                    }
                }
                if (!submitted) return@LaunchedEffect
                lastPersistedPositionMs = pos
            }
        }
    }

    val tracks by engine.tracks.collectAsStateWithLifecycle()
    val selectedTrackSignature = tracks.audio.firstOrNull { it.selected }?.id to
        tracks.subtitle.firstOrNull { it.selected }?.id
    LaunchedEffect(mediaServerReportCoordinator, selectedTrackSignature) {
        val coordinator = mediaServerReportCoordinator ?: return@LaunchedEffect
        val status = engine.state.value.status
        if (status == PlaybackStatus.PLAYING || status == PlaybackStatus.PAUSED) {
            coordinator.reportNow(currentMediaServerPlaybackState())
                .exceptionOrNull()
                ?.let(::logMediaServerReportFailure)
        }
    }
    // 播放设置弹层(字幕/音轨/倍速 分页): 轨道切换 + 外挂加载 + 临时样式调整
    var showSettingsSheet by remember { mutableStateOf(false) }
    var showEpisodeSheet by remember { mutableStateOf(false) }
    // 用户手动选轨标记: 自动选轨仅在未手动选过且无已选轨道时触发, 避免覆盖用户选择(含"关闭字幕")
    var userPickedSubtitle by remember { mutableStateOf(false) }
    var userPickedAudio by remember { mutableStateOf(false) }
    // 临时覆盖的样式(默认来自设置, 面板内调时改这个, 实时应用不写回设置)
    var subScale by remember { mutableFloatStateOf(subtitleScale) }
    var subBorder by remember { mutableFloatStateOf(subtitleBorderSize) }
    var subBold by remember { mutableStateOf(subtitleBold) }
    // 本部覆盖加载后字幕参数会变(有效值叠加), 同步到会话本地态(面板临时调整仍只改本地态, 不写回)
    // 并补推引擎: 引擎 init 的 PlayerConfig 已带首组合有效值, init 前首跑被 isReady 守卫安全忽略;
    // 覆盖晚到(=init 后)时参数变化重跑 effect, 新样式经运行时属性(对齐面板回调属性名)到达引擎
    LaunchedEffect(subtitleScale) {
        subScale = subtitleScale
        engine.setPropertyString("sub-scale", subtitleScale.toString())
    }
    LaunchedEffect(subtitleBorderSize) {
        subBorder = subtitleBorderSize
        engine.setPropertyString("sub-border-size", subtitleBorderSize.toString())
    }
    LaunchedEffect(subtitleBold) {
        subBold = subtitleBold
        engine.setPropertyString("sub-bold", if (subtitleBold) "yes" else "no")
    }

    // 外挂字幕 SAF 选择器: 选 .srt/.ass/.ssa, 拷到 cache 再 sub-add 喂 mpv
    val pickSubLauncher = rememberLauncherForActivityResult(
        androidx.activity.result.contract.ActivityResultContracts.OpenDocument(),
    ) { uri: android.net.Uri? ->
        if (uri != null) {
            scope.launch(kotlinx.coroutines.Dispatchers.IO) {
                runSuspendCatching {
                    val name = uri.lastPathSegment?.substringAfterLast('/') ?: "subtitle"
                    val ext = name.substringAfterLast('.', "srt").lowercase()
                    val lease = tempFileSession.newFile("sub_import", ext)
                    try {
                        checkNotNull(context.contentResolver.openInputStream(uri)) { "无法打开字幕文件" }.use { input ->
                            lease.file.outputStream().use { output ->
                                input.copyExternalSubtitleTo(output)
                            }
                        }
                        lease.file to name
                    } finally {
                        lease.close()
                    }
                }.onSuccess { (tmp, name) ->
                    engine.addExternalSubtitle(tmp.absolutePath, title = name.substringBeforeLast('.'))
                } // 失败静默: 无 logger 实例, 不走 logcat; UI 层字幕未加载即用户可见反馈
            }
        }
    }

    // 自动选偏好语言字幕轨: 内置字幕轨到达后, 按偏好语言正则匹配 title+lang 自动切。
    // 仅用户手动选过(含"关闭字幕")才不抢; mpv 自带的默认选轨可以覆盖——否则 mpv 默认选了
    // 英文字幕时, 用户偏好中文也不会切, 偏好设置形同虚设。
    LaunchedEffect(tracks.subtitle, defaultSubtitleTrackPattern) {
        val pattern = defaultSubtitleTrackPattern.trim()
        if (pattern.isEmpty() || userPickedSubtitle) return@LaunchedEffect
        val match = tracks.subtitle.firstOrNull { it.matchesTrackPattern(pattern) } ?: return@LaunchedEffect
        // 已选中且就是偏好轨, 无需重复切
        if (!match.selected) {
            engine.setSubtitleTrack(match.id)
            appLogger?.appEvent("player", "自动选字幕轨 id=${match.id} title=${match.title}", LogLevel.INFO)
        }
    }
    // 自动选偏好语言音轨: 同字幕逻辑, 默认偏好日文(二次元动漫)。
    LaunchedEffect(tracks.audio, defaultAudioTrackPattern) {
        val pattern = defaultAudioTrackPattern.trim()
        if (pattern.isEmpty() || userPickedAudio) return@LaunchedEffect
        val match = tracks.audio.firstOrNull { it.matchesTrackPattern(pattern) } ?: return@LaunchedEffect
        if (!match.selected) {
            engine.setAudioTrack(match.id)
            appLogger?.appEvent("player", "自动选音轨 id=${match.id} title=${match.title}", LogLevel.INFO)
        }
    }
    // 运行时热切换: 设置改了, 当前播放的 engine 同步切换(无需重新进播放器)
    LaunchedEffect(hwdec) { engine.setHardwareDecoding(hwdec) }
    LaunchedEffect(audioOutput) { engine.setAudioOutput(audioOutput) }
    LaunchedEffect(hdrMode) { engine.setHdrMode(hdrMode) }
    // cacheSize 需要重新 init 才生效, 运行时只能提示
    PlayerReleaseEffect(
        engine = engine,
        appLogger = appLogger,
        recordRepo = recordRepo,
        recordKey = recordKey,
        tempFileSession = tempFileSession,
        recordWriteGate = recordWriteGate,
        sessionCloseLease = sessionCloseLease,
        onFinalizePlayback = mediaServerReportCoordinator?.let { coordinator ->
            { finalPositionMs, _, failed ->
                coordinator.reportStopped(
                    currentMediaServerPlaybackState(finalPositionMs),
                    failed = failed,
                ).getOrThrow()
            }
        },
        lastValidPlayback = { lastValidPositionMs to lastValidDurationMs },
    )

    val state by engine.state.collectAsStateWithLifecycle()

    // 单个 EOF 只处理一次。自动下一集由 Activity 重建会话，确保 URL 认证、播放记录与 native
    // 所有权沿既有初始化/释放链切换；无下一集或“播完暂停”都停在终态并释放屏幕常亮。
    var playbackEndHandled by remember(playUrl, mediaKey) { mutableStateOf(false) }
    LaunchedEffect(state.eof, state.status, playbackEndBehavior, playbackQueue?.currentIndex) {
        val ended = state.eof || state.status == PlaybackStatus.ENDED
        if (!ended || playbackEndHandled) return@LaunchedEffect
        playbackEndHandled = true
        val nextIndex = playbackQueue?.currentIndex?.plus(1)
            ?.takeIf { it in playbackQueue.items.indices }
        if (playbackEndBehavior == PlaybackEndBehavior.AUTO_NEXT && nextIndex != null) {
            // 给 EOF 最终进度/远端 Stopped 观察者一个收敛窗口，再切换到下一会话。
            delay(350L)
            onSelectQueueIndex(nextIndex)
        } else {
            engine.pause()
        }
    }

    // 仅实际播放且未暂停时保持屏幕常亮；暂停或离开播放状态后允许系统自动息屏。
    DisposableEffect(state.paused, state.status) {
        val window = activity?.window
        if (window != null) {
            val keepScreenOn = state.shouldKeepScreenOn()
            if (keepScreenOn) {
                window.addFlags(android.view.WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
            } else {
                window.clearFlags(android.view.WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
            }
        }
        onDispose { }
    }
    // B-03: 播放状态 ↔ 音频焦点联动。
    // - 播放中(未暂停且非 ENDED/ERROR): 请求焦点(幂等, 缓冲中同样保持);
    // - 暂停/播完/出错: 放弃焦点; **例外**: 因焦点丢失被暂停时不放弃——瞬时丢失(来电/导航提示)
    //   保留请求, 系统会在抢占方结束后回送 AUDIOFOCUS_GAIN 自动恢复; 放弃则 GAIN 永不再来。
    LaunchedEffect(state.paused, state.status) {
        if (!state.paused &&
            state.status != PlaybackStatus.ENDED &&
            state.status != PlaybackStatus.ERROR
        ) {
            audioFocusController.requestForPlayback()
        } else if (!audioFocusController.pausedByAudioFocusLoss) {
            audioFocusController.abandonForPlayback()
        }
    }
    // 退出播放器时释放音频焦点: 离开组合会取消上面的 effect 而不执行 abandon,
    // 不补的话 AudioFocusRequest 永久残留(AudioManager 长期认为本应用占有焦点, 影响其他媒体应用仲裁)。
    DisposableEffect(Unit) {
        onDispose { audioFocusController.abandonForPlayback() }
    }
    // 后台自动暂停 / 回前台条件续播: Home 回桌面或切到其他应用(ON_STOP)时若正在播放则暂停并标记,
    // 回到前台(ON_START)且非 EOF/ERROR 时续播。用 ON_STOP/ON_START 而非 ON_PAUSE/ON_RESUME——
    // 后者会被通知栏下拉/分屏失焦/透明 Activity 误触发。暂停走 engine.pause()(与用户点暂停/音频焦点同路径),
    // B-03 据 state.paused 自动 abandon/重请求焦点, 无需在此手动管焦点。
    // pausedByLifecycle 区分"被后台暂停"与"用户手动暂停": 用户手动暂停时本标志为 false, 回前台不续播。
    DisposableEffect(lifecycleOwner) {
        val observer = androidx.lifecycle.LifecycleEventObserver { _, event ->
            when (event) {
                androidx.lifecycle.Lifecycle.Event.ON_STOP -> {
                    playbackStartGate.setForeground(false)
                    val s = engine.state.value
                    if (!s.paused && s.status == PlaybackStatus.PLAYING) {
                        engine.pause()
                        pausedByLifecycle = true
                        appLogger?.appEvent("player", "进入后台, 自动暂停", LogLevel.INFO)
                    } else if (!resumeReady) {
                        pausedByLifecycle = true
                    }
                }
                androidx.lifecycle.Lifecycle.Event.ON_START -> {
                    playbackStartGate.setForeground(true)
                    val playbackPermitted = playbackStartGate.permitsCurrentPlayback()
                    if (pausedByLifecycle) {
                        pausedByLifecycle = false
                        val s = engine.state.value
                        if (
                            playbackPermitted &&
                            s.status != PlaybackStatus.ENDED &&
                            s.status != PlaybackStatus.ERROR
                        ) {
                            if (resumeReady) {
                                engine.resumeAfterBackground()
                            } else {
                                playRetrySignal++
                            }
                            appLogger?.appEvent("player", "回到前台, 自动续播", LogLevel.INFO)
                        }
                    } else if (
                        playbackPermitted &&
                        !resumeReady &&
                        engine.state.value.status != PlaybackStatus.ERROR
                    ) {
                        playRetrySignal++
                    }
                }
                else -> {}
            }
        }
        lifecycleOwner.lifecycle.addObserver(observer)
        onDispose {
            playbackStartGate.setForeground(false)
            lifecycleOwner.lifecycle.removeObserver(observer)
        }
    }
    LaunchedEffect(mediaServerReportCoordinator, state.paused) {
        val coordinator = mediaServerReportCoordinator ?: return@LaunchedEffect
        if (state.status == PlaybackStatus.PLAYING || state.status == PlaybackStatus.PAUSED) {
            coordinator.reportNow(currentMediaServerPlaybackState())
                .exceptionOrNull()
                ?.let(::logMediaServerReportFailure)
        }
    }
    LaunchedEffect(mediaServerReportCoordinator, state.eof) {
        val coordinator = mediaServerReportCoordinator ?: return@LaunchedEffect
        if (!state.eof) return@LaunchedEffect
        // 播完(EOF)立即用快照位置报一次, 服务端据此记"已看完"/清续播点; 周期报告因非 PLAYING 已跳过。
        coordinator.reportNow(currentMediaServerPlaybackState())
            .exceptionOrNull()
            ?.let(::logMediaServerReportFailure)
    }
    LaunchedEffect(mediaServerReportCoordinator, mediaServerSeekReportGeneration) {
        val coordinator = mediaServerReportCoordinator ?: return@LaunchedEffect
        if (mediaServerSeekReportGeneration == 0) return@LaunchedEffect
        delay(250)
        coordinator.reportNow(currentMediaServerPlaybackState())
            .exceptionOrNull()
            ?.let(::logMediaServerReportFailure)
    }
    val mediaInfo by engine.mediaInfo.collectAsStateWithLifecycle()

    // 弹幕数据加载: 视频 READY/PLAYING 后, DanmakuMatcher 自动匹配 + fetch 拉弹幕。
    // recognizeAnime 关 / 凭证空 / 弹幕关时不加载(entries 空 -> DanmakuLayer 不渲染)。
    var danmakuEntries by remember { mutableStateOf<List<DanmakuEntry>>(emptyList()) }
    // 匹配方式气泡提醒(开启时, 每次匹配到弹幕弹 2s 小气泡显示匹配方式)
    var matchToast by remember { mutableStateOf<String?>(null) }
    // 引擎一次性提示(例如 HDR 直出失败已自动降级 SDR): 独立于匹配气泡, 停留更久(3.5s)。
    var playerNotice by remember { mutableStateOf<PlayerNotice?>(null) }
    LaunchedEffect(engine) {
        engine.notices.collect { notice -> playerNotice = notice }
    }
    LaunchedEffect(playerNotice?.id) {
        if (playerNotice != null) {
            kotlinx.coroutines.delay(3500)
            playerNotice = null
        }
    }
    var screenshotInProgress by remember { mutableStateOf(false) }
    var videoSurfaceView by remember { mutableStateOf<SurfaceView?>(null) }
    var episodeDescriptionExpanded by remember(animeContext?.episodeDescription) { mutableStateOf(false) }
    // 手动匹配弹幕对话框(弹幕页按钮 或 自动匹配失败时主动触发)
    var showManualMatchDialog by remember { mutableStateOf(false) }
    var manualMatchFetchJob by remember(playUrl) { mutableStateOf<Job?>(null) }
    DisposableEffect(playUrl) {
        onDispose {
            manualMatchFetchJob?.cancel()
            manualMatchFetchJob = null
        }
    }
    LaunchedEffect(recognizeAnime) {
        if (!recognizeAnime) {
            showManualMatchDialog = false
            manualMatchFetchJob?.cancel()
            manualMatchFetchJob = null
        }
    }
    LaunchedEffect(matchToast) {
        if (matchToast != null) { kotlinx.coroutines.delay(2000); matchToast = null }
    }
    // 弹幕数据加载: key = (playUrl, danmakuConfig.enabled, playbackLoadGeneration)(不 key state.status)
    // -> 状态抖动(READY/PLAYING/BUFFERING 闪烁)不会取消正在跑的 fetch。内部等播放器就绪后再匹配+拉取。
    // - danmakuConfig.enabled 入 key(B-02): 以"弹幕关闭"进播放器后中途开启, key 变化重启 effect 加载本集弹幕;
    //   若只 key playUrl, 入场时 effect 跑一次即被 !enabled 守卫提前返回, 本集弹幕永不加载。
    // - playbackLoadGeneration 入 key(A-06): 错误页重试递增 generation 重启播放记录/外挂字幕流程, 弹幕随之重启;
    //   否则首次加载 ERROR 后点重试, 弹幕整场不加载。
    // effect 内的 danmakuEntries.isNotEmpty() 守卫保证重跑无重复加载副作用, 每个 playUrl 实质只加载一次。
    // - recognizeAnime 入 key: 关闭时取消正在等待就绪/匹配中的协程并跳过; 关闭期间进播放器再开启也重启加载。
    LaunchedEffect(playUrl, danmakuConfig.enabled, playbackLoadGeneration, recognizeAnime) {
        if (!recognizeAnime || !danmakuConfig.enabled) return@LaunchedEffect
        if (danmakuEntries.isNotEmpty()) return@LaunchedEffect  // 已加载, 不重复
        val api = dandanplayApi ?: return@LaunchedEffect  // 凭证空 -> api null -> 不加载
        // 等播放器就绪(READY/PLAYING); 出错则放弃。engine.state.first 挂起到首个匹配值。
        val st = engine.state.first {
            it.status == PlaybackStatus.READY || it.status == PlaybackStatus.PAUSED || it.status == PlaybackStatus.PLAYING || it.status == PlaybackStatus.ERROR
        }
        if (st.status == PlaybackStatus.ERROR) return@LaunchedEffect
        if (danmakuEntries.isNotEmpty()) return@LaunchedEffect  // double-check(等就绪期间可能已被填)

        val matchPath = if (playSourceKind == MediaSourceKind.SMB) {
            smbDanmakuMatchPath(playUrl)
        } else {
            mediaIdentityUrl
        }
        // 回退链先去 query 再去路径(A-10): 媒体服务器播放 URL 的 query 含 PlaySessionId,
        // 不能随文件名一起发给第三方弹弹play 匹配 API(也避免会话 ID 落日志)。
        val fileName = playTitle.ifBlank { matchPath.substringBefore('?').substringAfterLast('/') }.let {
            runCatching { java.net.URLDecoder.decode(it, "UTF-8") }.getOrDefault(it)
        }
        val matcher = DanmakuMatcher(api)
        val trustedSubjectId = animeContext?.bangumiSubjectId?.takeIf { it > 0L }
        val directAnimeId = animeContext?.dandanplayAnimeId?.takeIf { it > 0L }
        val bangumiAnimeId = trustedSubjectId?.let { subjectId ->
            withContext(Dispatchers.IO) {
                matcher.resolveAnimeIdByBangumiSubject(
                    subjectId,
                    listOfNotNull(animeContext.seriesTitle, DanmakuMatcher.cleanSearchKeyword(fileName)),
                    animeContext.localSeasonNumber?.takeIf { it in 1L..Int.MAX_VALUE.toLong() }?.toInt(),
                )
            }
        }
        val expectedAnimeId = bangumiAnimeId ?: directAnimeId
        val identityConstrained = trustedSubjectId != null || directAnimeId != null
        // 被忽略集(正漂移前 offset 集 = 先行篇): 各源话数体系分裂, 集号类匹配/缓存快捷路径
        // 全部绕开, 只信文件哈希(preferHash)。正漂移下其余集的顺序号也要按"排除被忽略集后
        // 的正片序数"换算(本地集号 - offset), 否则比弹弹条目内正片序列多出一集(实测 E2 匹配
        // 到第2话)。
        val ignoredEpisode = animeContext?.let { context ->
            context.localEpisodeNumber?.let { local ->
                isOffsetIgnoredEpisode(context.bangumiEpisodeOffset, local)
            }
        } == true
        val directEpisodeOrdinal = animeContext?.localEpisodeNumber
            ?.takeIf { it in 1L..Int.MAX_VALUE.toLong() }
            ?.toInt()
            ?.let { local ->
                shiftedDanmakuEpisodeNumber(local, animeContext?.bangumiEpisodeOffset ?: 0L)
            }
        val expectedShortcutEpisodeOrdinal = animeContext?.let { context ->
            directEpisodeOrdinal?.takeIf { context.bangumiEpisodeOffset != 0L }
        }
        if (bangumiAnimeId != null && directAnimeId != null && bangumiAnimeId != directAnimeId) {
            appLogger?.appEvent(
                "danmaku",
                "季度身份冲突：Bangumi 关联=$bangumiAnimeId，刮削记录=$directAnimeId，按 Bangumi 关联优先",
                LogLevel.WARN,
            )
        }

        // 先查播放记录: 有 danmaku_episode_id 直接套用(省 hash 计算 + 网络匹配), 跳过三级匹配
        // B-09: 读失败(SQLite 异常)视为无弹幕记录, 回落下方匹配流程, 不向 LaunchedEffect 抛。
        val pbRecord = withContext(Dispatchers.IO) {
            runSuspendCatching { recordRepo.getByMediaKey(recordKey) }.getOrNull()
        }
        if (pbRecord?.danmaku_episode_id != null && !ignoredEpisode && isDanmakuShortcutCompatible(
                savedAnimeId = pbRecord.danmaku_anime_id,
                savedMatchMethod = pbRecord.danmaku_match_method,
                expectedAnimeId = expectedAnimeId,
                identityConstrained = identityConstrained,
                savedEpisodeOrdinal = null,
                expectedEpisodeOrdinal = expectedShortcutEpisodeOrdinal,
            )
        ) {
            val entries = withContext(Dispatchers.IO) {
                runSuspendCatching { DandanplaySourceProvider(api).fetch(pbRecord.danmaku_episode_id) }
                    .getOrElse { emptyList() }
            }
            danmakuEntries = entries
            currentEpisodeTitle = pbRecord.danmaku_episode_title ?: ""
            if (danmakuShowMatchToast) matchToast = "弹幕匹配方式：播放记录（${pbRecord.danmaku_anime_title ?: ""}）"
            appLogger?.appEvent("danmaku", "播放记录命中 番=${pbRecord.danmaku_anime_title}", LogLevel.INFO)
            return@LaunchedEffect
        }
        if (pbRecord?.danmaku_episode_id != null && identityConstrained) {
            appLogger?.appEvent("danmaku", "忽略与当前季度身份不一致的旧播放记录", LogLevel.WARN)
        }

        // WebDAV 使用稳定 URL，SMB 使用无凭据 mediaKey；两者都只在 TMDB 未命中时计算远程哈希。
        // 本地没有稳定远程身份，先算文件哈希用于查手动匹配缓存。
        val stableRemoteKey = when {
            mediaServerPlayback != null -> null
            playSourceKind == MediaSourceKind.SMB -> recordKey
            mediaIdentityUrl.startsWith("http", ignoreCase = true) -> mediaIdentityUrl
            else -> null
        }
        val eagerFileHash = if (mediaServerPlayback == null && stableRemoteKey == null) computeHash() else null
        // 1. 查缓存：媒体服务器/SMB 用稳定 recordKey，WebDAV 用 URL，本地用文件哈希。
        val cacheKey = danmakuManualCacheKey(
            isMediaServer = mediaServerPlayback != null,
            recordKey = recordKey,
            stableRemoteKey = stableRemoteKey,
            fileHash = eagerFileHash?.second,
        )
        val cached = cacheKey?.let { k ->
            withContext(Dispatchers.IO) {
                runSuspendCatching { onLoadManualMatch?.invoke(k) }.getOrNull()
            }
        }
        if (cached != null && !ignoredEpisode && isDanmakuShortcutCompatible(
                savedAnimeId = cached.animeId,
                savedMatchMethod = cached.matchMethod,
                expectedAnimeId = expectedAnimeId,
                identityConstrained = identityConstrained,
                savedEpisodeOrdinal = cached.episodeOrdinal,
                expectedEpisodeOrdinal = expectedShortcutEpisodeOrdinal,
            )
        ) {
            val entries = withContext(Dispatchers.IO) {
                runSuspendCatching { DandanplaySourceProvider(api).fetch(cached.episodeId) }
                    .getOrElse { emptyList() }
            }
            danmakuEntries = entries
            currentEpisodeTitle = cached.episodeTitle
            if (danmakuShowMatchToast) matchToast = "弹幕匹配方式：缓存命中（${cached.animeTitle}）"
            appLogger?.appEvent("danmaku", "缓存命中 key=${cacheKey.take(8)} 番=${cached.animeTitle}", LogLevel.INFO)
            return@LaunchedEffect
        }
        if (cached != null && identityConstrained) {
            appLogger?.appEvent("danmaku", "忽略与当前季度身份不一致的旧文件缓存", LogLevel.WARN)
        }
        // 2. 自动匹配：数据库 TMDB -> 播放路径 TMDB -> hash。去掉文件名搜索(取首结果易错, 失败弹手动更准)
        val result = withContext(Dispatchers.IO) {
            runSuspendCatching {
                val hint = mediaServerPlayback?.plan?.danmakuHint
                if (tmdbId != null && hint?.tmdbId != null && tmdbId != hint.tmdbId) {
                    appLogger?.appEvent(
                        "danmaku",
                        "TMDB 元数据冲突：数据库=$tmdbId，媒体服务器=${hint.tmdbId}，按数据库优先",
                        LogLevel.WARN,
                    )
                }
                val structuredTmdbId = tmdbId ?: hint?.tmdbId
                val structuredSeason = resolveDanmakuSeasonHint(animeContext, seasonNumber, hint?.seasonNumber)
                // 被忽略集(先行篇)无可信集号(hint 置空); 正漂移下其余集换算到条目坐标
                // (本地-offset)防本地号直连条目集号错配一集; 负漂移保持本地号, 由 locateEpisode
                // 的正向换算(本地+offset=全系列号)兜底——无职 S1 下部既有正确路径, 不得回归。
                val structuredEpisode = resolveDanmakuEpisodeHint(animeContext, episodeNumber, hint?.episodeNumber)
                    ?.let { local -> shiftedDanmakuEpisodeNumber(local, animeContext?.bangumiEpisodeOffset ?: 0L) }
                val pathTmdbId = if (DanmakuMatchMethod.TMDB_PATH in danmakuMatchConfig.matchOrder) {
                    matcher.extractTmdbId(matchPath, danmakuMatchConfig.tmdbIdMatchPattern)
                } else {
                    null
                }
                if (structuredTmdbId != null && pathTmdbId != null && structuredTmdbId != pathTmdbId) {
                    appLogger?.appEvent(
                        "danmaku",
                        "TMDB 元数据冲突：数据库=$structuredTmdbId，播放路径=$pathTmdbId，按数据库优先",
                        LogLevel.WARN,
                    )
                }
                // 已确认条目身份优先精确匹配; 失败(条目仲裁错选/集号超界)时回落完整优先级链,
                // 让 TMDB 定位与全系列集号覆盖兜底接手, 不在此短路成"未匹配"。
                // 被忽略集(先行篇)例外: 条目集号体系对该集必然错位, 跳过集号捷径交由强制哈希。
                (if (expectedAnimeId != null && !ignoredEpisode) {
                    matcher.matchByAnimeId(
                        animeId = expectedAnimeId,
                        fileName = fileName,
                        episodeHint = structuredEpisode.takeIf { directEpisodeOrdinal == null },
                        episodeOrdinalHint = directEpisodeOrdinal,
                        bangumiEpisodeOffset = animeContext?.bangumiEpisodeOffset ?: 0L,
                        matchMethod = if (bangumiAnimeId != null) {
                            DanmakuMatchMethod.BANGUMI_DATABASE
                        } else {
                            DanmakuMatchMethod.DANDANPLAY_DATABASE
                        },
                    )
                } else {
                    null
                }) ?: matcher.matchByPriority(
                    fileName = fileName,
                    urlOrPath = matchPath,
                    config = danmakuMatchConfig,
                    hashProvider = { eagerFileHash ?: computeHash() },
                    databaseTmdbId = structuredTmdbId,
                    seasonHint = structuredSeason,
                    episodeHint = structuredEpisode,
                    episodeOrdinalHint = directEpisodeOrdinal,
                    bangumiEpisodeOffset = animeContext?.bangumiEpisodeOffset ?: 0L,
                    preferHash = animeContext?.episodeOutsideTmdb == true,
                )
            }.getOrNull()
        }
        if (result != null) {
            currentEpisodeTitle = result.episodeTitle
            // 存缓存：复用与查询相同的稳定身份或文件哈希。
            val saveKey = danmakuManualCacheKey(
                isMediaServer = mediaServerPlayback != null,
                recordKey = recordKey,
                stableRemoteKey = stableRemoteKey,
                fileHash = eagerFileHash?.second,
            )
            saveKey?.let { k ->
                onSaveManualMatch?.invoke(
                    k,
                    ManualMatchCacheEntry(
                        result.episodeId,
                        result.animeId,
                        result.animeTitle,
                        result.episodeTitle,
                        platformTimeMillis(),
                        result.matchMethod.name,
                        directEpisodeOrdinal,
                    ),
                )
            }
            // 存播放记录(下次套用省 hash+网络; media_key=contentUri/url 与缓存 key 互补)。
            // B11: 走与初始 upsert 同一序列化记录队列(recordAdmission FIFO, runSerialized); 旧实现裸
            // withContext(IO) 可能与初始整行 INSERT OR REPLACE 并行, 陈旧快照把刚写入的弹幕匹配字段擦除。
            // 队列饱和时 runSerialized 抛 RejectedExecutionException, 由 runSuspendCatching 吞掉(同原静默语义, 不新起线程/scope)。
            runSuspendCatching {
                AndroidPlayerLifecycleTasks.runSerialized(appLogger, "写弹幕匹配记录") {
                    recordRepo.updateDanmaku(recordKey, result.episodeId, result.animeId, result.animeTitle, result.episodeTitle, result.matchMethod.name)
                }
            }
            danmakuEntries = withContext(Dispatchers.IO) {
                runSuspendCatching { DandanplaySourceProvider(api).fetch(result.episodeId) }
                    .getOrElse { emptyList() }
            }
            appLogger?.appEvent("danmaku", "匹配命中 方式=${result.matchMethod} 番剧=${result.animeTitle} 集=${result.episodeTitle}", LogLevel.INFO)
            if (danmakuShowMatchToast) {
                matchToast = "弹幕匹配方式：${matchMethodLabel(result.matchMethod)}（${result.animeTitle}）"
            }
        } else {
            // 自动匹配失败 -> 开关开才主动弹手动匹配(关后需用户手动点按钮)
            appLogger?.appEvent("danmaku", "未匹配 文件名=$fileName, ${if (danmakuAutoManualMatch) "弹手动匹配" else "自动拉起已关"}", LogLevel.WARN)
            if (danmakuShowMatchToast) matchToast = "弹幕未匹配, 建议手动匹配"
            if (danmakuAutoManualMatch) showManualMatchDialog = true
        }
    }

    // 同目录外挂字幕自动加载(无内封时): 等就绪 + track-list 稳定后, 若 tracks.subtitle 为空
    // (无内封且未手动加外挂), 找同目录同名字幕(严格同名 + 带中文语言段, 按语言偏好排序)并加载首个。
    // PlayerActivity 独立 Activity 拿不到 source, siblingSubtitleLoader 从 mediaKey/contentUri 重建列目录能力。
    LaunchedEffect(playUrl) {
        if (!autoLoadSiblingSubtitle || siblingSubtitleLoader == null) return@LaunchedEffect
        var attempts = 0
        while (engine.state.value.status != PlaybackStatus.ERROR && attempts < 60) {
            val mi = engine.mediaInfo.value
            val durOk = engine.state.value.durationMs > 0
            if (durOk && mi != null && mi.width > 0) break
            if (durOk && attempts >= 30) break
            kotlinx.coroutines.delay(100)
            attempts++
        }
        if (engine.state.value.status == PlaybackStatus.ERROR) return@LaunchedEffect
        kotlinx.coroutines.delay(150)  // 让 track-list 上报稳定
        if (engine.tracks.value.subtitle.isNotEmpty()) return@LaunchedEffect  // 有内封或已加载外挂 -> 不抢
        val cands = withContext(Dispatchers.IO) {
            runSuspendCatching {
                siblingSubtitleLoader.listCandidates(mediaKey, contentUri, playTitle, subtitleLanguagePreference)
            }.getOrDefault(emptyList())
        }
        val first = cands.firstOrNull() ?: return@LaunchedEffect
        val lease = tempFileSession.newFile(
            "sub_auto",
            first.displayName.substringAfterLast('.', "srt"),
        )
        val file = try {
            siblingSubtitleLoader.download(first, lease.file)
        } finally {
            lease.close()
        } ?: return@LaunchedEffect
        engine.addExternalSubtitle(file.absolutePath, title = first.displayName.substringBeforeLast('.'))
        appLogger?.appEvent("player", "自动加载同目录字幕 ${first.displayName}", LogLevel.INFO)
    }

    // 同目录字幕手动选择器(字幕面板"从同目录选择"触发)
    var siblingSubs by remember { mutableStateOf<List<io.github.weiyongzenqi.unuplayer.core.media.SiblingSubtitleLoader.Candidate>>(emptyList()) }
    var showSiblingSubDialog by remember { mutableStateOf(false) }

    var showControls by remember { mutableStateOf(true) }
    var showInfoPanel by remember { mutableStateOf(false) }

    // 控制层 5 秒无操作自动隐藏: 显示后计时, 到点自动收起(拖动/长按进行中除外)。
    // 拖动 seek/长按倍速时 seeking/longPressActive 为 true, 此时即使到点也不隐藏。
    // sliderDragging: 进度条 Slider 拖动中(独立于根手势 seeking), 也抑制自动隐藏,
    // 但不触发根手势的浮动 seek 提示(那个用 seekTargetMs/seekBaseMs, 与 Slider 无关)。
    var seeking by remember { mutableStateOf(false) }
    var longPressActive by remember { mutableStateOf(false) }
    var sliderDragging by remember { mutableStateOf(false) }
    var controlsInteractionGeneration by remember { mutableLongStateOf(0L) }
    fun renewControlsDeadline(show: Boolean = false) {
        if (show) showControls = true
        controlsInteractionGeneration++
    }
    LaunchedEffect(showControls, controlsInteractionGeneration) {
        if (showControls) {
            val timeoutGeneration = controlsInteractionGeneration
            delay(5000)
            // 旧 timeout 不能关闭后续交互打开/续期的新一轮控制层。
            if (shouldHidePlayerControls(
                    timeoutGeneration = timeoutGeneration,
                    currentGeneration = controlsInteractionGeneration,
                    gestureActive = seeking || longPressActive || sliderDragging,
                )
            ) {
                showControls = false
            }
        }
    }

    // === 手势状态 ===
    val audioManager = remember { context.getSystemService(Context.AUDIO_SERVICE) as? AudioManager }
    val maxVolume = audioManager?.getStreamMaxVolume(AudioManager.STREAM_MUSIC) ?: 15
    val haptic = LocalHapticFeedback.current  // 长按倍速触觉提醒, 尊重系统触感设置(系统关则不震)

    // 读系统当前媒体音量(0..maxVolume → 归一化 0..1)
    fun systemVolumeRatio(): Float {
        val cur = audioManager?.getStreamVolume(AudioManager.STREAM_MUSIC) ?: 0
        return if (maxVolume > 0) cur.toFloat() / maxVolume else 0f
    }
    // 读系统当前亮度(归一化 0..1, 强制 coerce 防越界)。
    // 自动亮度模式回退 0.5(应用级 window brightness 无法读真实面板亮度, 用中间值作起点)。
    // 注: 安卓11 等旧版 SCREEN_BRIGHTNESS 在自动亮度下可能返回 255, 必须先判 mode。
    fun systemBrightnessRatio(): Float {
        val resolver = context.contentResolver
        val mode = runCatching {
            Settings.System.getInt(resolver, Settings.System.SCREEN_BRIGHTNESS_MODE, 0)
        }.getOrDefault(0)
        return if (mode == Settings.System.SCREEN_BRIGHTNESS_MODE_AUTOMATIC) {
            0.5f
        } else {
            runCatching {
                (Settings.System.getInt(resolver, Settings.System.SCREEN_BRIGHTNESS, 128)
                    .toFloat() / 255f).coerceIn(0f, 1f)
            }.getOrDefault(0.5f)
        }
    }

    // 长按倍速(longPressActive 已在上方声明, 与自动隐藏共用)
    var rateBeforeLongPress by remember { mutableFloatStateOf(1f) }

    // 横向 seek 拖动(seeking 已在上方声明, 与自动隐藏共用)
    var seekTargetMs by remember { mutableLongStateOf(0L) }
    var seekBaseMs by remember { mutableLongStateOf(0L) }   // 按下时位置, 供浮层算偏移

    // 纵向亮度(左半屏)/ 音量(右半屏)
    // P3③: systemBrightnessRatio/systemVolumeRatio 走 Settings.System.getInt(binder IPC),
    // 不在组合期(remember 初值)与手势主线程同步执行: 初值先用默认值顶上, LaunchedEffect 在 IO 异步读入,
    // 之后手势复用缓存值, 不再每按一次读一次。
    var showBrightness by remember { mutableStateOf(false) }
    var brightnessVal by remember { mutableFloatStateOf(0.5f) }  // 0.5 = 自动亮度回退中点, 与 systemBrightnessRatio 回退一致
    var showVolume by remember { mutableStateOf(false) }
    // 音量浮层量纲是 0..1 系统媒体音量比例, 初始用系统当前值(非 state.volume——那是 mpv volume 恒 100,
    // 否则首次显示音量浮层会显示 1000%)。首拖即被 baseVolume 覆盖, 此处仅为初始正确。
    var volumeVal by remember { mutableFloatStateOf(0f) }
    LaunchedEffect(Unit) {
        withContext(Dispatchers.IO) {
            brightnessVal = systemBrightnessRatio()
            volumeVal = systemVolumeRatio()
        }
    }

    // HDR: 按片源 gamma + 用户 hdrMode 动态切换 Activity window colorMode。
    // libmpv-android native 未设 ANativeWindow dataspace, setColorMode 是第一步补偿。
    // API 33+ 才有 Window.setColorMode; 低版本静默不切(不崩)。
    val hdrEnabled = hdrMode == HdrMode.HDR_PASSTHROUGH ||
        (hdrMode == HdrMode.AUTO && platformInfo.supportsHdr)
    val gamma = mediaInfo?.hdrInfo?.gamma
    DisposableEffect(gamma, hdrEnabled) {
        // hdrEnabled=false 时也要显式复位为 DEFAULT: 旧实现仅在 hdrEnabled=true 分支内设 colorMode,
        // 导致同一播放器会话内从 HDR 档切到 OFF/SDR 时 window 仍停留 COLOR_MODE_HDR → "关不掉"。
        // 注意(A-3 统一): HDR 三件套(target-colorspace-hint/tone-mapping/hdr-compute-peak)可运行时
        // 热切(引擎 setHdrMode); 但 HDR 直出需 Vulkan 后端——OpenGL 后端切直通档不生效
        // (引擎记 WARN), 需重进播放器 + HDR 片源触发 reinit 到 Vulkan。window colorMode
        // 跟着 hdrEnabled 实时复位无害, 且避免残留 HDR。
        if (Build.VERSION.SDK_INT >= 33) {
            val activity = context as? android.app.Activity
            activity?.window?.let { w ->
                val wantHdr = hdrEnabled && (gamma == "pq" || gamma == "hlg")
                // 动态切换: HDR 片源切 HDR, SDR 片源切回 DEFAULT(否则切视频后停留 HDR 发灰)
                w.colorMode =
                    if (wantHdr) ActivityInfo.COLOR_MODE_HDR else ActivityInfo.COLOR_MODE_DEFAULT
            }
        }
        onDispose {
            // 离开播放器复位为默认, 避免影响其他页面
            if (Build.VERSION.SDK_INT >= 33) {
                (context as? android.app.Activity)?.window?.colorMode =
                    ActivityInfo.COLOR_MODE_DEFAULT
            }
        }
    }

    // 海报墙明确剧集默认进入竖屏视频详情；全屏按钮切横屏时只改变布局和方向，不重建 engine。
    // 其他来源保留原有按视频尺寸锁定方向的行为。
    val videoW = mediaInfo?.width ?: 0
    val videoH = mediaInfo?.height ?: 0
    val isLandscapeVideo = videoW > 0 && videoH > 0 && videoW > videoH
    LaunchedEffect(hasAnimeDetail, animeFullscreen, isLandscapeVideo, videoW, videoH) {
        activity?.requestedOrientation = when {
            hasAnimeDetail && animeFullscreen -> ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE
            hasAnimeDetail -> ActivityInfo.SCREEN_ORIENTATION_SENSOR_PORTRAIT
            videoW > 0 && videoH > 0 && !isLandscapeVideo -> ActivityInfo.SCREEN_ORIENTATION_SENSOR_PORTRAIT
            else -> ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE
        }
    }
    DisposableEffect(activity) {
        onDispose { activity?.requestedOrientation = ActivityInfo.SCREEN_ORIENTATION_UNSPECIFIED }
    }

    DisposableEffect(smbFdAccess) {
        onDispose { smbFdAccess?.close() }
    }

    // B-03: 拔耳机/断蓝牙(ACTION_AUDIO_BECOMING_NOISY)立即暂停, 防声音突然外放; 不自动恢复(保守,
    // 用户手动继续)。receiver 生命周期随本组合: 进播放器注册, 任何出口(正常返回/预测返回/Activity 销毁)
    // onDispose 注销防泄漏。onReceive 在主线程, 只发 engine.pause() 指令(与用户点暂停同路径), 不做 IO。
    DisposableEffect(Unit) {
        val noisyReceiver = object : BroadcastReceiver() {
            override fun onReceive(receiverContext: Context?, receiverIntent: Intent?) {
                appLogger?.appEvent("player", "音频输出设备断开, 暂停播放", LogLevel.INFO)
                requestPause()
            }
        }
        // targetSdk 34+: 系统广播必须显式 RECEIVER_EXPORTED; ContextCompat 按版本分派。
        androidx.core.content.ContextCompat.registerReceiver(
            context,
            noisyReceiver,
            IntentFilter(AudioManager.ACTION_AUDIO_BECOMING_NOISY),
            androidx.core.content.ContextCompat.RECEIVER_EXPORTED,
        )
        onDispose {
            runCatching { context.unregisterReceiver(noisyReceiver) }
        }
    }

    // 播放器存续期间统一使用 edge-to-edge，由 Compose 在竖屏详情中消费安全区；
    // 全屏只切换系统栏可见性。避免 DecorView 与 Compose 两套 inset 机制在旋转时互相依赖。
    LaunchedEffect(isPortraitAnimeDetail, activity) {
        activity?.window?.let { w ->
            val controller = androidx.core.view.WindowInsetsControllerCompat(w, w.decorView)
            androidx.core.view.WindowCompat.setDecorFitsSystemWindows(w, false)
            if (isPortraitAnimeDetail) {
                controller.show(androidx.core.view.WindowInsetsCompat.Type.systemBars())
            } else {
                controller.systemBarsBehavior =
                    androidx.core.view.WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
                controller.hide(androidx.core.view.WindowInsetsCompat.Type.systemBars())
            }
            w.attributes = w.attributes.apply {
                // ALWAYS(API31+)强制铺满 cutout(含长边), 否则 SHORT_EDGES; 填横屏左侧挖孔
                layoutInDisplayCutoutMode = if (isPortraitAnimeDetail) {
                    android.view.WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_DEFAULT
                } else if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.S) {
                    android.view.WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_ALWAYS
                } else {
                    android.view.WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES
                }
            }
        }
    }

    // 离开播放器时统一复原系统栏、Cutout、常亮标记和进入前的窗口亮度。
    DisposableEffect(activity) {
        val originalBrightness = activity?.window?.attributes?.screenBrightness ?: -1f
        onDispose {
            val w = activity?.window
            if (w != null) {
                w.clearFlags(android.view.WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
                val controller = androidx.core.view.WindowInsetsControllerCompat(w, w.decorView)
                controller.show(androidx.core.view.WindowInsetsCompat.Type.systemBars())
                // 复位 edge-to-edge, 一次性写回(连同下方 attributes)
                androidx.core.view.WindowCompat.setDecorFitsSystemWindows(w, true)
                // 复位进入播放器前的窗口亮度与 Cutout 模式，一次性写回。
                w.attributes = w.attributes.apply {
                    screenBrightness = originalBrightness
                    layoutInDisplayCutoutMode =
                        android.view.WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_DEFAULT
                }
            }
        }
    }

    // 过渡遮罩: 方向/尺寸未定时黑屏盖住, 避免旋转期间渲染拉伸闪现。
    // 横屏视频: 进即锁横屏, 无拉伸, video-params 到来即可撤。
    // 竖屏视频: 进时短暂横屏, video-params 到来切竖屏(旋转~300ms), 用延迟盖住旋转过渡。
    // 统一: video-params 到来后延迟 600ms 再撤遮罩(横屏本就正确, 延迟无妨; 竖屏盖旋转)。
    // 预测性返回: 跟手轻缩反馈。commit 时 onBack(=finish) 由系统跨 Activity 过渡
    // 淡入竖屏首页——首页 Activity 不被播放器方向旋转, 故无黑幕/横屏首页/旋转闪烁。
    // 关闭开关则即时返回, 无跟手反馈。
    var backProgress by remember { mutableFloatStateOf(0f) }
    if (predictiveBack) {
        PredictiveBackHandler(enabled = true) { progress ->
            try {
                progress.collect { backProgress = it.progress }
                handleBack()
            } finally {
                backProgress = 0f
            }
        }
    } else {
        BackHandler(enabled = true, onBack = handleBack)
    }

    var surfaceReady by remember { mutableStateOf(false) }
    LaunchedEffect(videoW, videoH, playerPresentation) {
        surfaceReady = false
        if (videoW > 0 && videoH > 0) {
            delay(600)
            surfaceReady = true
        }
    }

    Column(
        modifier = Modifier
            .fillMaxSize()
            .background(if (isPortraitAnimeDetail) MaterialTheme.colorScheme.background else Color.Black)
            .then(
                if (isPortraitAnimeDetail) Modifier.windowInsetsPadding(WindowInsets.safeDrawing)
                else Modifier,
            ),
    ) {
    Box(
        modifier = (if (isPortraitAnimeDetail) {
            Modifier.fillMaxWidth().aspectRatio(16f / 9f)
        } else {
            Modifier.fillMaxSize()
        })
            .background(Color.Black)
            .graphicsLayer {
                val p = backProgress
                scaleX = 1f - 0.04f * p
                scaleY = 1f - 0.04f * p
            }
            // 单指手势统一分派: 单击/双击/长按倍速/横向seek/纵向亮度音量
            // 用 awaitEachGesture 手动分派, 避免 detectTapGestures 消费 down 事件后
            // detectDragGestures 拿不到事件(链式 pointerInput 互相阻塞)。
            .pointerInput(showSettingsSheet, showEpisodeSheet, showInfoPanel, playerPresentation, isPortraitOrientation) {
                // 设置弹层(ModalBottomSheet)自带 scrim, 打开时禁用根手势。
                // 技术信息面板打开时: 保留 tap(点空白处关闭面板), 禁 drag/longPress(下面条件 guard)。
                // 控制层显示时不屏蔽拖动: 进度条/按钮 consume down 后根手势拿不到(见 requireUnconsumed),
                // 空白处拖动仍可 seek/调亮度音量, 不与进度条冲突。
                if (showSettingsSheet || showEpisodeSheet) return@pointerInput
                val touchSlop = 40f   // 拖动判定阈值(px), 近似 viewConfiguration.pointerSlop
                val longPressTimeout = 500L  // 长按超时(ms), 近似 viewConfiguration.longPressTimeoutMillis
                val doubleTapTimeout = 280L  // 双击判定窗口(ms), 同时作单击延迟确认时长
                var lastTapTimeMs = 0L
                // 待确认的单击: 松开后不立即切面板, 延迟 doubleTapTimeout 看是否双击。
                // 期间第二次 tap 到达则取消(判双击, 不切面板), 避免双击暂停时面板误弹。
                var pendingSingleTap: Job? = null
                awaitEachGesture {
                    val down = awaitFirstDown(requireUnconsumed = true)  // 子节点(按钮/进度条)消费的 down 不到根, 避免点按钮误触发 tap
                    if (showControls) renewControlsDeadline()
                    val topDeadZonePx = 28.dp.toPx()
                    val bottomDeadZonePx = 48.dp.toPx()
                    val downInVerticalGestureDeadZone = shouldBlockPlayerGesture(
                        presentation = playerPresentation,
                        intent = PlayerGestureIntent.VERTICAL_DRAG,
                        isPortraitOrientation = isPortraitOrientation,
                        downY = down.position.y,
                        height = size.height.toFloat(),
                        topDeadZone = topDeadZonePx,
                        bottomDeadZone = bottomDeadZonePx,
                    )
                    down.consume()
                    val startX = down.position.x
                    val isLeftSide = startX < size.width / 2f
                    val pressTime = System.currentTimeMillis()
                    var dragged = false
                    var longPressFired = false
                    var gestureOwner = PlayerGestureOwner.SINGLE
                    var prevRate = 1f
                    // 按下时不显示亮度/音量 UI —— 必须拖动越 touchSlop 并锁定为纵向轴后才显示(基础死区)。
                    // 否则单击会被误判为亮度/音量调整, 双击也会被覆盖。
                    // 亮度/音量起点复用缓存值(brightnessVal/volumeVal: 首次=IO 异步读的系统值, 之后=上次调整值),
                    // 不每次按下重读系统(P3③: Settings.System 是 binder IPC, 不放手势主线程;
                    // 也避免自动亮度下 systemBrightnessRatio() 返回 0.5 与实际面板亮度不符致跳变)。
                    val baseBrightness = if (isLeftSide) brightnessVal else 0f
                    val baseVolume = if (!isLeftSide) volumeVal else 0f
                    val downY = down.position.y
                    seekBaseMs = engine.position.value
                    var prevX = startX
                    var prevY = down.position.y
                    var dragAxis: Int = 0  // 0=未定 1=横向seek 2=纵向亮度音量 3=边缘纵向已屏蔽
                    // 循环等后续事件, 直到松开或取消
                    while (true) {
                        // 长按改为超时驱动: 未拖动且未触发长按时, 用 withTimeoutOrNull 限时等下个事件,
                        // 超时(手指按住不动、无事件)即触发长按。原写法把判定放在 awaitPointerEvent() 之后,
                        // 手指不动时无触摸事件, awaitPointerEvent() 一直挂起, 长按永不触发(按很久才响应)。
                        // 控制层显示时禁用长按(否则手指在进度条上按住会误触发倍速)。
                        val event = if (!showControls && !showInfoPanel && !dragged && !longPressFired) {
                            val remaining = longPressTimeout - (System.currentTimeMillis() - pressTime)
                            if (remaining <= 0) null
                            else withTimeoutOrNull(remaining) { awaitPointerEvent() }
                        } else {
                            awaitPointerEvent()
                        }
                        if (event == null) {
                            // 超时: 触发长按(此时未拖动未触发过, 条件已满足)
                            prevRate = state.rate
                            engine.setRate(longPressSpeed)
                            haptic.performHapticFeedback(HapticFeedbackType.LongPress)  // 进入倍速震一下提醒
                            longPressActive = true
                            longPressFired = true
                            showBrightness = false
                            showVolume = false
                            continue
                        }
                        val pressedPointerCount = event.changes.count { it.pressed }
                        val nextGestureOwner = resolvePlayerGestureOwner(
                            current = gestureOwner,
                            pressedPointerCount = pressedPointerCount,
                        )
                        if (gestureOwner == PlayerGestureOwner.SINGLE && nextGestureOwner == PlayerGestureOwner.TRANSFORM) {
                            gestureOwner = nextGestureOwner
                            pendingSingleTap?.cancel()
                            pendingSingleTap = null
                            lastTapTimeMs = 0L

                            // 第二指接管手势时，单指事务必须全部撤销，不能提交半段 seek，
                            // 也不能留下亮度、音量或长按倍速的副作用。
                            if (longPressFired) {
                                engine.setRate(prevRate)
                                longPressActive = false
                                longPressFired = false
                            }
                            if (seeking) {
                                seekTargetMs = seekBaseMs
                                seeking = false
                            }
                            if (dragAxis == 2 && isLeftSide) {
                                brightnessVal = baseBrightness
                                activity?.window?.let { window ->
                                    window.attributes = window.attributes.apply {
                                        screenBrightness = baseBrightness
                                    }
                                }
                            } else if (dragAxis == 2) {
                                volumeVal = baseVolume
                                audioManager?.setStreamVolume(
                                    AudioManager.STREAM_MUSIC,
                                    (baseVolume * maxVolume).toInt().coerceIn(0, maxVolume),
                                    0,
                                )
                            }
                            showBrightness = false
                            showVolume = false
                            dragged = true
                            renewControlsDeadline()
                        }
                        if (gestureOwner == PlayerGestureOwner.TRANSFORM) {
                            val zoom = event.calculateZoom()
                            if (zoom != 1f) {
                                val currentZoom = engine.getPropertyDouble("video-zoom")
                                if (currentZoom != null) {
                                    engine.setPropertyString(
                                        "video-zoom",
                                        "%.3f".format((currentZoom + (zoom - 1f)).coerceIn(-1.0, 2.0)),
                                    )
                                }
                            }
                            event.changes.forEach { it.consume() }
                            if (pressedPointerCount == 0) {
                                renewControlsDeadline()
                                break
                            }
                            continue
                        }
                        val change = event.changes.firstOrNull() ?: continue
                        if (!change.pressed) {
                            // 松开
                            if (longPressFired) {
                                engine.setRate(prevRate)
                                longPressActive = false
                            } else if (!dragged) {
                                if (showInfoPanel) {
                                    // 信息面板打开时, tap 直接关闭面板(不走延迟/双击)
                                    showInfoPanel = false
                                } else {
                                    // tap: 单击延迟确认, 防双击暂停时面板误弹
                                    val now = System.currentTimeMillis()
                                    if (now - lastTapTimeMs < doubleTapTimeout) {
                                        // 双击: 取消第一次单击的延迟切面板, 只暂停/播放
                                        pendingSingleTap?.cancel()
                                        pendingSingleTap = null
                                        if (state.paused) requestPlay() else requestPause()
                                        lastTapTimeMs = 0L
                                    } else {
                                        // 可能单击: 延迟 doubleTapTimeout, 期间无第二次 tap 则切面板
                                        lastTapTimeMs = now
                                        pendingSingleTap?.cancel()
                                        pendingSingleTap = scope.launch {
                                            delay(doubleTapTimeout)
                                            showControls = !showControls
                                            pendingSingleTap = null
                                        }
                                    }
                                }
                            }
                            // 收尾: 若在 seek, 落地
                            if (seeking) {
                                engine.seekTo(seekTargetMs)
                                mediaServerSeekReportGeneration++
                                seeking = false
                            }
                            showBrightness = false
                            showVolume = false
                            renewControlsDeadline()
                            break
                        }
                        val dx = change.position.x - startX
                        val dy = change.position.y - down.position.y
                        val moved = abs(dx) > touchSlop || abs(dy) > touchSlop
                        if (moved && !longPressFired) {
                            // 增量
                            val incX = change.position.x - prevX
                            val incY = change.position.y - prevY
                            prevX = change.position.x
                            prevY = change.position.y
                            if (!dragged) {
                                // 首次越 touchSlop: 标记已拖动(无论控制层是否显示, 防松手误判 tap)
                                dragged = true
                                // 信息面板打开时不锁定方向(禁 drag); 控制层显示时仍可拖动:
                                // 进度条/按钮消费 down 不冲突, 空白处 seek/亮度音量照常。
                                if (!showInfoPanel) {
                                    // 首次越 touchSlop, 锁定主方向(基础死区: 不越阈值不触发任何调整)
                                    dragAxis = if (abs(dx) >= abs(dy)) {
                                        1
                                    } else if (downInVerticalGestureDeadZone) {
                                        3
                                    } else {
                                        2
                                    }
                                    if (dragAxis == 1) {
                                        seeking = true
                                        seekTargetMs = seekBaseMs
                                    } else if (dragAxis == 2 && isLeftSide) {
                                        brightnessVal = baseBrightness
                                        showBrightness = true
                                    } else if (dragAxis == 2) {
                                        volumeVal = baseVolume
                                        showVolume = true
                                    }
                                    // 首帧只锁定方向 + 重置基线, 不算 delta:
                                    // 此帧 incX 含 touchSlop 累计位移(可能 24px+), 直接算会首帧大跳 ~2s
                                    prevX = change.position.x
                                    prevY = change.position.y
                                }
                            } else if (!showInfoPanel) {
                                when (dragAxis) {
                                    1 -> {
                                        // 横向 seek: 按屏宽归一化, 全屏拖动=最多 90s(或整片时长),
                                        // 小拖动调整小; 防抖死区: 小于 8px 忽略
                                        if (abs(incX) >= 8f) {
                                            val seekRangeMs = state.durationMs.coerceAtMost(90_000L)
                                            val delta = (incX / size.width.toFloat() * seekRangeMs).toLong()
                                            seekTargetMs = (seekTargetMs + delta)
                                                .coerceIn(0, state.durationMs)
                                        }
                                    }
                                2 -> {
                                    // 纵向用绝对位移(相对按下点), 避免增量累加漂移/抖动
                                    val totalDy = change.position.y - downY
                                    if (isLeftSide) {
                                        // 亮度 0..1, 全屏高对应 1.0
                                        val b = (baseBrightness - totalDy / size.height).coerceIn(0f, 1f)
                                        // E-04 死区: 对齐音量死区(0.01f), 累计变化 ≥0.005 才写 window.attributes。
                                        // 每次写 attributes 触发 binder IPC, 无死区则每个 move 事件都 IPC; 与音量不对称。
                                        if (abs(b - brightnessVal) >= 0.005f) {
                                            brightnessVal = b
                                            activity?.window?.let { w ->
                                                val attrs = w.attributes
                                                attrs.screenBrightness = b
                                                w.attributes = attrs
                                            }
                                        }
                                    } else {
                                        // 系统媒体音量 0..1, 全屏高对应 1.0
                                        val v = (baseVolume - totalDy / size.height).coerceIn(0f, 1f)
                                        // 死区: 变化小于 1% 不写, 减少抖动
                                        if (abs(v - volumeVal) >= 0.01f) {
                                            volumeVal = v
                                            audioManager?.setStreamVolume(
                                                AudioManager.STREAM_MUSIC,
                                                (v * maxVolume).toInt().coerceIn(0, maxVolume),
                                                0,
                                            )
                                        }
                                    }
                                }
                                }
                            }
                        }
                    }
                }
            },
    ) {
        // 视频渲染层
        MpvVideoSurface(
            engine = engine,
            modifier = Modifier.fillMaxSize(),
            onSurfaceViewChanged = { videoSurfaceView = it },
        )

        // 弹幕层: 叠在视频之上, 手势穿透(不加 pointerInput -> 冒泡到根分派器); 加载遮罩/控制层在其上
        DanmakuLayer(
            playerEngine = engine,
            entries = danmakuEntries,
            config = danmakuConfig,
            modifier = Modifier.fillMaxSize(),
        )

        // 过渡遮罩: 方向/尺寸未定时黑屏盖住, 避免竖屏拉伸画面闪现; 中央转圈指示加载
        if (!surfaceReady) {
            Box(
                modifier = Modifier.fillMaxSize().background(Color.Black),
                contentAlignment = Alignment.Center,
            ) {
                CircularProgressIndicator(color = Color.White.copy(alpha = 0.8f))
            }
        }

        // 错误覆盖层: 播放失败时把原因展示给用户(半透明卡片 + 图标 + 重试/返回),
        // 而非黑屏转圈让人无从判断。state.error 来自 mpv create 失败或 END_FILE 的 file-error。
        val errMsg = state.error
        if (state.status == PlaybackStatus.ERROR && errMsg != null) {
            PlaybackErrorOverlay(
                error = errMsg,
                onRetry = {
                    if ((isWebDavMedia || mediaServerPlayback != null) && onReloadPlayback != null) {
                        onReloadPlayback()
                    } else {
                        // 普通来源保留原引擎重载，远端签名则由 Activity 重新准备。
                        scope.launch {
                            resumeReady = false
                            withContext(Dispatchers.IO) {
                                engine.load(playUrl)
                            }
                            playbackLoadGeneration++
                            resumeSeekFromRecord()
                        }
                    }
                },
                onBack = handleBack,
                modifier = Modifier.fillMaxSize(),
            )
        }

        // 控制层
        if (showControls) {
            PlayerControls(
                state = state,
                positionFlow = engine.position,
                mediaInfo = mediaInfo,
                playTitle = playTitle,
                episodeTitle = currentEpisodeTitle,
                showInfoPanel = showInfoPanel,
                onInteraction = { renewControlsDeadline(show = true) },
                onBack = handleBack,
                onPlayPause = {
                    if (state.paused) requestPlay() else requestPause()
                },
                onSeek = { ms -> engine.seekTo(ms) },
                onSeekStarted = {
                    sliderDragging = true
                    renewControlsDeadline(show = true)
                },
                onSeekFinished = {
                    sliderDragging = false
                    mediaServerSeekReportGeneration++
                    renewControlsDeadline(show = true)
                },
                onToggleInfo = { showInfoPanel = !showInfoPanel },
                onCaptureScreenshot = {
                    if (!screenshotInProgress) {
                        screenshotInProgress = true
                        scope.launch {
                            val result = runSuspendCatching {
                                captureAndroidVideoScreenshot(
                                    context = context,
                                    engine = engine,
                                    surfaceView = videoSurfaceView ?: error("视频画面尚未创建"),
                                )
                            }
                            matchToast = result.fold(
                                onSuccess = { "截图已保存：$it" },
                                onFailure = { "截图失败：${it.message ?: "未知错误"}" },
                            )
                            screenshotInProgress = false
                        }
                    }
                },
                screenshotEnabled = videoSurfaceView != null && (
                    state.status == PlaybackStatus.READY ||
                        state.status == PlaybackStatus.PLAYING ||
                        state.status == PlaybackStatus.PAUSED ||
                        state.status == PlaybackStatus.ENDED
                    ),
                screenshotInProgress = screenshotInProgress,
                onToggleSubtitle = { showSettingsSheet = !showSettingsSheet },
                danmakuEnabled = danmakuConfig.enabled,
                onToggleDanmaku = { onDanmakuConfigChange(danmakuConfig.copy(enabled = !danmakuConfig.enabled)) },
                onToggleFullscreen = if (hasAnimeDetail) {
                    {
                        animeFullscreen = !animeFullscreen
                        activity?.requestedOrientation = if (animeFullscreen) {
                            ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE
                        } else {
                            ActivityInfo.SCREEN_ORIENTATION_SENSOR_PORTRAIT
                        }
                    }
                } else null,
                onOpenEpisodeQueue = playbackQueue?.let { { showEpisodeSheet = true } },
                isFullscreen = animeFullscreen,
                compactPortrait = isPortraitAnimeDetail,
                modifier = Modifier.fillMaxSize(),
            )
        }

        // 播放设置弹层(字幕/音轨/倍速 分页): 轨道切换 + 外挂加载 + 临时样式调整
        if (showSettingsSheet) {
            PlayerSettingsSheet(
                tracks = tracks,
                currentSpeed = state.rate,
                speedPresets = speedPresets,
                onPickSubtitle = {
                    pickSubLauncher.launch(arrayOf(
                        "application/x-subrip", "text/plain",
                        "application/octet-stream",
                    ))
                },
                onPickSiblingSubtitle = {
                    if (siblingSubtitleLoader != null) {
                        scope.launch {
                            val subs = withContext(Dispatchers.IO) {
                                runSuspendCatching { siblingSubtitleLoader.listAllSubtitles(mediaKey, contentUri) }
                                    .getOrDefault(emptyList())
                            }
                            if (subs.isEmpty()) {
                                matchToast = "未找到同目录字幕文件"
                            } else {
                                // 与当前视频同集(SxxExx/EP)的字幕置顶, 方便识别
                                val curEp = EpisodeNumberExtractor.extractEpisode(playTitle)
                                siblingSubs = if (curEp != null) {
                                    subs.sortedByDescending { EpisodeNumberExtractor.extractEpisode(it.displayName) == curEp }
                                } else subs
                                showSiblingSubDialog = true
                                showSettingsSheet = false
                            }
                        }
                    }
                },
                onSelectSubtitle = { id ->
                    userPickedSubtitle = true
                    engine.setSubtitleTrack(id)
                },
                onSelectAudio = { id ->
                    userPickedAudio = true
                    engine.setAudioTrack(id)
                },
                onSelectSpeed = { v -> engine.setRate(v) },
                onDismiss = { showSettingsSheet = false },
                scale = subScale,
                borderSize = subBorder,
                bold = subBold,
                onScaleChange = { v ->
                    subScale = v
                    engine.setPropertyString("sub-scale", v.toString())
                },
                onBorderChange = { v ->
                    subBorder = v
                    engine.setPropertyString("sub-border-size", v.toString())
                },
                onBoldChange = { v ->
                    subBold = v
                    engine.setPropertyString("sub-bold", if (v) "yes" else "no")
                },
                danmakuConfig = danmakuConfig,
                onDanmakuConfigChange = onDanmakuConfigChange,
                danmakuShowMatchToast = danmakuShowMatchToast,
                onDanmakuMatchToastChange = onDanmakuMatchToastChange,
                danmakuApiReady = dandanplayApi != null && recognizeAnime,
                onManualMatch = {
                    showSettingsSheet = false
                    if (recognizeAnime) showManualMatchDialog = true
                },
            )
        }

        if (showEpisodeSheet && playbackQueue != null) {
            PlaybackQueueSheet(
                queue = playbackQueue,
                endBehavior = playbackEndBehavior,
                onEndBehaviorChange = onPlaybackEndBehaviorChange,
                onSelect = { index ->
                    showEpisodeSheet = false
                    if (index != playbackQueue.currentIndex) onSelectQueueIndex(index)
                },
                onDismiss = { showEpisodeSheet = false },
            )
        }

        // 同目录字幕选择对话框(字幕面板"从同目录选择"触发)
        if (showSiblingSubDialog) {
            val curEp = EpisodeNumberExtractor.extractEpisode(playTitle)
            androidx.compose.material3.AlertDialog(
                onDismissRequest = { showSiblingSubDialog = false },
                title = { Text("选择同目录字幕") },
                text = {
                    androidx.compose.foundation.lazy.LazyColumn(
                        modifier = Modifier
                            .fillMaxWidth()
                            .heightIn(max = 400.dp),
                    ) {
                        items(siblingSubs) { cand ->
                            val ep = EpisodeNumberExtractor.extractEpisode(cand.displayName)
                            val badge = EpisodeNumberExtractor.formatSxxExx(cand.displayName)
                                ?: ep?.let { "第${it}集" }
                            val isCur = ep != null && ep == curEp
                            androidx.compose.material3.TextButton(
                                onClick = {
                                    val picked = cand
                                    showSiblingSubDialog = false
                                    scope.launch {
                                        val f = withContext(Dispatchers.IO) {
                                            val lease = tempFileSession.newFile(
                                                "sub_auto",
                                                picked.displayName.substringAfterLast('.', "srt"),
                                            )
                                            try {
                                                siblingSubtitleLoader?.download(picked, lease.file)
                                            } finally {
                                                lease.close()
                                            }
                                        }
                                        if (f != null) {
                                            engine.addExternalSubtitle(f.absolutePath, title = picked.displayName.substringBeforeLast('.'))
                                            userPickedSubtitle = true
                                            appLogger?.appEvent("player", "手动加载同目录字幕 ${picked.displayName}", LogLevel.INFO)
                                        }
                                    }
                                },
                                modifier = Modifier.fillMaxWidth(),
                            ) {
                                Text(
                                    "${if (isCur) "▶ " else ""}${badge?.let { "[$it] " } ?: ""}${cand.displayName}",
                                    modifier = Modifier.fillMaxWidth(),
                                )
                            }
                        }
                    }
                },
                confirmButton = {},
                dismissButton = {
                    androidx.compose.material3.TextButton(onClick = { showSiblingSubDialog = false }) { Text("取消") }
                },
            )
        }

        // 手动匹配弹幕对话框(弹幕设置 Sheet 的"手动匹配弹幕"按钮触发)
        if (showManualMatchDialog && dandanplayApi != null && recognizeAnime) {
            val api = dandanplayApi  // 守卫已确保非空, 赋局部 val 供 lambda 内用(避 smart cast 不跨非 inline lambda)
            val initialKeyword = remember(mediaIdentityUrl, playTitle, playSourceKind, animeContext?.seriesTitle) {
                val matchPath = if (playSourceKind == MediaSourceKind.SMB) {
                    smbDanmakuMatchPath(playUrl)
                } else {
                    mediaIdentityUrl
                }
                val fallback = playTitle.ifBlank { matchPath.substringBefore('?').substringAfterLast('/') }.let {
                    // 同自动匹配回退: 先去 query 再去路径(A-10), 防 PlaySessionId 随搜索词发往第三方
                    runCatching { java.net.URLDecoder.decode(it, "UTF-8") }.getOrDefault(it)
                }
                resolveManualDanmakuSearchKeyword(animeContext?.seriesTitle, fallback)
            }
            ManualMatchDialog(
                api = api,
                initialKeyword = initialKeyword,
                onDismiss = { showManualMatchDialog = false },
                onConfirm = { sel ->
                    showManualMatchDialog = false
                    val targetUrl = playUrl  // 捕获当前 url, 回调时对比守卫(视频切走不加载)
                    manualMatchFetchJob?.cancel()
                    manualMatchFetchJob = scope.launch {
                        if (!recognizeAnimeState.value) return@launch
                        val entries = withContext(Dispatchers.IO) {
                            if (!recognizeAnimeState.value) return@withContext emptyList()
                            runSuspendCatching { DandanplaySourceProvider(api).fetch(sel.episodeId) }
                                .getOrElse { emptyList() }
                        }
                        if (playUrl == targetUrl && recognizeAnimeState.value) {
                            danmakuEntries = entries
                            currentEpisodeTitle = sel.episodeTitle
                            val stableRemoteKey = when {
                                mediaServerPlayback != null -> null
                                playSourceKind == MediaSourceKind.SMB -> recordKey
                                mediaIdentityUrl.startsWith("http", ignoreCase = true) -> mediaIdentityUrl
                                else -> null
                            }
                            val fileHash = if (mediaServerPlayback == null && stableRemoteKey == null) {
                                computeHash()?.second
                            } else {
                                null
                            }
                            if (!recognizeAnimeState.value) return@launch
                            val cacheKey = danmakuManualCacheKey(
                                isMediaServer = mediaServerPlayback != null,
                                recordKey = recordKey,
                                stableRemoteKey = stableRemoteKey,
                                fileHash = fileHash,
                            )
                            cacheKey?.let { k ->
                                onSaveManualMatch?.invoke(
                                    k,
                                    ManualMatchCacheEntry(
                                        sel.episodeId,
                                        sel.animeId,
                                        sel.animeTitle,
                                        sel.episodeTitle,
                                        platformTimeMillis(),
                                        DanmakuMatchMethod.MANUAL.name,
                                    ),
                                )
                            }
                            if (!recognizeAnimeState.value) return@launch
                            // B11: 与初始 upsert 同一序列化记录队列, 避免陈旧快照整行 upsert 擦除手动匹配。
                            runSuspendCatching {
                                AndroidPlayerLifecycleTasks.runSerialized(appLogger, "写手动匹配记录") {
                                    if (recognizeAnimeState.value) {
                                        recordRepo.updateDanmaku(
                                            recordKey,
                                            sel.episodeId,
                                            sel.animeId,
                                            sel.animeTitle,
                                            sel.episodeTitle,
                                            io.github.weiyongzenqi.unuplayer.danmaku.source.DanmakuMatchMethod.MANUAL.name,
                                        )
                                    }
                                }
                            }
                            if (!recognizeAnimeState.value) return@launch
                            if (danmakuShowMatchToast) matchToast = "弹幕匹配方式：手动匹配（${sel.animeTitle}）"
                            appLogger?.appEvent("danmaku", "手动匹配成功 episodeId=${sel.episodeId} 番=${sel.animeTitle}", LogLevel.INFO)
                        }
                    }
                },
            )
        }

        // 技术信息面板(可滑出, 右侧)
        if (showInfoPanel && mediaInfo != null) {
            TechInfoPanel(
                mediaInfo = mediaInfo!!,
                state = state,
                systemVolumePct = (volumeVal * 100).toInt(),  // P3③: 复用缓存值, 不在组合期同步读 Settings.System
                engine = engine,
                onClose = { showInfoPanel = false },
                modifier = Modifier
                    .align(Alignment.CenterEnd)
                    .widthIn(max = 320.dp)
                    .fillMaxHeight(),
            )
        }

        // === 手势 transient 浮层 ===
        // 匹配方式气泡提醒(2s 自动消失)
        matchToast?.let { toast ->
            GestureHint(
                text = toast,
                modifier = Modifier.align(Alignment.TopCenter).padding(top = 48.dp).widthIn(max = 340.dp),
            )
        }
        // 引擎一次性提示(如 HDR 直出失败自动降级 SDR): 与匹配气泡同屏时下移避免重叠。
        playerNotice?.let { notice ->
            GestureHint(
                text = notice.message,
                modifier = Modifier.align(Alignment.TopCenter)
                    .padding(top = if (matchToast != null) 96.dp else 48.dp)
                    .widthIn(max = 340.dp),
            )
        }
        if (longPressActive) {
            GestureHint(
                text = "%.1fx".format(longPressSpeed),
                modifier = Modifier.align(Alignment.TopCenter),
            )
        }
        if (seeking) {
            // 显示相对偏移(+/- 秒) + 目标时间, 让用户感知拖了多少
            val deltaSec = (seekTargetMs - seekBaseMs) / 1000
            val sign = if (deltaSec >= 0) "+" else "-"
            GestureHint(
                text = "$sign${kotlin.math.abs(deltaSec)}s  →  ${formatTimeMs(seekTargetMs)}",
                modifier = Modifier.align(Alignment.Center).offset(y = (-80).dp),
            )
        }
        if (showBrightness) {
            GestureHint(
                icon = Icons.Filled.Brightness6,
                text = "${(brightnessVal.coerceIn(0f, 1f) * 100).toInt()}%",
                modifier = Modifier.align(Alignment.Center).offset(y = (-80).dp),
            )
        }
        if (showVolume) {
            GestureHint(
                icon = Icons.AutoMirrored.Filled.VolumeUp,
                text = "${(volumeVal * 100).toInt()}%",
                modifier = Modifier.align(Alignment.Center).offset(y = (-80).dp),
            )
        }

        // 性能监测 overlay(默认关; 设置-播放里开启, 左上角常驻 FPS/帧耗时/内存/CPU, 用于排查掉帧)
        if (perfMonitorOverlay) {
            PerfMonitorOverlay(modifier = Modifier.align(Alignment.TopStart).padding(top = 28.dp, start = 4.dp))
        }
    }
        if (isPortraitAnimeDetail) {
            val detail = requireNotNull(animeContext)
            Column(
                Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 10.dp),
                verticalArrangement = Arrangement.spacedBy(2.dp),
            ) {
                Text(
                    detail.seriesTitle.ifBlank { playTitle },
                    style = MaterialTheme.typography.titleMedium,
                    fontWeight = FontWeight.SemiBold,
                    color = MaterialTheme.colorScheme.onBackground,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                )
                Text(
                    buildList {
                        seasonNumber?.takeIf { it > 0L }?.let { add("第${it}季") }
                        // 显示话数统一为官方坐标系: 本地集号 - 漂移(负漂移=全系列连续号,
                        // 正漂移=先行篇/第0话), 无本地坐标时回落 TMDB 集号。
                        val displayEpisode = detail.localEpisodeNumber
                            ?.let { local -> (local - detail.bangumiEpisodeOffset).coerceAtLeast(0L) }
                            ?: episodeNumber
                        add("第${displayEpisode}集")
                        detail.episodeTitle?.takeIf { it.isNotBlank() }?.let(::add)
                    }.joinToString(" · "),
                    style = MaterialTheme.typography.bodyMedium,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                    maxLines = 2,
                    overflow = TextOverflow.Ellipsis,
                )
                detail.episodeDescription?.takeIf { it.isNotBlank() }?.let { description ->
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .clickable { episodeDescriptionExpanded = !episodeDescriptionExpanded }
                            .padding(top = 3.dp, bottom = 1.dp),
                        verticalAlignment = Alignment.Top,
                    ) {
                        Text(
                            text = description,
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                            maxLines = if (episodeDescriptionExpanded) Int.MAX_VALUE else 1,
                            overflow = TextOverflow.Ellipsis,
                            modifier = Modifier.weight(1f),
                        )
                        Icon(
                            imageVector = if (episodeDescriptionExpanded) Icons.Filled.ExpandLess else Icons.Filled.ExpandMore,
                            contentDescription = if (episodeDescriptionExpanded) "收起本集简介" else "展开本集简介",
                            tint = MaterialTheme.colorScheme.onSurfaceVariant,
                            modifier = Modifier.size(18.dp),
                        )
                    }
                }
            }
            HorizontalDivider()
            if (!recognizeAnime) {
                Box(Modifier.fillMaxWidth().weight(1f), contentAlignment = Alignment.Center) {
                    Text("番剧识别已关闭，本集评论不可用", color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
            } else {
                BangumiEpisodeCommentPanel(
                    state = episodeCommentState,
                    configured = episodeCommentConfigured,
                    listState = episodeCommentListState,
                    expanded = shouldExpandEpisodeCommentsForSession,
                    onExpandedChange = { episodeCommentsRevealed = it },
                    modifier = Modifier.fillMaxWidth().weight(1f),
                    emojiBaseUrl = bangumiEndpoints.imageBaseUrl,
                    allowedImageHosts = bangumiEndpoints.allowedAvatarHosts,
                )
            }
        }
    }
}

internal enum class AnimePlayerPresentation { PORTRAIT_DETAIL, FULLSCREEN }

internal enum class PlayerGestureIntent { TAP, DOUBLE_TAP, HORIZONTAL_DRAG, VERTICAL_DRAG, LONG_PRESS }

internal enum class PlayerGestureOwner { SINGLE, TRANSFORM }

internal fun resolvePlayerGestureOwner(
    current: PlayerGestureOwner,
    pressedPointerCount: Int,
): PlayerGestureOwner = when {
    current == PlayerGestureOwner.TRANSFORM -> PlayerGestureOwner.TRANSFORM
    pressedPointerCount >= 2 -> PlayerGestureOwner.TRANSFORM
    else -> PlayerGestureOwner.SINGLE
}

internal fun shouldHidePlayerControls(
    timeoutGeneration: Long,
    currentGeneration: Long,
    gestureActive: Boolean,
): Boolean = timeoutGeneration == currentGeneration && !gestureActive

internal fun shouldPrepareEpisodeComments(
    recognizeAnime: Boolean,
    hasAnimeDetail: Boolean,
): Boolean = recognizeAnime && hasAnimeDetail

internal fun shouldExpandEpisodeComments(
    recognizeAnime: Boolean,
    hasAnimeDetail: Boolean,
    commentsRevealed: Boolean,
): Boolean = recognizeAnime && hasAnimeDetail && commentsRevealed

internal fun resolveAnimePlayerPresentation(
    hasAnimeDetail: Boolean,
    fullscreenRequested: Boolean,
    isPortraitOrientation: Boolean,
): AnimePlayerPresentation = if (hasAnimeDetail && !fullscreenRequested && isPortraitOrientation) {
    AnimePlayerPresentation.PORTRAIT_DETAIL
} else {
    AnimePlayerPresentation.FULLSCREEN
}

internal fun shouldBlockPlayerGesture(
    presentation: AnimePlayerPresentation,
    intent: PlayerGestureIntent,
    isPortraitOrientation: Boolean,
    downY: Float,
    height: Float,
    topDeadZone: Float,
    bottomDeadZone: Float,
): Boolean {
    if (
        presentation != AnimePlayerPresentation.FULLSCREEN ||
        intent != PlayerGestureIntent.VERTICAL_DRAG ||
        isPortraitOrientation ||
        height <= 0f
    ) return false
    return downY < topDeadZone || downY > height - bottomDeadZone
}

/** 媒体服务器 URL 可能含播放会话；标题为空时只能回退到稳定 item ID。 */
internal fun resolvePlaybackRecordTitle(
    playTitle: String,
    playUrl: String,
    mediaServerItemId: String?,
): String = playTitle.ifBlank {
    mediaServerItemId?.takeIf { it.isNotBlank() } ?: playUrl.substringAfterLast('/')
}

/** 控制层: 顶栏(返回/信息) + 底栏(播放/暂停/进度条/时间)。 */
@Composable
private fun PlayerControls(
    state: io.github.weiyongzenqi.unuplayer.core.player.PlayerState,
    positionFlow: StateFlow<Long>,
    mediaInfo: io.github.weiyongzenqi.unuplayer.core.player.MediaInfo?,
    playTitle: String = "",
    episodeTitle: String = "",
    showInfoPanel: Boolean,
    onInteraction: () -> Unit,
    onBack: () -> Unit,
    onPlayPause: () -> Unit,
    onSeek: (Long) -> Unit,
    onSeekStarted: () -> Unit,
    onSeekFinished: () -> Unit,
    onToggleInfo: () -> Unit,
    onCaptureScreenshot: () -> Unit,
    screenshotEnabled: Boolean,
    screenshotInProgress: Boolean,
    onToggleSubtitle: () -> Unit,
    danmakuEnabled: Boolean,
    onToggleDanmaku: () -> Unit,
    onToggleFullscreen: (() -> Unit)?,
    onOpenEpisodeQueue: (() -> Unit)?,
    isFullscreen: Boolean,
    compactPortrait: Boolean,
    modifier: Modifier = Modifier,
) {
    val currentOnInteraction by rememberUpdatedState(onInteraction)
    Box(
        modifier = modifier.pointerInput(Unit) {
            awaitPointerEventScope {
                while (true) {
                    val event = awaitPointerEvent(PointerEventPass.Initial)
                    if (event.changes.any { it.pressed && !it.previousPressed }) {
                        currentOnInteraction()
                    }
                }
            }
        },
    ) {
        // 顶栏
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .background(Color.Black.copy(alpha = 0.5f))
                .padding(horizontal = if (compactPortrait) 4.dp else 8.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            IconButton(onClick = onBack) {
                Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "返回", tint = Color.White)
            }
            // 标题区: 主标题(文件名) + 剧集标题(小字), 都 Marquee 滚动; weight 占剩余, 右侧按钮固定不被挤
            Row(
                modifier = Modifier.weight(1f),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Text(
                    // 优先 playTitle: 本地 content:// 会在引擎内转 fdclose://, 用透传的文件名展示;
                    // WebDAV 时 playTitle 多为空, 回落 mediaInfo.title(文件名)
                    text = playTitle.ifBlank { mediaInfo?.title ?: "播放中" },
                    color = Color.White,
                    style = MaterialTheme.typography.titleMedium,
                    maxLines = 1,
                    modifier = Modifier
                        .weight(1f)
                        .basicMarquee()
                        .padding(start = 8.dp),
                )
                if (episodeTitle.isNotBlank()) {
                    Text(
                        text = episodeTitle,
                        color = Color.White.copy(alpha = 0.6f),
                        style = MaterialTheme.typography.labelSmall,
                        maxLines = 1,
                        modifier = Modifier
                            .weight(0.7f)
                            .basicMarquee()
                            .padding(start = 6.dp),
                    )
                }
            }
            IconButton(
                onClick = onCaptureScreenshot,
                enabled = screenshotEnabled && !screenshotInProgress,
            ) {
                Icon(
                    Icons.Filled.PhotoCamera,
                    contentDescription = if (screenshotInProgress) "正在截图" else "截取视频画面",
                    tint = if (screenshotEnabled && !screenshotInProgress) Color.White else Color.Gray,
                )
            }
            IconButton(onClick = onToggleSubtitle) {
                Icon(Icons.Filled.Settings, contentDescription = "播放设置", tint = Color.White)
            }
            IconButton(onClick = onToggleInfo) {
                Icon(Icons.Filled.Info, contentDescription = "技术信息", tint = Color.White)
            }
            if (compactPortrait) {
                IconButton(onClick = onToggleDanmaku) {
                    Icon(
                        Icons.Filled.Subtitles,
                        contentDescription = if (danmakuEnabled) "关闭弹幕" else "开启弹幕",
                        tint = if (danmakuEnabled) Color.White else Color.Gray,
                    )
                }
            }
        }

        // 底栏: positionFlow 唯一订阅点抽成叶子(PlaybackBottomBar), time-pos 10-30Hz 重组
        // 收缩在底栏子树内, 顶栏(返回/信息按钮 + marquee 标题)不再随进度 tick 重组。
        PlaybackBottomBar(
            positionFlow = positionFlow,
            durationMs = state.durationMs,
            paused = state.paused,
            buffering = state.buffering,
            danmakuEnabled = danmakuEnabled,
            onPlayPause = onPlayPause,
            onToggleDanmaku = onToggleDanmaku,
            onToggleFullscreen = onToggleFullscreen,
            onOpenEpisodeQueue = onOpenEpisodeQueue,
            isFullscreen = isFullscreen,
            compactPortrait = compactPortrait,
            onSeek = onSeek,
            onSeekStarted = onSeekStarted,
            onSeekFinished = onSeekFinished,
            modifier = Modifier
                .align(Alignment.BottomCenter)
                .fillMaxWidth()
                .background(Color.Black.copy(alpha = 0.5f))
                .padding(horizontal = if (compactPortrait) 4.dp else 8.dp),
        )
    }
}

/**
 * 播放底栏(进度滑条 + 按钮行 + 时间文本): 控制层内唯一订阅 [positionFlow] 的叶子。
 *
 * time-pos 10-30Hz 更新只重组本底栏子树, 顶栏与播放页其余部分不受波及; 底栏内播放/弹幕按钮
 * 参数(值类型/回调)在进度 tick 间不变, 重组被跳过 —— 高频实际重组只有 Slider(随 ms 平滑)
 * 与 [PlaybackTimeText](按显示秒派生, 秒数不变跳过)。参数全为值类型 + 回调, 订阅面不外溢。
 *
 * 进度条行为: 拖动中用本地值(不被 time-pos 回推拉回), 松手才 seek 一次。
 * 旧实现 onValueChange 每帧都 seekTo → WebDAV 流式源每次 seek 都是新 range 请求,
 * 拖一下进度条发几十次 HTTP, 严重卡顿。
 */
@Composable
private fun PlaybackBottomBar(
    positionFlow: StateFlow<Long>,
    durationMs: Long,
    paused: Boolean,
    buffering: Boolean,
    danmakuEnabled: Boolean,
    onPlayPause: () -> Unit,
    onToggleDanmaku: () -> Unit,
    onToggleFullscreen: (() -> Unit)?,
    onOpenEpisodeQueue: (() -> Unit)?,
    isFullscreen: Boolean,
    compactPortrait: Boolean,
    onSeek: (Long) -> Unit,
    onSeekStarted: () -> Unit,
    onSeekFinished: () -> Unit,
    modifier: Modifier = Modifier,
) {
    val duration = durationMs.coerceAtLeast(1)
    val positionMs by positionFlow.collectAsStateWithLifecycle()
    var sliderDragging by remember { mutableStateOf(false) }
    var sliderValue by remember { mutableFloatStateOf(0f) }
    // 松手后等 mpv 真实位置追上 seek 目标期间, 继续显示目标(不切回 positionMs)。
    // 否则松手瞬间 positionMs 仍是拖动前旧值 → 滑块 snap 回旧位置闪一下 + 时间文本瞬显旧进度。
    var pendingSeekMs by remember { mutableLongStateOf(-1L) }
    var seekFromMs by remember { mutableLongStateOf(0L) }   // 拖动前位置, 判断 seek 是否已落地
    val displayPos = when {
        sliderDragging -> (sliderValue * duration).toLong()
        pendingSeekMs >= 0 -> pendingSeekMs
        else -> positionMs
    }
    val displayedValue = (displayPos.toFloat() / duration).coerceIn(0f, 1f)
    val onSliderValueChange: (Float) -> Unit = { ratio ->
        if (!sliderDragging) {
            sliderDragging = true
            onSeekStarted()
        }
        sliderValue = ratio
    }
    val onSliderValueChangeFinished: () -> Unit = {
        val target = (sliderValue * duration).toLong()
        seekFromMs = positionMs
        onSeek(target)
        pendingSeekMs = target
        sliderDragging = false
        onSeekFinished()
    }

    // 等真实播放位置追上 seek 目标后切回实时位置。
    LaunchedEffect(positionMs, pendingSeekMs) {
        if (pendingSeekMs >= 0) {
            val moved = abs(positionMs - seekFromMs) > 500
            val nearTarget = abs(positionMs - pendingSeekMs) < 2000
            if (moved && nearTarget) pendingSeekMs = -1L
        }
    }

    Row(modifier = modifier, verticalAlignment = Alignment.CenterVertically) {
        IconButton(onClick = onPlayPause, enabled = !buffering) {
            if (buffering) {
                CircularProgressIndicator(
                    modifier = Modifier.size(22.dp),
                    color = Color.White,
                    strokeWidth = 2.dp,
                )
            } else {
                Icon(
                    if (paused) Icons.Filled.PlayArrow else Icons.Filled.Pause,
                    contentDescription = "播放/暂停",
                    tint = Color.White,
                )
            }
        }
        if (!compactPortrait) {
            IconButton(onClick = onToggleDanmaku) {
                Icon(
                    Icons.Filled.Subtitles,
                    contentDescription = if (danmakuEnabled) "关闭弹幕" else "开启弹幕",
                    tint = if (danmakuEnabled) Color.White else Color.Gray,
                )
            }
        }
        CompactPlaybackSlider(
            value = displayedValue,
            onValueChange = onSliderValueChange,
            onValueChangeFinished = onSliderValueChangeFinished,
            modifier = Modifier.weight(1f),
        )
        // 显示 displayPos: 拖动中=手指目标, 松手后等落地期间=seek 目标, 否则=实时位置。
        PlaybackTimeText(
            positionSeconds = displayPos / 1000,
            durationSeconds = durationMs / 1000,
            compact = true,
        )
        onOpenEpisodeQueue?.let { openQueue ->
            Box(
                modifier = Modifier.width(48.dp).height(48.dp).clickable(onClick = openQueue),
                contentAlignment = Alignment.CenterEnd,
            ) {
                Text(
                    "选集",
                    modifier = Modifier.padding(end = 2.dp),
                    color = Color.White,
                    style = MaterialTheme.typography.labelSmall,
                )
            }
        }
        onToggleFullscreen?.let { toggle ->
            Box(
                modifier = Modifier.width(48.dp).height(48.dp).clickable(onClick = toggle),
                contentAlignment = Alignment.CenterStart,
            ) {
                Icon(
                    if (isFullscreen) Icons.Filled.FullscreenExit else Icons.Filled.Fullscreen,
                    contentDescription = if (isFullscreen) "退出全屏" else "全屏播放",
                    tint = Color.White,
                    modifier = Modifier.padding(start = 2.dp),
                )
            }
        }
    }
}

@Composable
@OptIn(ExperimentalMaterial3Api::class)
private fun CompactPlaybackSlider(
    value: Float,
    onValueChange: (Float) -> Unit,
    onValueChangeFinished: () -> Unit,
    modifier: Modifier = Modifier,
) {
    val sliderColors = SliderDefaults.colors(
        activeTrackColor = Color.White,
        inactiveTrackColor = Color.White.copy(alpha = 0.35f),
    )
    Slider(
        value = value,
        onValueChange = onValueChange,
        onValueChangeFinished = onValueChangeFinished,
        modifier = modifier,
        colors = sliderColors,
        thumb = {
            Box(
                modifier = Modifier.size(10.dp),
                contentAlignment = Alignment.Center,
            ) {
                Box(Modifier.size(10.dp).background(Color.White, CircleShape))
            }
        },
        track = { sliderState ->
            Box(
                modifier = Modifier.fillMaxWidth().height(10.dp),
                contentAlignment = Alignment.Center,
            ) {
                SliderDefaults.Track(
                    sliderState = sliderState,
                    modifier = Modifier.fillMaxWidth().height(2.dp),
                    enabled = true,
                    colors = sliderColors,
                    drawStopIndicator = null,
                    thumbTrackGapSize = 0.dp,
                    trackInsideCornerSize = 1.dp,
                )
            }
        },
    )
}

/** 播放时间文本(当前/总时长): 参数为整数秒, 秒数不变则跳过重组(配合 [PlaybackBottomBar] 的按秒派生)。 */
@Composable
private fun PlaybackTimeText(positionSeconds: Long, durationSeconds: Long, compact: Boolean = false) {
    Text(
        text = "${formatTimeMs(positionSeconds * 1000)} / ${formatTimeMs(durationSeconds * 1000)}",
        color = Color.White,
        style = if (compact) MaterialTheme.typography.labelSmall else MaterialTheme.typography.bodySmall,
        maxLines = 1,
    )
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
private fun PlaybackQueueSheet(
    queue: PlaybackQueue,
    endBehavior: PlaybackEndBehavior,
    onEndBehaviorChange: (PlaybackEndBehavior) -> Unit,
    onSelect: (Int) -> Unit,
    onDismiss: () -> Unit,
) {
    val sheetState = rememberModalBottomSheetState(skipPartiallyExpanded = true)
    val listState = rememberLazyListState(initialFirstVisibleItemIndex = queue.currentIndex.coerceAtLeast(0))
    val sheetHeight = LocalConfiguration.current.screenHeightDp.dp * 0.82f
    ModalBottomSheet(
        onDismissRequest = onDismiss,
        sheetState = sheetState,
        dragHandle = null,
        sheetGesturesEnabled = false,
    ) {
        Column(
            modifier = Modifier
                .fillMaxWidth()
                .height(sheetHeight)
                .padding(horizontal = 16.dp),
        ) {
            Row(
                modifier = Modifier.fillMaxWidth().padding(bottom = 4.dp),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Text(
                    "选集",
                    modifier = Modifier.weight(1f),
                    style = MaterialTheme.typography.headlineSmall,
                    fontWeight = FontWeight.SemiBold,
                )
                Row(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                    PlaybackEndBehavior.entries.forEach { behavior ->
                        val selected = endBehavior == behavior
                        Surface(
                            modifier = Modifier.clickable { onEndBehaviorChange(behavior) },
                            shape = RoundedCornerShape(8.dp),
                            color = if (selected) {
                                MaterialTheme.colorScheme.primaryContainer
                            } else {
                                MaterialTheme.colorScheme.surfaceContainer
                            },
                        ) {
                            Text(
                                behavior.label,
                                modifier = Modifier.padding(horizontal = 8.dp, vertical = 5.dp),
                                style = MaterialTheme.typography.labelSmall,
                                color = if (selected) {
                                    MaterialTheme.colorScheme.onPrimaryContainer
                                } else {
                                    MaterialTheme.colorScheme.onSurfaceVariant
                                },
                            )
                        }
                    }
                }
            }
            Text(
                "第 ${queue.currentIndex + 1} / ${queue.items.size} 项",
                modifier = Modifier.padding(bottom = 6.dp),
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
            HorizontalDivider()
            LazyColumn(
                state = listState,
                modifier = Modifier.fillMaxWidth().weight(1f),
                contentPadding = PaddingValues(vertical = 8.dp),
                overscrollEffect = null,
            ) {
                itemsIndexed(queue.items, key = { index, item -> item.mediaKey ?: "${item.url.hashCode()}:$index" }) { index, item ->
                    val selected = index == queue.currentIndex
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .clip(RoundedCornerShape(10.dp))
                            .background(
                                if (selected) MaterialTheme.colorScheme.secondaryContainer
                                else Color.Transparent,
                            )
                            .clickable { onSelect(index) }
                            .padding(horizontal = 12.dp, vertical = 11.dp),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Text(
                            (index + 1).toString(),
                            modifier = Modifier.width(36.dp),
                            style = MaterialTheme.typography.labelLarge,
                            color = if (selected) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                        Column(Modifier.weight(1f)) {
                            Text(
                                item.animeContext?.episodeTitle?.takeIf(String::isNotBlank) ?: item.title,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                                fontWeight = if (selected) FontWeight.SemiBold else FontWeight.Normal,
                            )
                            item.animeContext?.episodeTitle?.takeIf { it.isNotBlank() && it != item.title }?.let {
                                Text(
                                    item.title,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis,
                                    style = MaterialTheme.typography.bodySmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                )
                            }
                        }
                        if (selected) Icon(Icons.Filled.Check, contentDescription = "当前播放")
                    }
                }
            }
        }
    }
}

/** 技术信息面板(可滑出, 分组卡片)。 */
@Composable
private fun TechInfoPanel(
    mediaInfo: io.github.weiyongzenqi.unuplayer.core.player.MediaInfo,
    state: io.github.weiyongzenqi.unuplayer.core.player.PlayerState,
    systemVolumePct: Int,
    engine: io.github.weiyongzenqi.unuplayer.core.player.PlayerEngine,
    onClose: () -> Unit,
    modifier: Modifier = Modifier,
) {
    // 码率轮询: 面板可见时每 1s 读瞬时码率。面板关 -> TechInfoPanel 离开组合 -> LaunchedEffect 自动取消, 不后台耗电。
    // 不用 observe: video-bitrate 高频变化会产生大量事件; 轮询只在用户看面板时做, 功耗更低。
    var videoBitrate by remember { mutableStateOf(mediaInfo.videoBitrate) }
    var audioBitrate by remember { mutableStateOf(mediaInfo.audioBitrate) }
    LaunchedEffect(Unit) {
        while (true) {
            val (v, a) = withContext(Dispatchers.IO) {
                (engine.getPropertyDouble("video-bitrate")?.toInt() ?: 0) to
                    (engine.getPropertyDouble("audio-bitrate")?.toInt() ?: 0)
            }
            if (v > 0) videoBitrate = v
            if (a > 0) audioBitrate = a
            kotlinx.coroutines.delay(1000)
        }
    }
    Column(
        modifier = modifier
            .background(Color.Black.copy(alpha = 0.85f))
            .padding(12.dp),
        verticalArrangement = Arrangement.spacedBy(8.dp),
    ) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            Text("技术信息", color = Color.White, style = MaterialTheme.typography.titleSmall)
            Box(modifier = Modifier.weight(1f))
            IconButton(onClick = onClose) {
                Icon(Icons.Filled.Info, contentDescription = "关闭", tint = Color.White)
            }
        }
        InfoGroup("视频") {
            InfoRow("编码", mediaInfo.videoCodec)
            InfoRow("分辨率", "${mediaInfo.width}x${mediaInfo.height}")
            InfoRow("帧率", "%.2f".format(mediaInfo.fps))
            InfoRow("码率", "${videoBitrate / 1000} kbps")
            if (mediaInfo.rotation != 0) InfoRow("旋转", "${mediaInfo.rotation}°")
            mediaInfo.hdrInfo?.let { InfoRow("HDR", it.gamma ?: "是") }
        }
        InfoGroup("音频") {
            InfoRow("编码", mediaInfo.audioCodec)
            InfoRow("采样率", "${mediaInfo.audioSampleRate} Hz")
            InfoRow("声道", "${mediaInfo.audioChannels}")
        }
        InfoGroup("解码") {
            InfoRow("解码器", mediaInfo.hwdecCurrent ?: "—")
            InfoRow("请求", mediaInfo.requestedHwdec ?: "—")
        }
        InfoGroup("渲染") {
            InfoRow("渲染器", mediaInfo.vo ?: "—")
            InfoRow("图形API", mediaInfo.gpuApi ?: "—")
        }
        InfoGroup("状态") {
            InfoRow("速度", "${state.rate}x")
            // 音量显示系统媒体音量(手势调的就是系统 STREAM_MUSIC), 非 mpv volume(恒 100)
            InfoRow("音量", "$systemVolumePct%")
        }
    }
}

@Composable
private fun InfoGroup(title: String, content: @Composable () -> Unit) {
    Column {
        Text(title, color = MaterialTheme.colorScheme.primary, style = MaterialTheme.typography.labelMedium)
        content()
    }
}

@Composable
private fun InfoRow(label: String, value: String?) {
    Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween) {
        Text(label, color = Color.White.copy(alpha = 0.7f), style = MaterialTheme.typography.bodySmall)
        Text(value ?: "—", color = Color.White, style = MaterialTheme.typography.bodySmall)
    }
}

private enum class AndroidPlayerSettingsPane { SUBTITLE, AUDIO, SPEED, DANMAKU }

/**
 * 播放设置弹层: 字幕 / 音轨 / 倍速 / 弹幕 四分页。
 * - 字幕页: 关闭字幕 + 内置/外挂字幕轨 + 加载外挂 + 临时样式(缩放/描边/粗体)
 * - 音轨页: 内置音轨切换
 * - 倍速页: 预设档切换
 * - 弹幕页: 开关 + 不透明度/字号/速度/区域 + 内核切换(含原理说明) + 匹配方式气泡提醒
 * 字幕临时样式不写回设置, 仅本次播放生效; 弹幕页设置写回全局设置(经 onDanmakuConfigChange)。
 */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
private fun PlayerSettingsSheet(
    tracks: io.github.weiyongzenqi.unuplayer.core.player.TrackList,
    currentSpeed: Float,
    speedPresets: List<Float>,
    onPickSubtitle: () -> Unit,
    onSelectSubtitle: (Int) -> Unit,
    onSelectAudio: (Int) -> Unit,
    onSelectSpeed: (Float) -> Unit,
    onDismiss: () -> Unit,
    scale: Float,
    borderSize: Float,
    bold: Boolean,
    onScaleChange: (Float) -> Unit,
    onBorderChange: (Float) -> Unit,
    onBoldChange: (Boolean) -> Unit,
    danmakuConfig: DanmakuConfig,
    onDanmakuConfigChange: (DanmakuConfig) -> Unit,
    danmakuShowMatchToast: Boolean,
    onDanmakuMatchToastChange: (Boolean) -> Unit,
    danmakuApiReady: Boolean = false,
    onManualMatch: () -> Unit = {},
    onPickSiblingSubtitle: () -> Unit = {},
) {
    var pane by remember { mutableStateOf(AndroidPlayerSettingsPane.SUBTITLE) }
    val sheetState = rememberModalBottomSheetState(skipPartiallyExpanded = true)
    ModalBottomSheet(
        onDismissRequest = onDismiss,
        sheetState = sheetState,
        containerColor = MaterialTheme.colorScheme.surface,
        contentColor = MaterialTheme.colorScheme.onSurface,
    ) {
        Column(
            modifier = Modifier
                .fillMaxWidth()
                .height(440.dp)
                .padding(horizontal = 16.dp, vertical = 8.dp),
        ) {
            Text("播放设置", style = MaterialTheme.typography.titleLarge, fontWeight = FontWeight.Bold)
            Spacer(Modifier.height(12.dp))
            Row(
                modifier = Modifier.fillMaxSize(),
                horizontalArrangement = Arrangement.spacedBy(12.dp),
            ) {
                // 左侧分页按钮
                Column(
                    modifier = Modifier
                        .width(112.dp)
                        .fillMaxHeight(),
                    verticalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    SettingsPaneButton("字幕", pane == AndroidPlayerSettingsPane.SUBTITLE) { pane = AndroidPlayerSettingsPane.SUBTITLE }
                    SettingsPaneButton("音轨", pane == AndroidPlayerSettingsPane.AUDIO) { pane = AndroidPlayerSettingsPane.AUDIO }
                    SettingsPaneButton("倍速", pane == AndroidPlayerSettingsPane.SPEED) { pane = AndroidPlayerSettingsPane.SPEED }
                    SettingsPaneButton("弹幕", pane == AndroidPlayerSettingsPane.DANMAKU) { pane = AndroidPlayerSettingsPane.DANMAKU }
                }
                // 右侧内容
                Surface(
                    modifier = Modifier
                        .weight(1f)
                        .fillMaxHeight(),
                    color = MaterialTheme.colorScheme.surfaceContainer,
                    shape = RoundedCornerShape(12.dp),
                    border = BorderStroke(1.dp, MaterialTheme.colorScheme.outlineVariant),
                ) {
                    LazyColumn(
                        modifier = Modifier.fillMaxSize(),
                        contentPadding = PaddingValues(10.dp),
                        verticalArrangement = Arrangement.spacedBy(4.dp),
                    ) {
                        when (pane) {
                            AndroidPlayerSettingsPane.SUBTITLE -> {
                                val subTracks = tracks.subtitle
                                if (subTracks.isNotEmpty()) {
                                    item {
                                        SheetOptionRow(
                                            label = "关闭字幕",
                                            selected = subTracks.none { it.selected },
                                            onSelect = { onSelectSubtitle(0) },
                                        )
                                    }
                                    items(subTracks) { track ->
                                        SheetOptionRow(
                                            label = trackLabel(track),
                                            selected = track.selected,
                                            onSelect = { onSelectSubtitle(track.id) },
                                        )
                                    }
                                } else {
                                    item {
                                        Text(
                                            "无可用字幕轨",
                                            modifier = Modifier.padding(12.dp),
                                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                                        )
                                    }
                                }
                                item {
                                    HorizontalDivider(modifier = Modifier.padding(vertical = 6.dp))
                                    OutlinedButton(onClick = onPickSubtitle, modifier = Modifier.fillMaxWidth()) {
                                        Icon(
                                            Icons.Filled.Subtitles,
                                            contentDescription = null,
                                            modifier = Modifier.padding(end = 4.dp).size(18.dp),
                                        )
                                        Text("加载外挂字幕(.srt/.ass)")
                                    }
                                }
                                item {
                                    OutlinedButton(onClick = onPickSiblingSubtitle, modifier = Modifier.fillMaxWidth()) {
                                        Icon(
                                            Icons.Filled.Subtitles,
                                            contentDescription = null,
                                            modifier = Modifier.padding(end = 4.dp).size(18.dp),
                                        )
                                        Text("从同目录选择字幕")
                                    }
                                }
                                item {
                                    Text("字号缩放  ${"%.1f".format(scale)}x", style = MaterialTheme.typography.bodySmall)
                                    Slider(
                                        value = scale,
                                        onValueChange = onScaleChange,
                                        valueRange = 0.5f..4.0f,
                                        steps = 34,
                                        modifier = Modifier.fillMaxWidth(),
                                    )
                                }
                                item {
                                    Text("描边  ${"%.1f".format(borderSize)}", style = MaterialTheme.typography.bodySmall)
                                    Slider(
                                        value = borderSize,
                                        onValueChange = onBorderChange,
                                        valueRange = 0.0f..6.0f,
                                        steps = 59,
                                        modifier = Modifier.fillMaxWidth(),
                                    )
                                }
                                item {
                                    Row(
                                        modifier = Modifier.fillMaxWidth(),
                                        verticalAlignment = Alignment.CenterVertically,
                                        horizontalArrangement = Arrangement.SpaceBetween,
                                    ) {
                                        Text("粗体", style = MaterialTheme.typography.bodySmall)
                                        Switch(checked = bold, onCheckedChange = onBoldChange)
                                    }
                                }
                            }

                            AndroidPlayerSettingsPane.AUDIO -> {
                                val audioTracks = tracks.audio
                                if (audioTracks.isEmpty()) {
                                    item {
                                        Text(
                                            "无可用音轨",
                                            modifier = Modifier.padding(12.dp),
                                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                                        )
                                    }
                                }
                                items(audioTracks) { track ->
                                    SheetOptionRow(
                                        label = trackLabel(track),
                                        selected = track.selected,
                                        onSelect = { onSelectAudio(track.id) },
                                    )
                                }
                            }

                            AndroidPlayerSettingsPane.SPEED -> {
                                items(speedPresets) { speed ->
                                    SheetOptionRow(
                                        label = formatSpeed(speed),
                                        selected = kotlin.math.abs(currentSpeed - speed) < 0.001f,
                                        onSelect = { onSelectSpeed(speed) },
                                    )
                                }
                            }
                            AndroidPlayerSettingsPane.DANMAKU -> {
                                item { SheetSwitchRow(
                                    label = "显示弹幕",
                                    checked = danmakuConfig.enabled,
                                    onCheckedChange = { v -> onDanmakuConfigChange(danmakuConfig.copy(enabled = v)) },
                                ) }
                                item {
                                    OutlinedButton(
                                        onClick = onManualMatch,
                                        modifier = Modifier.fillMaxWidth(),
                                        enabled = danmakuApiReady,
                                    ) {
                                        Icon(
                                            Icons.Filled.Search,
                                            contentDescription = null,
                                            modifier = Modifier.size(18.dp).padding(end = 4.dp),
                                        )
                                        Text("手动匹配弹幕")
                                    }
                                }
                                item { SheetSliderRow(
                                    title = "不透明度", valueText = "%.0f%%".format(danmakuConfig.opacity * 100),
                                    value = danmakuConfig.opacity, range = 0.2f..1f,
                                    onValueChangeFinished = { v -> onDanmakuConfigChange(danmakuConfig.copy(opacity = v)) },
                                ) }
                                item { SheetSliderRow(
                                    title = "字号", valueText = if (danmakuConfig.fontSize <= 0) "默认" else "%.0f".format(danmakuConfig.fontSize),
                                    value = if (danmakuConfig.fontSize <= 0) 0f else danmakuConfig.fontSize, range = 0f..48f,
                                    onValueChangeFinished = { v -> onDanmakuConfigChange(danmakuConfig.copy(fontSize = v)) },
                                ) }
                                item { SheetSliderRow(
                                    title = "滚动速度", valueText = "%.1fx".format(danmakuConfig.speedMultiplier),
                                    value = danmakuConfig.speedMultiplier, range = 0.5f..2f,
                                    onValueChangeFinished = { v -> onDanmakuConfigChange(danmakuConfig.copy(speedMultiplier = v)) },
                                ) }
                                item { SheetSliderRow(
                                    title = "显示区域", valueText = "%.0f%%".format(danmakuConfig.displayArea * 100),
                                    value = danmakuConfig.displayArea, range = 0.3f..1f,
                                    onValueChangeFinished = { v -> onDanmakuConfigChange(danmakuConfig.copy(displayArea = v)) },
                                ) }
                                item { SheetSliderRow(
                                    title = "同屏上限", valueText = if (danmakuConfig.maxOnScreen <= 0) "自动（最多5000）" else danmakuConfig.maxOnScreen.toString(),
                                    value = danmakuConfig.maxOnScreen.toFloat(), range = 0f..300f,
                                    onValueChangeFinished = { v -> onDanmakuConfigChange(danmakuConfig.copy(maxOnScreen = v.toInt())) },
                                ) }
                                item {
                                    Text("渲染内核", style = MaterialTheme.typography.labelLarge,
                                        modifier = Modifier.padding(top = 6.dp, bottom = 2.dp))
                                }
                                item { SheetOptionRow(
                                    label = "Canvas drawText（兼容性优先）",
                                    selected = danmakuConfig.engineType == io.github.weiyongzenqi.unuplayer.danmaku.model.DanmakuEngineType.COMPOSE,
                                    onSelect = { onDanmakuConfigChange(danmakuConfig.copy(engineType = io.github.weiyongzenqi.unuplayer.danmaku.model.DanmakuEngineType.COMPOSE)) },
                                ) }
                                item { SheetOptionRow(
                                    label = "位图缓存（实验性）",
                                    selected = danmakuConfig.engineType == io.github.weiyongzenqi.unuplayer.danmaku.model.DanmakuEngineType.BITMAP,
                                    onSelect = { onDanmakuConfigChange(danmakuConfig.copy(engineType = io.github.weiyongzenqi.unuplayer.danmaku.model.DanmakuEngineType.BITMAP)) },
                                ) }
                                item { SheetOptionRow(
                                    label = "Atlas 批渲染（默认）",
                                    selected = danmakuConfig.engineType == io.github.weiyongzenqi.unuplayer.danmaku.model.DanmakuEngineType.ATLAS,
                                    onSelect = { onDanmakuConfigChange(danmakuConfig.copy(engineType = io.github.weiyongzenqi.unuplayer.danmaku.model.DanmakuEngineType.ATLAS)) },
                                ) }
                                item {
                                    Text(
                                        "内核说明:\n" +
                                            "• Canvas：每帧绘制文字，兼容性最好，高密度时提交较多。\n" +
                                            "• 位图缓存（实验性）：唯一文本预渲染后贴图，以缓存空间换取较少的重复光栅化。\n" +
                                            "• Atlas（默认）：文本缓存到有界图集；Android 10+ 合并连续同页批次，兼顾顺序和高密度性能。",
                                        style = MaterialTheme.typography.bodySmall,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                                        modifier = Modifier.padding(vertical = 4.dp),
                                    )
                                }
                                item { SheetSwitchRow(
                                    label = "匹配方式气泡提醒",
                                    subtitle = "每次匹配到弹幕弹 2s 提示(tmdb/哈希/文件名)",
                                    checked = danmakuShowMatchToast,
                                    onCheckedChange = onDanmakuMatchToastChange,
                                ) }
                            }
                        }
                    }
                }
            }
            Spacer(Modifier.height(12.dp))
        }
    }
}

@Composable
private fun SettingsPaneButton(text: String, selected: Boolean, onClick: () -> Unit) {
    Surface(
        modifier = Modifier
            .fillMaxWidth()
            .clip(RoundedCornerShape(10.dp))
            .clickable(onClick = onClick),
        color = if (selected) MaterialTheme.colorScheme.primaryContainer else MaterialTheme.colorScheme.surfaceContainer,
        contentColor = if (selected) MaterialTheme.colorScheme.onPrimaryContainer else MaterialTheme.colorScheme.onSurface,
        shape = RoundedCornerShape(10.dp),
        border = BorderStroke(1.dp, MaterialTheme.colorScheme.outlineVariant),
    ) {
        Row(
            modifier = Modifier.padding(horizontal = 12.dp, vertical = 12.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Text(text, modifier = Modifier.weight(1f), fontWeight = if (selected) FontWeight.Bold else FontWeight.Normal)
            if (selected) Icon(Icons.Filled.Check, contentDescription = null, modifier = Modifier.size(18.dp))
        }
    }
}

@Composable
private fun SheetOptionRow(label: String, selected: Boolean, onSelect: () -> Unit) {
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .clickable(onClick = onSelect)
            .padding(vertical = 6.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        RadioButton(selected = selected, onClick = onSelect)
        Text(
            label,
            modifier = Modifier.padding(start = 8.dp),
            fontWeight = if (selected) FontWeight.Bold else FontWeight.Normal,
        )
    }
}

/** 弹层内开关行(显示弹幕 / 匹配气泡提醒 用)。 */
@Composable
private fun SheetSwitchRow(
    label: String,
    checked: Boolean,
    onCheckedChange: (Boolean) -> Unit,
    subtitle: String? = null,
) {
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .clickable { onCheckedChange(!checked) }
            .padding(vertical = 6.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Column(modifier = Modifier.weight(1f)) {
            Text(label, fontWeight = FontWeight.Medium)
            subtitle?.let {
                Text(it, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
        }
        Switch(checked = checked, onCheckedChange = onCheckedChange)
    }
}

/**
 * 弹层内滑条行(弹幕不透明度/字号/速度/区域 用)。
 * 松手才回调 [onValueChangeFinished](对齐 SettingsScreen 的写盘时机, 避免拖动中频繁写设置)。
 */
@Composable
private fun SheetSliderRow(
    title: String,
    valueText: String,
    value: Float,
    range: ClosedFloatingPointRange<Float>,
    onValueChangeFinished: (Float) -> Unit,
) {
    var local by remember { mutableFloatStateOf(value) }
    LaunchedEffect(value) { local = value }
    Column(modifier = Modifier.fillMaxWidth().padding(vertical = 4.dp)) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            Text(title, modifier = Modifier.weight(1f))
            Text(valueText, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
        Slider(
            value = local,
            onValueChange = { local = it },
            valueRange = range,
            onValueChangeFinished = { onValueChangeFinished(local) },
        )
    }
}

private fun trackLabel(track: io.github.weiyongzenqi.unuplayer.core.player.TrackInfo): String = buildString {
    track.title?.let { append(it) }
    track.lang?.let { if (isNotEmpty()) append(" · "); append(it) }
    if (track.external) { if (isNotEmpty()) append(" · "); append("外挂") }
    if (isEmpty()) append("轨道 ${track.id}")
}

private fun formatSpeed(speed: Float): String =
    if (speed == 1f) "1x" else "${"%.2f".format(speed).trimEnd('0').trimEnd('.')}x"

/** 弹幕匹配方式 -> 中文标签(气泡提醒用)。 */
private fun matchMethodLabel(method: io.github.weiyongzenqi.unuplayer.danmaku.source.DanmakuMatchMethod): String = when (method) {
    io.github.weiyongzenqi.unuplayer.danmaku.source.DanmakuMatchMethod.BANGUMI_DATABASE -> "Bangumi季度"
    io.github.weiyongzenqi.unuplayer.danmaku.source.DanmakuMatchMethod.DANDANPLAY_DATABASE -> "弹弹季度"
    io.github.weiyongzenqi.unuplayer.danmaku.source.DanmakuMatchMethod.TMDB_DATABASE -> "TMDB数据库"
    io.github.weiyongzenqi.unuplayer.danmaku.source.DanmakuMatchMethod.TMDB_PATH -> "TMDB路径"
    io.github.weiyongzenqi.unuplayer.danmaku.source.DanmakuMatchMethod.TMDB_QUICK -> "TMDB快速"
    io.github.weiyongzenqi.unuplayer.danmaku.source.DanmakuMatchMethod.HASH -> "哈希"
    io.github.weiyongzenqi.unuplayer.danmaku.source.DanmakuMatchMethod.FILENAME_SEARCH -> "文件名搜索"
    io.github.weiyongzenqi.unuplayer.danmaku.source.DanmakuMatchMethod.MANUAL -> "手动匹配"
    io.github.weiyongzenqi.unuplayer.danmaku.source.DanmakuMatchMethod.NONE -> "未匹配"
}

/** A-P2-8: 重试加载等待就绪超时(ms)。超时后发布 ERROR, 防病理流永久转圈。 */
private const val LOAD_WAIT_TIMEOUT_MS = 30_000L

/** 手势提示浮层: 半透明圆角胶囊, 居中或顶部, 显示图标+文本(倍速/seek 时间/亮度/音量)。 */
@Composable
private fun GestureHint(
    text: String,
    modifier: Modifier = Modifier,
    icon: androidx.compose.ui.graphics.vector.ImageVector? = null,
) {
    Row(
        modifier = modifier
            .padding(top = 24.dp)
            .background(Color.Black.copy(alpha = 0.6f), shape = RoundedCornerShape(12.dp))
            .padding(horizontal = 16.dp, vertical = 10.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        if (icon != null) {
            Icon(icon, contentDescription = null, tint = Color.White, modifier = Modifier.padding(end = 8.dp))
        }
        Text(text, color = Color.White, fontSize = 18.sp, fontWeight = FontWeight.Bold)
    }
}

/**
 * 播放失败覆盖层。半透明黑底 + 居中卡片: 错误图标 + 友好标题 + 原文详情 + 重试/返回。
 *
 * state.error 来自 mpv 的 file-error 英文技术串(如 "Loading failed"), [friendlyError]
 * 做轻量中文映射 + 保留原文小字供排查。
 */
@Composable
private fun PlaybackErrorOverlay(
    error: String,
    onRetry: () -> Unit,
    onBack: () -> Unit,
    modifier: Modifier = Modifier,
) {
    val (title, hint) = friendlyError(error)
    Box(modifier = modifier.background(Color.Black.copy(alpha = 0.85f)), contentAlignment = Alignment.Center) {
        Surface(
            color = MaterialTheme.colorScheme.surfaceContainerHighest,
            shape = RoundedCornerShape(20.dp),
            border = BorderStroke(1.dp, MaterialTheme.colorScheme.outlineVariant),
            modifier = Modifier.widthIn(max = 360.dp).padding(24.dp),
        ) {
            Column(
                modifier = Modifier.padding(28.dp),
                horizontalAlignment = Alignment.CenterHorizontally,
            ) {
                Icon(
                    Icons.Filled.ErrorOutline,
                    contentDescription = null,
                    tint = MaterialTheme.colorScheme.error,
                    modifier = Modifier.size(56.dp),
                )
                Spacer(Modifier.height(16.dp))
                Text(
                    title,
                    color = MaterialTheme.colorScheme.onSurface,
                    style = MaterialTheme.typography.titleMedium,
                    fontWeight = FontWeight.Bold,
                    textAlign = TextAlign.Center,
                )
                if (hint != null) {
                    Spacer(Modifier.height(8.dp))
                    Text(
                        hint,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        style = MaterialTheme.typography.bodySmall,
                        textAlign = TextAlign.Center,
                    )
                }
                Spacer(Modifier.height(16.dp))
                // 原文: 供排查用, 小字次色, 截断长串
                Text(
                    error,
                    color = MaterialTheme.colorScheme.onSurfaceVariant.copy(alpha = 0.7f),
                    style = MaterialTheme.typography.labelSmall,
                    textAlign = TextAlign.Center,
                    maxLines = 3,
                    overflow = androidx.compose.ui.text.style.TextOverflow.Ellipsis,
                    modifier = Modifier.fillMaxWidth(),
                )
                Spacer(Modifier.height(24.dp))
                Row(horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                    OutlinedButton(onClick = onBack) {
                        Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = null, modifier = Modifier.size(18.dp))
                        Spacer(Modifier.width(6.dp))
                        Text("返回")
                    }
                    OutlinedButton(onClick = onRetry) {
                        Icon(Icons.Filled.Refresh, contentDescription = null, modifier = Modifier.size(18.dp))
                        Spacer(Modifier.width(6.dp))
                        Text("重试")
                    }
                }
            }
        }
    }
}

/**
 * 把 mpv file-error 英文串映射为友好中文标题 + 可选提示。返回 (title, hint?)。
 * 不命中则用通用提示。原文仍由覆盖层底部小字展示, 此处只做首屏可读性。
 */
private fun friendlyError(error: String): Pair<String, String?> {
    val e = error.lowercase()
    return when {
        "smb 凭据" in e ->
            "SMB 凭据不可用" to "请返回影视源重新输入密码后重试"
        "smb 连接不存在" in e ->
            "SMB 连接不存在" to "该连接可能已被删除，请返回影视源重新选择"
        "smb 连接失败" in e || "smb 播放会话" in e ->
            "SMB 连接失败" to "请检查网络、NAS 地址、共享名和账号设置"
        "unreachable" in e || "network" in e || "timed out" in e || "timeout" in e ->
            "网络连接失败" to "请检查网络或 WebDAV 服务器是否可达"
        "permission" in e || "401" in e || "403" in e || "unauthorized" in e || "forbidden" in e ->
            "无访问权限" to "账号密码错误, 或服务器拒绝访问该文件"
        "404" in e || "not found" in e ->
            "文件不存在" to "URL 已失效或路径错误"
        "tls" in e || "certificate" in e || "ssl" in e || "handshake" in e ->
            "HTTPS 证书验证失败" to "可在设置→安全打开「允许 TLS 降级」后重试(有中间人风险)"
        "loading failed" in e || "failed to open" in e ->
            "无法加载视频" to "格式不支持、链接失效或服务器拒绝"
        "mpv create failed" in e ->
            "播放内核启动失败" to "尝试重启 App; 若反复出现请开启日志反馈"
        else -> "播放失败" to null
    }
}
