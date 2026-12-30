package io.github.weiyongzenqi.unuplayer.bangumi.comment

import io.github.weiyongzenqi.unuplayer.core.platform.platformTimeMillis
import io.github.weiyongzenqi.unuplayer.webdav.createStrictHttpClient
import io.github.weiyongzenqi.unuplayer.bangumi.ImageKind
import io.github.weiyongzenqi.unuplayer.bangumi.withImageRedirects
import io.github.weiyongzenqi.unuplayer.core.network.isCompleteFileResponse
import io.ktor.client.statement.bodyAsChannel
import io.ktor.http.HttpHeaders
import io.ktor.utils.io.ByteReadChannel
import io.ktor.utils.io.readAvailable
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext

object BangumiAvatarRepository {
    private val httpClient by lazy(::createStrictHttpClient)
    private val cache = CommentMemoryCache<String, ByteArray>(
        ttlMillis = AVATAR_CACHE_TTL_MILLIS,
        maxEntries = AVATAR_CACHE_MAX_ENTRIES,
        nowMillis = ::platformTimeMillis,
    )

    suspend fun load(url: String): ByteArray = withContext(Dispatchers.IO) {
        cache.getOrLoad(url, refresh = false) {
            httpClient.withImageRedirects(url, ImageKind.AVATAR, maxRedirects = 4) { response ->
                if (!response.isCompleteFileResponse) {
                    response.bodyAsChannel().cancel(null)
                    throw BangumiAvatarException("头像请求失败：HTTP ${response.status.value}")
                }
                val contentType = response.headers[HttpHeaders.ContentType].orEmpty().substringBefore(';').lowercase()
                if (!contentType.startsWith("image/")) {
                    response.bodyAsChannel().cancel(null)
                    throw BangumiAvatarException("头像响应不是图片")
                }
                val declaredLength = response.headers[HttpHeaders.ContentLength]?.toLongOrNull()
                if (declaredLength != null && declaredLength > MAX_AVATAR_BYTES) {
                    response.bodyAsChannel().cancel(null)
                    throw BangumiAvatarException("头像响应超过大小上限")
                }
                readLimitedAvatar(response.bodyAsChannel())
            }
        }
    }
}

private suspend fun readLimitedAvatar(channel: ByteReadChannel): ByteArray = try {
    readLimitedImageBytes(channel, MAX_AVATAR_BYTES)
} catch (_: ImageBytesLimitExceededException) {
    throw BangumiAvatarException("头像响应超过大小上限")
}

/**
 * 限长读取图片响应体(头像与评论内容图片共用):
 * 采用 16 KiB 起按需扩展的缓冲, readAvailable 循环读取; 实际读到超过 maxBytes 抛 [ImageBytesLimitExceededException],
 * 最后 cancel 通道。
 */
internal suspend fun readLimitedImageBytes(channel: ByteReadChannel, maxBytes: Int): ByteArray = try {
    var bytes = ByteArray(minOf(maxBytes + 1, 16 * 1024))
    var total = 0
    while (total <= maxBytes) {
        if (total == bytes.size) bytes = bytes.copyOf(minOf(maxBytes + 1, bytes.size * 2))
        val read = channel.readAvailable(bytes, total, bytes.size - total)
        if (read <= 0) break
        total += read
    }
    if (total > maxBytes) throw ImageBytesLimitExceededException()
    check(total > 0) { "图片内容为空" }
    if (total == bytes.size) bytes else bytes.copyOf(total)
} finally {
    channel.cancel(null)
}

internal class ImageBytesLimitExceededException : Exception()

private class BangumiAvatarException(message: String) : Exception(message)

private const val MAX_AVATAR_BYTES = 256 * 1024
private const val AVATAR_CACHE_MAX_ENTRIES = 64
private const val AVATAR_CACHE_TTL_MILLIS = 30L * 60L * 1000L
