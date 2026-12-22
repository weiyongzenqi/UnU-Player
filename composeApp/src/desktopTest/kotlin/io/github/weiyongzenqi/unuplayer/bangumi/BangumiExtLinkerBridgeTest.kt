package io.github.weiyongzenqi.unuplayer.bangumi

import com.sun.net.httpserver.HttpServer
import kotlinx.coroutines.runBlocking
import java.net.InetSocketAddress
import java.util.concurrent.Executors
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.ResponseBody.Companion.toResponseBody
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertTrue

class BangumiExtLinkerBridgeTest {
    @Test
    fun `默认映射请求只到网关且携带鉴权并缓存结果`() = runBlocking {
        var calls = 0
        val client = io.ktor.client.HttpClient(io.ktor.client.engine.okhttp.OkHttp) {
            engine {
                config {
                    addInterceptor { chain ->
                        val request = chain.request()
                        calls++
                        assertEquals(BangumiGatewayConfig.apiBaseUrl().trimEnd('/') + "/linker", request.url.toString())
                        assertTrue(!request.header("X-API-Key").isNullOrBlank())
                        okhttp3.Response.Builder().request(request).protocol(okhttp3.Protocol.HTTP_1_1)
                            .code(200).message("OK")
                            .body("[{\"bgm_id\":3,\"tmdb_id\":\"tv/1/season/1\"}]".toResponseBody("application/json".toMediaType()))
                            .build()
                    }
                }
            }
        }
        try {
            val bridge = BangumiExtLinkerBridge(httpClient = client, cache = BangumiExtLinkerCache())
            assertEquals(listOf(3L), bridge.find(1, 1).map { it.subjectId })
            assertEquals(listOf(3L), bridge.find(1, 1).map { it.subjectId })
            assertEquals(1, calls)
        } finally { client.close() }
    }

    @Test
    fun `优先返回季度精确映射并保留系列级回退`() = runBlocking {
        val body = """[
            {"name":"季度条目","name_cn":"季度条目","date":"2023-09","bgm_id":400602,"tmdb_id":"tv/209867/season/1"},
            {"name":"系列条目","name_cn":"系列条目","date":"2002-04","bgm_id":"12","tmdb_id":"tv/37527"}
        ]""".trimIndent()
        withServer(body) { url ->
            val bridge = BangumiExtLinkerBridge(dataUrl = url, cache = BangumiExtLinkerCache())
            val exact = bridge.find(209867, 1)
            assertEquals(listOf(400602L), exact.map { it.subjectId })
            assertTrue(exact.single().seasonExact)

            val fallback = bridge.find(37527, 1)
            assertEquals(listOf(12L), fallback.map { it.subjectId })
            assertFalse(fallback.single().seasonExact)
        }
    }

    private suspend fun withServer(body: String, block: suspend (String) -> Unit) {
        val executor = Executors.newSingleThreadExecutor()
        val server = HttpServer.create(InetSocketAddress("127.0.0.1", 0), 0).apply {
            this.executor = executor
            createContext("/anime_map.json") { exchange ->
                val bytes = body.encodeToByteArray()
                exchange.responseHeaders.add("Content-Type", "application/json")
                exchange.sendResponseHeaders(200, bytes.size.toLong())
                exchange.responseBody.use { it.write(bytes) }
            }
            start()
        }
        try {
            block("http://127.0.0.1:${server.address.port}/anime_map.json")
        } finally {
            server.stop(0)
            executor.shutdownNow()
        }
    }
}
