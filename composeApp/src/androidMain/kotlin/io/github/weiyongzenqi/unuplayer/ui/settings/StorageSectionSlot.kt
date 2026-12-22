package io.github.weiyongzenqi.unuplayer.ui.settings

import android.content.Intent
import android.os.Process
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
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
import androidx.compose.ui.unit.dp
import coil3.SingletonImageLoader
import io.github.weiyongzenqi.unuplayer.core.coroutines.runSuspendCatching
import io.github.weiyongzenqi.unuplayer.domain.FileFormatUtil
import io.github.weiyongzenqi.unuplayer.library.PosterCache
import io.github.weiyongzenqi.unuplayer.library.PosterCacheScope
import io.github.weiyongzenqi.unuplayer.library.ScrapedLibraryRepository
import io.github.weiyongzenqi.unuplayer.platform.AndroidAppLogger
import io.github.weiyongzenqi.unuplayer.platform.AppLogger
import io.github.weiyongzenqi.unuplayer.platform.SystemFonts
import io.github.weiyongzenqi.unuplayer.playback.DatabaseLocationStore
import io.github.weiyongzenqi.unuplayer.playback.UnuDatabaseProvider
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.io.File

/**
 * 缓存管理区(androidMain actual)。
 *
 * 逐类显示占用并可单项清理；图片缓存按来源拆成「番剧海报与集照」「在线刮削图片」
 * 「时间表与在线预览图片」三项（前两项来自 PosterCache 的不同目录，第三项来自 Coil 磁盘缓存）。
 * 底部提供一键清理与数据库维护。大小计算走 IO 线程，不阻塞 UI。
 * 字体为用户导入，不参与一键清理（仅单项），避免误删。
 */
@Composable
actual fun StorageSectionSlot(
    appLogger: AppLogger?,
    scrapedRepo: ScrapedLibraryRepository?,
) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    val logger = appLogger ?: AndroidAppLogger.get(context)
    val posterCache = remember(context) { PosterCache.get(context) }
    var items by remember { mutableStateOf<List<CacheEntry>>(emptyList()) }
    var busy by remember { mutableStateOf(false) }
    var message by remember { mutableStateOf<String?>(null) }
    var showClearAllConfirm by remember { mutableStateOf(false) }
    var showClearScrapedConfirm by remember { mutableStateOf(false) }
    var showDbLocationConfirm by remember { mutableStateOf(false) }
    var migrating by remember { mutableStateOf(false) }
    var dbLocation by remember { mutableStateOf(DatabaseLocationStore.get(context)) }

    suspend fun compute(): List<CacheEntry> = withContext(Dispatchers.IO) {
        listOf(
            CacheEntry(
                kind = CacheKind.POSTERS,
                name = "番剧海报与集照",
                detail = "NFO 海报、季海报与剧照、本地生成的集照缩略图",
                size = posterCache.sizeBytes(PosterCacheScope.POSTERS),
            ),
            CacheEntry(
                kind = CacheKind.ONLINE_SCRAPE,
                name = "在线刮削图片",
                detail = "刮削时从 Bangumi/TMDB 下载的背景、季海报与剧集剧照",
                size = posterCache.sizeBytes(PosterCacheScope.ONLINE_SCRAPE),
            ),
            CacheEntry(
                kind = CacheKind.COIL,
                name = "时间表与在线预览图片",
                detail = "时间表封面、详情页背景与剧照、在线搜索缩略图",
                size = coilDiskCacheBytes(context),
            ),
            CacheEntry(
                kind = CacheKind.TEMP,
                name = "播放临时文件",
                detail = "播放与字幕导入产生的临时文件",
                size = sizeOfTempFiles(context),
            ),
            CacheEntry(
                kind = CacheKind.LOGS,
                name = "日志文件",
                detail = "应用与播放内核日志",
                size = logger.logsSize(),
            ),
            CacheEntry(
                kind = CacheKind.CA,
                name = "系统 CA 证书缓存",
                detail = "启动时导出，可按需重建",
                size = File(context.cacheDir, "system-ca-bundle.pem").takeIf { it.exists() }?.length() ?: 0L,
            ),
            CacheEntry(
                kind = CacheKind.FONTS,
                name = "字幕字体",
                detail = "用户导入的字体，不参与一键清理",
                size = SystemFonts.fontDir(context).listFiles()?.sumOf { it.length() } ?: 0L,
            ),
        )
    }

    suspend fun refresh() {
        items = compute()
    }

    LaunchedEffect(Unit) { refresh() }

    val totalSize = items.sumOf { it.size }
    Column(Modifier.fillMaxWidth().padding(16.dp)) {
        Text("缓存管理", style = MaterialTheme.typography.titleMedium)
        Spacer(Modifier.height(4.dp))
        Text(
            if (busy && items.isEmpty()) "正在计算占用…" else "总占用 ${FileFormatUtil.formatSize(totalSize)}",
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
        )
        Text(
            "各类缓存分开放置，可单独清理；清理后下次浏览会重新下载，不影响播放记录与刮削数据。",
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
        )
        Spacer(Modifier.height(8.dp))

        items.forEachIndexed { index, entry ->
            Row(
                modifier = Modifier.fillMaxWidth().padding(vertical = 8.dp),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Column(Modifier.weight(1f)) {
                    Text(entry.name, style = MaterialTheme.typography.bodyLarge)
                    Text(entry.detail, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    Text(
                        FileFormatUtil.formatSize(entry.size),
                        style = MaterialTheme.typography.labelMedium,
                        color = MaterialTheme.colorScheme.primary,
                    )
                }
                TextButton(
                    enabled = entry.size > 0 && !busy,
                    onClick = {
                        scope.launch {
                            busy = true
                            try {
                                runSuspendCatching {
                                    withContext(Dispatchers.IO) {
                                        when (entry.kind) {
                                            CacheKind.POSTERS -> posterCache.clear(PosterCacheScope.POSTERS)
                                            CacheKind.ONLINE_SCRAPE -> posterCache.clear(PosterCacheScope.ONLINE_SCRAPE)
                                            CacheKind.COIL -> clearCoilDiskCache(context)
                                            CacheKind.TEMP -> clearTempFiles(context)
                                            CacheKind.LOGS -> logger.clearLogs()
                                            CacheKind.CA -> File(context.cacheDir, "system-ca-bundle.pem").takeIf { it.exists() }?.delete()
                                            CacheKind.FONTS -> SystemFonts.clearFonts(context)
                                        }
                                    }
                                }.onFailure { message = "清理失败：${it.message ?: it::class.simpleName}" }
                                    .onSuccess { message = "已清理「${entry.name}」" }
                                refresh()
                            } finally {
                                busy = false
                            }
                        }
                    },
                ) { Text("清理") }
            }
            if (index < items.lastIndex) HorizontalDivider()
        }

        Spacer(Modifier.height(12.dp))
        OutlinedButton(
            onClick = { showClearAllConfirm = true },
            modifier = Modifier.fillMaxWidth(),
            enabled = !busy,
        ) { Text("一键清理全部图片缓存") }
        OutlinedButton(
            onClick = {
                scope.launch {
                    busy = true
                    try {
                        runSuspendCatching {
                            withContext(Dispatchers.IO) {
                                clearTempFiles(context)
                                logger.clearLogs()
                                File(context.cacheDir, "system-ca-bundle.pem").takeIf { it.exists() }?.delete()
                            }
                        }.onFailure { message = "清理失败：${it.message ?: it::class.simpleName}" }
                            .onSuccess { message = "已清理临时文件、日志与证书缓存" }
                        refresh()
                    } finally {
                        busy = false
                    }
                }
            },
            modifier = Modifier.fillMaxWidth().padding(top = 4.dp),
            enabled = !busy,
        ) { Text("一键清理临时文件/日志/证书") }
        message?.let {
            Text(
                it,
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.primary,
                modifier = Modifier.padding(vertical = 4.dp),
            )
        }

        Spacer(Modifier.height(16.dp))
        SubsectionTitle("数据库")
        Text(
            if (dbLocation == DatabaseLocationStore.EXTERNAL) "外部存储 · Android/data（用户可见）"
            else "内部存储 · /data（隐私高）",
            style = MaterialTheme.typography.bodyMedium,
        )
        Text(
            "播放记录、刮削索引与连接配置同库。切换位置会自动迁移并重启；WebDAV 密码等敏感信息始终留在 /data。",
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
        )
        OutlinedButton(
            onClick = { showDbLocationConfirm = true },
            modifier = Modifier.fillMaxWidth().padding(top = 4.dp),
            enabled = !migrating,
        ) { Text(if (dbLocation == DatabaseLocationStore.EXTERNAL) "迁移到内部存储(/data)" else "迁移到外部存储(Android/data)") }
        OutlinedButton(
            onClick = {
                scope.launch {
                    // 旧实现丢弃结果、无条件报"已压缩": WAL 截断失败(库被占用/IO 错误)时
                    // 用户会以为优化成功, 实际空间与日志都没变。
                    runSuspendCatching { scrapedRepo?.checkpointTruncate() }
                        .onFailure { message = "数据库优化失败：${it.message ?: it::class.simpleName}" }
                        .onSuccess { ok -> message = if (ok == true) "已压缩数据库 WAL" else "数据库优化失败：数据库仍被占用" }
                    refresh()
                }
            },
            modifier = Modifier.fillMaxWidth().padding(top = 4.dp),
            enabled = scrapedRepo != null && !busy,
        ) { Text("优化数据库(WAL 截断)") }
        OutlinedButton(
            onClick = { showClearScrapedConfirm = true },
            modifier = Modifier.fillMaxWidth().padding(top = 4.dp),
            enabled = scrapedRepo != null && !busy,
        ) { Text("清空刮削索引与海报缓存") }

        if (showClearAllConfirm) {
            AlertDialog(
                onDismissRequest = { showClearAllConfirm = false },
                title = { Text("清空全部图片缓存") },
                text = { Text("将删除番剧海报、在线刮削图片与时间表预览图。播放记录、刮削数据与收藏不受影响。") },
                confirmButton = {
                    TextButton(onClick = {
                        showClearAllConfirm = false
                        scope.launch {
                            busy = true
                            try {
                                runSuspendCatching {
                                    withContext(Dispatchers.IO) {
                                        posterCache.clear(PosterCacheScope.ALL)
                                        clearCoilDiskCache(context)
                                    }
                                }.onFailure { message = "清理失败：${it.message ?: it::class.simpleName}" }
                                    .onSuccess { message = "已清空全部图片缓存" }
                                refresh()
                            } finally {
                                busy = false
                            }
                        }
                    }) { Text("清空") }
                },
                dismissButton = { TextButton(onClick = { showClearAllConfirm = false }) { Text("取消") } },
            )
        }
        if (showClearScrapedConfirm) {
            AlertDialog(
                onDismissRequest = { showClearScrapedConfirm = false },
                title = { Text("清空刮削数据") },
                text = { Text("将删除所有番剧/季/剧集索引并清空海报缓存（保留刮削库配置），需要重新扫描。") },
                confirmButton = {
                    TextButton(onClick = {
                        showClearScrapedConfirm = false
                        scope.launch {
                            busy = true
                            try {
                                runSuspendCatching {
                                    withContext(Dispatchers.IO) {
                                        posterCache.clear(PosterCacheScope.ALL)
                                        scrapedRepo?.deleteAllScrapedData()
                                    }
                                }.onFailure { message = "清理失败：${it.message ?: it::class.simpleName}" }
                                    .onSuccess { message = "已清空刮削数据" }
                                refresh()
                            } finally {
                                busy = false
                            }
                        }
                    }) { Text("确认") }
                },
                dismissButton = { TextButton(onClick = { showClearScrapedConfirm = false }) { Text("取消") } },
            )
        }
        if (showDbLocationConfirm) {
            val target = if (dbLocation == DatabaseLocationStore.EXTERNAL) {
                DatabaseLocationStore.INTERNAL
            } else {
                DatabaseLocationStore.EXTERNAL
            }
            AlertDialog(
                onDismissRequest = { showDbLocationConfirm = false },
                title = { Text("切换数据库位置") },
                text = {
                    Text(
                        if (target == DatabaseLocationStore.EXTERNAL)
                            "数据库将迁移到 Android/data（用户可见），隐私性略降；WebDAV 密码等仍在 /data。切换后自动重启。"
                        else "数据库将迁移回 /data（隐私高、用户不可见）。切换后自动重启。",
                    )
                },
                confirmButton = {
                    TextButton(onClick = {
                        showDbLocationConfirm = false
                        migrating = true
                        scope.launch {
                            val ok = withContext(Dispatchers.IO) { UnuDatabaseProvider.migrate(context, target) }
                            if (ok) {
                                context.packageManager.getLaunchIntentForPackage(context.packageName)
                                    ?.addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_NEW_TASK)
                                    ?.let { context.startActivity(it) }
                                Process.killProcess(Process.myPid())
                            } else {
                                migrating = false
                                dbLocation = DatabaseLocationStore.get(context)
                                message = "数据库迁移失败，位置未改变"
                            }
                        }
                    }) { Text(if (migrating) "正在迁移…" else "确认切换并重启") }
                },
                dismissButton = { TextButton(onClick = { showDbLocationConfirm = false }) { Text("取消") } },
            )
        }
    }
}

private enum class CacheKind { POSTERS, ONLINE_SCRAPE, COIL, TEMP, LOGS, CA, FONTS }

private data class CacheEntry(val kind: CacheKind, val name: String, val detail: String, val size: Long)

/** Coil 磁盘缓存（时间表与在线预览图走这里）。单例未初始化时返回 0，不影响其它项。 */
private suspend fun coilDiskCacheBytes(context: android.content.Context): Long = withContext(Dispatchers.IO) {
    runSuspendCatching { SingletonImageLoader.get(context).diskCache?.size ?: 0L }.getOrDefault(0L)
}

private suspend fun clearCoilDiskCache(context: android.content.Context) = withContext(Dispatchers.IO) {
    runSuspendCatching {
        val loader = SingletonImageLoader.get(context)
        loader.diskCache?.clear()
        loader.memoryCache?.clear()
    }
    Unit
}

private fun sizeOfTempFiles(context: android.content.Context): Long {
    val cache = context.cacheDir
    return cache.listFiles()?.filter {
        val n = it.name
        n.startsWith("local_play_") || n.startsWith("sub_import_") ||
            n.startsWith("sub_auto_") || n.startsWith("font_import_")
    }?.sumOf { it.length() } ?: 0L
}

private fun clearTempFiles(context: android.content.Context) {
    context.cacheDir.listFiles()?.filter {
        val n = it.name
        n.startsWith("local_play_") || n.startsWith("sub_import_") ||
            n.startsWith("sub_auto_") || n.startsWith("font_import_")
    }?.forEach { it.delete() }
}
