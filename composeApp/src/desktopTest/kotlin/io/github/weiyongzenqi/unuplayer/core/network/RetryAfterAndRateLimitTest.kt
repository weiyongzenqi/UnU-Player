package io.github.weiyongzenqi.unuplayer.core.network

import io.ktor.http.Headers
import io.ktor.http.HttpHeaders
import io.ktor.http.headersOf
import kotlinx.coroutines.runBlocking
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertNotNull
import kotlin.test.assertNull
import kotlin.test.assertTrue

class RetryAfterAndRateLimitTest {
    private fun headers(vararg pairs: Pair<String, String>): Headers =
        headersOf(*pairs.map { (name, value) -> name to listOf(value) }.toTypedArray())

    @Test
    fun `RetryAfter 支持 delta seconds 与三种 HTTP-date 且封顶不溢出`() {
        val rfcExampleEpochMillis = 784_111_777_000L // 1994-11-06 08:49:37 UTC

        assertEquals(120_000L, RetryAfter.parseMillis("120", 0L))
        assertEquals(5_000L, RetryAfter.parseMillis("5", rfcExampleEpochMillis))
        assertEquals(0L, RetryAfter.parseMillis("0", rfcExampleEpochMillis))
        assertNull(RetryAfter.parseMillis("-1", rfcExampleEpochMillis))
        assertNull(RetryAfter.parseMillis("", rfcExampleEpochMillis))
        assertNull(RetryAfter.parseMillis("not-a-date", rfcExampleEpochMillis))

        assertEquals(
            rfcExampleEpochMillis,
            RetryAfter.parseHttpDateMillis("Sun, 06 Nov 1994 08:49:37 GMT"),
        )
        assertEquals(
            rfcExampleEpochMillis,
            RetryAfter.parseHttpDateMillis("Sunday, 06-Nov-94 08:49:37 GMT"),
        )
        assertEquals(
            rfcExampleEpochMillis,
            RetryAfter.parseHttpDateMillis("Sun Nov  6 08:49:37 1994"),
        )
        assertNull(RetryAfter.parseHttpDateMillis("Sun, 06 Nov 1994 08:49:37 PST"))
        assertNull(RetryAfter.parseHttpDateMillis("Sun, 31 Feb 1994 08:49:37 GMT"))

        assertEquals(
            5_000L,
            RetryAfter.parseMillis("Sun, 06 Nov 1994 08:49:37 GMT", rfcExampleEpochMillis - 5_000L),
        )
        assertEquals(
            0L,
            RetryAfter.parseMillis("Sun, 06 Nov 1994 08:49:37 GMT", rfcExampleEpochMillis + 5_000L),
        )

        assertEquals(30L, RetryAfter.boundedSeconds(null, 0L, defaultSeconds = 30L, maxSeconds = 60L))
        assertEquals(30L, RetryAfter.boundedSeconds("garbage", 0L, defaultSeconds = 30L, maxSeconds = 60L))
        assertEquals(30L, RetryAfter.boundedSeconds("-5", 0L, defaultSeconds = 30L, maxSeconds = 60L))
        assertEquals(1L, RetryAfter.boundedSeconds("0", 0L, defaultSeconds = 30L, maxSeconds = 60L))
        assertEquals(1L, RetryAfter.boundedSeconds("1", 0L, defaultSeconds = 30L, maxSeconds = 60L))
        assertEquals(60L, RetryAfter.boundedSeconds("999", 0L, defaultSeconds = 30L, maxSeconds = 60L))
        assertEquals(
            60L,
            RetryAfter.boundedSeconds(Long.MAX_VALUE.toString(), 0L, defaultSeconds = 30L, maxSeconds = 60L),
        )
        assertEquals(
            60L,
            RetryAfter.boundedSeconds("999999999999999999999999999999", 0L, defaultSeconds = 30L, maxSeconds = 60L),
        )
        assertEquals(9_223_372_036_854_775L, RetryAfter.secondsUntil("9223372036854775807", 0L))
        assertEquals(
            9_223_372_036_854_775L,
            RetryAfter.secondsUntil("999999999999999999999999999999", 0L),
        )
        assertEquals(0L, RetryAfter.ceilSeconds(0L), "0 毫秒向上取整仍为 0")
        assertEquals(1L, RetryAfter.ceilSeconds(1L))
        assertEquals(1L, RetryAfter.ceilSeconds(1_000L))
        assertEquals(2L, RetryAfter.ceilSeconds(1_001L))
    }

    @Test
    fun `HostRateLimit 按主机端口退避且取更长截止时间`() = runBlocking {
        var now = 1_000L
        HostRateLimit.resetForTest { now }
        try {
            val url = "https://gateway.example.test:8443/i/pic/a.jpg"
            assertEquals(0L, HostRateLimit.remainingMillisForUrl(url))

            HostRateLimit.recordResponse(url, 429, headers(HttpHeaders.RetryAfter to "7"))
            assertEquals(7_000L, HostRateLimit.remainingMillisForUrl(url))
            assertEquals(
                0L,
                HostRateLimit.remainingMillisForUrl("https://gateway.example.test/i/pic/a.jpg"),
                "不同端口独立退避",
            )

            HostRateLimit.recordHeader(url, "3")
            assertEquals(7_000L, HostRateLimit.remainingMillisForUrl(url), "较短的新退避不能覆盖更长截止时间")

            now += 2_500L
            assertEquals(4_500L, HostRateLimit.remainingMillisForUrl(url))

            HostRateLimit.recordResponse("https://edge.example.test/x", 503, headers())
            assertEquals(5_000L, HostRateLimit.remainingMillis("edge.example.test"))

            HostRateLimit.recordResponse(
                "https://challenge.example.test/x",
                403,
                headers("cf-mitigated" to "challenge", "cf-ray" to "8abc-SJC"),
            )
            assertEquals(30_000L, HostRateLimit.remainingMillis("challenge.example.test"))

            HostRateLimit.recordResponse("https://edge2.example.test/x", 524, headers())
            assertEquals(10_000L, HostRateLimit.remainingMillis("edge2.example.test"))

            assertTrue(HostRateLimit.shouldBackoff(429, headers()))
            assertTrue(HostRateLimit.shouldBackoff(503, headers()))
            assertTrue(HostRateLimit.shouldBackoff(403, headers("cf-mitigated" to "challenge")))
            assertTrue(HostRateLimit.shouldBackoff(521, headers()))
            assertTrue(HostRateLimit.shouldBackoff(400, headers(HttpHeaders.RetryAfter to "2")))
            assertFalse(HostRateLimit.shouldBackoff(500, headers()))
            assertFalse(HostRateLimit.shouldBackoff(200, headers()))
            assertFalse(HostRateLimit.shouldBackoff(400, headers()))
        } finally {
            HostRateLimit.resetForTest()
        }
    }

    @Test
    fun `Cloudflare 响应识别与诊断后缀清洗 cf-ray`() {
        val challenge = headers("cf-mitigated" to "Challenge", "cf-ray" to "8ABC123-SJC")
        assertTrue(CloudflareProtection.isChallenge(challenge))
        assertTrue(CloudflareProtection.isBlocked(403, challenge))
        assertEquals("8ABC123-SJC", CloudflareProtection.cfRay(challenge))
        val suffix = CloudflareProtection.diagnosticSuffix(403, challenge)
        assertNotNull(suffix)
        assertTrue(suffix.contains("Cloudflare 验证挑战"))
        assertTrue(suffix.contains("cf-ray=8ABC123-SJC"))

        listOf(520, 521, 522, 523, 524).forEach { status ->
            assertTrue(CloudflareProtection.isEdgeFailure(status))
            assertTrue(CloudflareProtection.isBlocked(status, headers()))
        }
        assertFalse(CloudflareProtection.isEdgeFailure(525))
        val edgeSuffix = CloudflareProtection.diagnosticSuffix(
            524,
            headers("cf-ray" to "invalid ray value"),
        )
        assertTrue(edgeSuffix.contains("Cloudflare 边缘/源站异常"))
        assertFalse(edgeSuffix.contains("invalid ray"))

        assertEquals("（请求过于频繁）", CloudflareProtection.diagnosticSuffix(429, headers()))
        assertEquals("（鉴权失败或缺少权限）", CloudflareProtection.diagnosticSuffix(401, headers()))
        assertEquals("", CloudflareProtection.diagnosticSuffix(500, headers()))
    }
}
