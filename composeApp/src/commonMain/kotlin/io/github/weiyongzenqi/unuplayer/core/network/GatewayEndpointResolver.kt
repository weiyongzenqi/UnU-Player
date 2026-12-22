package io.github.weiyongzenqi.unuplayer.core.network

import io.github.weiyongzenqi.unuplayer.bangumi.BangumiGatewayConfig
import io.github.weiyongzenqi.unuplayer.bangumi.TmdbGatewayConfig
import io.github.weiyongzenqi.unuplayer.danmaku.source.DandanplayProxyConfig
import io.ktor.http.Url

/** 把内置模块根地址替换为自定义网关基础地址 + 内置模块路径；空串保持内置默认。 */
internal object GatewayEndpointResolver {
    fun resolve(builtin: String, modulePath: String): String {
        val custom = GatewayConnectionPolicy.gatewayBaseUrlOverride().trim().trimEnd('/')
        return if (custom.isEmpty()) builtin else custom + modulePath
    }
}

/** 当前（内置或自定义）网关各模块端点根地址。 */
internal fun gatewayEndpointBases(): List<String> = listOf(
    BangumiGatewayConfig.apiBaseUrl(),
    BangumiGatewayConfig.imageBaseUrl(),
    TmdbGatewayConfig.baseUrl(),
    DandanplayProxyConfig.proxyUrl(),
)

/** 当前（内置或自定义）网关所有端点的主机集合；DNS 优选与 Coil 严格抓取只认这些主机。 */
internal fun gatewayEndpointHosts(): Set<String> = buildSet {
    gatewayEndpointBases().forEach { endpoint ->
        runCatching { Url(endpoint).host.lowercase() }.getOrNull()
            ?.takeIf { it.isNotBlank() }
            ?.let(::add)
    }
}

/** 仅完整 origin 且路径位于已知模块端点前缀内才算网关资源；异端口或同域其他路径按外部资源处理。 */
internal fun isGatewayEndpointUrl(url: String): Boolean {
    val target = runCatching { Url(url) }.getOrNull() ?: return false
    if (target.user != null || target.password != null) return false
    val targetScheme = target.protocol.name.lowercase()
    if (targetScheme != "https" && targetScheme != "http") return false
    return gatewayEndpointBases().any { base ->
        val endpoint = runCatching { Url(base) }.getOrNull() ?: return@any false
        endpoint.user == null && endpoint.password == null &&
            endpoint.protocol.name.equals(target.protocol.name, ignoreCase = true) &&
            endpoint.host.equals(target.host, ignoreCase = true) &&
            endpoint.port == target.port &&
            isPathWithinEndpoint(target.encodedPath, endpoint.encodedPath)
    }
}

private fun isPathWithinEndpoint(path: String, prefix: String): Boolean {
    val normalized = prefix.trimEnd('/')
    return if (normalized.isEmpty()) path.startsWith("/") else path == normalized || path.startsWith("$normalized/")
}
