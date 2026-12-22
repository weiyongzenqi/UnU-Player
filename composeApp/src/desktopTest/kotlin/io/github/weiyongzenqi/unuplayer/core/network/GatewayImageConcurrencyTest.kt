package io.github.weiyongzenqi.unuplayer.core.network

import coil3.decode.DataSource
import coil3.decode.ImageSource
import coil3.fetch.FetchResult
import coil3.fetch.Fetcher
import coil3.fetch.SourceFetchResult
import io.ktor.client.HttpClient
import io.ktor.client.engine.okhttp.OkHttp
import io.ktor.client.request.prepareGet
import io.ktor.client.statement.bodyAsChannel
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.joinAll
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import okio.Buffer
import okio.FileSystem
import java.net.InetSocketAddress
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicInteger
import com.sun.net.httpserver.HttpExchange
import com.sun.net.httpserver.HttpServer
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertTrue

class GatewayImageConcurrencyTest {
    @Test
    fun `网关图片全局并发不超过上限`() = runBlocking {
        val active = AtomicInteger(0)
        val maxActive = AtomicInteger(0)
        coroutineScope {
            List(GatewayImageConcurrency.MAX_CONCURRENT_REQUESTS * 3) {
                launch(Dispatchers.Default) {
                    GatewayImageConcurrency.withPermit {
                        val now = active.incrementAndGet()
                        maxActive.updateAndGet { maxOf(it, now) }
                        delay(40)
                        active.decrementAndGet()
                    }
                }
            }.joinAll()
        }
        assertEquals(0, active.get())
        assertTrue(maxActive.get() in 1..GatewayImageConcurrency.MAX_CONCURRENT_REQUESTS)
    }

    @Test
    fun `网关图片并发许可在响应源关闭前保持占用`() = runBlocking {
        HostRateLimit.resetForTest { 0L }
        try {
            val delegate = object : Fetcher {
                override suspend fun fetch(): FetchResult = SourceFetchResult(
                    ImageSource(Buffer(), FileSystem.SYSTEM),
                    "image/png",
                    DataSource.NETWORK,
                )
            }
            val fetched = AtomicInteger(0)
            val completed = AtomicInteger(0)
            val releaseSources = CompletableDeferred<Unit>()
            val jobs = List(GatewayImageConcurrency.MAX_CONCURRENT_REQUESTS + 2) { index ->
                launch(Dispatchers.Default) {
                    val result = GatewayImageFetcher(
                        delegate,
                        "https://gw.example.test/image/$index.png",
                    ).fetch() as SourceFetchResult
                    try {
                        fetched.incrementAndGet()
                        releaseSources.await()
                    } finally {
                        result.source.close()
                        fetched.decrementAndGet()
                        completed.incrementAndGet()
                    }
                }
            }
            try {
                withTimeout(3_000L) {
                    while (fetched.get() < GatewayImageConcurrency.MAX_CONCURRENT_REQUESTS) delay(10)
                }
                delay(100)
                assertEquals(GatewayImageConcurrency.MAX_CONCURRENT_REQUESTS, fetched.get())
                assertEquals(0, completed.get())
            } finally {
                releaseSources.complete(Unit)
                jobs.joinAll()
            }
            assertEquals(GatewayImageConcurrency.MAX_CONCURRENT_REQUESTS + 2, completed.get())
            // 重复关闭同一响应源不得重复释放或抛异常
            val repeated = GatewayImageFetcher(
                delegate,
                "https://gw.example.test/image/repeated.png",
            ).fetch() as SourceFetchResult
            repeat(4) { repeated.source.close() }
        } finally {
            HostRateLimit.resetForTest()
        }
    }

    @Test
    fun `严格客户端插件把 429 RetryAfter 写入共享主机退避`() = runBlocking {
        var now = 0L
        HostRateLimit.resetForTest { now }
        val executor = Executors.newSingleThreadExecutor()
        val server = HttpServer.create(InetSocketAddress("127.0.0.1", 0), 0).apply {
            this.executor = executor
            createContext("/limited") { exchange: HttpExchange ->
                exchange.responseHeaders.add("Retry-After", "2")
                exchange.sendResponseHeaders(429, -1)
                exchange.close()
            }
            start()
        }
        val client = HttpClient(OkHttp) {
            followRedirects = false
            install(GatewayHostThrottlePlugin)
        }
        try {
            val url = "http://127.0.0.1:${server.address.port}/limited"
            val status = client.prepareGet(url).execute { response ->
                val value = response.status.value
                response.bodyAsChannel().cancel(null)
                value
            }
            assertEquals(429, status)
            assertEquals(2_000L, HostRateLimit.remainingMillisForUrl(url))
        } finally {
            client.close()
            server.stop(0)
            executor.shutdownNow()
            HostRateLimit.resetForTest()
        }
    }
}
