package io.github.weiyongzenqi.unuplayer.core.network

import coil3.Uri
import coil3.fetch.Fetcher
import coil3.request.Options
import coil3.ImageLoader
import coil3.SingletonImageLoader
import coil3.network.ktor3.KtorNetworkFetcherFactory
import io.github.weiyongzenqi.unuplayer.library.desktopImageMemoryCache
import io.github.weiyongzenqi.unuplayer.webdav.createStrictHttpClient
import okhttp3.Dns
import java.io.IOException
import java.net.Inet4Address
import java.net.Inet6Address
import java.net.InetAddress
import java.net.Proxy
import java.net.ProxySelector
import java.net.SocketAddress
import java.net.URI
import java.net.UnknownHostException

private fun parsePreferredIps(raw: String): List<InetAddress> {
    require(raw.length <= 2048) { "优选 IP 内容过长" }
    if (raw.isBlank()) return emptyList()
    val values = raw.trim().split(Regex("[\\s,;，]+")).distinct()
    require(values.size <= 8) { "最多填写 8 个 IP" }
    return values.map { input ->
        val text = if (input.startsWith("[") && input.endsWith("]")) input.drop(1).dropLast(1) else input
        val address = if (':' in text) {
            require(text.all { it in "0123456789abcdefABCDEF:." }) { "IPv6 地址格式无效，不接受域名、端口或区域标识" }
            try { InetAddress.getByName(text) } catch (_: Exception) { throw IllegalArgumentException("IPv6 地址格式无效") }
        } else {
            val parts = text.split('.')
            require(parts.size == 4 && parts.all { it.isNotEmpty() && it.length <= 3 && it.all { ch -> ch in '0'..'9' } && (it == "0" || !it.startsWith("0")) && (it.toIntOrNull() ?: -1) in 0..255 }) {
                "请输入数字 IP，不接受域名、URL 或端口"
            }
            InetAddress.getByAddress(parts.map { it.toInt().toByte() }.toByteArray())
        }
        require(!address.isAnyLocalAddress && !address.isMulticastAddress && !address.isLinkLocalAddress &&
            !(address is Inet4Address && address.address.all { (it.toInt() and 255) == 255 })) { "请填写可连接的单播 IP" }
        address
    }.distinctBy { it.hostAddress }
}

actual fun normalizeGatewayPreferredIps(raw: String, ipv6Enabled: Boolean): String {
    val ips = parsePreferredIps(raw)
    require(ipv6Enabled || ips.none { it is Inet6Address }) { "包含 IPv6 地址，请先启用 IPv6" }
    return ips.joinToString("\n") { it.hostAddress.orEmpty() }
}

/** 只为当前网关端点（内置或自定义地址）改变 DNS；媒体源、个人服务、官方/自定义镜像保持原解析。 */
internal class GatewayDns(
    private val delegate: Dns = Dns.SYSTEM,
    private val options: () -> GatewayConnectionOptions = { GatewayConnectionPolicy.current },
    private val hosts: Set<String>? = null,
) : Dns {
    override fun lookup(hostname: String): List<InetAddress> {
        val gatewayHosts = hosts ?: gatewayEndpointHosts()
        if (hostname.lowercase() !in gatewayHosts) return delegate.lookup(hostname)
        val config = options()
        val ips = if (config.preferredIps.isBlank()) delegate.lookup(hostname) else try {
            parsePreferredIps(config.preferredIps)
        } catch (error: IllegalArgumentException) {
            throw UnknownHostException(error.message ?: "网关优选 IP 无效")
        }
        return ips.filter { config.ipv6Enabled || it is Inet4Address }.ifEmpty {
            throw UnknownHostException("网关没有符合当前 IPv4/IPv6 设置的地址")
        }
    }
}

/** 手动优选 IP 时绕过系统 HTTP 代理，让本地 DNS 选址实际生效；VPN/TUN 仍由系统路由。 */
internal class GatewayProxySelector(
    private val delegate: ProxySelector? = ProxySelector.getDefault(),
    private val options: () -> GatewayConnectionOptions = { GatewayConnectionPolicy.current },
    private val hosts: Set<String>? = null,
) : ProxySelector() {
    override fun select(uri: URI): List<Proxy> {
        val gatewayHosts = hosts ?: gatewayEndpointHosts()
        return if (uri.host?.lowercase() in gatewayHosts && options().preferredIps.isNotBlank()) listOf(Proxy.NO_PROXY)
        else delegate?.select(uri)?.takeIf { it.isNotEmpty() } ?: listOf(Proxy.NO_PROXY)
    }
    override fun connectFailed(uri: URI, sa: SocketAddress, ioe: IOException) { delegate?.connectFailed(uri, sa, ioe) }
}

/** 评论外链等继续使用原网络工厂；只有当前网关域名使用禁止重定向的严格客户端与有界并发。 */
internal fun gatewayImageFetcherFactory(): Fetcher.Factory<Uri> = object : Fetcher.Factory<Uri> {
    private val gateway = KtorNetworkFetcherFactory(httpClient = { createStrictHttpClient() })
    private val external = KtorNetworkFetcherFactory()
    override fun create(data: Uri, options: Options, imageLoader: ImageLoader): Fetcher? {
        val url = data.toString()
        val isGateway = isGatewayEndpointUrl(url)
        val delegate = (if (isGateway) gateway else external).create(data, options, imageLoader) ?: return null
        return if (isGateway) GatewayImageFetcher(delegate, url) else delegate
    }
}

private val gatewayImageLoaderRegistration = lazy {
    SingletonImageLoader.setSafe { context ->
        ImageLoader.Builder(context).components {
            add(gatewayImageFetcherFactory())
        }
            // 与 ScrapedImage.desktop 的同名注册保持同一份缓存上限(两处 setSafe 先到先得)。
            .memoryCache { desktopImageMemoryCache() }
            .build()
    }
}

actual fun applyGatewayConnectionOptions(options: GatewayConnectionOptions, apiKey: String) {
    GatewayConnectionPolicy.configure(options, apiKey)
    // Coil 单例可能已被更早的图片请求创建, setSafe 会抛异常; 注册失败只影响网关域名
    // 是否走严格客户端, 不能让整个设置加载失败。
    runCatching { gatewayImageLoaderRegistration.value }
}
