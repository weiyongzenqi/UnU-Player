package io.github.weiyongzenqi.unuplayer.bangumi.comment

import io.github.weiyongzenqi.unuplayer.core.platform.platformTimeMillis
import io.github.weiyongzenqi.unuplayer.webdav.createStrictHttpClient
import io.ktor.client.HttpClient
import io.github.weiyongzenqi.unuplayer.bangumi.ImageKind
import io.github.weiyongzenqi.unuplayer.bangumi.withImageRedirects
import io.github.weiyongzenqi.unuplayer.core.network.isCompleteFileResponse
import io.ktor.client.statement.bodyAsChannel
import io.ktor.http.HttpHeaders
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.async
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.sync.withPermit

/**
 * 评论/吐槽/讨论正文内联图片(表情包 gif、[img])加载仓库。
 * - per-URL 单飞 + 全局并发闸门(Semaphore 4);
 * - 下载任务由仓库级 supervisor 持有, 列表项离开视口不会取消已开始的请求;
 * - 手动跟随最多 [MAX_CONTENT_IMAGE_REDIRECTS] 次重定向, 每跳重新执行图片 URL 策略;
 * - 失败不缓存, TTL 10 分钟 / 32 条 / 总字节 ≤ 16MB / 单张 ≤ 2MB。
 */
internal class BangumiContentImageRepository(
    private val httpClient: HttpClient = createStrictHttpClient(),
    private val ttlMillis: Long = CONTENT_IMAGE_CACHE_TTL_MILLIS,
    private val maxEntries: Int = 32,
    private val nowMillis: () -> Long = ::platformTimeMillis,
) {
    private val cache = CommentMemoryCache<ContentImageKey, ByteArray>(
        ttlMillis = ttlMillis,
        maxEntries = maxEntries,
        maxWeight = MAX_CONTENT_IMAGE_CACHE_BYTES.toLong(),
        weightOf = { it.size.toLong() },
        nowMillis = nowMillis,
    )
    private val loadSlots = Semaphore(4)
    private val loaderScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val loadMutex = Mutex()
    private val activeLoads = mutableMapOf<ContentImageKey, Deferred<ByteArray>>()

    suspend fun load(url: String, allowedHosts: Set<String> = DEFAULT_ALLOWED_IMAGE_HOSTS): ByteArray {
        val key = ContentImageKey(url, allowedHosts.sorted())
        val deferred = loadMutex.withLock {
            activeLoads[key] ?: loaderScope.async {
                try {
                    cache.getOrLoad(key, refresh = false) {
                        // 只限制真正成为 getOrLoad leader 的 fetch; 缓存命中和单飞跟随者不占槽位。
                        loadSlots.withPermit { fetchFollowingRedirects(url, allowedHosts) }
                    }
                } finally {
                    loadMutex.withLock { activeLoads.remove(key) }
                }
            }.also { activeLoads[key] = it }
        }
        // await 对调用方可取消, 但不会取消仓库级下载任务; 滚出 LazyColumn 后仍能完成并进入缓存。
        return deferred.await()
    }

    suspend fun shouldRestore(url: String, allowedHosts: Set<String>): Boolean {
        val key = ContentImageKey(url, allowedHosts.sorted())
        return cache.contains(key) || loadMutex.withLock { activeLoads.containsKey(key) }
    }

    suspend fun invalidate(url: String, allowedHosts: Set<String>) {
        cache.invalidate(ContentImageKey(url, allowedHosts.sorted()))
    }

    private suspend fun fetchFollowingRedirects(url: String, allowedHosts: Set<String>): ByteArray {
        return httpClient.withImageRedirects(url, ImageKind.CONTENT, MAX_CONTENT_IMAGE_REDIRECTS, allowedHosts) { response ->
            if (!response.isCompleteFileResponse) {
                response.bodyAsChannel().cancel(null)
                throw BangumiContentImageException("内容图片请求失败：HTTP ${response.status.value}")
            }
            val contentType = response.headers[HttpHeaders.ContentType].orEmpty().substringBefore(';').lowercase()
            if (!contentType.startsWith("image/")) {
                response.bodyAsChannel().cancel(null)
                throw BangumiContentImageException("内容图片响应不是图片")
            }
            val declaredLength = response.headers[HttpHeaders.ContentLength]?.toLongOrNull()
            if (declaredLength != null && declaredLength > MAX_CONTENT_IMAGE_BYTES) {
                response.bodyAsChannel().cancel(null)
                throw BangumiContentImageException("内容图片响应超过大小上限")
            }
            try {
                readLimitedImageBytes(response.bodyAsChannel(), MAX_CONTENT_IMAGE_BYTES)
            } catch (_: ImageBytesLimitExceededException) {
                throw BangumiContentImageException("内容图片响应超过大小上限")
            }
        }
    }
}

private data class ContentImageKey(val url: String, val allowedHosts: List<String>)

private class BangumiContentImageException(message: String) : Exception(message)

private const val MAX_CONTENT_IMAGE_BYTES = 2 * 1024 * 1024
private const val MAX_CONTENT_IMAGE_CACHE_BYTES = 16 * 1024 * 1024
private const val MAX_CONTENT_IMAGE_REDIRECTS = 4
private const val CONTENT_IMAGE_CACHE_TTL_MILLIS = 10L * 60L * 1000L

private val DEFAULT_ALLOWED_IMAGE_HOSTS = setOf("lain.bgm.tv")

private val sharedBangumiContentImageRepository by lazy { BangumiContentImageRepository() }

/** 加载 Bangumi 评论正文内联图片(表情包/[img]), 走进程级共享单例(缓存 + 并发闸门)。 */
internal suspend fun loadBangumiContentImage(
    url: String,
    allowedHosts: Set<String> = DEFAULT_ALLOWED_IMAGE_HOSTS,
): ByteArray = sharedBangumiContentImageRepository.load(url, allowedHosts)

internal suspend fun shouldRestoreBangumiContentImage(url: String, allowedHosts: Set<String>): Boolean =
    sharedBangumiContentImageRepository.shouldRestore(url, allowedHosts)

internal suspend fun invalidateBangumiContentImage(url: String, allowedHosts: Set<String>) =
    sharedBangumiContentImageRepository.invalidate(url, allowedHosts)
