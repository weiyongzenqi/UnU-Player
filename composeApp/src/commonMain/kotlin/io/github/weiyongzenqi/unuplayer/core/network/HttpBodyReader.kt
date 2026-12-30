package io.github.weiyongzenqi.unuplayer.core.network

import io.ktor.utils.io.ByteReadChannel
import io.ktor.utils.io.readAvailable
import io.github.weiyongzenqi.unuplayer.util.Crypto
import io.github.weiyongzenqi.unuplayer.util.resolveRangeTotalSize
import io.ktor.client.HttpClient
import io.ktor.client.statement.bodyAsChannel
import io.ktor.http.HttpHeaders

private const val HASH_PREFIX_BYTES = 16 * 1024 * 1024

/** 只在拿到从零开始的完整前缀时匹配。Range 被忽略时依旧按上限提前结束。 */
internal suspend fun HttpClient.hashRemotePrefix(
    url: String,
    headers: Map<String, String>,
    allowCredentials: (String) -> Boolean = { true },
    guard: (String) -> Boolean = { true },
): Pair<Long, String>? = withFileRedirects(
    url, headers, "bytes=0-${HASH_PREFIX_BYTES - 1}", allowCredentials, guard,
) { response ->
    val channel = response.bodyAsChannel()
    try {
        val range = response.headers[HttpHeaders.ContentRange]
        val length = response.headers[HttpHeaders.ContentLength]
        val size = resolveRangeTotalSize(range, length)?.takeIf { it > 0L } ?: return@withFileRedirects null
        val expected = minOf(size, HASH_PREFIX_BYTES.toLong()).toInt()
        when (response.status.value) {
            200 -> if (range != null) return@withFileRedirects null
            206 -> {
                if (!range.equals("bytes 0-${expected - 1}/$size", ignoreCase = true)) return@withFileRedirects null
                if (length != null && length.toLongOrNull() != expected.toLong()) return@withFileRedirects null
            }
            else -> return@withFileRedirects null
        }
        size to hashPrefixMd5AndCancel(channel, expected, requireFullPrefix = true)
    } finally {
        channel.cancel(null)
    }
}

/**
 * 流式读取最多 [limit] 字节并计算 MD5(32 位小写 hex), 始终取消未消费的响应体。
 *
 * 与"整块 ByteArray(limit) 读完再整体摘要"不同: 按 1MB 分块 update、末次 digest,
 * 峰值内存仅单块缓冲(旧实现对 16MB 前缀整块分配)。分块粒度与本地哈希
 * (DanmakuHash 各端实现)一致, 同一文件本地/远程算出的哈希相同。
 * Range 被服务端忽略(返回完整文件)时也只读 [limit] 字节即取消, 避免继续下载完整响应。
 */
internal suspend fun hashPrefixMd5AndCancel(
    channel: ByteReadChannel,
    limit: Int,
    requireFullPrefix: Boolean = false,
): String {
    require(limit >= 0) { "limit must be non-negative" }
    return try {
        val accumulator = Crypto.md5Accumulator()
        val buffer = ByteArray(minOf(limit, 1024 * 1024))
        var remaining = limit
        while (remaining > 0) {
            val read = channel.readAvailable(buffer, 0, minOf(buffer.size, remaining))
            if (read <= 0) break // EOF(文件 < limit)
            accumulator.update(buffer, 0, read)
            remaining -= read
        }
        check(!requireFullPrefix || remaining == 0) { "远程文件前缀不完整" }
        accumulator.hexDigest()
    } finally {
        channel.cancel(null)
    }
}
