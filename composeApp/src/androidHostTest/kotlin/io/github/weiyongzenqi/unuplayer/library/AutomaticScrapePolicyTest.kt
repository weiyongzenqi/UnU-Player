package io.github.weiyongzenqi.unuplayer.library

import io.github.weiyongzenqi.unuplayer.core.media.MediaSource
import io.github.weiyongzenqi.unuplayer.core.media.MediaSourceKind
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertTrue
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout

class AutomaticScrapePolicyTest {
    private val nfo = LibraryConfig(
        id = 1, name = "NFO", sourceKind = MediaSourceKind.WEBDAV, connectionId = "test",
        localUri = null, rootPath = "/", scanDepth = 2, lastScannedAt = null, createdAt = 0,
    )
    private val anchor = nfo.copy(id = 2, scanMode = ScanMode.ANCHOR)

    @Test
    fun onlyRecognizedAnchorLibraryCanStartAutomaticTasksForItsOwnShows() {
        assertFalse(nfo.allowsAutomaticScrape(nfo.id, true))
        assertFalse(anchor.allowsAutomaticScrape(nfo.id, true))
        assertFalse(anchor.allowsAutomaticScrape(null, true))
        assertFalse(anchor.allowsAutomaticScrape(anchor.id, false))
        assertTrue(anchor.allowsAutomaticScrape(anchor.id, true))
    }

    @Test
    fun afterScanCannotStartNfoEvenForScanAllButManualStillWorks() = runBlocking {
        val started = CompletableDeferred<Long>()
        val coordinator = BatchScrapeCoordinator(object : MediaSourceFactory {
            override suspend fun create(library: LibraryConfig): MediaSource? = error("测试不能请求媒体源")
            override suspend fun credentialsToken(library: LibraryConfig): String? = null
        })
        val scraper = object : BatchScraper {
            override suspend fun scrapePendingInCoordinator(
                library: LibraryConfig,
                anchorOnly: Boolean,
                concurrency: Int,
                hashProvider: (suspend (String) -> Pair<Long, String>?)?,
                cooldownMs: Long,
                onProgress: suspend (Int, Int, String) -> Unit,
            ): Int {
                started.complete(library.id)
                return 0
            }
        }
        try {
            assertFalse(coordinator.start(nfo, scraper, false, 1, BatchScrapeReason.AFTER_SCAN))
            assertFalse(coordinator.start(nfo, scraper, true, 1, BatchScrapeReason.AFTER_SCAN))
            assertEquals(0L, coordinator.state.value.runId)
            assertTrue(coordinator.start(nfo, scraper, false, 1, BatchScrapeReason.MANUAL))
            assertEquals(nfo.id, withTimeout(5_000) { started.await() })
        } finally {
            coordinator.close()
        }
    }
}
