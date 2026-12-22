package io.github.weiyongzenqi.unuplayer.core.network

import io.github.weiyongzenqi.unuplayer.bangumi.BangumiGatewayConfig
import io.github.weiyongzenqi.unuplayer.bangumi.GATEWAY_BANGUMI_ENDPOINTS
import io.github.weiyongzenqi.unuplayer.bangumi.TmdbGatewayConfig
import io.github.weiyongzenqi.unuplayer.danmaku.source.DandanplayProxyConfig
import okhttp3.Dns
import java.net.Inet4Address
import java.net.InetAddress
import java.net.Proxy
import java.net.ProxySelector
import java.net.URI
import java.net.UnknownHostException
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFailsWith
import kotlin.test.assertTrue

class GatewayConnectionOptionsTest {
    private val host = "gateway.example.test"
    private fun ip(value: String) = InetAddress.getByName(value)

    @Test
    fun defaultIsIpv4AndUnrelatedHostsKeepSystemPolicy() {
        val answers = listOf(ip("2001:db8::1"), ip("192.0.2.1"))
        val dns = GatewayDns(Dns { answers }, { GatewayConnectionOptions() }, setOf(host))
        assertTrue(dns.lookup(host).single() is Inet4Address)
        assertEquals(answers, dns.lookup("media.example.test"))
        assertEquals(answers, GatewayDns(Dns { answers }, { GatewayConnectionOptions(ipv6Enabled = true) }, setOf(host)).lookup(host))
        assertFailsWith<UnknownHostException> { GatewayDns(Dns { listOf(ip("2001:db8::1")) }, { GatewayConnectionOptions() }, setOf(host)).lookup(host) }
    }

    @Test
    fun manualAddressesKeepOrderAndNeverFallBackToDns() {
        var lookups = 0
        val options = GatewayConnectionOptions("192.0.2.2,192.0.2.1")
        val dns = GatewayDns(Dns { lookups++; listOf(ip("192.0.2.3")) }, { options }, setOf(host))
        assertEquals(listOf("192.0.2.2", "192.0.2.1"), dns.lookup(host.uppercase()).map { it.hostAddress })
        assertEquals(0, lookups)
        assertFailsWith<UnknownHostException> { GatewayDns(Dns { lookups++; emptyList() }, { options.copy(preferredIps = "invalid.example.test") }, setOf(host)).lookup(host) }
        assertEquals(0, lookups)
        assertFailsWith<UnknownHostException> { GatewayDns(Dns { error("unexpected DNS") }, { GatewayConnectionOptions("2001:db8::1") }, setOf(host)).lookup(host) }
    }

    @Test
    fun validatesLiteralAddressesAndIpv6OptIn() {
        assertEquals("192.0.2.1\n192.0.2.2", normalizeGatewayPreferredIps("192.0.2.1, 192.0.2.2\n192.0.2.1", false))
        assertTrue(normalizeGatewayPreferredIps("[2001:db8::1]", true).contains(':'))
        listOf("https://192.0.2.1", "192.0.2.1:443", "a.example.test", "012.0.0.1", "256.0.0.1", "0.0.0.0", "224.0.0.1", "fe80::1%wlan0").forEach {
            assertFailsWith<IllegalArgumentException>(it) { normalizeGatewayPreferredIps(it, true) }
        }
        assertFailsWith<IllegalArgumentException> { normalizeGatewayPreferredIps("2001:db8::1", false) }
        assertFailsWith<IllegalArgumentException> { normalizeGatewayPreferredIps((1..9).joinToString(",") { "192.0.2.$it" }, false) }
    }

    @Test
    fun `自定义网关地址规范化仅接受 HTTPS origin 和路径前缀`() {
        assertEquals("", GatewayConnectionPolicy.normalizeGatewayBaseUrl(""))
        assertEquals("", GatewayConnectionPolicy.normalizeGatewayBaseUrl("   "))
        assertEquals(
            "https://gateway.example.test",
            GatewayConnectionPolicy.normalizeGatewayBaseUrl(" https://gateway.example.test/ "),
        )
        assertEquals(
            "https://gateway.example.test:8443/prefix/sub",
            GatewayConnectionPolicy.normalizeGatewayBaseUrl("https://gateway.example.test:8443/prefix/sub/"),
        )
        listOf(
            "http://gateway.example.test",
            "https://user:pass@gateway.example.test",
            "https://gateway.example.test/prefix?x=1",
            "https://gateway.example.test/prefix?",
            "https://gateway.example.test/prefix#frag",
            "https://gateway.example.test/a/../b",
            "https://gateway.example.test/a/./b",
            "https://gateway.example.test/a//b",
            "https://gateway.example.test//",
            "https://gateway.example.test/a b",
            "https://gateway.example.test/a\\b",
            "https://gateway.example.test\\evil/prefix",
            "https://gateway.example.test/prefix/%2e%2e",
            "https://gateway.example.test/prefix/%2f",
            "https://gateway.example.test/prefix/%5c",
            "https://gateway.example.test/prefix/%252e",
            "https://gateway.example.test/prefix/%20",
            "https://gateway.example.test/prefix/%zz",
            "https:///missing-host",
            "https://gateway.example.test/" + "a".repeat(500),
        ).forEach { raw ->
            assertFailsWith<IllegalArgumentException>(raw) {
                GatewayConnectionPolicy.normalizeGatewayBaseUrl(raw)
            }
        }
    }

    @Test
    fun `自定义网关地址同时解析四类模块端点与主机集合`() {
        try {
            GatewayConnectionPolicy.configure(
                GatewayConnectionOptions(gatewayBaseUrl = "https://gw.example.test/prefix/"),
                "",
            )
            assertEquals("https://gw.example.test/prefix", GatewayConnectionPolicy.current.gatewayBaseUrl)
            assertEquals("https://gw.example.test/prefix/bgm", BangumiGatewayConfig.apiBaseUrl())
            assertEquals("https://gw.example.test/prefix/bgm/i", BangumiGatewayConfig.imageBaseUrl())
            assertEquals("https://gw.example.test/prefix/tmdb", TmdbGatewayConfig.baseUrl())
            assertEquals("https://gw.example.test/prefix/dandan", DandanplayProxyConfig.proxyUrl())
            assertEquals(BangumiGatewayConfig.apiBaseUrl(), GATEWAY_BANGUMI_ENDPOINTS.apiBaseUrl)
            assertEquals(BangumiGatewayConfig.imageBaseUrl(), GATEWAY_BANGUMI_ENDPOINTS.imageBaseUrl)
            assertEquals(setOf("gw.example.test"), gatewayEndpointHosts())
            assertTrue(isGatewayEndpointUrl("https://gw.example.test/prefix/bgm/i/pic/a.jpg"))
            assertTrue(isGatewayEndpointUrl("https://gw.example.test/prefix/tmdb/t/p/a.jpg"))
            assertTrue(isGatewayEndpointUrl("https://gw.example.test/prefix/dandan/asset/dd?path=/a"))
            assertTrue(!isGatewayEndpointUrl("https://lain.bgm.tv/pic/a.jpg"))
            assertTrue(!isGatewayEndpointUrl("https://gw.example.test/prefix/other/pic/a.jpg"))
            assertTrue(!isGatewayEndpointUrl("https://gw.example.test:8443/prefix/bgm/i/pic/a.jpg"))
            assertTrue(!isGatewayEndpointUrl("https://gw.example.test/prefix/bgm2/i/pic/a.jpg"))
        } finally {
            GatewayConnectionPolicy.configure(GatewayConnectionOptions(), "")
        }
    }

    @Test
    fun manualPinBypassesOnlyGatewayHttpProxy() {
        val proxy = Proxy(Proxy.Type.HTTP, java.net.InetSocketAddress("127.0.0.1", 9876))
        val delegate = object : ProxySelector() {
            override fun select(uri: URI) = listOf(proxy)
            override fun connectFailed(uri: URI, sa: java.net.SocketAddress, ioe: java.io.IOException) {}
        }
        val selector = GatewayProxySelector(delegate, { GatewayConnectionOptions("192.0.2.1") }, setOf(host))
        assertEquals(listOf(Proxy.NO_PROXY), selector.select(URI("https://$host/path")))
        assertEquals(listOf(proxy), selector.select(URI("https://media.example.test/path")))
        assertEquals(listOf(proxy), GatewayProxySelector(delegate, { GatewayConnectionOptions() }, setOf(host)).select(URI("https://$host/path")))
    }
}
