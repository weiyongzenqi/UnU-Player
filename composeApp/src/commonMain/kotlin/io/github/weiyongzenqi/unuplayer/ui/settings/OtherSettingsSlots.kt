package io.github.weiyongzenqi.unuplayer.ui.settings

import androidx.compose.runtime.Composable
import io.github.weiyongzenqi.unuplayer.domain.SettingsRepository
import io.github.weiyongzenqi.unuplayer.library.PosterWallScanCoordinator
import io.github.weiyongzenqi.unuplayer.library.ScrapedLibraryRepository
import io.github.weiyongzenqi.unuplayer.platform.AppLogger
import io.github.weiyongzenqi.unuplayer.smb.SmbConnectionRepository
import io.github.weiyongzenqi.unuplayer.webdav.WebDavConnectionRepository

/**
 * 媒体库管理页(从海报墙设置拆出): 刮削库列表与删除、媒体库导入导出、屏蔽管理。
 *
 * 归入「其他」二级菜单，与海报墙的展示/扫描配置分开，避免一个页面同时承担配置与破坏性操作。
 */
@Composable
expect fun LibraryManagementSlot(
    scrapedRepo: ScrapedLibraryRepository,
    webDavRepo: WebDavConnectionRepository,
    smbRepo: SmbConnectionRepository?,
    scanCoordinator: PosterWallScanCoordinator?,
    repository: SettingsRepository,
)
