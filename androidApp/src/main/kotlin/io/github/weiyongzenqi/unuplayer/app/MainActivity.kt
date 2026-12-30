package io.github.weiyongzenqi.unuplayer.app

import android.content.Intent
import android.net.Uri
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.MainScope
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.collect
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import io.github.weiyongzenqi.unuplayer.domain.SettingsRepositoryProvider
import io.github.weiyongzenqi.unuplayer.domain.SettingsLoadState
import kotlinx.coroutines.flow.first
import io.github.weiyongzenqi.unuplayer.library.PosterWallScanCoordinator
import io.github.weiyongzenqi.unuplayer.library.BatchScrapeCoordinator
import io.github.weiyongzenqi.unuplayer.library.ScrapeFactory
import io.github.weiyongzenqi.unuplayer.library.createAndroidScraper
import io.github.weiyongzenqi.unuplayer.mediaserver.AndroidMediaServerClientIdentityProvider
import io.github.weiyongzenqi.unuplayer.mediaserver.MediaServerConnectionRepositoryProvider
import io.github.weiyongzenqi.unuplayer.mediaserver.MediaServerConnectionService
import io.github.weiyongzenqi.unuplayer.mediaserver.MediaServerVendor
import io.github.weiyongzenqi.unuplayer.local.AndroidLocalDirectoryRepository
import io.github.weiyongzenqi.unuplayer.playback.PlaybackRecordRepositoryImpl
import io.github.weiyongzenqi.unuplayer.playback.sync.PlaybackSyncTriggerProvider
import io.github.weiyongzenqi.unuplayer.platform.AndroidStorage
import io.github.weiyongzenqi.unuplayer.core.platform.AppNotif
import io.github.weiyongzenqi.unuplayer.platform.AndroidAppLogger
import io.github.weiyongzenqi.unuplayer.platform.LogLevel
import io.github.weiyongzenqi.unuplayer.ui.App
import io.github.weiyongzenqi.unuplayer.ui.AppDependencies
import io.github.weiyongzenqi.unuplayer.ui.theme.UnUTheme
import io.github.weiyongzenqi.unuplayer.webdav.WebDavConnectionRepositoryProvider
import io.github.weiyongzenqi.unuplayer.smb.SmbConnectionRepositoryProvider
import io.github.weiyongzenqi.unuplayer.webdav.setSharedHttpClientTlsInsecure
import io.github.weiyongzenqi.unuplayer.core.media.MediaSourceKind
import io.github.weiyongzenqi.unuplayer.schedule.SettingsAwareScheduleRepository
import io.github.weiyongzenqi.unuplayer.anirss.AniRssRepositoryProvider

/**
 * Android 壳入口。
 *
 * 构造平台依赖(Storage/Repository)注入 commonMain 的 App()。
 * 处理外部 Intent 拉起(P1-6, 见 DESIGN.md §11.6):
 * - ACTION_VIEW / ACTION_SEND + video 通配 或扩展名
 * - content:// 原样传给播放器, 由 Android 引擎在每次 load 时转 fdclose://
 * - file:// / http(s):// 直接用 uri
 */
class MainActivity : ComponentActivity() {

    private lateinit var appScope: CoroutineScope

    companion object {
        // 进程级扫描协调器: Activity 重建不丢进行中的扫描 job。coordinator 内部 scope 进程级,
        // 切 tab/进详情/Activity 不重建都不取消扫描。首次构造后复用同实例。
        @Volatile private var scanCoordinator: PosterWallScanCoordinator? = null
        @Volatile private var batchScrapeCoordinator: BatchScrapeCoordinator? = null
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)

        AppNotif.init(applicationContext)

        val storage = AndroidStorage(applicationContext)
        appScope = MainScope()
        val appLogger = AndroidAppLogger.get(applicationContext)
        // 进程级单例(P1/B10 修复): 与 PlayerActivity 共用同一设置/WebDAV 仓库实例。
        // 设置仓库 update() 从本实例 state 变换后全量写穿存储, 多实例会互相还原更新;
        // WebDAV 仓库读路径含密文迁移回写, 多实例的实例锁挡不住并发丢更新。
        val settingsRepo = SettingsRepositoryProvider.get(applicationContext)
        val webDavRepo = WebDavConnectionRepositoryProvider.get(applicationContext)
        val smbRepo = SmbConnectionRepositoryProvider.get(applicationContext)
        val mediaServerService = MediaServerConnectionService(
            repository = MediaServerConnectionRepositoryProvider.get(applicationContext),
            clientIdentityProvider = AndroidMediaServerClientIdentityProvider(storage, BuildConfig.VERSION_NAME),
            logger = appLogger,
        )
        // 启动、手动和退出播放同步必须共用同一进程级触发器，确保互斥与防抖任务可被设置变更收敛。
        val syncTrigger = PlaybackSyncTriggerProvider.get(applicationContext, appLogger)
        val scrapedRepo = io.github.weiyongzenqi.unuplayer.library.ScrapedLibraryRepositoryImpl.get(applicationContext)
        val mediaSourceFactory = io.github.weiyongzenqi.unuplayer.library.AndroidMediaSourceFactory(
            applicationContext,
            webDavRepo,
            smbRepo,
        )
        val deps = AppDependencies(
            webDavRepository = webDavRepo,
            smbRepository = smbRepo,
            settingsRepository = settingsRepo,
            localDirectoryRepository = AndroidLocalDirectoryRepository(storage, applicationContext),
            appLogger = appLogger,
            playbackRepository = PlaybackRecordRepositoryImpl.get(applicationContext),
            scrapedRepository = scrapedRepo,
            mediaSourceFactory = mediaSourceFactory,
            posterWallScanCoordinator = scanCoordinator
                ?: PosterWallScanCoordinator(scrapedRepo, mediaSourceFactory).also { scanCoordinator = it },
            batchScrapeCoordinator = batchScrapeCoordinator
                ?: BatchScrapeCoordinator(mediaSourceFactory).also { batchScrapeCoordinator = it },
            mediaServerConnectionService = mediaServerService,
            supportedMediaServerVendors = setOf(MediaServerVendor.JELLYFIN, MediaServerVendor.EMBY),
            playbackSyncTrigger = syncTrigger,
            scheduleRepository = SettingsAwareScheduleRepository(
                settingsRepository = settingsRepo,
                scrapedRepository = scrapedRepo,
            ),
            aniRssRepository = AniRssRepositoryProvider.get(applicationContext, settingsRepo),
        )

        // 海报墙与时间表可同时存在，也可能都不在前台。只在入口订阅一次扫描完成任务。
        appScope.launch {
            settingsRepo.loadState.first { it == SettingsLoadState.Loaded }
            val batch = requireNotNull(deps.batchScrapeCoordinator)
            requireNotNull(deps.posterWallScanCoordinator).followUps.observe(settingsRepo.state, batch) { settings ->
                ScrapeFactory.createAndroidScraper(applicationContext, settings, scrapedRepo)
            }
        }

        // 设置驱动日志目录: 开启且选了目录 → 写; 否则不写。随设置变化更新。
        appScope.launch {
            settingsRepo.state.collect { s ->
                appLogger.setDirectory(if (s.enableLogs) s.logDirUri else null)
                appLogger.setAppLogLevel(runCatching { LogLevel.valueOf(s.appLogLevel.uppercase()) }.getOrDefault(LogLevel.INFO))
                // B12: TLS 降级开关同步到进程级共享 HTTP 客户端(WebDAV 列目录/弹弹play 匹配/字幕下载)。
                setSharedHttpClientTlsInsecure(s.allowTlsInsecure)
                // 状态流是自动同步任务的权威收敛入口，覆盖设置页销毁及全局保存重试路径。
                syncTrigger.reconcileAutoSyncSettings(s)
            }
        }

        // 设置加载后向进程级触发器调度一次启动同步；Activity 重建不会重复执行或中断已调度任务。
        appScope.launch {
            settingsRepo.awaitLoaded()
            syncTrigger.scheduleStartupSync(settingsRepo.state.value)
        }

        setContent {
            val settings by settingsRepo.state.collectAsState()
            UnUTheme(
                dynamicColor = settings.dynamicColor,
                darkTheme = settings.darkTheme,
            ) {
                App(
                    dependencies = deps,
                    onPlay = { playable ->
                        // 拉起独立 PlayerActivity：只传媒体定位信息；远程凭据由播放器按稳定连接 ID 重载。
                        // 标题用于本地弹幕文件名匹配; contentUri 用于本地 content:// 弹幕哈希匹配;
                        // mediaKey 用于播放记录(导航位置 key, source 层 fill)。
                        appLogger.appEvent("app", "应用内播放 ${playable.title}", LogLevel.INFO)
                        val playbackQueueToken = playable.playbackQueue?.let(PlaybackQueueRegistry::register)
                        startActivity(
                            PlayerActivity.newIntent(
                                context = this,
                                url = playable.url,
                                title = playable.title,
                                contentUri = playable.contentUri,
                                mediaKey = playable.mediaKey,
                                sourceKind = playable.sourceKind,
                                // 三元组(刮削番剧跨库续播锚点)
                                tmdbId = playable.tmdbId,
                                seasonNumber = playable.seasonNumber,
                                episodeNumber = playable.episodeNumber,
                                animeContext = playable.animeContext,
                                playbackQueueToken = playbackQueueToken,
                            ),
                        )
                    },
                    onPlayMediaServer = { locator ->
                        appLogger.appEvent("app", "应用内媒体服务器播放 ${locator.title}", LogLevel.INFO)
                        startActivity(PlayerActivity.newMediaServerIntent(this, locator))
                    },
                    onExitApp = { finishAffinity() },
                )
            }
        }

        // 外部拉起(ACTION_VIEW/SEND): 直接开 PlayerActivity 播放, 不进首页导航。
        // 首页 MainActivity 始终竖屏, 不被播放器方向影响。
        // E-01: 仅首次创建消费外部 Intent(savedInstanceState == null)。Activity 重建(深色切换/
        // 进程恢复)时系统以滞留 intent 重走 onCreate, 守卫避免重复拉起播放器; 单实例重入走
        // onNewIntent, 不受此守卫影响。
        if (savedInstanceState == null) {
            val initialIntent = intent
            appScope.launch {
                val initialPlay = withContext(Dispatchers.IO) {
                    initialIntent?.let { resolvePlayFromIntent(it) }
                }
                if (initialPlay != null) {
                    appLogger.appEvent("app", "外部拉起 ${initialPlay.second}", LogLevel.INFO)
                    startActivity(
                        PlayerActivity.newIntent(
                            this@MainActivity,
                            initialPlay.first,
                            initialPlay.second,
                            initialPlay.third,
                            sourceKind = MediaSourceKind.EXTERNAL,
                        ),
                    )
                }
            }
        }
    }

    override fun onDestroy() {
        super.onDestroy()
        // 取消本 Activity 的协程(设置收集 job), 防泄漏。AppLogger 是进程单例, 不在此关闭。
        if (::appScope.isInitialized) appScope.cancel()
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        // singleTop: 已有实例时收到新外部 Intent, 直接开 PlayerActivity 播放。
        val newIntent = intent
        appScope.launch {
            val resolved = withContext(Dispatchers.IO) { resolvePlayFromIntent(newIntent) }
            resolved?.let { (url, title, contentUri) ->
                startActivity(
                    PlayerActivity.newIntent(
                        this@MainActivity,
                        url,
                        title,
                        contentUri,
                        sourceKind = MediaSourceKind.EXTERNAL,
                    ),
                )
            }
        }
    }

    /**
     * 从 Intent 解析播放 URL + 标题。
     *
     * - ACTION_VIEW: intent.data
     * - ACTION_SEND: EXTRA_STREAM
     * - content://: 原样传给播放器, 由 Android 引擎在每次 load 时转 fdclose://; 标题查 DISPLAY_NAME
     * - file:// / http(s)://: 直接用 uri 字符串; 标题取 uri 末段
     *
     * @return (url, title, contentUri?); title 为文件名; contentUri 为原始 content://(透传给播放器算弹幕哈希), 非 content 为 null
     */
    private fun resolvePlayFromIntent(intent: Intent): Triple<String, String, String?>? {
        val uri: Uri = when (intent.action) {
            Intent.ACTION_VIEW -> intent.data ?: return null
            Intent.ACTION_SEND -> {
                @Suppress("DEPRECATION")
                intent.getParcelableExtra<Uri>(Intent.EXTRA_STREAM) ?: return null
            }
            else -> return null
        }
        val target = resolveExternalPlaybackTarget(
            parts = ExternalPlaybackUriParts(
                scheme = uri.scheme,
                rawUri = uri.toString(),
                path = uri.path,
                lastPathSegment = uri.lastPathSegment,
                encodedUserInfo = uri.encodedUserInfo,
            ),
            displayName = resolveDisplayName(uri),
        ) ?: return null
        return Triple(target.url, target.title, target.contentUri)
    }

    /** 查 content URI 的显示名(文件名), 用于本地弹幕文件名匹配。仅允许从 IO 线程调用。 */
    private fun resolveDisplayName(uri: Uri): String {
        if (uri.scheme?.lowercase() != "content") return ""
        return runCatching {
            contentResolver.query(
                uri, arrayOf(android.provider.OpenableColumns.DISPLAY_NAME), null, null, null,
            )?.use { c -> if (c.moveToFirst() && !c.isNull(0)) c.getString(0) else "" } ?: ""
        }.getOrDefault("")
    }

}
