package io.github.weiyongzenqi.unuplayer.bangumi

import io.github.weiyongzenqi.unuplayer.core.network.APP_USER_AGENT
import io.github.weiyongzenqi.unuplayer.core.network.HostRateLimit
import io.github.weiyongzenqi.unuplayer.core.network.isGatewayEndpointUrl
import io.github.weiyongzenqi.unuplayer.core.network.safeFileUrl
import io.github.weiyongzenqi.unuplayer.core.network.sameFileOrigin
import io.github.weiyongzenqi.unuplayer.core.network.withFileRedirects
import io.github.weiyongzenqi.unuplayer.core.network.GatewayConnectionPolicy
import io.github.weiyongzenqi.unuplayer.core.network.GatewayConnectionSnapshot
import io.ktor.client.HttpClient
import io.ktor.client.statement.HttpResponse
import io.ktor.http.HttpHeaders
import io.ktor.http.URLProtocol
import io.ktor.http.Url

internal enum class ImageKind { POSTER, AVATAR, CONTENT }

/** 只有图片入口才允许网关鉴权，不能把正文中的图片地址当成任意 API 请求。 */
internal fun isGatewayImageEndpoint(value: String, snapshot: GatewayConnectionSnapshot = GatewayConnectionPolicy.snapshot): Boolean {
    if (!isGatewayEndpointUrl(value, snapshot)) return false
    val path = Url(value).encodedPath
    fun within(base: Url, suffix: String) = path.startsWith(base.encodedPath.trimEnd('/') + suffix)
    val endpoints = snapshot.endpoints
    return within(endpoints.image, "/") || within(endpoints.bangumi, "/asset/") ||
        within(endpoints.tmdb, "/asset/") || within(endpoints.dandan, "/asset/")
}

private val posterHosts = setOf(
    "lain.bgm.tv", "image.tmdb.org", "www.themoviedb.org", "media.themoviedb.org",
    "mikanani.me", "mikanime.tv", "cdn.dandanplay.net", "img.dandanplay.net",
)

/** 初始头像由评论提供方按当前官方源／自定义镜像校验。后续仅允许原站和已知图片服务。 */
internal class ImageRedirectPolicy(
    private val initial: String,
    private val kind: ImageKind,
    private val allowedHosts: Set<String> = emptySet(),
    private val snapshot: GatewayConnectionSnapshot = GatewayConnectionPolicy.snapshot,
) {
    private val origin = safeFileUrl(initial)
    private val initialPolicy = if (kind == ImageKind.CONTENT) bangumiContentImageUrlPolicy(initial, allowedHosts) else null
    private val gatewayOrigin = isGatewayImageEndpoint(initial, snapshot)

    fun allowCredentials(value: String) = gatewayOrigin && isGatewayImageEndpoint(value, snapshot)

    fun headers(): Map<String, String> = if (gatewayOrigin) {
        gatewayImageAuthHeaders(initial, snapshot).filterKeys { it != HttpHeaders.UserAgent }
    } else emptyMap()

    fun allows(value: String): Boolean {
        val start = origin ?: return false
        val target = safeFileUrl(value) ?: return false
        if (value.length > 4096 || '#' in value) return false
        val sameSite = sameFileOrigin(initial, value) ||
            (start.host.equals(target.host, true) && start.protocol == URLProtocol.HTTP && start.port == 80 &&
                target.protocol == URLProtocol.HTTPS && target.port == 443)
        val gateway = isGatewayImageEndpoint(value, snapshot)
        if (isGatewayEndpointUrl(value, snapshot) && !gateway) return false
        if (gatewayOrigin && sameSite && !gateway) return false
        val publicHttps = target.protocol == URLProtocol.HTTPS && target.port == 443
        val official = publicHttps && target.host.equals("lain.bgm.tv", true)
        return when (kind) {
            ImageKind.POSTER -> sameSite || gateway || publicHttps && target.host.lowercase() in posterHosts
            ImageKind.AVATAR -> value.length <= 1024 && target.protocol == URLProtocol.HTTPS &&
                (sameSite || gateway || official)
            ImageKind.CONTENT -> {
                if (initialPolicy == BangumiImageUrlPolicy.REJECT) return false
                val policy = bangumiContentImageUrlPolicy(value, allowedHosts)
                policy != BangumiImageUrlPolicy.REJECT &&
                    (official || policy == BangumiImageUrlPolicy.AUTO_LOAD && (sameSite || gateway) ||
                        initialPolicy == BangumiImageUrlPolicy.CLICK_TO_LOAD && sameSite)
            }
        }
    }
}

internal suspend fun <T> HttpClient.withImageRedirects(
    url: String,
    kind: ImageKind,
    maxRedirects: Int,
    allowedHosts: Set<String> = emptySet(),
    consume: suspend (HttpResponse) -> T,
): T {
    val policy = ImageRedirectPolicy(url, kind, allowedHosts)
    return withFileRedirects(
        url = url,
        headers = policy.headers(),
        allowCredentials = policy::allowCredentials,
        guard = policy::allows,
        maxRedirects = maxRedirects,
        accept = "image/*",
        userAgent = APP_USER_AGENT,
        beforeRequest = { HostRateLimit.awaitUrl(it) },
        consume = consume,
    )
}
