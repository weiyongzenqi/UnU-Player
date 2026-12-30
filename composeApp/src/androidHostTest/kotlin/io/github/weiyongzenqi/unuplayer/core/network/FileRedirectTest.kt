package io.github.weiyongzenqi.unuplayer.core.network

import com.sun.net.httpserver.HttpExchange
import com.sun.net.httpserver.HttpServer
import io.github.weiyongzenqi.unuplayer.bangumi.BangumiGatewayConfig
import io.github.weiyongzenqi.unuplayer.bangumi.BangumiGatewayEndpoint
import io.github.weiyongzenqi.unuplayer.bangumi.ImageKind
import io.github.weiyongzenqi.unuplayer.bangumi.ImageRedirectPolicy
import io.github.weiyongzenqi.unuplayer.bangumi.isGatewayImageEndpoint
import io.github.weiyongzenqi.unuplayer.bangumi.withImageRedirects
import io.github.weiyongzenqi.unuplayer.core.media.MediaEntry
import io.github.weiyongzenqi.unuplayer.core.player.HttpRedirectPolicy
import io.github.weiyongzenqi.unuplayer.domain.WebDavConnection
import io.github.weiyongzenqi.unuplayer.webdav.WebDavClient
import io.github.weiyongzenqi.unuplayer.webdav.WebDavSource
import io.github.weiyongzenqi.unuplayer.webdav.resolvePlayMediaForMpv
import io.ktor.client.HttpClient
import io.ktor.client.engine.okhttp.OkHttp
import io.ktor.client.request.get
import io.ktor.client.request.header
import io.ktor.client.statement.bodyAsText
import java.net.InetSocketAddress
import java.util.concurrent.CopyOnWriteArrayList
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFailsWith
import kotlin.test.assertFalse
import kotlin.test.assertNull
import kotlin.test.assertTrue
import kotlinx.coroutines.runBlocking

class FileRedirectTest {
    @Test
    fun redirectsRejectAmbiguousAuthorityDowngradeLoopsAndOverlongChains() {
        val base = "https://example.test/dir/file?old"
        for (target in listOf("http://example.test", "file:///a", "//user@host", "https:///empty", "/a\\b", "ftp:bad")) {
            assertNull(resolveFileRedirect(base, target))
        }
        val chain = FileRedirectChain(base, maxRedirects = 2)
        chain.follow("../signed?x=%2B&x=a%2Fb")
        assertEquals("https://example.test/signed?x=%2B&x=a%2Fb", chain.url)
        chain.follow("//cdn.test/a")
        assertFalse(chain.authenticated)
        assertFailsWith<FileRedirectException> { chain.follow("/extra") }
        assertFailsWith<FileRedirectException> { FileRedirectChain(base).follow("#loop") }
    }

    @Test
    fun redirectsToGatewayDoNotCreateNewAuthorizationOrBypassClickPolicy() {
        val root = BangumiGatewayConfig.imageBaseUrl()
        val poster = "$root/pic/a.jpg"
        val official = "https://lain.bgm.tv/pic/a.jpg"
        val policy = ImageRedirectPolicy(poster, ImageKind.POSTER)
        val chain = FileRedirectChain(poster, policy::allowCredentials, policy::allows)
        assertTrue(chain.authenticated)
        chain.follow(official)
        assertFalse(chain.authenticated)
        chain.follow("$root/pic/b.jpg")
        assertFalse(chain.authenticated)
        assertFalse(isGatewayImageEndpoint("$root/%2e%2e/q"))
        assertFalse(ImageRedirectPolicy(poster, ImageKind.AVATAR).allows("https://external.invalid/x"))
        assertFalse(ImageRedirectPolicy(official, ImageKind.CONTENT, setOf("lain.bgm.tv")).allows("https://external.invalid/x"))
        val clicked = ImageRedirectPolicy("https://img.example/a", ImageKind.CONTENT)
        assertTrue(clicked.allows("https://img.example/b"))
        assertFalse(clicked.allows("https://other.example/b"))
    }

    @Test
    fun unrelatedGatewayOverrideNeverReceivesCurrentKey() = runBlocking {
        withServers { origin, _, client ->
            val headers = CopyOnWriteArrayList<String>()
            origin.route("/bgm/cal") {
                headers += requestHeaders.getFirst("X-API-Key").orEmpty()
                body("[]")
            }
            val endpoint = BangumiGatewayEndpoint(client, "${origin.url}/bgm")
            assertEquals("[]", endpoint.calendar())
            assertEquals(listOf(""), headers.toList())
        }
    }

    @Test
    fun gatewayHeadersUseTheSameSnapshotAsHostValidation() {
        val old = GatewayConnectionSnapshot(GatewayConnectionOptions(gatewayBaseUrl = "https://old.invalid"), "old-key")
        val next = GatewayConnectionSnapshot(GatewayConnectionOptions(gatewayBaseUrl = "https://new.invalid"), "new-key")
        val url = "https://old.invalid/bgm/i/pic/cover.jpg"
        val policy = ImageRedirectPolicy(url, ImageKind.POSTER, snapshot = old)
        assertEquals("old-key", policy.headers()["X-API-Key"])
        assertFalse(policy.allowCredentials("https://new.invalid/bgm/i/pic/cover.jpg"))
        assertTrue(ImageRedirectPolicy(url, ImageKind.POSTER, snapshot = next).headers().isEmpty())
        assertFalse(old.toString().contains("old-key"))
    }

    @Test
    fun leavingWebDavMountRemovesBasicEvenAfterReturningToOriginalPath() = runBlocking {
        withServers { origin, _, client ->
            val hits = CopyOnWriteArrayList<Boolean>()
            fun HttpExchange.record() {
                hits += requestHeaders.getFirst("Authorization") != null
            }
            origin.route("/dav/start") { record(); redirect("/d/download") }
            origin.route("/d/download") { record(); redirect("/dav/final") }
            origin.route("/dav/final") { record(); body("abc") }
            val dav = WebDavClient(client, "${origin.url}/dav", "u", "p")
            assertEquals("abc", dav.fetchText("/start"))
            assertEquals(3L, dav.fetchRangeForHash("/start")?.first)
            assertEquals("abc", dav.fetchBytesStrict("/start").decodeToString())
            assertEquals(List(3) { listOf(true, false, false) }.flatten(), hits.toList())
            val play = dav.resolvePlaybackRequest("/start")
            assertEquals("${origin.url}/d/download", play.url)
            assertTrue(play.headers.isEmpty())
            assertEquals(10, hits.size)
        }
    }

    @Test
    fun webDavDoesNotProbeSameOriginSignedTickets() = runBlocking {
        withServers { origin, _, client ->
            val hits = CopyOnWriteArrayList<String>()
            origin.route("/start") { redirect("/signed?X-Amz-Signature=once") }
            origin.route("/signed") { hits += "consumed"; body("abc") }
            val request = WebDavClient(client, origin.url, "u", "p").resolvePlaybackRequest("/start")
            assertEquals(HttpRedirectPolicy.FOLLOW_LIMITED, request.redirectPolicy)
            assertTrue(request.headers.isEmpty())
            assertTrue(hits.isEmpty())
        }
    }

    @Test
    fun webDavHashesAndNfoKeepRangeButNeverRestoreAuthentication() = runBlocking {
        withServers { origin, cdn, client ->
            val hits = CopyOnWriteArrayList<Pair<Boolean, String?>>()
            fun HttpExchange.record() {
                hits += (requestHeaders.getFirst("Authorization") != null) to requestHeaders.getFirst("Range")
            }
            origin.route("/start") { record(); redirect("/step") }
            origin.route("/step") { record(); redirect("${cdn.url}/signed?single=use") }
            cdn.route("/signed") { record(); redirect("${origin.url}/return") }
            origin.route("/return") {
                record()
                if (requestHeaders.getFirst("Range") != null) {
                    responseHeaders.add("Content-Range", "bytes 0-2/3")
                    body("abc", 206)
                } else body("\uFEFF动画")
            }
            val webDav = WebDavClient(client, origin.url, "u", "p")
            assertEquals("动画", webDav.fetchText("/start"))
            assertEquals(3L to "900150983cd24fb0d6963f7d28e17f72", webDav.fetchRangeForHash("/start"))
            val authorized = listOf(true, true, false, false)
            assertEquals(authorized + authorized, hits.map { it.first })
            assertEquals(List<String?>(4) { null } + List(4) { "bytes=0-16777215" }, hits.map { it.second })
        }
    }

    @Test
    fun partialFilesAndMisalignedHashPrefixesAreNotPublished() = runBlocking {
        withServers { origin, _, client ->
            origin.route("/partial") { responseHeaders.add("Content-Range", "bytes 1-3/4"); body("abc", 206) }
            origin.route("/wrong") { responseHeaders.add("Content-Range", "bytes 0-2/4"); body("abc") }
            val dav = WebDavClient(client, origin.url, "", "")
            for (path in listOf("/partial", "/wrong")) {
                assertNull(dav.fetchRangeForHash(path))
                assertNull(dav.fetchText(path))
                assertNull(dav.fetchBytes(path))
            }
        }
    }

    @Test
    fun webDavThumbnailPropagatesLimitedPolicyWithoutUsingTicket() = runBlocking {
        withServers { origin, cdn, client ->
            val hits = CopyOnWriteArrayList<String>()
            origin.route("/start") { redirect("${cdn.url}/ticket") }
            cdn.route("/ticket") { hits += "consumed"; body("abc") }
            val source = WebDavSource(WebDavConnection("id", "name", origin.url, "u", "p"), client)
            val request = source.resolvePlayMediaForMpv(MediaEntry("start", "/start", false))
            assertEquals(HttpRedirectPolicy.FOLLOW_LIMITED, request.redirectPolicy)
            assertTrue(request.headers.isEmpty())
            assertTrue(hits.isEmpty())
        }
    }

    @Test
    fun coilAndRawDownloadsFollowRelativeUrlWithoutCarryingPriorQueryOrApiKey() = runBlocking {
        withServers { origin, _, client ->
            val hits = CopyOnWriteArrayList<Pair<String, String?>>()
            origin.route("/start") { redirect("final?ticket=ok") }
            origin.route("/final") {
                hits += requestURI.toString() to requestHeaders.getFirst("X-API-Key")
                responseHeaders.add("Content-Type", "image/png")
                body("abc")
            }
            val url = "${origin.url}/start?private=discard"
            val images = client.config { followRedirects = false; install(CoilImageRedirects) }
            try {
                assertEquals("abc", images.get(url) { header("X-API-Key", "stale") }.bodyAsText())
                assertEquals("abc", client.withImageRedirects(url, ImageKind.POSTER, 3) { it.bodyAsText() })
                assertEquals(List<Pair<String, String?>>(2) { "/final?ticket=ok" to null }, hits.toList())
            } finally {
                images.close()
            }
        }
    }

    private val HttpServer.url get() = "http://127.0.0.1:${address.port}"

    private suspend fun withServers(block: suspend (HttpServer, HttpServer, HttpClient) -> Unit) {
        fun server() = HttpServer.create(InetSocketAddress("127.0.0.1", 0), 0).apply { start() }
        val origin = server()
        val cdn = server()
        val client = HttpClient(OkHttp)
        try {
            block(origin, cdn, client)
        } finally {
            client.close()
            origin.stop(0)
            cdn.stop(0)
        }
    }

    private fun HttpServer.route(path: String, action: HttpExchange.() -> Unit) {
        createContext(path) { exchange -> exchange.use { it.action() } }
    }

    private fun HttpExchange.redirect(target: String) {
        responseHeaders.add("Location", target)
        sendResponseHeaders(302, -1)
    }

    private fun HttpExchange.body(value: String, status: Int = 200) {
        val bytes = value.encodeToByteArray()
        sendResponseHeaders(status, bytes.size.toLong())
        responseBody.write(bytes)
    }
}
