package io.github.weiyongzenqi.unuplayer.core.network

import io.github.weiyongzenqi.unuplayer.core.platform.platformTimeMillis
import io.ktor.http.Headers
import io.ktor.http.HttpHeaders
import io.ktor.http.Url
import kotlinx.coroutines.delay
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlin.time.TimeSource

/**
 * `Retry-After`（RFC 9110 §10.2.3）解析：支持 delta-seconds 与 HTTP-date。
 *
 * 只做纯计算；调用方负责按自己的上限封顶并写入共享退避。HTTP-date 三种历史形态都接受：
 * IMF-fixdate、obsolete RFC 850 与 asctime。默认按 UTC 解析，避免依赖平台时区与 java.time。
 */
internal object RetryAfter {
    private val HTTP_DATE_WHITESPACE = Regex("\\s+")
    private val MONTHS = mapOf(
        "Jan" to 1, "Feb" to 2, "Mar" to 3, "Apr" to 4,
        "May" to 5, "Jun" to 6, "Jul" to 7, "Aug" to 8,
        "Sep" to 9, "Oct" to 10, "Nov" to 11, "Dec" to 12,
    )

    /** 解析成距 [nowEpochMillis] 的毫秒数；无效或缺少值返回 null，已经过去的日期返回 0。 */
    fun parseMillis(value: String?, nowEpochMillis: Long): Long? {
        val raw = value?.trim()?.takeIf { it.isNotEmpty() } ?: return null
        if (raw.all { it in '0'..'9' }) {
            val seconds = raw.toLongOrNull() ?: Long.MAX_VALUE
            val cappedSeconds = seconds.coerceAtLeast(0L).coerceAtMost(Long.MAX_VALUE / 1000L)
            return cappedSeconds * 1000L
        }
        val epochMillis = parseHttpDateMillis(raw) ?: return null
        return (epochMillis - nowEpochMillis).coerceAtLeast(0L)
    }

    /** 毫秒向上取整为秒（不执行 `millis + 999`，避免接近 Long.MAX_VALUE 时溢出）。 */
    fun ceilSeconds(millis: Long): Long {
        val safe = millis.coerceAtLeast(0L)
        return safe / 1000L + if (safe % 1000L == 0L) 0L else 1L
    }

    /** 解析 Retry-After 并向上取整为秒；缺失/非法返回 null。 */
    fun secondsUntil(value: String?, nowEpochMillis: Long): Long? =
        parseMillis(value, nowEpochMillis)?.let(::ceilSeconds)

    /** 有界秒数：缺失/非法用 [defaultSeconds]，结果强制落在 1..[maxSeconds]。 */
    fun boundedSeconds(
        value: String?,
        nowEpochMillis: Long,
        defaultSeconds: Long,
        maxSeconds: Long = 60L,
    ): Long {
        val max = maxSeconds.coerceAtLeast(1L)
        val fallback = defaultSeconds.coerceIn(1L, max)
        val millis = parseMillis(value, nowEpochMillis) ?: return fallback
        return ceilSeconds(millis).coerceIn(1L, max)
    }

    /** 解析 IMF-fixdate / RFC 850 / asctime 为 UTC epoch 毫秒；只接受 GMT 时区。 */
    fun parseHttpDateMillis(raw: String): Long? {
        val tokens = raw.trim().split(HTTP_DATE_WHITESPACE).filter(String::isNotEmpty)
        return when {
            // IMF-fixdate: Sun, 06 Nov 1994 08:49:37 GMT
            tokens.size == 6 && tokens[0].endsWith(',') && tokens[5].equals("GMT", ignoreCase = true) ->
                parseDateParts(dayRaw = tokens[1], monthRaw = tokens[2], yearRaw = tokens[3], timeRaw = tokens[4])
            // RFC 850: Sunday, 06-Nov-94 08:49:37 GMT
            tokens.size == 4 && tokens[0].endsWith(',') && tokens[3].equals("GMT", ignoreCase = true) -> {
                val dateParts = tokens[1].split('-')
                if (dateParts.size != 3) null
                else parseDateParts(dayRaw = dateParts[0], monthRaw = dateParts[1], yearRaw = dateParts[2], timeRaw = tokens[2])
            }
            // asctime: Sun Nov  6 08:49:37 1994
            tokens.size == 5 && !tokens[0].endsWith(',') -> {
                val month = parseMonth(tokens[1]) ?: return null
                val day = tokens[2].toIntOrNull() ?: return null
                val time = parseTime(tokens[3]) ?: return null
                val year = tokens[4].toIntOrNull() ?: return null
                toEpochMillis(year, month, day, time)
            }
            else -> null
        }
    }

    private fun parseDateParts(dayRaw: String, monthRaw: String, yearRaw: String, timeRaw: String): Long? {
        val day = dayRaw.toIntOrNull() ?: return null
        val month = parseMonth(monthRaw) ?: return null
        val year = parseYear(yearRaw) ?: return null
        val time = parseTime(timeRaw) ?: return null
        return toEpochMillis(year, month, day, time)
    }

    private fun parseYear(raw: String): Int? = when {
        raw.length == 4 -> raw.toIntOrNull()
        raw.length == 2 -> raw.toIntOrNull()?.let { y ->
            // RFC 9110: 两位年份 00-69 -> 2000-2069, 70-99 -> 1970-1999。
            if (y in 0..69) 2000 + y else 1900 + y
        }
        else -> null
    }

    private fun parseMonth(raw: String): Int? = MONTHS[raw.lowercase().replaceFirstChar { it.uppercase() }]

    private fun parseTime(raw: String): Triple<Int, Int, Int>? {
        val parts = raw.split(':')
        if (parts.size != 3 || parts.any { it.length != 2 }) return null
        val hour = parts[0].toIntOrNull() ?: return null
        val minute = parts[1].toIntOrNull() ?: return null
        val second = parts[2].toIntOrNull() ?: return null
        if (hour !in 0..23 || minute !in 0..59 || second !in 0..60) return null
        return Triple(hour, minute, second.coerceAtMost(59))
    }

    private fun toEpochMillis(year: Int, month: Int, day: Int, time: Triple<Int, Int, Int>): Long? {
        if (year !in 1970..9999 || month !in 1..12) return null
        val maxDay = daysInMonth(year, month)
        if (day !in 1..maxDay) return null
        val days = daysFromCivil(year, month, day)
        val (hour, minute, second) = time
        return days * MILLIS_PER_DAY + hour * MILLIS_PER_HOUR + minute * MILLIS_PER_MINUTE + second * 1000L
    }

    private fun daysFromCivil(year: Int, month: Int, day: Int): Long {
        // Howard Hinnant civil-from-days 逆变换；纯整数避免 java.time 平台依赖。
        val y = year - if (month <= 2) 1 else 0
        val era = (if (y >= 0) y else y - 399) / 400
        val yoe = y - era * 400
        val mp = month + if (month > 2) -3 else 9
        val doy = (153 * mp + 2) / 5 + day - 1
        val doe = yoe * 365 + yoe / 4 - yoe / 100 + doy
        return era.toLong() * 146097L + doe - 719468L
    }

    private fun isLeapYear(year: Int): Boolean = (year % 4 == 0 && year % 100 != 0) || year % 400 == 0

    private fun daysInMonth(year: Int, month: Int): Int = when (month) {
        1, 3, 5, 7, 8, 10, 12 -> 31
        4, 6, 9, 11 -> 30
        2 -> if (isLeapYear(year)) 29 else 28
        else -> 0
    }

    private const val MILLIS_PER_MINUTE = 60L * 1000L
    private const val MILLIS_PER_HOUR = 60L * MILLIS_PER_MINUTE
    private const val MILLIS_PER_DAY = 24L * MILLIS_PER_HOUR
}

/**
 * 进程级按主机退避表：统一网关/图片/CDN 的 429、Cloudflare 挑战与 503 退避。
 *
 * 使用单调时钟计算 deadline，避免系统时间回拨把等待拉长；不同通道（Bangumi JSON、TMDB、
 * 弹弹play、RemoteImageFetcher、Coil 图片）共用同一张表，任何一条命中退避后其它通道一并
 * 等待。远端头的 HTTP-date 需要墙钟，仅用于把绝对日期换算成秒数。
 */
internal object HostRateLimit {
    private val mutex = Mutex()
    private val deadlineByHost = mutableMapOf<String, Long>()
    private val monotonicOrigin = TimeSource.Monotonic.markNow()
    private var clock: () -> Long = { monotonicOrigin.elapsedNow().inWholeMilliseconds }

    const val MAX_BACKOFF_SECONDS = 60L
    const val DEFAULT_BACKOFF_SECONDS = 30L

    /** 提取 host[:port] 作为桶键；无法解析返回 null。 */
    fun hostKey(url: String?): String? {
        val raw = url?.trim()?.takeIf { it.isNotEmpty() } ?: return null
        val parsed = runCatching { Url(raw) }.getOrNull() ?: return null
        val host = parsed.host.lowercase().takeIf { it.isNotBlank() } ?: return null
        val port = parsed.port
        return if (port == parsed.protocol.defaultPort) host else "$host:$port"
    }

    /** 进入请求前等待该主机退避到期；等待期间可被取消。 */
    suspend fun awaitUrl(url: String?) = awaitHost(hostKey(url))

    suspend fun awaitHost(host: String?) {
        val key = host?.trim()?.lowercase()?.takeIf { it.isNotEmpty() } ?: return
        while (true) {
            val remaining = mutex.withLock {
                ((deadlineByHost[key] ?: 0L) - clock()).coerceAtLeast(0L)
            }
            if (remaining == 0L) return
            delay(remaining.coerceAtMost(MAX_BACKOFF_SECONDS * 1000L))
        }
    }

    /** 失败响应：429/503、Cloudflare 挑战或 52x、或带 Retry-After 的 4xx/5xx 时写入共享退避。 */
    suspend fun recordResponse(url: String?, statusCode: Int, headers: Headers) {
        if (!shouldBackoff(statusCode, headers)) return
        val defaultSeconds = when {
            statusCode == 503 -> 5L
            statusCode in 520..524 -> 10L
            else -> DEFAULT_BACKOFF_SECONDS
        }
        recordHeader(url, headers[HttpHeaders.RetryAfter], defaultSeconds, MAX_BACKOFF_SECONDS)
    }

    /** 直接按头值记录（也用于经注入 HttpClient 的单元测试）；不合法头按默认秒数。 */
    suspend fun recordHeader(
        url: String?,
        retryAfterHeader: String?,
        defaultSeconds: Long = DEFAULT_BACKOFF_SECONDS,
        maxSeconds: Long = MAX_BACKOFF_SECONDS,
    ) {
        val host = hostKey(url) ?: return
        val seconds = RetryAfter.boundedSeconds(
            value = retryAfterHeader,
            nowEpochMillis = platformTimeMillis(),
            defaultSeconds = defaultSeconds,
            maxSeconds = maxSeconds,
        )
        val waitMillis = seconds * 1000L
        mutex.withLock {
            val now = clock()
            if (deadlineByHost.size > 64) deadlineByHost.entries.removeAll { it.value <= now }
            val deadline = now + waitMillis
            deadlineByHost[host] = maxOf(deadlineByHost[host] ?: 0L, deadline)
        }
    }

    /** 该主机剩余退避毫秒（未命中返回 0）；供 UI/日志/测试查询，不阻塞。 */
    suspend fun remainingMillis(host: String?): Long {
        val key = host?.trim()?.lowercase()?.takeIf { it.isNotEmpty() } ?: return 0L
        return mutex.withLock {
            ((deadlineByHost[key] ?: 0L) - clock()).coerceAtLeast(0L)
        }
    }

    suspend fun remainingMillisForUrl(url: String?): Long = remainingMillis(hostKey(url))

    internal fun shouldBackoff(statusCode: Int, headers: Headers): Boolean =
        statusCode == 429 ||
            statusCode == 503 ||
            CloudflareProtection.isBlocked(statusCode, headers) ||
            (statusCode >= 400 && !headers[HttpHeaders.RetryAfter].isNullOrBlank())

    /** 仅供测试注入可控时钟并清空退避表。 */
    internal suspend fun resetForTest(newClock: (() -> Long)? = null) {
        mutex.withLock {
            deadlineByHost.clear()
            clock = newClock ?: { monotonicOrigin.elapsedNow().inWholeMilliseconds }
        }
    }
}
