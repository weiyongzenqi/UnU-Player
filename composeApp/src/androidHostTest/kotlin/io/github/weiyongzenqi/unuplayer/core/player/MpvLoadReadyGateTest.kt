package io.github.weiyongzenqi.unuplayer.core.player

import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.async
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertTrue

class MpvLoadReadyGateTest {

    @Test
    fun `等待者在 load 开始前启动也能收到本轮 READY`() = runBlocking {
        val gate = MpvLoadReadyGate()
        val result = async { gate.awaitCurrentTerminal() }

        gate.onLoadStarted()
        assertTrue(gate.tryPublishReady())

        assertEquals(PlaybackStatus.READY, result.await())
    }

    @Test
    fun `强制错误后拒绝迟到 READY 且下一轮 load 自动恢复`() = runBlocking {
        val gate = MpvLoadReadyGate()
        gate.onLoadStarted()
        gate.publishError()

        assertFalse(gate.tryPublishReady())
        assertEquals(PlaybackStatus.ERROR, gate.awaitCurrentTerminal())

        gate.onLoadStarted()
        assertTrue(gate.tryPublishReady())
        assertEquals(PlaybackStatus.READY, gate.awaitCurrentTerminal())
    }

    @Test
    fun `等待者跟随被取代的 load 代次等待最终结果`() = runBlocking {
        val gate = MpvLoadReadyGate()
        gate.onLoadStarted()
        // 立即订阅, 锁定第一代尚未终结的 load(模拟 HDR 恢复加载被降级重载取代)。
        val result = async(start = CoroutineStart.UNDISPATCHED) { gate.awaitCurrentTerminal() }

        gate.onLoadStarted()
        assertTrue(gate.tryPublishReady())

        assertEquals(PlaybackStatus.READY, withTimeout(1_000) { result.await() })
    }
}
