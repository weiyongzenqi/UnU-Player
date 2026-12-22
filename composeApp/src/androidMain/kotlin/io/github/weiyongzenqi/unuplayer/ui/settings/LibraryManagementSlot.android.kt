package io.github.weiyongzenqi.unuplayer.ui.settings

import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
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
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import io.github.weiyongzenqi.unuplayer.core.coroutines.runSuspendCatching
import io.github.weiyongzenqi.unuplayer.domain.SettingsRepository
import io.github.weiyongzenqi.unuplayer.domain.WebDavConnection
import io.github.weiyongzenqi.unuplayer.domain.SmbConnection
import io.github.weiyongzenqi.unuplayer.library.LibraryConfig
import io.github.weiyongzenqi.unuplayer.library.PosterWallScanCoordinator
import io.github.weiyongzenqi.unuplayer.library.ScrapedBlocked
import io.github.weiyongzenqi.unuplayer.library.ScrapedLibraryRepository
import io.github.weiyongzenqi.unuplayer.smb.SmbConnectionRepository
import io.github.weiyongzenqi.unuplayer.ui.posterwall.AddLibraryDialog
import io.github.weiyongzenqi.unuplayer.ui.posterwall.librarySourceKindLabel
import io.github.weiyongzenqi.unuplayer.webdav.WebDavConnectionRepository
import kotlinx.coroutines.launch

/** 媒体库管理页(androidMain actual)：刮削库增删/设默认、导入导出、屏蔽恢复。 */
@Composable
actual fun LibraryManagementSlot(
    scrapedRepo: ScrapedLibraryRepository,
    webDavRepo: WebDavConnectionRepository,
    smbRepo: SmbConnectionRepository?,
    scanCoordinator: PosterWallScanCoordinator?,
    repository: SettingsRepository,
) {
    val settings by repository.state.collectAsStateWithLifecycle()
    val scope = rememberCoroutineScope()
    var libraries by remember { mutableStateOf(emptyList<LibraryConfig>()) }
    var blocked by remember { mutableStateOf(emptyList<ScrapedBlocked>()) }
    var showAddDialog by remember { mutableStateOf(false) }
    var pendingDelete by remember { mutableStateOf<LibraryConfig?>(null) }
    var message by remember { mutableStateOf<String?>(null) }

    suspend fun reload() {
        runSuspendCatching {
            val loaded = scrapedRepo.listLibraries()
            libraries = loaded
            blocked = loaded.flatMap {
                runSuspendCatching { scrapedRepo.listBlocked(it.id) }.getOrDefault(emptyList())
            }
        }.onFailure { message = "读取刮削库失败：${it.message ?: it::class.simpleName}" }
    }
    LaunchedEffect(Unit) { reload() }

    Column(Modifier.fillMaxWidth().padding(vertical = 8.dp)) {
        SubsectionTitle("刮削库")
        if (libraries.isEmpty()) {
            Text(
                "还没有刮削库，先添加一个再扫描。",
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.padding(horizontal = 16.dp, vertical = 4.dp),
            )
        }
        libraries.forEach { lib ->
            Row(
                modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 4.dp),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Text(
                    "${lib.name}（${librarySourceKindLabel(lib.sourceKind)}）",
                    style = MaterialTheme.typography.bodyLarge,
                    modifier = Modifier.weight(1f),
                )
                TextButton(onClick = {
                    scope.launch { repository.update { it.copy(posterWallDefaultLibraryId = lib.id) } }
                }) { Text(if (settings.posterWallDefaultLibraryId == lib.id) "当前默认" else "设默认") }
                TextButton(onClick = { pendingDelete = lib }) { Text("删除") }
            }
        }
        Button(
            onClick = { showAddDialog = true },
            modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 4.dp),
        ) { Text("添加刮削库") }

        LibraryTransferSection(
            scrapedRepo = scrapedRepo,
            webDavRepo = webDavRepo,
            smbRepo = smbRepo,
            scanCoordinator = scanCoordinator,
            settings = settings,
        )

        message?.let {
            Text(
                it,
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.primary,
                modifier = Modifier.padding(horizontal = 16.dp, vertical = 4.dp),
            )
        }

        SubsectionTitle("屏蔽管理")
        if (blocked.isEmpty()) {
            Text(
                "无屏蔽番剧",
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.padding(horizontal = 16.dp, vertical = 8.dp),
            )
        } else {
            blocked.forEach { b ->
                Row(
                    modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 4.dp),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Text(
                        b.title ?: b.show_path.trimEnd('/').substringAfterLast('/'),
                        style = MaterialTheme.typography.bodyLarge,
                        modifier = Modifier.weight(1f),
                    )
                    TextButton(onClick = {
                        scope.launch {
                            scrapedRepo.unblock(b.id)
                            reload()
                        }
                    }) { Text("恢复") }
                }
            }
        }
    }

    // 删除刮削库不可撤销且会连带删除索引与图片缓存, 必须二次确认。
    pendingDelete?.let { lib ->
        AlertDialog(
            onDismissRequest = { pendingDelete = null },
            title = { Text("删除刮削库") },
            text = { Text("确定删除「${lib.name}」？该库下的番剧、季、剧集索引与图片缓存会一并删除。") },
            confirmButton = {
                TextButton(onClick = {
                    pendingDelete = null
                    scope.launch {
                        runSuspendCatching {
                            scrapedRepo.deleteLibrary(lib.id)
                            if (settings.posterWallDefaultLibraryId == lib.id) {
                                repository.update { it.copy(posterWallDefaultLibraryId = null) }
                            }
                        }.onFailure { message = "删除失败：${it.message ?: it::class.simpleName}" }
                        reload()
                    }
                }) { Text("删除") }
            },
            dismissButton = { TextButton(onClick = { pendingDelete = null }) { Text("取消") } },
        )
    }

    if (showAddDialog) {
        var webDavConnections by remember { mutableStateOf(emptyList<WebDavConnection>()) }
        var smbConnections by remember { mutableStateOf(emptyList<SmbConnection>()) }
        LaunchedEffect(Unit) {
            webDavConnections = webDavRepo.loadAll()
            smbConnections = smbRepo?.loadAll().orEmpty()
        }
        AddLibraryDialog(
            webDavConnections = webDavConnections,
            smbConnections = smbConnections,
            onConfirm = { name, sourceKind, connectionId, localUri, rootPath, scanMode, anchorFilenames ->
                scope.launch {
                    scrapedRepo.addLibrary(
                        name = name,
                        sourceKind = sourceKind,
                        connectionId = connectionId,
                        localUri = localUri,
                        rootPath = rootPath,
                        scanDepth = settings.posterWallScanDepth,
                        scanMode = scanMode,
                        anchorFilenames = anchorFilenames,
                    )
                    reload()
                }
                showAddDialog = false
            },
            onDismiss = { showAddDialog = false },
        )
    }
}
