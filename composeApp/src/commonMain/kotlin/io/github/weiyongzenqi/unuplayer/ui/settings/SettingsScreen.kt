package io.github.weiyongzenqi.unuplayer.ui.settings

import io.github.weiyongzenqi.unuplayer.ui.AppBackHandler
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyListScope
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.automirrored.rounded.Article
import androidx.compose.material.icons.automirrored.rounded.KeyboardArrowRight
import androidx.compose.material.icons.rounded.Info
import androidx.compose.material.icons.rounded.LiveTv
import androidx.compose.material.icons.rounded.MoreVert
import androidx.compose.material.icons.rounded.Palette
import androidx.compose.material.icons.rounded.PlayCircle
import androidx.compose.material.icons.rounded.Security
import androidx.compose.material.icons.rounded.Storage
import androidx.compose.material.icons.rounded.Subtitles
import androidx.compose.material.icons.rounded.VideoLibrary
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.FilterChip
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.RadioButton
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Slider
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.Stable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.saveable.Saver
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import io.github.weiyongzenqi.unuplayer.core.media.PlayableMedia
import io.github.weiyongzenqi.unuplayer.mediaserver.MediaServerPlaybackLocator
import io.github.weiyongzenqi.unuplayer.mediaserver.MediaServerConnectionService
import io.github.weiyongzenqi.unuplayer.core.player.HdrMode
import io.github.weiyongzenqi.unuplayer.domain.SettingsRepository
import io.github.weiyongzenqi.unuplayer.domain.SettingsState
import io.github.weiyongzenqi.unuplayer.domain.RECOGNIZE_ANIME_DISABLED_MESSAGE
import io.github.weiyongzenqi.unuplayer.domain.ScrapeTriggerMode
import io.github.weiyongzenqi.unuplayer.domain.StartupHome
import io.github.weiyongzenqi.unuplayer.domain.WebDavConnection
import io.github.weiyongzenqi.unuplayer.library.PosterWallScanCoordinator
import io.github.weiyongzenqi.unuplayer.library.ScrapedLibraryRepository
import io.github.weiyongzenqi.unuplayer.webdav.WebDavConnectionRepository
import io.github.weiyongzenqi.unuplayer.smb.SmbConnectionRepository
import io.github.weiyongzenqi.unuplayer.domain.WebDavSortPreset
import io.github.weiyongzenqi.unuplayer.domain.WebDavSearchScope
import io.github.weiyongzenqi.unuplayer.domain.WebDavSearchTarget
import io.github.weiyongzenqi.unuplayer.domain.WebDavSearchTimeout
import androidx.compose.material.icons.rounded.Cloud
import androidx.compose.material.icons.rounded.History
import androidx.compose.material.icons.rounded.Refresh
import androidx.compose.material3.Button
import androidx.compose.material3.AlertDialog
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import io.github.weiyongzenqi.unuplayer.danmaku.source.DandanplayApi
import io.github.weiyongzenqi.unuplayer.danmaku.source.DandanplayProxyConfig
import io.github.weiyongzenqi.unuplayer.danmaku.source.DanmakuMatcher
import io.github.weiyongzenqi.unuplayer.danmaku.source.DanmakuMatchConfig
import io.github.weiyongzenqi.unuplayer.danmaku.source.DanmakuMatchMethod
import io.github.weiyongzenqi.unuplayer.danmaku.source.parseDanmakuMatchOrder
import io.github.weiyongzenqi.unuplayer.platform.AppLogger
import io.github.weiyongzenqi.unuplayer.core.coroutines.runSuspendCatching
import io.github.weiyongzenqi.unuplayer.playback.sync.PlaybackSyncTrigger
import io.github.weiyongzenqi.unuplayer.ui.danmakuEngineDetailsText
import io.github.weiyongzenqi.unuplayer.ui.danmakuEnginePresentations
import io.github.weiyongzenqi.unuplayer.bangumi.BangumiSourcePreset
import io.github.weiyongzenqi.unuplayer.bangumi.recoverBangumiCustomSiteBaseUrl
import io.github.weiyongzenqi.unuplayer.bangumi.resolveBangumiEndpoints
import io.github.weiyongzenqi.unuplayer.bangumi.validateBangumiCustomEndpoints
import io.github.weiyongzenqi.unuplayer.bangumi.comment.BangumiCommentApi
import io.github.weiyongzenqi.unuplayer.bangumi.gatewayEndpointOrNull
import io.github.weiyongzenqi.unuplayer.anirss.AniRssRepository
import io.github.weiyongzenqi.unuplayer.anirss.AniRssConnectionState
import io.github.weiyongzenqi.unuplayer.anirss.AniRssServerProfile
import io.github.weiyongzenqi.unuplayer.anirss.validateAniRssBaseUrl

private const val SETTINGS_TEXT_DEBOUNCE_MS = 400L

@Stable
private class DebouncedTextState(initial: String) {
    var text by mutableStateOf(initial)
    var error by mutableStateOf<String?>(null)
}

/**
 * 区分“仓库回灌的外部值”“自己迟到的写入回声”和“用户尚未提交的新输入”：
 * - 自己提交过的值会回传为 stored，不得覆盖正在输入的新值；
 * - 外部重置仅在用户没有未提交内容时回灌输入框；
 * - 离页 flush 跳过已经提交过的相同值。
 */
internal class DebouncedSettingTextSync(initialStored: String) {
    private var lastSynced = initialStored
    private var lastSubmitted: String? = null
    private val pendingEchoes = ArrayDeque<String>()

    fun markSubmitted(value: String) {
        lastSubmitted = value
        if (pendingEchoes.lastOrNull() != value) pendingEchoes.addLast(value)
    }

    /** 返回 true 表示应把输入框回灌为 [newStored]；自己迟到的回声不覆盖当前输入。 */
    fun onStoredChanged(newStored: String, currentText: String): Boolean {
        if (newStored == lastSynced) return false
        val previous = lastSynced
        lastSynced = newStored
        val ownEcho = if (newStored in pendingEchoes) {
            pendingEchoes.remove(newStored)
            true
        } else {
            false
        }
        if (newStored == currentText) return false
        if (ownEcho) return false
        return if (currentText == previous || currentText == lastSubmitted) {
            lastSubmitted = newStored
            true
        } else {
            false
        }
    }

    fun shouldFlush(currentText: String, stored: String): Boolean =
        currentText != stored && currentText != lastSubmitted
}

private val DebouncedTextStateSaver = Saver<DebouncedTextState, String>(
    save = { it.text },
    restore = { DebouncedTextState(it) },
)

/**
 * 设置页文本输入的统一定时提交器：
 * - 输入期间 400ms 防抖，不逐键写盘；
 * - 外部设置变化（如重置）时回灌输入框，但不覆盖用户尚未提交的新输入；
 * - 离页/字段移除时把尚未提交且合法的内容提交到仓库应用作用域，避免导航取消协程丢末次编辑；
 * - 校验失败只内联报错、不落库。
 */
@Composable
private fun rememberDebouncedSettingText(
    stored: String,
    repository: SettingsRepository,
    saveable: Boolean = true,
    validate: (String) -> Boolean = { true },
    invalidMessage: String = "",
    apply: (SettingsState, String) -> SettingsState,
): DebouncedTextState {
    val state: DebouncedTextState = if (saveable) {
        rememberSaveable(saver = DebouncedTextStateSaver) { DebouncedTextState(stored) }
    } else {
        remember { DebouncedTextState(stored) }
    }
    val sync = remember { DebouncedSettingTextSync(stored) }
    val storedState = rememberUpdatedState(stored)
    val latestRepository by rememberUpdatedState(repository)
    val latestValidate by rememberUpdatedState(validate)
    val latestInvalidMessage by rememberUpdatedState(invalidMessage)
    val latestApply by rememberUpdatedState(apply)

    LaunchedEffect(stored) {
        if (sync.onStoredChanged(stored, state.text)) {
            state.text = stored
            state.error = null
        }
    }

    LaunchedEffect(state.text, stored) {
        if (state.text == stored) {
            // 输入回到当前已存值时必须清理旧校验错误，不能保留假报错。
            state.error = null
            return@LaunchedEffect
        }
        delay(SETTINGS_TEXT_DEBOUNCE_MS)
        val value = state.text
        if (value == stored) {
            state.error = null
            return@LaunchedEffect
        }
        if (latestValidate(value)) {
            state.error = null
            sync.markSubmitted(value)
            latestRepository.updateInBackground { latestApply(it, value) }
        } else {
            state.error = latestInvalidMessage
        }
    }

    val latestState = rememberUpdatedState(state)
    val latestSync = rememberUpdatedState(sync)
    DisposableEffect(Unit) {
        onDispose {
            val value = latestState.value.text
            if (latestSync.value.shouldFlush(value, storedState.value) && latestValidate(value)) {
                latestSync.value.markSubmitted(value)
                latestRepository.updateInBackground { latestApply(it, value) }
            }
        }
    }
    return state
}

/**
 * 设置页。二级菜单: 根页是分类列表, 点进分类看具体项(根页不再一屏铺开所有设置)。
 *
 * @param onBack 可选返回回调。作为底部导航 tab 进入时传 null(根页无返回箭头);
 *        作为独立页面 push 进入时传非 null(根页显示返回箭头退出设置)。
 *        进入子分类后, 返回箭头/系统返回键始终先回到根页。
 */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun SettingsScreen(
    onBack: (() -> Unit)? = null,
    repository: SettingsRepository,
    webDavRepository: WebDavConnectionRepository,
    smbRepository: SmbConnectionRepository? = null,
    mediaServerService: MediaServerConnectionService? = null,
    scrapedRepository: ScrapedLibraryRepository? = null,
    posterWallScanCoordinator: PosterWallScanCoordinator? = null,
    appLogger: AppLogger? = null,
    playbackSyncTrigger: PlaybackSyncTrigger? = null,
    aniRssRepository: AniRssRepository? = null,
    scheduleAvailable: Boolean = false,
    onPlay: (PlayableMedia) -> Unit = {},
    onPlayMediaServer: (MediaServerPlaybackLocator) -> Unit = {},
) {
    val state by repository.state.collectAsStateWithLifecycle()
    val scope = rememberCoroutineScope()
    var connections by remember { mutableStateOf(emptyList<WebDavConnection>()) }
    LaunchedEffect(Unit) { connections = webDavRepository.loadAll() }
    // 用 String 持久化当前分类 key(rememberSaveable 对 String 最稳, 跨配置变更/切 tab 保留),
    // 空串=根页; 取值时 valueOf 映射回枚举, 容错非法值。
    var sectionKey by rememberSaveable { mutableStateOf("") }
    val section = when {
        sectionKey.isEmpty() -> null
        // 兼容旧版本已保存的二级页面 key；安全、日志、存储现在统一归入“其他”。
        sectionKey == "SECURITY" || sectionKey == "LOG" || sectionKey == "STORAGE" -> SettingsSection.OTHER
        else -> runCatching { SettingsSection.valueOf(sectionKey) }.getOrNull()
    }

    // 三级菜单: 子页先回父分类, 顶层分类再回根页, 根页才交给 onBack。
    fun navigateUp() {
        val current = section
        sectionKey = if (current?.parent != null) current.parent.name else ""
    }
    AppBackHandler(enabled = section != null) { navigateUp() }

    Scaffold(
        topBar = {
            TopAppBar(
                title = { Text(section?.title ?: "设置") },
                navigationIcon = {
                    if (section != null || onBack != null) {
                        IconButton(onClick = {
                            if (section != null) navigateUp() else onBack?.invoke()
                        }) {
                            Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "返回")
                        }
                    }
                },
            )
        },
    ) { padding ->
        LazyColumn(
            modifier = Modifier
                .fillMaxSize()
                .padding(padding),
        ) {
            val s = section
            if (s == null) {
                categoryItems(parent = null) { sectionKey = it.name }
            } else {
                when (s) {
                    SettingsSection.PLAYBACK -> playbackItems(state, scope, repository)
                    SettingsSection.SUBTITLE -> subtitleItems(state, scope, repository)
                    SettingsSection.ANIME -> animeItems(state, scope, repository)
                    SettingsSection.POSTER_WALL -> item {
                        if (scrapedRepository != null) {
                            PosterWallSettingsSlot(
                                repository = repository,
                                scrapedRepo = scrapedRepository,
                                webDavRepo = webDavRepository,
                                smbRepo = smbRepository,
                                scanCoordinator = posterWallScanCoordinator,
                            )
                        } else {
                            Text("海报墙不可用")
                        }
                    }
                    SettingsSection.INTERFACE -> interfaceItems(state, scope, repository, scheduleAvailable)
                    SettingsSection.GATEWAY -> item { GatewayConnectionSettingsSlot(repository) }
                    SettingsSection.OTHER -> {
                        categoryItems(parent = s) { sectionKey = it.name }
                        // 低频且风险高的开关固定放在「其他」最底部，避免误触。
                        item { SubsectionTitle("安全与诊断") }
                        securityItems(state, scope, repository)
                        item { LogSettingsSlot(repository = repository) }
                    }
                    SettingsSection.WEBDAV -> webdavItems(state, scope, repository, connections)
                    SettingsSection.LIBRARY_MANAGEMENT -> item {
                        if (scrapedRepository != null) {
                            LibraryManagementSlot(
                                scrapedRepo = scrapedRepository,
                                webDavRepo = webDavRepository,
                                smbRepo = smbRepository,
                                scanCoordinator = posterWallScanCoordinator,
                                repository = repository,
                            )
                        } else {
                            Text("媒体库不可用", modifier = Modifier.padding(16.dp))
                        }
                    }
                    SettingsSection.CACHE -> item {
                        StorageSectionSlot(appLogger = appLogger, scrapedRepo = scrapedRepository)
                    }
                    SettingsSection.PLAYBACK_HISTORY -> {
                        // 同步设置放顶部: 避免被长列表播放记录顶下去需拉半天才看到。
                        item {
                            PlaybackSyncSettingsSlot(
                                repository = repository,
                                webDavRepository = webDavRepository,
                                playbackSyncTrigger = playbackSyncTrigger,
                            )
                        }
                        item {
                            PlaybackHistorySlot(
                                webDavRepository = webDavRepository,
                                mediaServerService = mediaServerService,
                                onPlay = onPlay,
                                onPlayMediaServer = onPlayMediaServer,
                            )
                        }
                    }
                    SettingsSection.ABOUT -> aboutItems()
                    SettingsSection.ANI_RSS -> item { AniRssSettingsSlot(aniRssRepository, onlineEnabled = state.recognizeAnime) }
                }
            }
        }
    }
}

/** 设置分类(二级菜单根项)。 */
enum class SettingsSection(
    val title: String,
    val icon: ImageVector,
    val summary: String,
    /** 非空表示这是某个分类的子页，只在父分类页面里以入口行的形式出现。 */
    val parent: SettingsSection? = null,
) {
    PLAYBACK("播放", Icons.Rounded.PlayCircle, "解码、音频、HDR 与倍速"),
    SUBTITLE("字幕", Icons.Rounded.Subtitles, "字体、样式与自动选轨"),
    PLAYBACK_HISTORY("播放记录", Icons.Rounded.History, "续播进度与跨设备同步"),
    ANIME("番剧", Icons.Rounded.LiveTv, "番剧识别、刮削与弹幕"),
    POSTER_WALL("海报墙", Icons.Rounded.VideoLibrary, "海报布局、排序与扫描"),
    INTERFACE("界面", Icons.Rounded.Palette, "启动首页、主题与动效"),
    OTHER("其他", Icons.Rounded.MoreVert, "媒体库、网络服务与缓存"),
    LIBRARY_MANAGEMENT("媒体库管理", Icons.Rounded.VideoLibrary, "建库、迁移与屏蔽管理", OTHER),
    GATEWAY("网关", Icons.Rounded.Cloud, "地址、密钥与优选 IP", OTHER),
    WEBDAV("WebDAV", Icons.Rounded.Cloud, "默认目录、排序与搜索", OTHER),
    ANI_RSS("Ani-RSS", Icons.Rounded.Cloud, "服务器连接与验证", OTHER),
    CACHE("缓存管理", Icons.Rounded.Storage, "空间清理与数据库维护", OTHER),
    ABOUT("关于", Icons.Rounded.Info, "项目地址与开源许可"),
}

@Composable
private fun AniRssSettingsSlot(repository: AniRssRepository?, onlineEnabled: Boolean) {
    if (repository == null) {
        Text("Ani-RSS 当前不可用", modifier = Modifier.padding(16.dp))
        return
    }
    if (!onlineEnabled) {
        Column(Modifier.fillMaxWidth().padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            Text("Ani-RSS 连接", style = MaterialTheme.typography.titleMedium)
            Text(RECOGNIZE_ANIME_DISABLED_MESSAGE, color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
        return
    }
    val scope = rememberCoroutineScope()
    var baseUrl by rememberSaveable { mutableStateOf("") }
    // 凭据不得进入 SavedState；配置变更时要求用户重新输入，已保存密钥仍由安全存储保留。
    var apiKey by remember { mutableStateOf("") }
    var cleartextConfirmed by rememberSaveable { mutableStateOf(false) }
    var saving by remember { mutableStateOf(false) }
    var connection by remember { mutableStateOf<AniRssConnectionState?>(null) }
    var profile by remember { mutableStateOf<AniRssServerProfile?>(null) }
    var message by remember { mutableStateOf<AniRssSettingsMessage?>(null) }
    var showDisconnectConfirm by remember { mutableStateOf(false) }
    LaunchedEffect(repository) {
        runSuspendCatching { repository.connectionState() }
            .onSuccess { state ->
                connection = state
                baseUrl = state.baseUrl
                cleartextConfirmed = state.cleartextConfirmed
                if (state.configured) {
                    runSuspendCatching { repository.serverProfile() }
                        .onSuccess { profile = it }
                        .onFailure { message = AniRssSettingsMessage(it.message ?: "连接状态检查失败", true) }
                }
            }
            .onFailure { message = AniRssSettingsMessage(it.message ?: "连接设置读取失败", true) }
    }
    Column(Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 12.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
        Text("Ani-RSS 连接", style = MaterialTheme.typography.titleMedium)
        Text(
            when {
                connection?.configured == true && profile != null ->
                    "已验证 Ani-RSS v${profile!!.version.removePrefix("v")} · 备用 RSS ${if (profile!!.standbyRssEnabled) "已开启" else "未开启"}"
                connection?.configured == true -> "连接配置已保存，实时验证状态未知"
                else -> "尚未连接"
            },
            color = if (connection?.configured == true && profile != null) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurfaceVariant,
        )
        Text("连接管理只在这里进行。API Key 留空表示保留已安全存储的密钥。", style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
        OutlinedTextField(value = baseUrl, onValueChange = { baseUrl = it; message = null }, modifier = Modifier.fillMaxWidth(), singleLine = true, label = { Text("服务地址") })
        OutlinedTextField(value = apiKey, onValueChange = { apiKey = it; message = null }, modifier = Modifier.fillMaxWidth(), singleLine = true, label = { Text("API Key（留空保留）") }, visualTransformation = PasswordVisualTransformation())
        val validation = validateAniRssBaseUrl(baseUrl, cleartextConfirmed)
        if (validation.requiresCleartextConfirmation) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                androidx.compose.material3.Checkbox(checked = cleartextConfirmed, onCheckedChange = { cleartextConfirmed = it })
                Text("我确认使用 HTTP 明文连接")
            }
        }
        Row(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalAlignment = Alignment.CenterVertically) {
            Button(
                onClick = {
                    scope.launch {
                        saving = true
                        message = null
                        runSuspendCatching {
                            repository.saveConnection(baseUrl, apiKey, cleartextConfirmed) to repository.connectionState()
                        }.onSuccess { (verified, savedConnection) ->
                            profile = verified
                            connection = savedConnection
                            apiKey = ""
                            message = AniRssSettingsMessage("连接已验证并保存", false)
                        }
                            .onFailure { message = AniRssSettingsMessage(it.message ?: "连接验证失败", true) }
                        saving = false
                    }
                },
                enabled = !saving && validation.isValid,
            ) { Text(if (saving) "验证中…" else "验证并保存") }
            if (connection?.configured == true) {
                TextButton(onClick = { showDisconnectConfirm = true }, enabled = !saving) { Text("断开连接") }
            }
        }
        message?.let { state ->
            Text(state.text, color = if (state.isError) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.primary)
        }
    }
    if (showDisconnectConfirm) {
        AlertDialog(
            onDismissRequest = { showDisconnectConfirm = false },
            title = { Text("断开 Ani-RSS") },
            text = { Text("将清除本机保存的服务地址和 API Key，不会修改 Ani-RSS 服务端订阅。") },
            confirmButton = {
                TextButton(
                    onClick = {
                        showDisconnectConfirm = false
                        scope.launch {
                            saving = true
                            runSuspendCatching {
                                repository.clearConnection()
                                repository.connectionState()
                            }.onSuccess { clearedConnection ->
                                connection = clearedConnection
                                profile = null
                                baseUrl = ""
                                apiKey = ""
                                cleartextConfirmed = false
                                message = AniRssSettingsMessage("本机 Ani-RSS 连接已清除", false)
                            }
                                .onFailure { message = AniRssSettingsMessage(it.message ?: "断开连接失败", true) }
                            saving = false
                        }
                    },
                ) { Text("清除本机连接") }
            },
            dismissButton = { TextButton(onClick = { showDisconnectConfirm = false }) { Text("取消") } },
        )
    }
}

private data class AniRssSettingsMessage(val text: String, val isError: Boolean)

private val categoryGroups = SettingsSection.entries.groupBy { it.parent }.mapValues { (_, sections) ->
    sections.groupBy { section ->
        when (section) {
            SettingsSection.PLAYBACK, SettingsSection.SUBTITLE, SettingsSection.PLAYBACK_HISTORY -> "观看"
            SettingsSection.ANIME, SettingsSection.POSTER_WALL -> "番剧与海报"
            SettingsSection.INTERFACE, SettingsSection.OTHER, SettingsSection.ABOUT -> "应用"
            SettingsSection.LIBRARY_MANAGEMENT, SettingsSection.CACHE -> "媒体与存储"
            SettingsSection.GATEWAY, SettingsSection.WEBDAV, SettingsSection.ANI_RSS -> "连接与订阅"
        }
    }
}

private fun LazyListScope.categoryItems(parent: SettingsSection?, onSelect: (SettingsSection) -> Unit) {
    categoryGroups.getValue(parent).forEach { (title, sections) ->
        item(key = "heading-${sections.first().name}") {
            Text(
                title,
                modifier = Modifier.padding(start = 20.dp, top = 12.dp, bottom = 8.dp).semantics { heading() },
                style = MaterialTheme.typography.labelLarge,
                color = MaterialTheme.colorScheme.primary,
            )
        }
        sections.forEachIndexed { index, section ->
            item(key = section.name) {
                CategoryRow(section, first = index == 0, last = index == sections.lastIndex) { onSelect(section) }
            }
        }
    }
}

@Composable
private fun CategoryRow(cat: SettingsSection, first: Boolean, last: Boolean, onClick: () -> Unit) {
    val colors = MaterialTheme.colorScheme
    val top = if (first) 16.dp else 0.dp
    val bottom = if (last) 16.dp else 0.dp
    Column(
        Modifier.fillMaxWidth()
            .padding(start = 16.dp, end = 16.dp, bottom = if (last) 8.dp else 0.dp)
            .clip(RoundedCornerShape(topStart = top, topEnd = top, bottomStart = bottom, bottomEnd = bottom))
            .background(colors.surfaceContainerLow),
    ) {
        Row(
            modifier = Modifier.fillMaxWidth()
                .clickable(role = Role.Button, onClick = onClick)
                .padding(horizontal = 14.dp, vertical = 12.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(12.dp),
        ) {
            Box(
                Modifier.size(36.dp).background(colors.primaryContainer, RoundedCornerShape(12.dp)),
                contentAlignment = Alignment.Center,
            ) {
                Icon(cat.icon, contentDescription = null, modifier = Modifier.size(20.dp), tint = colors.onPrimaryContainer)
            }
            Column(modifier = Modifier.weight(1f)) {
                Text(cat.title, style = MaterialTheme.typography.titleMedium, color = colors.onSurface)
                Text(cat.summary, style = MaterialTheme.typography.bodySmall, color = colors.onSurfaceVariant)
            }
            Icon(
                Icons.AutoMirrored.Rounded.KeyboardArrowRight,
                contentDescription = null,
                modifier = Modifier.size(20.dp),
                tint = colors.onSurfaceVariant,
            )
        }
        if (!last) {
            HorizontalDivider(
                modifier = Modifier.padding(start = 62.dp, end = 14.dp),
                color = colors.outlineVariant.copy(alpha = 0.45f),
            )
        }
    }
}

// === 各分类的设置项 ===

private fun LazyListScope.playbackItems(
    state: SettingsState,
    scope: CoroutineScope,
    repository: SettingsRepository,
) {
    // 解码(平台相关: Android MediaCodec / 桌面 vaapi/nvdec/d3d11va, 见 PlaybackSectionSlots actual)
    item { DecodingSection(state, scope, repository) }

    // 音频后端(平台相关: Android audiotrack/opensles / 桌面 pipewire/pulse/alsa/wasapi)
    item { AudioOutputSection(state, scope, repository) }

    item { AnimePortraitPlaybackSection(state, scope, repository) }

    // 默认音轨匹配(自动选轨, 支持正则)
    item {
        SubsectionTitle("默认音轨匹配(自动选轨, 支持正则)")
        Text(
            "按正则匹配轨道标题/语言; 留空则不自动选。例: ja-Jpan-JP|Japanese|日语",
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            modifier = Modifier.padding(horizontal = 16.dp),
        )
        val audioPattern = rememberDebouncedSettingText(
            stored = state.defaultAudioTrackPattern,
            repository = repository,
            apply = { s, value -> s.copy(defaultAudioTrackPattern = value) },
        )
        OutlinedTextField(
            value = audioPattern.text,
            onValueChange = { audioPattern.text = it },
            modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 8.dp),
            singleLine = true,
            label = { Text("音轨关键词 / 正则") },
        )
    }

    // 长按倍速(播放时长按屏幕临时加速, 松手恢复原速)--档位滑条, 紧凑好调
    item {
        PresetSlider(
            title = "长按倍速",
            presets = listOf(1.5f, 2.0f, 2.5f, 3.0f, 3.5f, 4.0f),
            current = state.longPressSpeed,
            valueLabel = { "${"%.1f".format(it).trimEnd('0').trimEnd('.')}x" },
            onValueChange = { speed -> scope.launch { repository.update { it.copy(longPressSpeed = speed) } } },
            description = "播放时长按屏幕临时加速, 松手恢复原速",
        )
    }

    // HDR(运行时热切换: target-colorspace-hint/tone-mapping/hdr-compute-peak)
    item {
        SubsectionTitle("HDR")
        val hdrOptions = listOf(
            HdrMode.AUTO to "自动",
            HdrMode.TONE_MAP_SDR to "SDR 映射(可靠)",
            HdrMode.HDR_PASSTHROUGH to "HDR 直通(实验性, 依赖设备支持)",
            HdrMode.OFF to "关闭",
        )
        hdrOptions.forEach { (value, label) ->
            RadioRow(
                label = label,
                selected = state.hdrMode == value,
                onSelect = {
                    scope.launch { repository.update { it.copy(hdrMode = value) } }
                },
            )
        }
    }

    // 缓存大小(内存-only 不写盘)
    item {
        PresetSlider(
            title = "缓存大小",
            presets = listOf(16, 32, 64, 128, 256, 512),
            current = state.cacheSize,
            valueLabel = { "$it MiB" },
            onValueChange = { miB -> scope.launch { repository.update { it.copy(cacheSize = miB) } } },
            description = "内存, 不写入硬盘",
        )
    }

    // 缓存时长(cache-secs, 需重新进播放器生效)
    item {
        PresetSlider(
            title = "缓存时长",
            presets = listOf(10, 20, 30, 60, 120),
            current = state.cacheSecs,
            valueLabel = { "$it 秒" },
            onValueChange = { secs -> scope.launch { repository.update { it.copy(cacheSecs = secs) } } },
            description = "需重进播放器生效",
        )
    }

    // 性能监测 overlay(仅 Android 播放器实现; 桌面隐藏避免出现无效开关)
    if (io.github.weiyongzenqi.unuplayer.core.platform.isAndroidPlatform()) {
        item {
            SwitchRow(
                title = "性能监测 overlay",
                subtitle = "播放器左上角常驻 FPS/帧耗时/帧分布/内存/CPU(排查掉帧用, 不需要时关闭省开销)",
                checked = state.perfMonitorOverlay,
                onCheckedChange = { v -> scope.launch { repository.update { it.copy(perfMonitorOverlay = v) } } },
            )
        }
    }
}

private fun LazyListScope.subtitleItems(
    state: SettingsState,
    scope: CoroutineScope,
    repository: SettingsRepository,
) {
    // 自动加载同目录字幕
    item {
        SwitchRow(
            title = "自动加载同目录字幕",
            subtitle = "无内封字幕时自动加载同目录同名 .ass/.ssa/.srt 文件",
            checked = state.autoLoadSiblingSubtitle,
            onCheckedChange = { v -> scope.launch { repository.update { it.copy(autoLoadSiblingSubtitle = v) } } },
        )
    }
    // 字幕语言偏好(同目录有多语言字幕时, 自动加载按此优先)
    item {
        SubsectionTitle("字幕语言偏好")
        listOf(
            "sc" to "简中优先(ZC/SC/CHS)",
            "tc" to "繁中优先(TC/CHT)",
            "none" to "不限(严格同名, 不识别语言段)",
        ).forEach { (value, label) ->
            RadioRow(
                label = label,
                selected = state.subtitleLanguagePreference == value,
                onSelect = { scope.launch { repository.update { it.copy(subtitleLanguagePreference = value) } } },
            )
        }
    }
    // ASS 样式覆盖模式
    item {
        SubsectionTitle("ASS 样式覆盖")
        val overrideOptions = listOf(
            "force" to "强制覆盖(用下方统一样式)",
            "scale" to "仅缩放(保留 ASS 原样式)",
            "yes" to "覆盖(部分)",
            "no" to "不覆盖(用字幕自带样式)",
        )
        overrideOptions.forEach { (value, label) ->
            RadioRow(
                label = label,
                selected = state.subtitleStyleOverride == value,
                onSelect = {
                    scope.launch { repository.update { it.copy(subtitleStyleOverride = value) } }
                },
            )
        }
    }

    // 字体选择(系统字体 + 已导入字体, 平台 slot 实现)
    item { SubtitleFontsSlot(repository = repository) }

    // 字号缩放(连续, 0.1 步进; 松手才写盘, 见 SliderRow 说明)
    item {
        var scale by remember { mutableFloatStateOf(state.subtitleScale) }
        LaunchedEffect(state.subtitleScale) { scale = state.subtitleScale }
        SliderRow(
            title = "字号缩放",
            valueText = "${"%.1f".format(scale)}x",
            value = scale,
            onValueChange = { scale = it },
            onValueChangeFinished = {
                scope.launch { repository.update { it.copy(subtitleScale = scale) } }
            },
            valueRange = 0.5f..4.0f,
            steps = 34,
            description = "1.0x 为原始大小",
        )
    }

    // 描边粗细(连续, 0.1 步进)
    item {
        var border by remember { mutableFloatStateOf(state.subtitleBorderSize) }
        LaunchedEffect(state.subtitleBorderSize) { border = state.subtitleBorderSize }
        SliderRow(
            title = "描边",
            valueText = "%.1f".format(border),
            value = border,
            onValueChange = { border = it },
            onValueChangeFinished = {
                scope.launch { repository.update { it.copy(subtitleBorderSize = border) } }
            },
            valueRange = 0.0f..6.0f,
            steps = 59,
            description = "0 为无描边, 越大越粗",
        )
    }

    // 粗体
    item {
        SwitchRow(
            title = "粗体",
            subtitle = null,
            checked = state.subtitleBold,
            onCheckedChange = { v ->
                scope.launch { repository.update { it.copy(subtitleBold = v) } }
            },
        )
    }

    // 字幕颜色
    item {
        SubsectionTitle("字幕颜色")
        val colorOptions = listOf(
            "#FFFFFFFF" to "白",
            "#FFFFFF00" to "黄",
            "#FF00CCFF" to "青",
            "#FFFF8800" to "橙",
        )
        Row(
            modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 4.dp),
            horizontalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            colorOptions.forEach { (hex, label) ->
                FilterChip(
                    selected = state.subtitleColor.equals(hex, ignoreCase = true),
                    onClick = {
                        scope.launch { repository.update { it.copy(subtitleColor = hex) } }
                    },
                    label = { Text(label) },
                )
            }
        }
    }

    // 默认字幕匹配(自动选轨, 支持正则)
    item {
        SubsectionTitle("默认字幕匹配(自动选轨, 支持正则)")
        Text(
            "按正则匹配轨道标题/语言; 留空则不自动选。默认优先简体中文",
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            modifier = Modifier.padding(horizontal = 16.dp),
        )
        val subtitlePattern = rememberDebouncedSettingText(
            stored = state.defaultSubtitleTrackPattern,
            repository = repository,
            apply = { s, value -> s.copy(defaultSubtitleTrackPattern = value) },
        )
        OutlinedTextField(
            value = subtitlePattern.text,
            onValueChange = { subtitlePattern.text = it },
            modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 8.dp),
            singleLine = true,
            label = { Text("字幕关键词 / 正则") },
        )
    }
}

private fun LazyListScope.animeItems(
    state: SettingsState,
    scope: CoroutineScope,
    repository: SettingsRepository,
) {
    // 番剧识别开关
    item {
        SwitchRow(
            title = "识别视频为番剧",
            subtitle = "关闭则纯播放器模式, 不发任何番剧相关请求",
            checked = state.recognizeAnime,
            onCheckedChange = { v ->
                scope.launch { repository.update { it.copy(recognizeAnime = v) } }
            },
        )
    }

    // 在线刮削(无锚点/缺元数据番剧补全, 见 .claude/plans/online-scraping-2026-08-06.md)
    item { SubsectionTitle("在线刮削(补全缺元数据番剧)") }
    item {
        Text(
            "自动补全仅适用于锚点库。NFO 库读取媒体源中的文件，可手动补刮或纠正。",
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            modifier = Modifier.padding(horizontal = 16.dp),
        )
    }
    item {
        val current = runCatching { ScrapeTriggerMode.valueOf(state.scrapeTriggerMode) }
            .getOrDefault(ScrapeTriggerMode.LAZY)
        Text(
            "锚点库自动触发",
            style = MaterialTheme.typography.bodyMedium,
            modifier = Modifier.padding(horizontal = 16.dp),
        )
        Row(
            modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 4.dp),
            horizontalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            ScrapeTriggerMode.entries.forEach { mode ->
                FilterChip(
                    selected = current == mode,
                    onClick = { scope.launch { repository.update { it.copy(scrapeTriggerMode = mode.name) } } },
                    label = { Text(mode.label) },
                )
            }
        }
        Text(
            "基础补全季照、剧集等缺项。全面补全还会检查简介和 TMDB 关联。",
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            modifier = Modifier.padding(horizontal = 16.dp),
        )
    }
    item {
        Text(
            "全局并发",
            style = MaterialTheme.typography.bodyMedium,
            modifier = Modifier.padding(horizontal = 16.dp),
        )
        Row(
            modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 4.dp),
            horizontalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            (1..4).forEach { n ->
                FilterChip(
                    selected = state.scrapeConcurrency == n,
                    onClick = { scope.launch { repository.update { it.copy(scrapeConcurrency = n) } } },
                    label = { Text("$n") },
                )
            }
        }
        Text(
            "批量补刮时的请求并发(懒触发单部恒 1); 越高越快但更依赖限流",
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            modifier = Modifier.padding(horizontal = 16.dp),
        )
    }
    item {
        SwitchRow(
            title = "唯一结果自动应用",
            subtitle = "搜索结果唯一且年份相符时直接应用，即使标题与文件夹名不完全相同；关闭后仅精确匹配自动应用，其余弹出候选确认",
            checked = state.scrapeUniqueAutoApply,
            onCheckedChange = { v ->
                scope.launch { repository.update { it.copy(scrapeUniqueAutoApply = v) } }
            },
        )
    }
    item { BangumiSourceSettings(state, scope, repository) }

    // 弹弹play 凭证(弹幕数据源; 用户手动填写, 见 DESIGN.md §12.1.2)
    item { SubsectionTitle("弹弹play 凭证") }
    item {
        // 本地 state 缓存输入避免光标跳动；离页/失焦由 helper 兜底提交。
        val appId = rememberDebouncedSettingText(
            stored = state.dandanplayAppId,
            repository = repository,
            apply = { s, value -> s.copy(dandanplayAppId = value) },
        )
        OutlinedTextField(
            value = appId.text,
            onValueChange = { appId.text = it },
            modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 4.dp),
            singleLine = true,
            label = { Text("AppId") },
        )
    }
    item {
        // AppSecret 只留在当前 Compose 内存，不进入 SavedState/Bundle。
        val appSecret = rememberDebouncedSettingText(
            stored = state.dandanplayAppSecret,
            repository = repository,
            saveable = false,
            apply = { s, value -> s.copy(dandanplayAppSecret = value) },
        )
        OutlinedTextField(
            value = appSecret.text,
            onValueChange = { appSecret.text = it },
            modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 4.dp),
            singleLine = true,
            label = { Text("AppSecret") },
            visualTransformation = PasswordVisualTransformation(),
            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Password),
        )
    }
    // 代理缓存模式(配置内置于 DandanplayProxyConfig, 混淆存储, 不在 UI 展示任何细节)
    item { SubsectionTitle("代理缓存模式") }
    item {
        SwitchRow(
            title = "启用代理模式",
            subtitle = "开启后弹幕请求经代理转发(签名/缓存/限流在服务端); 关闭则用上方 AppId/AppSecret 直连弹弹",
            checked = state.dandanplayUseProxy,
            onCheckedChange = { v ->
                scope.launch { repository.update { it.copy(dandanplayUseProxy = v) } }
            },
        )
    }
    item {
        // 测试连接: 用填写的凭证调 search/episodes?tmdbId=206629(义妹生活),
        // 验证签名 + 网络 + 凭证是否有效。结果直接显示在按钮下。
        var testResult by remember { mutableStateOf<String?>(null) }
        var testing by remember { mutableStateOf(false) }
        Button(
            onClick = {
                if (!state.recognizeAnime) {
                    testResult = RECOGNIZE_ANIME_DISABLED_MESSAGE
                    return@Button
                }
                val proxyReady = state.dandanplayUseProxy   // 端点 + Key 由网关连接配置提供
                val directReady = !state.dandanplayUseProxy && state.dandanplayAppId.isNotBlank() && state.dandanplayAppSecret.isNotBlank()
                if (!proxyReady && !directReady) {
                    testResult = "请先填写 AppId / AppSecret"; return@Button
                }
                if (state.dandanplayUseProxy && !isGatewayRuntimeCurrent(state)) {
                    testResult = "网关设置已修改，请先重启播放器再测试"; return@Button
                }
                testing = true; testResult = null
                scope.launch {
                    testResult = runSuspendCatching {
                        withContext(Dispatchers.IO) {
                            val api = if (state.dandanplayUseProxy) DandanplayProxyConfig.createApi() else DandanplayApi(state.dandanplayAppId, state.dandanplayAppSecret)
                            val r = api.searchEpisodesByTmdb(206629L)
                            val first = r.animes.firstOrNull()
                            "✅ 连接成功: 匹配 ${r.animes.size} 部番剧" +
                                first?.let { "(${it.animeTitle}, ${it.episodes.size}集)" }.orEmpty()
                        }
                    }.getOrElse { "❌ 失败: ${it.message}" }
                    testing = false
                }
            },
            enabled = !testing,
            modifier = Modifier.padding(horizontal = 16.dp, vertical = 4.dp),
        ) {
            Text(if (testing) "测试中..." else "测试连接(义妹生活 tmdbId=206629)")
        }
        testResult?.let {
            Text(
                it,
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.padding(horizontal = 16.dp, vertical = 4.dp),
            )
        }
    }

    // 测试匹配策略: tmdb 快速匹配 + 哈希回落(用已知义妹生活 S01E03 数据, 期望 episodeId=175290003)
    item {
        var matchResult by remember { mutableStateOf<String?>(null) }
        var matching by remember { mutableStateOf(false) }
        Button(
            onClick = {
                if (!state.recognizeAnime) {
                    matchResult = RECOGNIZE_ANIME_DISABLED_MESSAGE
                    return@Button
                }
                val proxyReady = state.dandanplayUseProxy   // 端点 + Key 由网关连接配置提供
                val directReady = !state.dandanplayUseProxy && state.dandanplayAppId.isNotBlank() && state.dandanplayAppSecret.isNotBlank()
                if (!proxyReady && !directReady) {
                    matchResult = "请先填写 AppId / AppSecret"; return@Button
                }
                if (state.dandanplayUseProxy && !isGatewayRuntimeCurrent(state)) {
                    matchResult = "网关设置已修改，请先重启播放器再测试"; return@Button
                }
                matching = true; matchResult = null
                scope.launch {
                    matchResult = runSuspendCatching {
                        withContext(Dispatchers.IO) {
                            val api = if (state.dandanplayUseProxy) DandanplayProxyConfig.createApi() else DandanplayApi(state.dandanplayAppId, state.dandanplayAppSecret)
                            val matcher = DanmakuMatcher(api)
                            val fileName = "[LoliHouse] 义妹生活 S01E03-反射与修正.mkv"
                            // 1. tmdb 快速匹配(url 含 tmdbid=206629)
                            val tmdbRes = matcher.match(
                                fileName = fileName,
                                urlOrPath = "https://example.com/tmdbid=206629/义妹生活.mkv",
                                config = DanmakuMatchConfig(
                                    "tmdb(id)?[=-](\\d+)",
                                    listOf(DanmakuMatchMethod.TMDB_DATABASE, DanmakuMatchMethod.TMDB_PATH),
                                ),
                            )
                            // 2. 哈希匹配(url 不含 tmdbId -> tmdb 失败 -> 哈希回落, 硬编码已知 hash)
                            val hashRes = matcher.match(
                                fileName = fileName,
                                urlOrPath = "https://example.com/义妹生活.mkv",
                                config = DanmakuMatchConfig(
                                    "tmdb(id)?[=-](\\d+)",
                                    listOf(
                                        DanmakuMatchMethod.TMDB_DATABASE,
                                        DanmakuMatchMethod.TMDB_PATH,
                                        DanmakuMatchMethod.HASH,
                                    ),
                                ),
                                hashProvider = { 754553960L to "e78917bc796a7d792b8f3dd3d8830a01" },
                            )
                            val tmdbStr = tmdbRes?.let { "tmdb: ${it.episodeId} (${it.animeTitle} ${it.episodeTitle})" } ?: "tmdb: 未匹配"
                            val hashStr = hashRes?.let { "哈希: ${it.episodeId} (${it.animeTitle} ${it.episodeTitle})" } ?: "哈希: 未匹配"
                            "$tmdbStr\n$hashStr"
                        }
                    }.getOrElse { "❌ 失败: ${it.message}" }
                    matching = false
                }
            },
            enabled = !matching,
            modifier = Modifier.padding(horizontal = 16.dp, vertical = 4.dp),
        ) {
            Text(if (matching) "测试中..." else "测试匹配(tmdb+哈希, 期望 175290003)")
        }
        matchResult?.let {
            Text(
                it,
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.padding(horizontal = 16.dp, vertical = 4.dp),
            )
        }
    }

    // 弹幕渲染设置
    item { SubsectionTitle("弹幕显示") }
    item {
        SwitchRow(
            title = "显示弹幕",
            subtitle = "播放时叠加弹幕(需番剧识别开 + 凭证)",
            checked = state.danmakuEnabled,
            onCheckedChange = { v -> scope.launch { repository.update { it.copy(danmakuEnabled = v) } } },
        )
    }
    item {
        SwitchRow(
            title = "未匹配自动弹出手动匹配",
            subtitle = "关闭后匹配失败不自动弹窗, 需手动点'手动匹配弹幕'",
            checked = state.danmakuAutoManualMatch,
            onCheckedChange = { v -> scope.launch { repository.update { it.copy(danmakuAutoManualMatch = v) } } },
        )
    }
    item {
        var localOpacity by remember { mutableStateOf(state.danmakuOpacity) }
        SliderRow(
            title = "不透明度",
            valueText = "%.0f%%".format(localOpacity * 100),
            value = localOpacity,
            onValueChange = { localOpacity = it },
            onValueChangeFinished = { scope.launch { repository.update { it.copy(danmakuOpacity = localOpacity) } } },
            valueRange = 0.2f..1f,
        )
    }
    item {
        var localSize by remember { mutableStateOf(state.danmakuFontSize) }
        SliderRow(
            title = "字号",
            valueText = if (localSize <= 0) "默认" else "%.0f".format(localSize),
            value = if (localSize <= 0) 0f else localSize,
            onValueChange = { localSize = it },
            onValueChangeFinished = { scope.launch { repository.update { it.copy(danmakuFontSize = localSize) } } },
            valueRange = 0f..48f,
            description = "0 = 默认字号",
        )
    }
    item {
        var localSpeed by remember { mutableStateOf(state.danmakuSpeedMultiplier) }
        SliderRow(
            title = "滚动速度",
            valueText = "%.1fx".format(localSpeed),
            value = localSpeed,
            onValueChange = { localSpeed = it },
            onValueChangeFinished = { scope.launch { repository.update { it.copy(danmakuSpeedMultiplier = localSpeed) } } },
            valueRange = 0.5f..2f,
        )
    }
    item {
        var localArea by remember { mutableStateOf(state.danmakuDisplayArea) }
        SliderRow(
            title = "显示区域",
            valueText = "%.0f%%".format(localArea * 100),
            value = localArea,
            onValueChange = { localArea = it },
            onValueChangeFinished = { scope.launch { repository.update { it.copy(danmakuDisplayArea = localArea) } } },
            valueRange = 0.3f..1f,
        )
    }
    item {
        var localMax by remember { mutableStateOf(state.danmakuMaxOnScreen.toFloat()) }
        SliderRow(
            title = "同屏上限",
            valueText = if (localMax <= 0f) "自动（最多 5000）" else localMax.toInt().toString(),
            value = localMax,
            onValueChange = { localMax = it },
            onValueChangeFinished = { scope.launch { repository.update { it.copy(danmakuMaxOnScreen = localMax.toInt()) } } },
            valueRange = 0f..300f,
            description = "0 = 自动上限 5000（防高密度卡顿/遮挡）",
        )
    }
    item {
        var localStroke by remember { mutableStateOf(state.danmakuStrokeWidth) }
        SliderRow(
            title = "描边粗细",
            valueText = if (localStroke <= 0f) "无描边" else "%.1fpx".format(localStroke),
            value = localStroke,
            onValueChange = { localStroke = it },
            onValueChangeFinished = { scope.launch { repository.update { it.copy(danmakuStrokeWidth = localStroke) } } },
            valueRange = 0f..6f,
            steps = 11,
            description = "0 = 无描边",
        )
    }
    item {
        var localOffset by remember { mutableStateOf(state.danmakuTimeOffsetSec.toFloat()) }
        SliderRow(
            title = "时间偏移",
            valueText = when {
                localOffset > 0f -> "推迟 %.1f秒".format(localOffset)
                localOffset < 0f -> "提前 %.1f秒".format(-localOffset)
                else -> "同步"
            },
            value = localOffset,
            onValueChange = { localOffset = it },
            onValueChangeFinished = { scope.launch { repository.update { it.copy(danmakuTimeOffsetSec = localOffset.toDouble()) } } },
            valueRange = -5f..5f,
            steps = 19,
            description = "正=推迟(弹幕比画面晚出现), 负=提前",
        )
    }
    // 弹幕匹配方式(2026-08-14): 顺序/启用禁用可自定义, 本部专属设置同款列表。
    item { SubsectionTitle("弹幕匹配方式") }
    item {
        Text(
            "按从上到下的顺序尝试，命中即用；关闭开关跳过该方式，已禁用排在下方",
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            modifier = Modifier.padding(horizontal = 16.dp),
        )
    }
    item {
        val order = parseDanmakuMatchOrder(state.danmakuMatchPriority)
        DanmakuMatchOrderList(
            current = order,
            onChange = { newOrder ->
                scope.launch {
                    repository.update { it.copy(danmakuMatchPriority = newOrder.map { m -> m.name }) }
                }
            },
            modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp),
        )
        if (DanmakuMatchMethod.TMDB_PATH in order) {
            // D-V04: 用户输入的正则必须通过校验(长度 ≤64 且可编译)才落库, 失败内联提示(设置页家族风格)。
            val tmdbPattern = rememberDebouncedSettingText(
                stored = state.tmdbIdMatchPattern,
                repository = repository,
                validate = { DanmakuMatcher.isValidIdMatchPattern(it) },
                invalidMessage = "正则无效或超过 64 字符, 未保存",
                apply = { s, value -> s.copy(tmdbIdMatchPattern = value) },
            )
            OutlinedTextField(
                value = tmdbPattern.text,
                onValueChange = { tmdbPattern.text = it },
                modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 4.dp),
                singleLine = true,
                isError = tmdbPattern.error != null,
                label = { Text("tmdbId 匹配正则") },
            )
            tmdbPattern.error?.let { message ->
                Text(
                    message,
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.error,
                    modifier = Modifier.padding(horizontal = 16.dp),
                )
            }
        }
    }
    item {
        SubsectionTitle("弹幕渲染内核")
        danmakuEnginePresentations.forEach { option ->
            RadioRow(
                label = option.label,
                selected = state.danmakuEngine == option.type.name,
                onSelect = {
                    scope.launch { repository.update { it.copy(danmakuEngine = option.type.name) } }
                },
            )
        }
        Text(
            danmakuEngineDetailsText,
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            modifier = Modifier.padding(vertical = 4.dp),
        )
    }
    item {
        SwitchRow(
            title = "匹配方式气泡提醒",
            subtitle = "每次匹配到弹幕弹 2s 提示匹配方式(tmdb快速/哈希/文件名搜索)",
            checked = state.danmakuShowMatchToast,
            onCheckedChange = { v -> scope.launch { repository.update { it.copy(danmakuShowMatchToast = v) } } },
        )
    }
}

@Composable
private fun BangumiSourceSettings(
    state: SettingsState,
    scope: CoroutineScope,
    repository: SettingsRepository,
) {
    var pendingPreset by remember { mutableStateOf<BangumiSourcePreset?>(null) }
    var showDisclaimer by remember { mutableStateOf(false) }
    var editingCustom by remember { mutableStateOf(state.bangumiDataSource.preset == BangumiSourcePreset.CUSTOM) }
    var localSite by rememberSaveable {
        mutableStateOf(recoverBangumiCustomSiteBaseUrl(state.bangumiDataSource.customSiteBaseUrl))
    }
    var localApi by rememberSaveable { mutableStateOf(state.bangumiDataSource.customApiBaseUrl) }
    var localNext by rememberSaveable { mutableStateOf(state.bangumiDataSource.customNextApiBaseUrl) }
    var localImage by rememberSaveable { mutableStateOf(state.bangumiDataSource.customImageBaseUrl) }
    var validationMessage by remember { mutableStateOf<String?>(null) }
    var testMessage by remember { mutableStateOf<String?>(null) }
    var testing by remember { mutableStateOf(false) }

    fun selectPreset(preset: BangumiSourcePreset) {
        if (preset == BangumiSourcePreset.CUSTOM) {
            val customError = validateBangumiCustomEndpoints(localSite, localApi, localNext, localImage)
            if (customError != null) {
                editingCustom = true
                validationMessage = customError
                testMessage = null
                return
            }
        } else {
            editingCustom = false
        }
        val endpoints = resolveBangumiEndpoints(
            preset = preset,
            customSiteBaseUrl = localSite,
            customApiBaseUrl = localApi,
            customNextApiBaseUrl = localNext,
            customImageBaseUrl = localImage,
        )
        if (preset == BangumiSourcePreset.OFFICIAL || preset == BangumiSourcePreset.GATEWAY ||
            state.bangumiDataSource.thirdPartyDisclaimerAcceptedFor == endpoints.identity
        ) {
            scope.launch {
                repository.update {
                    val selectedSource = it.bangumiDataSource.copy(preset = preset)
                    it.copy(
                        bangumiDataSource = if (preset == BangumiSourcePreset.CUSTOM) {
                            selectedSource.copy(
                                customSiteBaseUrl = endpoints.siteBaseUrl,
                                customApiBaseUrl = endpoints.apiBaseUrl,
                                customNextApiBaseUrl = endpoints.nextApiBaseUrl,
                                customImageBaseUrl = endpoints.imageBaseUrl,
                            )
                        } else {
                            selectedSource
                        },
                    )
                }
            }
        } else {
            pendingPreset = preset
            showDisclaimer = true
        }
    }

    Column(Modifier.fillMaxWidth()) {
        SubsectionTitle("Bangumi 数据源")
        Text(
            "自建网关为默认选择；第三方源不会自动启用或静默回退。",
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            modifier = Modifier.padding(horizontal = 16.dp, vertical = 4.dp),
        )
        Row(
            modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 4.dp),
            horizontalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            FilterChip(
                selected = state.bangumiDataSource.preset == BangumiSourcePreset.GATEWAY,
                onClick = { selectPreset(BangumiSourcePreset.GATEWAY) },
                label = { Text("UnU Gateway") },
            )
            FilterChip(
                selected = state.bangumiDataSource.preset == BangumiSourcePreset.OFFICIAL,
                onClick = { selectPreset(BangumiSourcePreset.OFFICIAL) },
                label = { Text("官方") },
            )
            FilterChip(
                selected = state.bangumiDataSource.preset == BangumiSourcePreset.CUSTOM,
                onClick = { selectPreset(BangumiSourcePreset.CUSTOM) },
                label = { Text("自定义") },
            )
        }
        Text(
            when (state.bangumiDataSource.preset) {
                BangumiSourcePreset.GATEWAY -> "当前使用 UnU Gateway转发bangumi：Bangumi 请求与图片均经自建网关中转。"
                BangumiSourcePreset.OFFICIAL -> "当前使用 Bangumi 官方 v0 API、Next API 与图片服务。"
                BangumiSourcePreset.CUSTOM -> "当前使用用户配置的独立 v0 API、Next API 与图片地址。"
            } + " 时间表聚合、TMDB、弹弹代理与映射不属于 Bangumi 源预设范围，始终走当前网关（若已设置自定义网关地址则走自定义网关）。",
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            modifier = Modifier.padding(horizontal = 16.dp, vertical = 4.dp),
        )

        if (state.bangumiDataSource.preset == BangumiSourcePreset.CUSTOM || editingCustom) {
            // 站点地址仅用于兼容 identity/来源标识，无实际抓取或外链消费，故不提供可编辑入口。
            BangumiEndpointField("v0 API 地址", localApi) { localApi = it }
            BangumiEndpointField("Next API 地址（含 /p1）", localNext) { localNext = it }
            BangumiEndpointField("图片地址", localImage) { localImage = it }
            Button(
                onClick = {
                    validationMessage = validateBangumiCustomEndpoints(localSite, localApi, localNext, localImage)
                    if (validationMessage == null) {
                        val endpoints = resolveBangumiEndpoints(
                            preset = BangumiSourcePreset.CUSTOM,
                            customSiteBaseUrl = localSite,
                            customApiBaseUrl = localApi,
                            customNextApiBaseUrl = localNext,
                            customImageBaseUrl = localImage,
                        )
                        val requiresReconfirmation = state.bangumiDataSource.preset == BangumiSourcePreset.CUSTOM &&
                            state.bangumiDataSource.thirdPartyDisclaimerAcceptedFor != endpoints.identity
                        scope.launch {
                            repository.update {
                                it.copy(
                                    bangumiDataSource = it.bangumiDataSource.copy(
                                        customSiteBaseUrl = endpoints.siteBaseUrl,
                                        customApiBaseUrl = endpoints.apiBaseUrl,
                                        customNextApiBaseUrl = endpoints.nextApiBaseUrl,
                                        customImageBaseUrl = endpoints.imageBaseUrl,
                                    ),
                                )
                            }
                            validationMessage = if (requiresReconfirmation) {
                                "自定义源已保存；端点已变化，已切回网关预设，请重新选择自定义并确认风险"
                            } else {
                                "自定义源已保存"
                            }
                        }
                    }
                },
                modifier = Modifier.padding(horizontal = 16.dp, vertical = 4.dp),
            ) { Text("保存自定义源") }
            validationMessage?.let {
                Text(
                    it,
                    style = MaterialTheme.typography.bodySmall,
                    color = if (it.startsWith("自定义源已保存")) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.error,
                    modifier = Modifier.padding(horizontal = 16.dp, vertical = 4.dp),
                )
            }
        }

        Button(
            onClick = {
                if (!state.recognizeAnime) {
                    testMessage = RECOGNIZE_ANIME_DISABLED_MESSAGE
                    return@Button
                }
                val presetForTest = if (editingCustom) BangumiSourcePreset.CUSTOM else state.bangumiDataSource.preset
                if (presetForTest == BangumiSourcePreset.GATEWAY && !isGatewayRuntimeCurrent(state)) {
                    testMessage = "网关设置已修改，请先重启播放器再测试"
                    return@Button
                }
                testing = true
                testMessage = null
                scope.launch {
                    testMessage = runSuspendCatching {
                        val endpoints = resolveBangumiEndpoints(
                            preset = if (editingCustom) BangumiSourcePreset.CUSTOM else state.bangumiDataSource.preset,
                            customSiteBaseUrl = localSite,
                            customApiBaseUrl = localApi,
                            customNextApiBaseUrl = localNext,
                            customImageBaseUrl = localImage,
                        )
                        check(
                            endpoints.preset == BangumiSourcePreset.OFFICIAL ||
                                endpoints.preset == BangumiSourcePreset.GATEWAY ||
                                state.bangumiDataSource.thirdPartyDisclaimerAcceptedFor == endpoints.identity,
                        ) { "请先选择该第三方源并确认风险" }
                        withContext(Dispatchers.IO) {
                            val api = BangumiCommentApi(
                                officialBaseUrl = endpoints.apiBaseUrl,
                                nextBaseUrl = endpoints.nextApiBaseUrl,
                                gateway = endpoints.gatewayEndpointOrNull(),
                            )
                            val episodes = api.getEpisodes(623854L, 1, 0)
                            val season = api.getSeasonComments(623854L, 1, 0)
                            val episode = api.getEpisodeComments(1670640L)
                            check(episodes.data.isNotEmpty()) { "v0 API 未返回集数" }
                            "连接成功：v0 集索引 ${episodes.total}，季评论 ${season.total}，样例集评论 ${episode.size}"
                        }
                    }.getOrElse { error -> "连接失败：${error.message?.take(120) ?: error::class.simpleName}" }
                    testing = false
                }
            },
            enabled = !testing,
            modifier = Modifier.padding(horizontal = 16.dp, vertical = 4.dp),
        ) { Text(if (testing) "测试中..." else "测试 Bangumi 数据源") }
        testMessage?.let {
            Text(
                it,
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.padding(horizontal = 16.dp, vertical = 4.dp),
            )
        }

        Text(
            "自建完整镜像可参考 Mirrox：https://github.com/mirrox-dev/mirrox。" +
                " anibt.net 与 https://github.com/Yuri-NagaSaki/bangumi-proxy 仅覆盖 v0 API/图片，不支持当前评论所需的 Next API。",
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            modifier = Modifier.padding(horizontal = 16.dp, vertical = 8.dp),
        )
        if (state.bangumiDataSource.preset != BangumiSourcePreset.OFFICIAL || editingCustom) {
            Text(
                THIRD_PARTY_BANGUMI_DISCLAIMER,
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.error,
                modifier = Modifier.padding(horizontal = 16.dp, vertical = 8.dp),
            )
        }
    }

    if (showDisclaimer) {
        AlertDialog(
            onDismissRequest = { showDisclaimer = false; pendingPreset = null },
            title = { Text("第三方 Bangumi 数据源风险") },
            text = { Text(THIRD_PARTY_BANGUMI_DISCLAIMER) },
            confirmButton = {
                TextButton(onClick = {
                    val selected = pendingPreset
                    showDisclaimer = false
                    pendingPreset = null
                    if (selected != null) {
                        val endpoints = if (selected == BangumiSourcePreset.CUSTOM) {
                            val customError = validateBangumiCustomEndpoints(localSite, localApi, localNext, localImage)
                            if (customError != null) {
                                editingCustom = true
                                validationMessage = customError
                                return@TextButton
                            }
                            resolveBangumiEndpoints(
                                preset = selected,
                                customSiteBaseUrl = localSite,
                                customApiBaseUrl = localApi,
                                customNextApiBaseUrl = localNext,
                                customImageBaseUrl = localImage,
                            )
                        } else {
                            resolveBangumiEndpoints(
                                preset = selected,
                                customSiteBaseUrl = localSite,
                                customApiBaseUrl = localApi,
                                customNextApiBaseUrl = localNext,
                                customImageBaseUrl = localImage,
                            )
                        }
                        editingCustom = selected == BangumiSourcePreset.CUSTOM
                        scope.launch {
                            repository.update {
                                val selectedSource = it.bangumiDataSource.copy(
                                    preset = selected,
                                    thirdPartyDisclaimerAcceptedFor = endpoints.identity,
                                )
                                it.copy(
                                    bangumiDataSource = if (selected == BangumiSourcePreset.CUSTOM) {
                                        selectedSource.copy(
                                            customSiteBaseUrl = endpoints.siteBaseUrl,
                                            customApiBaseUrl = endpoints.apiBaseUrl,
                                            customNextApiBaseUrl = endpoints.nextApiBaseUrl,
                                            customImageBaseUrl = endpoints.imageBaseUrl,
                                        )
                                    } else {
                                        selectedSource
                                    },
                                )
                            }
                        }
                    }
                }) { Text("理解风险并使用") }
            },
            dismissButton = {
                TextButton(onClick = { showDisclaimer = false; pendingPreset = null }) { Text("取消") }
            },
        )
    }
}

@Composable
private fun BangumiEndpointField(label: String, value: String, onValueChange: (String) -> Unit) {
    OutlinedTextField(
        value = value,
        onValueChange = onValueChange,
        modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 4.dp),
        singleLine = true,
        label = { Text(label) },
    )
}

private const val THIRD_PARTY_BANGUMI_DISCLAIMER =
    "第三方镜像并非 Bangumi 官方服务。本应用不保证其内容真实性、完整性、可用性、维护状态或安全性。" +
        "镜像运营者可看到你的 IP、客户端信息及访问的条目和章节，也可能记录或修改响应。" +
        "请勿向第三方源发送 Bangumi 密码、Cookie 或 Access Token；第三方源可能随时失效、限流或更换域名。"

private fun LazyListScope.interfaceItems(
    state: SettingsState,
    scope: CoroutineScope,
    repository: SettingsRepository,
    scheduleAvailable: Boolean,
) {
    item { DesktopInterfaceSettingsSlot(state, scope, repository) }

    item {
        SubsectionTitle("启动首页")
        val options = buildList {
            add(StartupHome.MEDIA_SOURCE to "影视源")
            if (scheduleAvailable) add(StartupHome.SCHEDULE to "时间表")
            add(StartupHome.ANIME to "番剧")
            add(StartupHome.RECENT to "最近播放")
        }
        options.forEach { (value, label) ->
            RadioRow(
                label = label,
                selected = state.startupHome == value,
                onSelect = {
                    scope.launch { repository.update { it.copy(startupHome = value) } }
                },
            )
        }
        Text(
            text = "下次启动生效",
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            modifier = Modifier.padding(horizontal = 16.dp, vertical = 4.dp),
        )
    }

    item {
        SubsectionTitle("时间表")
        if (scheduleAvailable) {
            SwitchRow(
                title = "隐藏剧场版电影",
                subtitle = "历史季度浏览时隐藏 Bangumi 收录的剧场版(默认显示全部动画)",
                checked = state.scheduleHideTheatrical,
                onCheckedChange = { v -> scope.launch { repository.update { it.copy(scheduleHideTheatrical = v) } } },
            )
        } else {
            Text(
                "时间表仅 Android 端提供",
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.padding(horizontal = 16.dp, vertical = 4.dp),
            )
        }
    }

    if (io.github.weiyongzenqi.unuplayer.core.platform.isAndroidPlatform()) {
        item {
            SwitchRow(
                title = "预测性返回动画",
                subtitle = "返回时播放器跟手缩放平移(Android 14+)",
                checked = state.predictiveBack,
                onCheckedChange = { v ->
                    scope.launch { repository.update { it.copy(predictiveBack = v) } }
                },
            )
        }

        item {
            SwitchRow(
                title = "动态取色",
                subtitle = "Android 12+ 跟随系统壁纸配色",
                checked = state.dynamicColor,
                onCheckedChange = { v ->
                    scope.launch { repository.update { it.copy(dynamicColor = v) } }
                },
            )
        }
    }
    item {
        SwitchRow(
            title = "深色主题",
            subtitle = null,
            checked = state.darkTheme,
            onCheckedChange = { v ->
                scope.launch { repository.update { it.copy(darkTheme = v) } }
            },
        )
    }
}

private fun LazyListScope.securityItems(
    state: SettingsState,
    scope: CoroutineScope,
    repository: SettingsRepository,
) {
    // TLS 降级开关(init-only, 需重进播放器生效)
    item {
        SwitchRow(
            title = "允许 TLS 降级",
            subtitle = "默认关闭。证书验证失败时, 默认宁可播放失败也不关闭证书验证。" +
                "打开后: HTTPS 连接不再验证服务端证书身份, 中间人可窃听/篡改流量" +
                "(WebDAV 账号密码、视频内容)。仅用于自签证书等无法正常播放的特殊服务器," +
                "且需自行承担风险。改后需重新进入播放器生效。",
            checked = state.allowTlsInsecure,
            onCheckedChange = { v ->
                scope.launch { repository.update { it.copy(allowTlsInsecure = v) } }
            },
        )
    }
}

@Composable
internal fun SubsectionTitle(text: String) {
    Text(
        text = text,
        style = MaterialTheme.typography.labelMedium,
        modifier = Modifier
            .fillMaxWidth()
            .padding(start = 16.dp, top = 8.dp, bottom = 4.dp),
    )
}

@Composable
internal fun RadioRow(label: String, selected: Boolean, onSelect: () -> Unit) {
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .padding(horizontal = 16.dp, vertical = 4.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        RadioButton(selected = selected, onClick = onSelect)
        Text(label, modifier = Modifier.padding(start = 8.dp))
    }
}

/**
 * 设置滑条统一版式: 标题左 + 当前值右(主题色)一行, 可选说明小字, 下面 Slider。
 * 连续值(字号/描边)与离散预设(长按倍速/缓存)共用此版式, 外观一致。
 *
 * 本地态拖动, 松手(onValueChangeFinished)才持久化: 避免 onValueChange 每 tick 都写
 * DataStore(IO 风暴+耗电)。
 */
@Composable
internal fun SliderRow(
    title: String,
    valueText: String,
    value: Float,
    onValueChange: (Float) -> Unit,
    onValueChangeFinished: () -> Unit,
    valueRange: ClosedFloatingPointRange<Float>,
    steps: Int = 0,
    description: String? = null,
) {
    Column(modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 6.dp)) {
        Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween) {
            Text(title, style = MaterialTheme.typography.titleSmall)
            Text(valueText, style = MaterialTheme.typography.titleSmall, color = MaterialTheme.colorScheme.primary)
        }
        if (description != null) {
            Text(
                description,
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
        }
        Slider(
            value = value,
            onValueChange = onValueChange,
            onValueChangeFinished = onValueChangeFinished,
            valueRange = valueRange,
            steps = steps,
        )
    }
}

/**
 * 预设档位滑条: 把一组离散预设值排成可拖动滑条(档位吸附), 比单选列表省竖向空间,
 * 也比无级滑条好调(只能落在预设值上)。预设非等距(如 16/32/64/128/256/512)也能用--
 * 滑条位置=预设下标, 显示/持久化时映射回预设值。布局复用 [SliderRow]。
 */
@Composable
internal fun <T> PresetSlider(
    title: String,
    presets: List<T>,
    current: T,
    valueLabel: (T) -> String,
    onValueChange: (T) -> Unit,
    description: String? = null,
) {
    val lastIndex = presets.lastIndex
    var idx by remember { mutableFloatStateOf(presets.indexOf(current).coerceIn(0, lastIndex).toFloat()) }
    LaunchedEffect(current) { idx = presets.indexOf(current).coerceIn(0, lastIndex).toFloat() }
    SliderRow(
        title = title,
        valueText = valueLabel(presets[idx.toInt().coerceIn(0, lastIndex)]),
        value = idx,
        onValueChange = { idx = it },
        onValueChangeFinished = { onValueChange(presets[idx.toInt().coerceIn(0, lastIndex)]) },
        valueRange = 0f..lastIndex.toFloat(),
        steps = (presets.size - 2).coerceAtLeast(0),
        description = description,
    )
}

private fun LazyListScope.webdavItems(
    state: SettingsState,
    scope: CoroutineScope,
    repository: SettingsRepository,
    connections: List<WebDavConnection>,
) {
    // 默认连接
    item {
        SubsectionTitle("默认连接")
        Text(
            "打开浏览器时自动选中的连接",
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            modifier = Modifier.padding(horizontal = 16.dp),
        )
        RadioRow(
            label = "不自动选中",
            selected = state.webdavDefaultConnectionId == null,
            onSelect = { scope.launch { repository.update { it.copy(webdavDefaultConnectionId = null) } } },
        )
        connections.forEach { conn ->
            RadioRow(
                label = conn.name,
                selected = state.webdavDefaultConnectionId == conn.id,
                onSelect = { scope.launch { repository.update { it.copy(webdavDefaultConnectionId = conn.id) } } },
            )
        }
    }

    // 默认目录
    item {
        SubsectionTitle("默认目录")
        // 本地 state 持有并防抖写回；外部重置时 sync，离页时 helper 兜底提交。
        val dirState = rememberDebouncedSettingText(
            stored = state.webdavDefaultDirectory,
            repository = repository,
            apply = { s, value -> s.copy(webdavDefaultDirectory = value) },
        )
        OutlinedTextField(
            value = dirState.text,
            onValueChange = { dirState.text = it },
            modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 4.dp),
            singleLine = true,
            label = { Text("例如: /视频/动画") },
            trailingIcon = {
                IconButton(onClick = {
                    dirState.text = "/"
                }) {
                    Icon(Icons.Rounded.Refresh, contentDescription = "重置")
                }
            },
        )
    }

    // 排序预设
    item {
        SubsectionTitle("文件排序")
        WebDavSortPreset.entries.forEach { p ->
            RadioRow(
                label = "${p.displayName}（${p.description}）",
                selected = state.webdavSortPreset == p,
                onSelect = { scope.launch { repository.update { it.copy(webdavSortPreset = p) } } },
            )
        }
    }

    // 显示面包屑
    item {
        SwitchRow(
            title = "显示路径导航",
            subtitle = "顶部显示可点击的路径面包屑",
            checked = state.webdavShowBreadcrumb,
            onCheckedChange = { v -> scope.launch { repository.update { it.copy(webdavShowBreadcrumb = v) } } },
        )
    }

    // 自动进入 Season 文件夹
    item {
        SwitchRow(
            title = "自动进入 Season 文件夹",
            subtitle = "打开默认目录时自动进入匹配的子文件夹",
            checked = state.webdavAutoEnterSeasonFolder,
            onCheckedChange = { v -> scope.launch { repository.update { it.copy(webdavAutoEnterSeasonFolder = v) } } },
        )
    }
    if (state.webdavAutoEnterSeasonFolder) {
        item {
            val patternState = rememberDebouncedSettingText(
                stored = state.webdavSeasonFolderPattern,
                repository = repository,
                apply = { s, value -> s.copy(webdavSeasonFolderPattern = value) },
            )
            OutlinedTextField(
                value = patternState.text,
                onValueChange = { patternState.text = it },
                modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 4.dp),
                singleLine = true,
                label = { Text("匹配模式（支持 * 和 ?）") },
            )
            Row(
                modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 4.dp),
                horizontalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                listOf("Season*", "Season ??", "S*", "Disc*").forEach { preset ->
                    FilterChip(
                        selected = false,
                        onClick = {
                            patternState.text = preset
                        },
                        label = { Text(preset) },
                    )
                }
            }
        }
    }

    // 文件搜索
    item {
        SubsectionTitle("文件搜索")
        SwitchRow(
            title = "文件搜索",
            subtitle = "在浏览器显示搜索按钮",
            checked = state.webdavEnableSearch,
            onCheckedChange = { v -> scope.launch { repository.update { it.copy(webdavEnableSearch = v) } } },
        )
    }
    if (state.webdavEnableSearch) {
        item {
            SubsectionTitle("搜索范围")
            WebDavSearchScope.entries.forEach { s ->
                RadioRow(
                    label = "${s.displayName}（${s.description}）",
                    selected = state.webdavSearchScope == s,
                    onSelect = { scope.launch { repository.update { it.copy(webdavSearchScope = s) } } },
                )
            }
        }
        item {
            var depth by remember { mutableStateOf(state.webdavSearchDepthLimit.toFloat()) }
            LaunchedEffect(state.webdavSearchDepthLimit) { depth = state.webdavSearchDepthLimit.toFloat() }
            SliderRow(
                title = "层级限制",
                valueText = "${state.webdavSearchDepthLimit} 层",
                value = depth,
                onValueChange = { depth = it },
                onValueChangeFinished = { scope.launch { repository.update { it.copy(webdavSearchDepthLimit = depth.toInt()) } } },
                valueRange = 1f..10f,
                steps = 8,
                description = "向下遍历子目录的层数",
            )
        }
        item {
            SubsectionTitle("搜索目标（可多选）")
            Row(
                modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 4.dp),
                horizontalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                WebDavSearchTarget.entries.forEach { t ->
                    FilterChip(
                        selected = t in state.webdavSearchTargets,
                        onClick = {
                            val newTargets = if (t in state.webdavSearchTargets) state.webdavSearchTargets - t
                            else state.webdavSearchTargets + t
                            // 至少保留一个: 若移除后为空则不改
                            if (newTargets.isNotEmpty()) {
                                scope.launch { repository.update { it.copy(webdavSearchTargets = newTargets) } }
                            }
                        },
                        label = { Text(t.displayName) },
                    )
                }
            }
        }
        item {
            SubsectionTitle("搜索超时")
            WebDavSearchTimeout.entries.forEach { t ->
                RadioRow(
                    label = t.displayName,
                    selected = state.webdavSearchTimeout == t,
                    onSelect = { scope.launch { repository.update { it.copy(webdavSearchTimeout = t) } } },
                )
            }
        }
        item {
            var interval by remember { mutableStateOf(state.webdavSearchRequestInterval.toFloat()) }
            LaunchedEffect(state.webdavSearchRequestInterval) { interval = state.webdavSearchRequestInterval.toFloat() }
            SliderRow(
                title = "请求间隔",
                valueText = "${state.webdavSearchRequestInterval} ms",
                value = interval,
                onValueChange = { interval = it },
                onValueChangeFinished = { scope.launch { repository.update { it.copy(webdavSearchRequestInterval = interval.toInt()) } } },
                valueRange = 0f..1000f,
                steps = 19,
                description = "防止请求过快被服务器限制, 0 表示无延迟",
            )
        }
        item {
            var maxR by remember { mutableStateOf(state.webdavSearchMaxResults.toFloat()) }
            LaunchedEffect(state.webdavSearchMaxResults) { maxR = state.webdavSearchMaxResults.toFloat() }
            SliderRow(
                title = "最大结果数",
                valueText = "${state.webdavSearchMaxResults}",
                value = maxR,
                onValueChange = { maxR = it },
                onValueChangeFinished = { scope.launch { repository.update { it.copy(webdavSearchMaxResults = maxR.toInt()) } } },
                valueRange = 50f..2000f,
                steps = 38,
                description = "达到上限时自动停止",
            )
        }
    }

    // 重置所有 WebDAV 设置
    item {
        TextButton(
            onClick = {
                scope.launch {
                    repository.update {
                        it.copy(
                            webdavDefaultConnectionId = null,
                            webdavDefaultDirectory = "/",
                            webdavSortPreset = WebDavSortPreset.DEFAULT,
                            webdavShowBreadcrumb = true,
                            webdavAutoEnterSeasonFolder = false,
                            webdavSeasonFolderPattern = "Season*",
                            webdavEnableSearch = true,
                            webdavSearchScope = WebDavSearchScope.CURRENT_WITH_DEPTH,
                            webdavSearchDepthLimit = 3,
                            webdavSearchTargets = WebDavSearchTarget.DEFAULT,
                            webdavSearchTimeout = WebDavSearchTimeout.SECONDS_30,
                            webdavSearchRequestInterval = 100,
                            webdavSearchMaxResults = 500,
                        )
                    }
                }
            },
            modifier = Modifier.padding(16.dp),
        ) { Text("重置所有 WebDAV 设置") }
    }
}

@Composable
internal fun SwitchRow(title: String, subtitle: String?, checked: Boolean, onCheckedChange: (Boolean) -> Unit) {
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .padding(horizontal = 16.dp, vertical = 8.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Column(modifier = Modifier.weight(1f)) {
            Text(title, style = MaterialTheme.typography.bodyLarge)
            if (subtitle != null) {
                Text(
                    subtitle,
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurface.copy(alpha = 0.6f),
                )
            }
        }
        Switch(checked = checked, onCheckedChange = onCheckedChange)
    }
}
