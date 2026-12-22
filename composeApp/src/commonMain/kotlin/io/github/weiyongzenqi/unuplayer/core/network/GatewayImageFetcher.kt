package io.github.weiyongzenqi.unuplayer.core.network

import coil3.decode.ImageSource
import coil3.fetch.FetchResult
import coil3.fetch.Fetcher
import coil3.fetch.SourceFetchResult
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.Semaphore
import okio.Buffer
import okio.BufferedSource
import okio.Source
import okio.Timeout
import okio.buffer

/** 网关图片请求的全局有界并发（JSON 请求不受此闸限制；不新建线程池）。 */
internal object GatewayImageConcurrency {
    private val semaphore = Semaphore(MAX_CONCURRENT_REQUESTS)

    suspend fun acquire() = semaphore.acquire()
    fun release() = semaphore.release()

    suspend fun <T> withPermit(block: suspend () -> T): T {
        acquire()
        try {
            return block()
        } finally {
            release()
        }
    }

    const val MAX_CONCURRENT_REQUESTS = 4
}

/** 把并发许可挂到响应源生命周期：解码器读完/关闭 source 才释放，而不是只包住响应头获取。 */
private class PermitHoldingSource(
    private val delegate: BufferedSource,
    private val owner: ImageSource,
    private val releasePermit: () -> Unit,
) : Source {
    private val closeMutex = Mutex()
    private var released = false

    override fun read(sink: Buffer, byteCount: Long): Long = delegate.read(sink, byteCount)

    override fun timeout(): Timeout = delegate.timeout()

    override fun close() {
        if (!closeMutex.tryLock()) return
        try {
            if (released) return
            try {
                owner.close()
            } finally {
                released = true
                releasePermit()
            }
        } finally {
            closeMutex.unlock()
        }
    }
}

/** 给 Coil 网关图片 Fetcher 套上主机退避等待与全局并发上限；外部域名不经过本类。 */
internal class GatewayImageFetcher(
    private val delegate: Fetcher,
    private val url: String,
) : Fetcher {
    override suspend fun fetch(): FetchResult? {
        HostRateLimit.awaitUrl(url)
        GatewayImageConcurrency.acquire()
        var permitHandedOff = false
        try {
            val result = delegate.fetch()
            if (result is SourceFetchResult && result.source.fileOrNull() == null) {
                val originalSource = result.source
                val wrappedSource = PermitHoldingSource(
                    delegate = originalSource.source(),
                    owner = originalSource,
                ) { GatewayImageConcurrency.release() }.buffer()
                val wrapped = SourceFetchResult(
                    ImageSource(wrappedSource, originalSource.fileSystem, originalSource.metadata),
                    result.mimeType,
                    result.dataSource,
                )
                permitHandedOff = true
                return wrapped
            }
            return result
        } finally {
            if (!permitHandedOff) GatewayImageConcurrency.release()
        }
    }
}
