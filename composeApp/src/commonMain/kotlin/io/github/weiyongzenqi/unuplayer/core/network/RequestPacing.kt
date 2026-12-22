package io.github.weiyongzenqi.unuplayer.core.network

import kotlinx.coroutines.delay
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlin.time.TimeSource

/**
 * 按端点键的串行请求间隔门（单调时钟）：
 * - 不同 TMDB/弹弹代理端点互不拖累（测试临时端口也各自计量）；
 * - 同一端点的并发调用按 interval 排队；429/503 的更长退避由 [HostRateLimit] 统一承担。
 */
internal object RequestPacing {
    private val mutex = Mutex()
    private val nextAtByKey = mutableMapOf<String, Long>()
    private val monotonicOrigin = TimeSource.Monotonic.markNow()

    suspend fun awaitSlot(key: String, intervalMillis: Long) {
        require(intervalMillis >= 0L)
        if (intervalMillis == 0L) return
        while (true) {
            val waitMillis = mutex.withLock {
                val now = monotonicOrigin.elapsedNow().inWholeMilliseconds
                if (nextAtByKey.size > 64) nextAtByKey.entries.removeAll { it.value <= now }
                val next = nextAtByKey[key] ?: 0L
                val remaining = (next - now).coerceAtLeast(0L)
                if (remaining == 0L) nextAtByKey[key] = now + intervalMillis
                remaining
            }
            if (waitMillis == 0L) return
            delay(waitMillis)
        }
    }

    internal suspend fun resetForTest() {
        mutex.withLock { nextAtByKey.clear() }
    }
}
