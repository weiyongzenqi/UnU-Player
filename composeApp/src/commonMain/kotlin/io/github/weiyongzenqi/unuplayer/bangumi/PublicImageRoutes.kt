package io.github.weiyongzenqi.unuplayer.bangumi

import io.github.weiyongzenqi.unuplayer.danmaku.source.DandanplayProxyConfig
import io.ktor.http.Url
import io.ktor.http.encodeURLParameter

/**
 * 只用于公共海报/头像的入口；评论外链、媒体源和同步不得调用此解析器。
 *
 * 已知图床（lain/TMDB/弹弹/Mikan）按配置改写成网关地址；合规性校验不通过时返回 null。
 * 非受管主机按预设处理：GATEWAY 预设返回 null（内置网关不静默直连未知图床），
 * 官方/自定义预设原样返回。需要"解析失败也保留原图"的调用方（如 Ani-RSS 订阅封面，
 * 其图片来自用户自建服务）应在调用处用 `?: 原值` 兜底。
 */
fun publicImageUrl(
    value: String?,
    bangumi: BangumiEndpointConfig = GATEWAY_BANGUMI_ENDPOINTS,
    ddGateway: Boolean = true,
): String? {
    val raw = value?.trim()?.takeIf { it.isNotEmpty() && it.length <= 2048 } ?: return null
    val normalized = if (raw.startsWith("//")) "https:$raw" else raw
    val url = runCatching { Url(normalized) }.getOrNull() ?: return null
    if (url.user != null || url.password != null || '#' in normalized) return null
    // 只接受 http(s)：file://、content:// 等由调用方自己处理，不在这里放行。
    if (url.protocol.name != "https" && url.protocol.name != "http") return null
    val gatewayBases = listOf(BangumiGatewayConfig.apiBaseUrl(), TmdbGatewayConfig.baseUrl(), DandanplayProxyConfig.proxyUrl())
    if (gatewayBases.any { isWithinImageBase(url, it) }) return normalized
    if (bangumi.preset == BangumiSourcePreset.CUSTOM && isWithinImageBase(url, bangumi.imageBaseUrl)) return normalized

    val host = url.host.lowercase()
    if (host !in KNOWN_IMAGE_HOSTS) {
        return if (bangumi.preset == BangumiSourcePreset.GATEWAY) null else normalized
    }
    // 受管图床：接下来要拼进网关 URL，必须逐项校验，不合法就放弃这张图。
    if (url.protocol.name != "https" && !(url.protocol.name == "http" && host == "lain.bgm.tv")) return null
    if (url.port != url.protocol.defaultPort) return null
    if (host != "lain.bgm.tv" && (url.encodedQuery.isNotEmpty() || url.trailingQuery)) return null
    val path = url.encodedPath
    if (!PUBLIC_IMAGE_PATH.matches(path) || ".." in path || "//" in path) return null
    return when (host) {
        "lain.bgm.tv" -> if (bangumi.preset == BangumiSourcePreset.GATEWAY) {
            bangumi.imageBaseUrl.trimEnd('/') + path + querySuffix(url)
        } else "https://lain.bgm.tv$path" + querySuffix(url)
        "image.tmdb.org" -> gatewayAssetUrl("tmdb", path, TmdbGatewayConfig.baseUrl())
        "cdn.dandanplay.net" -> if (ddGateway) gatewayAssetUrl("dd", path, DandanplayProxyConfig.proxyUrl()) else normalized
        "img.dandanplay.net" -> if (ddGateway) gatewayAssetUrl("dd-img", path, DandanplayProxyConfig.proxyUrl()) else normalized
        "mikanani.me" -> gatewayAssetUrl("mikan", path, BangumiGatewayConfig.apiBaseUrl())
        "mikanime.tv" -> gatewayAssetUrl("mikan-tv", path, BangumiGatewayConfig.apiBaseUrl())
        else -> normalized
    }
}

/** 由网关统一代理的图床；其余主机一律原样返回。 */
private val KNOWN_IMAGE_HOSTS = setOf(
    "lain.bgm.tv",
    "image.tmdb.org",
    "cdn.dandanplay.net",
    "img.dandanplay.net",
    "mikanani.me",
    "mikanime.tv",
)

internal fun gatewayAssetUrl(source: String, path: String, base: String): String =
    base.trimEnd('/') + "/asset/" + source + "?path=" + path.encodeURLParameter()

private fun isWithinImageBase(url: Url, base: String): Boolean {
    val origin = runCatching { Url(base) }.getOrNull() ?: return false
    val path = origin.encodedPath.trimEnd('/')
    return url.protocol == origin.protocol && url.host.equals(origin.host, true) && url.port == origin.port &&
        (url.encodedPath == path || url.encodedPath.startsWith("$path/"))
}

private val PUBLIC_IMAGE_PATH = Regex("^/[A-Za-z0-9/_.-]{1,1000}$")

private fun querySuffix(url: Url): String = if (url.encodedQuery.isEmpty()) "" else "?" + url.encodedQuery
