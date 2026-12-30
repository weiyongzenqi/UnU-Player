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

/** 只解析当前快照一次，避免图片链逐跳拼接不同设置下的地址。 */
internal class GatewayEndpoints(options: GatewayConnectionOptions) {
    private val base = options.gatewayBaseUrl
    val bangumi = Url(if (base.isEmpty()) BangumiGatewayConfig.builtinApiBaseUrl() else "$base/bgm")
    val image = Url(if (base.isEmpty()) BangumiGatewayConfig.builtinImageBaseUrl() else "$base/bgm/i")
    val tmdb = Url(if (base.isEmpty()) TmdbGatewayConfig.builtinBaseUrl() else "$base/tmdb")
    val dandan = Url(if (base.isEmpty()) DandanplayProxyConfig.builtinProxyUrl() else "$base/dandan")
    val all = listOf(bangumi, image, tmdb, dandan)
}

internal fun gatewayEndpointBases(): List<String> = GatewayConnectionPolicy.snapshot.endpoints.all.map { it.toString() }

/** 当前（内置或自定义）网关所有端点的主机集合；DNS 优选与 Coil 严格抓取只认这些主机。 */
internal fun gatewayEndpointHosts(): Set<String> = buildSet {
    gatewayEndpointBases().forEach { endpoint ->
        runCatching { Url(endpoint).host.lowercase() }.getOrNull()
            ?.takeIf { it.isNotBlank() }
            ?.let(::add)
    }
}

/** 仅完整 origin 且路径位于已知模块端点前缀内才算网关资源；异端口或同域其他路径按外部资源处理。 */
internal fun isGatewayEndpointUrl(url: String, snapshot: GatewayConnectionSnapshot = GatewayConnectionPolicy.snapshot): Boolean {
    val target = runCatching { Url(url) }.getOrNull() ?: return false
    if (target.user != null || target.password != null) return false
    val targetScheme = target.protocol.name.lowercase()
    if (targetScheme != "https" && targetScheme != "http") return false
    return snapshot.endpoints.all.any { endpoint ->
        endpoint.user == null && endpoint.password == null &&
            endpoint.protocol.name.equals(target.protocol.name, ignoreCase = true) &&
            endpoint.host.equals(target.host, ignoreCase = true) &&
            endpoint.port == target.port &&
            isPathWithinEndpoint(target.encodedPath, endpoint.encodedPath)
    }
}

private fun isPathWithinEndpoint(path: String, prefix: String): Boolean {
    // OkHttp 会在发送前折叠点段。含歧义分隔符或二次编码的路径不得获得网关头。
    if (path.split('/').any { it == "." || it == ".." } || unsafeGatewayPath.containsMatchIn(path)) return false
    val normalized = prefix.trimEnd('/')
    return if (normalized.isEmpty()) path.startsWith("/") else path == normalized || path.startsWith("$normalized/")
}

private val unsafeGatewayPath = Regex("""\\|%(?:2e|2f|5c|25)""", RegexOption.IGNORE_CASE)
