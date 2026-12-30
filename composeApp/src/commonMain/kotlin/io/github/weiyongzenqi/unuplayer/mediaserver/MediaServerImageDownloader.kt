package io.github.weiyongzenqi.unuplayer.mediaserver

import io.github.weiyongzenqi.unuplayer.core.network.isCompleteFileResponse
import io.github.weiyongzenqi.unuplayer.core.network.withFileRedirects
import io.github.weiyongzenqi.unuplayer.core.platform.PlatformFile
import io.github.weiyongzenqi.unuplayer.core.platform.deletePlatformFile
import io.github.weiyongzenqi.unuplayer.core.platform.openPlatformFileOutputStream
import io.github.weiyongzenqi.unuplayer.webdav.createHttpClient
import io.ktor.client.HttpClient
import io.ktor.client.statement.bodyAsChannel
import io.ktor.http.HttpHeaders
import io.ktor.utils.io.readAvailable
import kotlinx.coroutines.CancellationException

internal fun interface MediaServerImageDownloader {
    suspend fun download(request: MediaServerImageRequest, destination: PlatformFile): Boolean
}

/** 图片和字幕共用受控文件传输，不借用 mpv 的直放目标或其临时请求头。 */
internal suspend fun MediaServerResourcePolicy.downloadFile(
    url: String,
    headers: Map<String, String>,
    destination: PlatformFile,
    limit: Long,
    client: HttpClient = createHttpClient(),
): Boolean {
    var complete = false
    try {
        if (!guard(url) || !allowCredentials(url)) return false
        complete = client.withFileRedirects(url, headers, allowCredentials = ::allowCredentials, guard = ::guard) { response ->
            val channel = response.bodyAsChannel()
            try {
                val length = response.headers[HttpHeaders.ContentLength]?.toLongOrNull()
                val type = response.headers[HttpHeaders.ContentType]?.substringBefore(';')?.trim()
                if (!response.isCompleteFileResponse || length != null && length !in 1L..limit ||
                    type.equals("text/html", true) || type.equals("application/json", true)
                ) return@withFileRedirects false

                val buffer = ByteArray(BUFFER_SIZE)
                var total = 0L
                val output = openPlatformFileOutputStream(destination.path)
                try {
                    while (true) {
                        val read = channel.readAvailable(buffer)
                        if (read < 0) break
                        if (total > limit - read) return@withFileRedirects false
                        output.write(buffer, 0, read)
                        total += read
                    }
                } finally {
                    output.close()
                }
                total > 0 && (length == null || length == total)
            } finally {
                channel.cancel(null)
            }
        }
        return complete
    } catch (cancelled: CancellationException) {
        throw cancelled
    } catch (_: Exception) {
        return false
    } finally {
        if (!complete) runCatching { deletePlatformFile(destination.path) }
    }
}

internal class KtorMediaServerImageDownloader(
    baseHttpClient: HttpClient = createHttpClient(),
    private val maxImageBytes: Long = DEFAULT_MAX_IMAGE_BYTES,
) : MediaServerImageDownloader, AutoCloseable {
    private val httpClient = baseHttpClient.config {
        followRedirects = false
    }

    init {
        require(maxImageBytes > 0L) { "图片响应上限必须大于 0" }
    }

    override suspend fun download(
        request: MediaServerImageRequest,
        destination: PlatformFile,
    ): Boolean = request.resourcePolicy.downloadFile(request.url, request.headers, destination, maxImageBytes, httpClient)

    override fun close() {
        httpClient.close()
    }
}

private val sharedMediaServerImageDownloaderDelegate = lazy { KtorMediaServerImageDownloader() }

internal val sharedMediaServerImageDownloader: MediaServerImageDownloader
    get() = sharedMediaServerImageDownloaderDelegate.value

internal fun closeSharedMediaServerImageDownloader() {
    if (sharedMediaServerImageDownloaderDelegate.isInitialized()) {
        sharedMediaServerImageDownloaderDelegate.value.close()
    }
}

private const val BUFFER_SIZE = 64 * 1024
private const val DEFAULT_MAX_IMAGE_BYTES = 16L * 1024L * 1024L
