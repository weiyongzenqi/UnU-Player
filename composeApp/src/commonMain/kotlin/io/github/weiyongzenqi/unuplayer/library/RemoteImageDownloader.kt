package io.github.weiyongzenqi.unuplayer.library

import io.github.weiyongzenqi.unuplayer.core.coroutines.runSuspendCatching
import io.github.weiyongzenqi.unuplayer.core.network.CloudflareProtection
import io.github.weiyongzenqi.unuplayer.core.network.HostRateLimit
import io.github.weiyongzenqi.unuplayer.platform.AppLogger
import io.github.weiyongzenqi.unuplayer.platform.LogLevel
import io.github.weiyongzenqi.unuplayer.webdav.createStrictHttpClient
import io.ktor.client.HttpClient
import io.github.weiyongzenqi.unuplayer.core.network.FileRedirectException
import io.github.weiyongzenqi.unuplayer.core.network.resolveFileRedirect
import io.github.weiyongzenqi.unuplayer.bangumi.ImageKind
import io.github.weiyongzenqi.unuplayer.bangumi.withImageRedirects
import io.github.weiyongzenqi.unuplayer.core.network.isCompleteFileResponse
import io.ktor.client.statement.bodyAsChannel
import io.ktor.http.HttpHeaders
import io.ktor.utils.io.ByteReadChannel
import io.ktor.utils.io.readAvailable

// 在线刮削远程图片下载(commonMain 接口)。
//
// 弹弹 imageUrl / Bangumi images 是外网 http URL, 现有 MediaSource.downloadToFile 是
// 媒体源内路径下载(WebDAV/SAF), 不能直接下载外网图, 本接口是独立通道(见
// .claude/plans/online-scraping-2026-08-06.md 5.2.3 节)。
// 平台实现把图片下载到海报缓存稳定子目录(online-scrape/libraryId-hash(showPath)),
// 返回本地绝对路径，只写 ScrapedOnlineMeta；显示层以 LOCAL_FILE 显式直读，不污染 NFO 媒体源字段。
interface RemoteImageDownloader {
    /**
     * 通用远程图片下载: 下载到海报缓存稳定子目录(online-scrape/<libraryId>-<showPath>/<fileName>),
     * 返回本地绝对路径; null=失败(已记日志, 调用方跳过)。
     * 季照/TMDB 头图(backdrop)/剧集剧照(still)统一走此通道。
     * @param fileName 缓存文件名(如 "season1.jpg" / "backdrop.jpg" / "s1e5.jpg"; 调用方保证安全字符)。
     */
    suspend fun downloadImage(
        libraryId: Long,
        showPath: String,
        fileName: String,
        remoteUrl: String,
    ): String?

    /**
     * 季照下载(Bangumi/弹弹在线源): 文件名 season<N>.jpg。
     * 默认委托 [downloadImage], 平台实现只需实现通用通道。
     */
    suspend fun downloadSeasonPoster(
        libraryId: Long,
        showPath: String,
        seasonNumber: Int,
        remoteUrl: String,
    ): String? = downloadImage(libraryId, showPath, "season$seasonNumber.jpg", remoteUrl)
}

// 在线刮削季照的稳定缓存子目录键: 不随 title 变(刮削改 title 后已下载文件不孤儿化),
// 两端(android/desktop)共用同公式, 保证显示与下载路径一致。
fun onlineScrapeCacheKey(libraryId: Long, showPath: String): String =
    "online-scrape/${libraryId}-${sanitizeFileName(showPath)}"

// 远程图片 HTTP 获取(commonMain, 借鉴 BangumiAvatarRepository):
// GET + content-type image/* 校验 + 大小上限, 返回 ByteArray; 失败返回 null(不抛)。
// 共享进程级 client(createStrictHttpClient 同源 TLS 策略)。图片通常几十到几百 KB,
// 一次性加载可接受; 校验在写盘前完成, 防坏图/超限落缓存。
object RemoteImageFetcher {

    // 进程级共享 strict client; 测试可注入替代(共享单例会被 DanmakuNetworkLifecycleTest 关闭且不重建)。
    private val httpClientDelegate by lazy(::createStrictHttpClient)

    @Volatile
    private var testHttpClient: HttpClient? = null

    private val httpClient: HttpClient
        get() = testHttpClient ?: httpClientDelegate

    /** 仅供测试: 注入替代 HTTP 客户端; 传 null 恢复进程级共享单例。 */
    internal fun setHttpClientForTest(client: HttpClient?) {
        testHttpClient = client
    }

    /** 单次图片获取结果: 成功带字节, 失败带分类原因(日志可见化, 不再一律静默 null)。 */
    sealed interface ImageFetchOutcome {
        data class Success(val bytes: ByteArray) : ImageFetchOutcome
        data class Failure(val reason: Reason) : ImageFetchOutcome

        /** 失败原因分类, [description] 为可直接进日志的中文短语。 */
        sealed interface Reason {
            val description: String

            /** 网络层异常(连接失败/中断等), 带异常类名。 */
            data class NetworkError(val errorClass: String) : Reason {
                override val description: String get() = "网络异常($errorClass)"
            }

            /** 非 2xx HTTP 状态(3xx 重定向另见 [RedirectError])。 */
            data class HttpError(val statusCode: Int) : Reason {
                override val description: String get() = "HTTP $statusCode"
            }

            /** Cloudflare 挑战/边缘异常：停止自动重试并带 cf-ray 排障。 */
            data class CloudflareBlocked(val statusCode: Int, val cfRay: String?) : Reason {
                override val description: String
                    get() = "Cloudflare拦截(HTTP $statusCode${cfRay?.let { ", cf-ray=$it" }.orEmpty()})"
            }

            /** 响应 Content-Type 不是 image 开头, 带实际类型。 */
            data class NotImageType(val contentType: String) : Reason {
                override val description: String get() = "非图片类型($contentType)"
            }

            /** 声明长度或实际读取字节数超过 maxBytes 上限。 */
            data object ExceededSizeLimit : Reason {
                override val description: String get() = "超过大小上限"
            }

            /** 重定向 Location 缺失/非法或次数超限。 */
            data class RedirectError(val detail: String) : Reason {
                override val description: String get() = "重定向$detail"
            }

            /** 响应体读取失败(空响应体等)。 */
            data object ReadFailed : Reason {
                override val description: String get() = "读取失败(空响应体)"
            }
        }
    }

    suspend fun fetchImage(url: String, maxBytes: Long = DEFAULT_MAX_IMAGE_BYTES): ByteArray? =
        when (val outcome = fetchImageDetailed(url, maxBytes)) {
            is ImageFetchOutcome.Success -> outcome.bytes
            is ImageFetchOutcome.Failure -> null
        }

    /** 带失败原因的图片获取(原 [fetchImage] 委托本方法, 行为不变)。 */
    suspend fun fetchImageDetailed(url: String, maxBytes: Long = DEFAULT_MAX_IMAGE_BYTES): ImageFetchOutcome {
        val effectiveMaxBytes = maxBytes.coerceAtMost(MAX_IMAGE_BYTES)
        if (effectiveMaxBytes <= 0L) {
            return ImageFetchOutcome.Failure(ImageFetchOutcome.Reason.ExceededSizeLimit)
        }
        return runSuspendCatching {
            httpClient.withImageRedirects(url, ImageKind.POSTER, MAX_REDIRECTS) { response ->
                if (!response.isCompleteFileResponse) {
                    val status = response.status.value
                    val headers = response.headers
                    response.bodyAsChannel().cancel(null)
                    HostRateLimit.recordResponse(response.call.request.url.toString(), status, headers)
                    if (CloudflareProtection.isBlocked(status, headers)) {
                        return@withImageRedirects ImageFetchOutcome.Failure(
                            ImageFetchOutcome.Reason.CloudflareBlocked(
                                statusCode = status,
                                cfRay = CloudflareProtection.cfRay(headers),
                            ),
                        )
                    }
                    return@withImageRedirects ImageFetchOutcome.Failure(ImageFetchOutcome.Reason.HttpError(status))
                }
                val contentType = response.headers[HttpHeaders.ContentType].orEmpty().substringBefore(';').lowercase()
                if (!contentType.startsWith("image/")) {
                    response.bodyAsChannel().cancel(null)
                    return@withImageRedirects ImageFetchOutcome.Failure(ImageFetchOutcome.Reason.NotImageType(contentType))
                }
                val declaredLength = response.headers[HttpHeaders.ContentLength]?.toLongOrNull()
                if (declaredLength != null && declaredLength > effectiveMaxBytes) {
                    response.bodyAsChannel().cancel(null)
                    return@withImageRedirects ImageFetchOutcome.Failure(ImageFetchOutcome.Reason.ExceededSizeLimit)
                }
                when (val body = readLimitedImage(response.bodyAsChannel(), effectiveMaxBytes)) {
                    is BodyReadResult.Ok -> ImageFetchOutcome.Success(body.bytes)
                    BodyReadResult.Oversize -> ImageFetchOutcome.Failure(ImageFetchOutcome.Reason.ExceededSizeLimit)
                    BodyReadResult.Empty -> ImageFetchOutcome.Failure(ImageFetchOutcome.Reason.ReadFailed)
                }
            }
        }.getOrElse { error ->
            val reason = if (error is FileRedirectException) {
                ImageFetchOutcome.Reason.RedirectError(error.message.orEmpty())
            } else {
                ImageFetchOutcome.Reason.NetworkError(error::class.simpleName ?: "未知异常")
            }
            ImageFetchOutcome.Failure(reason)
        }
    }

    // === 图片 CDN 限流退避（委托进程级 HostRateLimit） ===
    // 与网关 JSON、Coil 图片共用同一张按主机退避表；按 host[:port] 区分主机，
    // image.tmdb.org 的 429 不会拖慢网关 /i 等其它 CDN。

    /** 指定主机(host[:port] 或 URL)的图片限流退避剩余毫秒; 未在退避期返回 0。 */
    suspend fun rateLimitBackoffRemainingMs(host: String?): Long =
        HostRateLimit.remainingMillis(HostRateLimit.hostKey(host) ?: host)

    /** 按图片 URL 目标主机的退避剩余毫秒(URL 无法解析返回 0)。 */
    suspend fun rateLimitBackoffRemainingMsForUrl(url: String): Long =
        HostRateLimit.remainingMillisForUrl(url)

    /** 仅供测试: 清除进程级限流退避状态, 防止跨测试污染。 */
    internal suspend fun resetRateLimitBackoffForTest() {
        HostRateLimit.resetForTest()
    }

    internal fun resolveRedirect(baseUrl: String, location: String?): String? =
        resolveFileRedirect(baseUrl, location)

    /** 响应体受控读取结果: Ok / 超限 / 空。 */
    private sealed interface BodyReadResult {
        data class Ok(val bytes: ByteArray) : BodyReadResult
        data object Oversize : BodyReadResult
        data object Empty : BodyReadResult
    }

    private suspend fun readLimitedImage(channel: ByteReadChannel, maxBytes: Long): BodyReadResult {
        try {
            // 从 64KiB 起按需倍增，主体缓冲最多到 limit；额外 1 字节用独立探针判断超限，
            // 避免刚好 32MiB 时为 limit+1 再复制一整块大数组。
            if (maxBytes <= 0L) return BodyReadResult.Oversize
            val cap = maxBytes.toInt()
            var bytes = ByteArray(minOf(INITIAL_IMAGE_READ_BUFFER_SIZE, cap))
            var total = 0
            while (total < cap) {
                if (total == bytes.size) {
                    val expandedSize = (bytes.size * 2).coerceAtMost(cap)
                    bytes = bytes.copyOf(expandedSize)
                }
                val read = channel.readAvailable(bytes, total, bytes.size - total)
                if (read <= 0) break
                total += read
            }
            if (total == cap) {
                val probe = ByteArray(1)
                if (channel.readAvailable(probe, 0, 1) > 0) return BodyReadResult.Oversize
            }
            if (total == 0) return BodyReadResult.Empty
            return BodyReadResult.Ok(if (total == bytes.size) bytes else bytes.copyOf(total))
        } finally {
            channel.cancel(null)
        }
    }

    private const val DEFAULT_MAX_IMAGE_BYTES = 4L * 1024L * 1024L
    private const val MAX_IMAGE_BYTES = 32L * 1024L * 1024L
    private const val INITIAL_IMAGE_READ_BUFFER_SIZE = 64 * 1024
    private const val MAX_REDIRECTS = 3
    private const val HTTP_TOO_MANY_REQUESTS = 429
}

/**
 * 在线图片下载失败日志(两平台下载器共用, 成功不记防噪声):
 * `在线图片下载失败 原因=<reason>`; 命中 429 时额外附退避剩余毫秒。
 */
internal suspend fun logFetchFailure(
    logger: AppLogger?,
    reason: RemoteImageFetcher.ImageFetchOutcome.Reason,
    remoteUrl: String,
) {
    if (logger == null) return
    val rateLimitNote = if (
        (reason is RemoteImageFetcher.ImageFetchOutcome.Reason.HttpError &&
            reason.statusCode == HTTP_TOO_MANY_REQUESTS) ||
        reason is RemoteImageFetcher.ImageFetchOutcome.Reason.CloudflareBlocked
    ) {
        val remaining = RemoteImageFetcher.rateLimitBackoffRemainingMsForUrl(remoteUrl)
        ", 限流退避剩余=${remaining}ms"
    } else {
        ""
    }
    logger.appEvent(
        "online-image",
        "在线图片下载失败 原因=<${reason.description}>$rateLimitNote",
        LogLevel.WARN,
    )
}

private const val HTTP_TOO_MANY_REQUESTS = 429
