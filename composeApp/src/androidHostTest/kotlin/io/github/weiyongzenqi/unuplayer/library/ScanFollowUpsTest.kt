package io.github.weiyongzenqi.unuplayer.library

import io.github.weiyongzenqi.unuplayer.core.media.MediaSource
import io.github.weiyongzenqi.unuplayer.core.media.MediaSourceKind
import io.github.weiyongzenqi.unuplayer.domain.ScrapeTriggerMode
import io.github.weiyongzenqi.unuplayer.domain.SettingsState
import java.lang.reflect.Proxy
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertNull
import kotlin.test.assertTrue
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.awaitCancellation
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeout

class ScanFollowUpsTest {
    private val anchor = LibraryConfig(
        1, "锚点", MediaSourceKind.LOCAL, null, "content://test", "/", 2, null, 0, ScanMode.ANCHOR,
    )
    private val settings = SettingsState(scrapeTriggerMode = ScrapeTriggerMode.SCAN_ALL.name)

    private fun repo(getLibrary: (Long) -> LibraryConfig?): ScrapedLibraryRepository =
        Proxy.newProxyInstance(
            ScrapedLibraryRepository::class.java.classLoader, arrayOf(ScrapedLibraryRepository::class.java),
        ) { _, method, args ->
            check(method.name == "getLibrary")
            getLibrary(args[0] as Long)
        } as ScrapedLibraryRepository

    private fun factory(onCreate: suspend () -> MediaSource?) = object : MediaSourceFactory {
        override suspend fun create(library: LibraryConfig) = onCreate()
        override suspend fun credentialsToken(library: LibraryConfig): String? = null
    }

    private fun scraper(onStart: suspend (Long) -> Unit) = object : BatchScraper {
        override suspend fun scrapePendingInCoordinator(
            library: LibraryConfig,
            anchorOnly: Boolean,
            concurrency: Int,
            hashProvider: (suspend (String) -> Pair<Long, String>?)?,
            cooldownMs: Long,
            onProgress: suspend (Int, Int, String) -> Unit,
        ): Int {
            onStart(library.id)
            return 0
        }
    }

    @Test
    fun completionBeforeSubscriptionWaitsForBusyBatchAndSkipsReconfiguredLibraries() = runBlocking {
        val valid = anchor.copy(id = 3)
        val queue = ScanFollowUps(repo { id ->
            when (id) {
                1L -> anchor.copy(scanMode = ScanMode.NFO)
                2L -> anchor.copy(id = id, createdAt = 99)
                else -> valid.copy(lastScannedAt = 1234)
            }
        })
        val batch = BatchScrapeCoordinator(factory { error("测试不能联网") })
        val gate = CompletableDeferred<Unit>()
        assertTrue(batch.start(anchor, scraper { gate.await() }, false, 1, BatchScrapeReason.MANUAL))
        for (id in 1L..3L) {
            queue.finish(queue.begin(anchor.copy(id = id), settings), true)
        }
        val started = CompletableDeferred<Long>()
        val observer = launch { queue.observe(MutableStateFlow(settings), batch) { scraper { started.complete(it) } } }
        try {
            gate.complete(Unit)
            assertEquals(valid.id, withTimeout(5_000) { started.await() })
            withTimeout(5_000) { batch.state.first { !it.isRunning } }
            assertEquals(2L, batch.state.value.runId)
            assertEquals(BatchScrapeReason.AFTER_SCAN, batch.state.value.reason)
        } finally {
            observer.cancelAndJoin()
            batch.close()
        }
    }

    @Test
    fun disabledOrStoppedScanDoesNotLeaveOldWorkBehind() = runBlocking {
        val queue = ScanFollowUps(repo { anchor.copy(id = it) })
        val old = queue.begin(anchor, settings)
        assertNull(queue.begin(anchor.copy(scanMode = ScanMode.NFO), settings))
        queue.finish(old, true)
        assertNull(queue.begin(anchor, settings.copy(recognizeAnime = false)))
        assertNull(queue.begin(anchor, SettingsState()))
        val stopped = queue.begin(anchor, settings)
        queue.discard(anchor.id)
        queue.finish(stopped, true)
        queue.finish(queue.begin(anchor.copy(id = 2), settings), false)
        queue.finish(queue.begin(anchor.copy(id = 3), settings), true)
        val batch = BatchScrapeCoordinator(factory { error("测试不能联网") })
        val started = CompletableDeferred<Long>()
        val observer = launch { queue.observe(MutableStateFlow(settings), batch) { scraper { started.complete(it) } } }
        try {
            assertEquals(3L, withTimeout(5_000) { started.await() })
            assertEquals(1L, batch.state.value.runId)
        } finally {
            observer.cancelAndJoin()
            batch.close()
        }
    }

    @Test
    fun stoppingManualBatchPreservesOtherLibrariesDuringAndAfterScan() = runBlocking {
        for (alreadyFinished in listOf(false, true)) {
            val queue = ScanFollowUps(repo { anchor.copy(id = it) })
            val batch = BatchScrapeCoordinator(factory { error("测试不能联网") })
            val other = anchor.copy(id = 2)
            val started = CompletableDeferred<Long>()
            assertTrue(batch.start(anchor, scraper { awaitCancellation() }, false, 1, BatchScrapeReason.MANUAL))
            queue.finish(queue.begin(anchor, settings), true)
            val scan = queue.begin(other, settings)
            if (alreadyFinished) queue.finish(scan, true)
            queue.stopBatch(batch)
            if (!alreadyFinished) queue.finish(scan, true)
            val observer = launch { queue.observe(MutableStateFlow(settings), batch) { scraper { started.complete(it) } } }
            try {
                assertEquals(other.id, withTimeout(5_000) { started.await() })
                assertEquals(2L, batch.state.value.runId)
                assertEquals(BatchScrapeReason.AFTER_SCAN, batch.state.value.reason)
            } finally {
                observer.cancelAndJoin()
                batch.close()
            }
        }
    }

    @Test
    fun cancellingScanCannotBeReplacedUntilCleanupFinishes() = runBlocking {
        val entered = CompletableDeferred<Unit>()
        val release = CompletableDeferred<Unit>()
        val coordinator = PosterWallScanCoordinator(repo { null }, factory {
            entered.complete(Unit)
            try {
                awaitCancellation()
            } finally {
                withContext(NonCancellable) { release.await() }
            }
        })
        try {
            coordinator.startScan(anchor, settings, true)
            withTimeout(5_000) { entered.await() }
            coordinator.stopScan()
            coordinator.rescanCurrent(anchor.copy(id = 2), settings)
            assertTrue(coordinator.isScanningLibrary(anchor.id))
            release.complete(Unit)
            withTimeout(5_000) { coordinator.state.first { !it.isScanning } }
            assertEquals("已停止", coordinator.state.value.status)
        } finally {
            release.complete(Unit)
            coordinator.close()
        }
    }
}
