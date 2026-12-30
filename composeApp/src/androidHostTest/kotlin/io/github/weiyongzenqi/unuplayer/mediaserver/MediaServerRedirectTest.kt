package io.github.weiyongzenqi.unuplayer.mediaserver

import com.sun.net.httpserver.HttpExchange
import com.sun.net.httpserver.HttpServer
import io.github.weiyongzenqi.unuplayer.core.network.FileRedirectException
import io.github.weiyongzenqi.unuplayer.core.platform.PlatformFile
import io.github.weiyongzenqi.unuplayer.core.player.HttpRedirectPolicy
import io.ktor.client.HttpClient
import io.ktor.client.engine.okhttp.OkHttp
import kotlinx.coroutines.runBlocking
import java.net.InetSocketAddress
import java.nio.file.Files
import java.util.concurrent.CopyOnWriteArrayList
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFailsWith
import kotlin.test.assertFalse
import kotlin.test.assertTrue

class MediaServerRedirectTest {
    private val headers = mapOf(
        "Authorization" to "MediaBrowser Token=\"canary-secret\"",
        "X-Emby-Token" to "canary-secret",
        "Cookie" to "session=private",
        "X-Playback" to "private",
    )

    @Test
    fun directPlayNeverConsumesSignedLinkAndNeverForwardsSourceHeaders() = runBlocking {
        withOrigins { source, cdn, policy, client, requests ->
            source.route("/emby/video") { redirect("/emby/stream") }
            source.route("/emby/stream") { redirect("${cdn.origin}/file?token=single-use") }
            cdn.route("/file") { success() }
            val result = policy.resolveStream("${source.origin}/emby/video", headers, client)
            assertEquals("${cdn.origin}/file?token=single-use", result.url)
            assertEquals(HttpRedirectPolicy.FOLLOW_LIMITED, result.redirectPolicy)
            assertTrue(result.headers.isEmpty())
            assertFalse(result.toString().contains("single-use"))
            assertEquals(listOf("/emby/video", "/emby/stream"), requests.map { it.path })
            assertTrue(requests.all { it.privateHeaders == headers && it.range == "bytes=0-0" })
        }
    }

    @Test
    fun directPlayRestrictsCredentialsToApiPathAndRejectsReflectedToken() = runBlocking {
        withOrigins { source, _, policy, client, requests ->
            source.route("/emby/start") { redirect("inside") }
            source.route("/emby/inside") { success() }
            source.route("/emby/public") { redirect("/other/media") }
            source.route("/emby/reflect") { redirect("/emby/%63anary-secret") }
            source.route("/emby/loop") { redirect("loop") }
            val api = "${source.origin}/emby"
            val result = policy.resolveStream("$api/start", headers, client)
            assertEquals("$api/inside", result.url)
            assertEquals(HttpRedirectPolicy.DENY, result.redirectPolicy)
            assertEquals(headers, result.headers)
            assertTrue(policy.resolveStream("$api/public", headers, client).headers.isEmpty())
            assertFailsWith<FileRedirectException> { policy.resolveStream("$api/reflect", headers, client) }
            assertFailsWith<FileRedirectException> { policy.resolveStream("$api/loop", headers, client) }
            assertEquals(5, requests.size)
        }
    }

    @Test
    fun imagesAndSubtitlesStayAnonymousAfterReturningFromCdn() = runBlocking {
        withOrigins { source, cdn, policy, client, requests ->
            val api = "${source.origin}/emby"
            source.route("/emby/picture") { redirect("${cdn.origin}/poster?sig=abc") }
            source.route("/emby/subtitle") { redirect("/other/media") }
            source.route("/other/media") { redirect("${cdn.origin}/poster?sig=xyz") }
            cdn.route("/poster") { redirect("${api}/result") }
            source.route("/emby/result") { success() }
            val file = Files.createTempFile("unu-redirect", ".part").toFile()
            val destination = PlatformFile(file.absolutePath)
            val downloader = KtorMediaServerImageDownloader(client)
            try {
                assertTrue(downloader.download(MediaServerImageRequest("${api}/picture", headers, "key", policy), destination))
                assertEquals("success", file.readText())
                assertTrue(policy.downloadFile("${api}/subtitle", headers, destination, 7, client))
                assertEquals("success", file.readText())
                assertEquals(
                    listOf("/emby/picture", "/poster", "/emby/result", "/emby/subtitle", "/other/media", "/poster", "/emby/result"),
                    requests.map { it.path },
                )
                for (request in requests) {
                    val original = request.path == "/emby/picture" || request.path == "/emby/subtitle"
                    assertEquals(if (original) headers else emptyMap(), request.privateHeaders)
                }
            } finally {
                downloader.close()
                file.delete()
            }
        }
    }

    @Test
    fun rejectsUnsafeRedirectsTruncatedFilesAndLoginHtml() = runBlocking {
        val secure = MediaServerResourcePolicy("https://test.invalid/emby", "canary-secret")
        assertFalse(secure.guard("http://test.invalid/video"))
        assertFalse(secure.guard("https://user@test.invalid/video"))
        assertFalse(secure.guard("https://test.invalid/emby/%252e%252e/media"))
        assertFalse(secure.guard("https://cdn.invalid/?sig=%63anary-secret"))
        assertTrue(secure.guard("https://cdn.invalid/?token=abc%2Bxyz%3D"))
        withOrigins { source, _, policy, client, _ ->
            source.route("/emby/error") { responseHeaders.add("Content-Type", "text/html"); success() }
            source.route("/emby/partial") { responseHeaders.add("Content-Range", "bytes 0-6/15"); success() }
            source.route("/emby/large") { success() }
            val file = Files.createTempFile("unu-redirect", ".part").toFile()
            try {
                for (path in listOf("error", "partial", "large")) {
                    val limit = if (path == "large") 6L else 7L
                    file.writeText("stale")
                    assertFalse(policy.downloadFile("${source.origin}/emby/${path}", headers, PlatformFile(file.path), limit, client))
                    assertFalse(file.exists())
                }
            } finally {
                file.delete()
            }
        }
    }

    private data class Request(val path: String, val privateHeaders: Map<String, String>, val range: String?)

    private val HttpServer.origin get() = "http://127.0.0.1:${address.port}"

    private suspend fun withOrigins(
        test: suspend (HttpServer, HttpServer, MediaServerResourcePolicy, HttpClient, List<Request>) -> Unit,
    ) {
        val requests = CopyOnWriteArrayList<Request>()
        fun server() = HttpServer.create(InetSocketAddress("127.0.0.1", 0), 0).apply {
            createContext("/") { exchange -> exchange.sendResponseHeaders(404, -1); exchange.close() }
            start()
        }
        val source = server()
        val cdn = server()
        val client = HttpClient(OkHttp)
        try {
            observed = requests
            test(source, cdn, MediaServerResourcePolicy("${source.origin}/emby", "canary-secret"), client, requests)
        } finally {
            client.close()
            source.stop(0)
            cdn.stop(0)
        }
    }

    private lateinit var observed: MutableList<Request>

    private fun HttpServer.route(path: String, action: HttpExchange.() -> Unit) {
        createContext(path) { exchange ->
            val received = exchange.requestHeaders
            observed += Request(path, headers.keys.mapNotNull { key -> received.getFirst(key)?.let { key to it } }.toMap(), received.getFirst("Range"))
            exchange.use { it.action() }
        }
    }

    private fun HttpExchange.redirect(target: String) {
        responseHeaders.add("Location", target)
        sendResponseHeaders(302, -1)
    }

    private fun HttpExchange.success() {
        sendResponseHeaders(200, 7)
        responseBody.write("success".toByteArray())
    }
}
