package io.github.weiyongzenqi.unuplayer.library

import io.github.weiyongzenqi.unuplayer.core.coroutines.runSuspendCatching
import io.github.weiyongzenqi.unuplayer.domain.ScrapeTriggerMode
import io.github.weiyongzenqi.unuplayer.domain.SettingsState
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.flow.update

/** 每库至多保留一次扫描意图。对象身份区分代次，不保存设置快照、凭据或页面对象。 */
class ScanFollowUps internal constructor(private val repo: ScrapedLibraryRepository) {
    internal class Ticket(val library: LibraryConfig, val trigger: String, val ready: Boolean = false)
    private val pending = MutableStateFlow<Map<Long, Ticket>>(emptyMap())

    private fun SettingsState.trigger(): String? = scrapeTriggerMode.takeIf {
        recognizeAnime && posterWallEnabled &&
            (it == ScrapeTriggerMode.SCAN_ALL.name || it == ScrapeTriggerMode.SCAN_ANCHOR_ONLY.name)
    }

    internal fun begin(library: LibraryConfig, settings: SettingsState): Ticket? {
        val ticket = settings.trigger()?.takeIf { library.scanMode == ScanMode.ANCHOR }
            ?.let { Ticket(library, it) }
        pending.update { if (ticket == null) it - library.id else it + (library.id to ticket) }
        return ticket
    }

    internal fun finish(ticket: Ticket?, successful: Boolean) {
        if (ticket == null) return
        val id = ticket.library.id
        pending.update {
            when {
                it[id] !== ticket -> it
                successful -> it + (id to Ticket(ticket.library, ticket.trigger, ready = true))
                else -> it - id
            }
        }
    }

    internal fun discard(libraryId: Long) {
        pending.update { it - libraryId }
    }

    internal fun discardAll() {
        pending.value = emptyMap()
    }

    /** 停止当前批量任务时，保留其他库正在扫描或已完成的补刮意图。 */
    fun stopBatch(batch: BatchScrapeCoordinator) {
        val current = batch.state.value
        if (!current.isRunning) return
        current.libraryId?.let(::discard)
        batch.stop()
    }

    /** 平台入口在主线程订阅。页面切换不取消，Activity 重建期间完成的任务由新订阅接续。 */
    suspend fun observe(
        settings: StateFlow<SettingsState>,
        batch: BatchScrapeCoordinator,
        createScraper: (SettingsState) -> BatchScraper,
    ) {
        val busy = batch.state.map { it.isRunning to it.runId }.distinctUntilChanged()
        combine(pending, settings, busy) { tickets, current, task -> Triple(tickets, current, task.first) }
            .collectLatest { (tickets, current, running) ->
                val trigger = current.trigger()
                if (tickets.values.any { it.trigger != trigger }) {
                    pending.update { entries -> entries.filterValues { it.trigger == settings.value.trigger() } }
                    return@collectLatest
                }
                if (running) return@collectLatest
                val ticket = tickets.values.firstOrNull { it.ready } ?: return@collectLatest
                val original = ticket.library
                // 直接查新配置，不依赖页面有没有加载列表，也不因扫描时间戳变化误判为换库。
                val library = runSuspendCatching { repo.getLibrary(original.id) }.getOrNull()
                if (pending.value[original.id] !== ticket || current != settings.value) return@collectLatest
                if (library == null || library.copy(lastScannedAt = original.lastScannedAt) != original) {
                    finish(ticket, false)
                    return@collectLatest
                }
                // 账号和设置只在真正接管时取用。若手动任务抢先，等其结束再尝试。
                if (batch.start(
                        library, createScraper(current),
                        anchorOnly = trigger == ScrapeTriggerMode.SCAN_ANCHOR_ONLY.name,
                        concurrency = current.scrapeConcurrency,
                        reason = BatchScrapeReason.AFTER_SCAN,
                    )
                ) finish(ticket, false)
            }
    }
}
