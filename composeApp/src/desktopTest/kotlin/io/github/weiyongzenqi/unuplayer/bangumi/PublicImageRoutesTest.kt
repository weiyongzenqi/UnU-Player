package io.github.weiyongzenqi.unuplayer.bangumi

import io.github.weiyongzenqi.unuplayer.danmaku.source.DandanplayProxyConfig
import io.ktor.http.Url
import io.github.weiyongzenqi.unuplayer.domain.normalizedForUse
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertNull
import kotlin.test.assertTrue

class PublicImageRoutesTest {
    @Test
    fun `弹弹API图片遵循代理开关且显式官方设置保持`() {
        val raw = "https://cdn.dandanplay.net/img/anime/a.jpg"
        val proxy = io.github.weiyongzenqi.unuplayer.danmaku.source.DandanplayApi(proxyApiKey = "test-key")
        val direct = io.github.weiyongzenqi.unuplayer.danmaku.source.DandanplayApi()
        assertEquals(publicImageUrl(raw), proxy.resolveResourceUrl(raw))
        assertEquals(raw, direct.resolveResourceUrl(raw))
        val official = io.github.weiyongzenqi.unuplayer.domain.BangumiDataSourceSettings(preset = BangumiSourcePreset.OFFICIAL)
        assertEquals(BangumiSourcePreset.OFFICIAL, official.normalizedForUse().preset)
    }

    @Test
    fun `代理模式相对路径映射到弹弹 asset 入口且直连模式保留原拼接`() {
        val proxy = io.github.weiyongzenqi.unuplayer.danmaku.source.DandanplayApi(
            baseUrl = "https://gw.example.test/dandan",
            proxyApiKey = "test-key",
        )
        val routed = Url(proxy.resolveResourceUrl("/cover.jpg")!!)
        assertEquals("https", routed.protocol.name)
        assertEquals("gw.example.test", routed.host)
        assertEquals("/dandan/asset/dd", routed.encodedPath)
        assertEquals("/cover.jpg", routed.parameters["path"])

        val direct = io.github.weiyongzenqi.unuplayer.danmaku.source.DandanplayApi(
            baseUrl = "https://api.dandanplay.net",
        )
        assertEquals("https://api.dandanplay.net/cover.jpg", direct.resolveResourceUrl("cover.jpg"))
        assertNull(proxy.resolveResourceUrl("  "))
    }

    @Test
    fun `历史图片统一按固定来源改写且可重复解析`() {
        val images = listOf(
            "https://image.tmdb.org/t/p/original/test.jpg" to TmdbGatewayConfig.baseUrl(),
            "https://cdn.dandanplay.net/img/anime/test.jpg" to DandanplayProxyConfig.proxyUrl(),
            "https://img.dandanplay.net/img/test.png" to DandanplayProxyConfig.proxyUrl(),
            "https://mikanani.me/images/Bangumi/test.jpg" to BangumiGatewayConfig.apiBaseUrl(),
            "https://mikanime.tv/images/test.jpg" to BangumiGatewayConfig.apiBaseUrl(),
        )
        images.forEach { (raw, base) ->
            val routed = publicImageUrl(raw)!!
            assertTrue(routed.startsWith(base.trimEnd('/') + "/asset/"), routed)
            assertEquals(Url(raw).encodedPath, Url(routed).parameters["path"])
            assertEquals(routed, publicImageUrl(routed))
            assertTrue(gatewayImageAuthHeaders(routed).containsKey("X-API-Key"))
            assertTrue(gatewayImageAuthHeaders(raw).isEmpty())
        }
    }

    @Test
    fun `默认未知图床拒绝但显式官方自定义与弹弹直连设置保留`() {
        val unknown = "https://covers.example.test/poster.jpg"
        assertNull(publicImageUrl(unknown))
        val official = OFFICIAL_BANGUMI_ENDPOINTS
        assertEquals(unknown, publicImageUrl(unknown, official))
        val custom = official.copy(preset = BangumiSourcePreset.CUSTOM, imageBaseUrl = "https://mirror.example.test/i")
        assertEquals("https://mirror.example.test/i/pic/a.jpg", publicImageUrl("https://mirror.example.test/i/pic/a.jpg", custom))
        val dd = "https://cdn.dandanplay.net/img/a.jpg"
        assertEquals(dd, publicImageUrl(dd, ddGateway = false))
        // 非 http(s) 一律拒绝，避免 file:// 之类进图片加载器。
        assertNull(publicImageUrl("file:///etc/passwd"))
    }

    @Test
    fun `非法公共图片地址不产生网关请求`() {
        listOf(
            "https://image.tmdb.org.evil.test/t/p/original/a.jpg",
            "https://user@image.tmdb.org/t/p/original/a.jpg",
            "https://image.tmdb.org:444/t/p/original/a.jpg",
            "https://image.tmdb.org/t/p/original/../a.jpg",
            "https://image.tmdb.org/t/p/original/a.jpg?url=http://127.0.0.1",
            "https://image.tmdb.org/t/p/original/a.jpg#x",
            "http://image.tmdb.org/t/p/original/a.jpg",
            "file:///etc/passwd",
        ).forEach { assertNull(publicImageUrl(it), it) }
    }
}
