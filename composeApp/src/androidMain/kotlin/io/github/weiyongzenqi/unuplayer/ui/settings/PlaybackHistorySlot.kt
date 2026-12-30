package io.github.weiyongzenqi.unuplayer.ui.settings

import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Delete
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import io.github.weiyongzenqi.unuplayer.core.media.MediaSourceKind
import io.github.weiyongzenqi.unuplayer.core.media.PlayableMedia
import io.github.weiyongzenqi.unuplayer.core.coroutines.runSuspendCatching
import io.github.weiyongzenqi.unuplayer.domain.FileFormatUtil
import io.github.weiyongzenqi.unuplayer.playback.PlaybackRecord
import io.github.weiyongzenqi.unuplayer.playback.PlaybackRecordRepositoryImpl
import io.github.weiyongzenqi.unuplayer.util.formatTimeMs
import io.github.weiyongzenqi.unuplayer.mediaserver.MediaServerPlaybackLocator
import io.github.weiyongzenqi.unuplayer.mediaserver.MediaServerConnectionService
import io.github.weiyongzenqi.unuplayer.mediaserver.parseMediaServerHistoryKey
import io.github.weiyongzenqi.unuplayer.mediaserver.resolveMediaServerHistoryConnectionId
import io.github.weiyongzenqi.unuplayer.webdav.WebDavConnectionRepository
import io.github.weiyongzenqi.unuplayer.webdav.selectWebDavConnectionForRecord

// 确认时沿用打开对话框时的媒体键，列表重排或版本变化后不能误删其他条目。
internal sealed class HistoryDeletion(private val version: Long) {
    class All(version: Long) : HistoryDeletion(version)
    class One(version: Long, val mediaKey: String, val title: String) : HistoryDeletion(version)

    suspend fun confirm(
        deleteOne: suspend (String, Long) -> Boolean,
        deleteAll: suspend (Long) -> Boolean,
    ): Boolean = when (this) {
        is One -> deleteOne(mediaKey, version)
        is All -> deleteAll(version)
    }
}

/**
 * 播放记录区(androidMain actual)。
 *
 * 列表展示(标题/番剧/集标题/进度条/时间), 单删/清空/点击继续播放。
 * 大小计算与删除走 IO; 继续播放 WebDAV 反查连接 auth header, 本地直接用 content_uri。
 * 分页: 先加载前 100 条(按 last_played_at 倒序), 够日常用; 超出再分页(后续优化)。
 */
@Composable
actual fun PlaybackHistorySlot(
    webDavRepository: WebDavConnectionRepository,
    mediaServerService: MediaServerConnectionService?,
    onPlay: (PlayableMedia) -> Unit,
    onPlayMediaServer: (MediaServerPlaybackLocator) -> Unit,
) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    val recordRepo = remember { PlaybackRecordRepositoryImpl.get(context) }
    val changeVersion = recordRepo.changeVersion.collectAsStateWithLifecycle().value
    var records by remember { mutableStateOf<List<PlaybackRecord>>(emptyList()) }
    var loadedVersion by remember { mutableStateOf<Long?>(null) }
    var retry by remember { mutableStateOf(0) }
    var loadFailed by remember { mutableStateOf(false) }
    var errorMessage by remember { mutableStateOf<String?>(null) }
    var pendingDeletion by remember { mutableStateOf<HistoryDeletion?>(null) }
    var deleting by remember { mutableStateOf(false) }
    val canDelete = !deleting && !loadFailed && loadedVersion == changeVersion && records.isNotEmpty()

    // 播放器退出后的最终写入、删除和同步均在事务提交后通知。版本更新会取消旧查询。
    LaunchedEffect(changeVersion, retry) {
        loadFailed = false
        runSuspendCatching { recordRepo.listPage(100, 0) }
            .onSuccess {
                records = it
                loadedVersion = changeVersion
            }
            .onFailure { loadFailed = true }
    }

    Column(Modifier.fillMaxWidth().padding(16.dp)) {
        Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.fillMaxWidth()) {
            Text("播放记录", style = MaterialTheme.typography.titleMedium, modifier = Modifier.weight(1f))
            TextButton(
                enabled = canDelete,
                onClick = { pendingDeletion = HistoryDeletion.All(changeVersion) },
            ) { Text("清空全部") }
        }
        Spacer(Modifier.height(8.dp))
        when {
            loadFailed -> {
                Text("读取播放记录失败", color = MaterialTheme.colorScheme.error)
                TextButton(onClick = { retry++ }) { Text("重试") }
            }
            loadedVersion == null -> CircularProgressIndicator()
            records.isEmpty() -> Text(
                "暂无播放记录",
                style = MaterialTheme.typography.bodyMedium,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
            else -> records.forEach { record ->
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .clickable {
                            scope.launch {
                                val mediaServerKey = parseMediaServerHistoryKey(record.media_key)
                                if (mediaServerKey != null) {
                                    val mediaServerConnections = runSuspendCatching {
                                        withContext(Dispatchers.IO) {
                                            mediaServerService?.listConnections().orEmpty()
                                        }
                                    }.getOrElse {
                                        errorMessage = "读取媒体服务器连接失败，请稍后重试"
                                        return@launch
                                    }
                                    val connectionId = resolveMediaServerHistoryConnectionId(
                                        mediaServerKey,
                                        mediaServerConnections,
                                    )
                                    if (connectionId == null) {
                                        errorMessage = "原媒体服务器连接已删除或身份不匹配，请重新添加连接后再试"
                                        return@launch
                                    }
                                    onPlayMediaServer(
                                        MediaServerPlaybackLocator(
                                            connectionId = connectionId,
                                            itemId = mediaServerKey.itemId,
                                            title = record.title,
                                            startPositionMs = if (record.is_completed == 0L) {
                                                record.position_ms.coerceAtLeast(0L)
                                            } else {
                                                0L
                                            },
                                        ),
                                    )
                                    return@launch
                                }
                                val headers = if (record.source_kind == "WEBDAV")
                                    withContext(Dispatchers.IO) { headersForRecord(webDavRepository, record) }
                                else emptyMap()
                                onPlay(
                                    PlayableMedia(
                                        url = record.url,
                                        headers = headers,
                                        title = record.title,
                                        sourceKind = runCatching { MediaSourceKind.valueOf(record.source_kind) }
                                            .getOrDefault(MediaSourceKind.WEBDAV),
                                        contentUri = record.content_uri,
                                        mediaKey = record.media_key,
                                    ),
                                )
                            }
                        }
                        .padding(vertical = 8.dp),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Column(Modifier.weight(1f)) {
                        Text(
                            record.title,
                            style = MaterialTheme.typography.bodyLarge,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                        )
                        if (!record.danmaku_anime_title.isNullOrBlank()) {
                            Text(
                                "${record.danmaku_anime_title} ${record.danmaku_episode_title ?: ""}",
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                            )
                        }
                        LinearProgressIndicator(
                            // F-2-7: 进度 clamp 到 [0,1](写侧已 coerce, 此处双保险防脏数据撑爆组件)。
                            progress = { record.watch_progress.toFloat().coerceIn(0f, 1f) },
                            modifier = Modifier.fillMaxWidth().padding(top = 4.dp),
                        )
                        Text(
                            "${formatTimeMs(record.position_ms)} / ${formatTimeMs(record.duration_ms)}    ${FileFormatUtil.formatDate(record.last_played_at)}",
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                    }
                    IconButton(
                        enabled = canDelete,
                        onClick = {
                            pendingDeletion = HistoryDeletion.One(changeVersion, record.media_key, record.title)
                        },
                    ) { Icon(Icons.Filled.Delete, contentDescription = "删除播放记录") }
                }
                HorizontalDivider()
            }
        }
    }

    pendingDeletion?.let { request ->
        val all = request is HistoryDeletion.All
        AlertDialog(
            onDismissRequest = { pendingDeletion = null },
            title = { Text(if (all) "清空全部播放记录？" else "删除这条播放记录？") },
            text = {
                Text(
                    when (request) {
                        is HistoryDeletion.All ->
                            "将删除所有媒体库和外部文件的播放记录及跨库续播进度，包括最近 100 条之外的记录。同步后，其他设备的旧记录也会被清除。此操作无法撤销。"
                        is HistoryDeletion.One ->
                            "将删除「${request.title}」的播放记录及关联的续播进度。此操作会随同步更新到其他设备，无法撤销。"
                    },
                )
            },
            dismissButton = { TextButton(onClick = { pendingDeletion = null }) { Text("取消") } },
            confirmButton = {
                TextButton(onClick = {
                    if (deleting || pendingDeletion !== request) return@TextButton
                    pendingDeletion = null
                    deleting = true
                    scope.launch {
                        try {
                            runSuspendCatching {
                                request.confirm(recordRepo::deleteByKeyIfCurrent, recordRepo::deleteAllIfCurrent)
                            }.onSuccess { deleted ->
                                if (!deleted) errorMessage = "播放记录已更新，请重新确认删除范围。"
                            }.onFailure { errorMessage = "删除播放记录失败，请稍后重试。" }
                        } finally {
                            deleting = false
                        }
                    }
                }) {
                    Text(if (all) "确认清空全部" else "确认删除", color = MaterialTheme.colorScheme.error)
                }
            },
        )
    }

    errorMessage?.let { message ->
        AlertDialog(
            onDismissRequest = { errorMessage = null },
            title = { Text("播放记录") },
            text = { Text(message) },
            confirmButton = {
                TextButton(onClick = { errorMessage = null }) { Text("确定") }
            },
        )
    }
}


/**
 * 从播放记录反查 WebDAV 连接的 Authorization header。
 * 连接选择委托 [selectWebDavConnectionForRecord](commonMain): media_key 精确优先 + URL 前缀兜底,
 * 两者都强制连接 baseUrl 与 record.url 同源, 防止导入构造/重算失败的 ghost 记录把凭据外发。
 * 无匹配/无凭证返回空。
 */
private suspend fun headersForRecord(
    repo: WebDavConnectionRepository,
    record: PlaybackRecord,
): Map<String, String> {
    val conn = selectWebDavConnectionForRecord(
        conns = repo.loadAll(),
        mediaKey = record.media_key,
        url = record.url,
    ) ?: return emptyMap()
    if (conn.username.isBlank()) return emptyMap()
    val credential = android.util.Base64.encodeToString(
        "${conn.username}:${conn.password}".toByteArray(),
        android.util.Base64.NO_WRAP,
    )
    return mapOf("Authorization" to "Basic $credential")
}
