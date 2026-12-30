package io.github.weiyongzenqi.unuplayer.mediaserver

import io.github.weiyongzenqi.unuplayer.core.network.FileRedirectChain
import io.github.weiyongzenqi.unuplayer.core.network.fileRedirectStatuses
import io.github.weiyongzenqi.unuplayer.core.network.safeFileUrl
import io.github.weiyongzenqi.unuplayer.core.player.HttpRedirectPolicy
import io.github.weiyongzenqi.unuplayer.webdav.createHttpClient
import io.ktor.client.HttpClient
import io.ktor.client.request.header
import io.ktor.client.request.prepareGet
import io.ktor.client.statement.bodyAsChannel
import io.ktor.http.HttpHeaders
import io.ktor.http.URLProtocol
import io.ktor.http.Url
import io.ktor.http.decodeURLPart
import io.ktor.http.encodedPath

/** 单次直放目标。持有任何原站请求头时，必须由应用而非 FFmpeg 处理跳转。 */
class MediaServerPlaybackStream internal constructor(
    val url: String,
    val headers: Map<String, String>,
    val redirectPolicy: HttpRedirectPolicy = HttpRedirectPolicy.DENY,
) {
    init {
        require(headers.isEmpty() || redirectPolicy == HttpRedirectPolicy.DENY)
    }

    override fun toString() = "MediaServerPlaybackStream(url=<redacted>, headers=<redacted>, policy=$redirectPolicy)"
}

/** 只处理由本次媒体服务器会话签发的资源。目录、登录及播放上报保持原有的拒绝跳转策略。 */
internal class MediaServerResourcePolicy(apiBaseUrl: String, private val accessToken: String) {
    private val base = Url(apiBaseUrl)

    fun allowCredentials(url: String): Boolean {
        val target = Url(url)
        return mediaServerUrlsHaveSameOrigin(base, target) && target.isWithinBasePath(base)
    }

    // CDN 常用独立的 token 查询参数。允许独立票据，但不能把会话令牌复制到路径或查询中。
    fun guard(url: String): Boolean = runCatching {
        val target = safeFileUrl(url) ?: return false
        if ('#' in url ||
            target.parameters.names().any { !it.equals("token", true) && isMediaServerCredentialParameter(it) } ||
            base.protocol == URLProtocol.HTTPS && target.protocol != URLProtocol.HTTPS
        ) return false
        var decoded = url
        var path = target.encodedPath
        repeat(3) {
            if (accessToken.isNotBlank() && decoded.contains(accessToken)) return false
            if ('\\' in path || path.split('/').any { it == "." || it == ".." }) return false
            if (!ENCODED_BYTE.containsMatchIn(decoded)) return true
            val next = decoded.decodeURLPart()
            if (next == decoded) return true
            decoded = next
            path = path.decodeURLPart()
        }
        false
    }.getOrDefault(false)

    /** 用一字节 Range 只探测授权端点。离开 API 范围或出现一次性票据后，直接交给无头播放器。 */
    suspend fun resolveStream(
        url: String,
        headers: Map<String, String>,
        client: HttpClient = createHttpClient(),
    ): MediaServerPlaybackStream {
        val chain = FileRedirectChain(url, ::allowCredentials, ::guard)
        if (!chain.authenticated) throw MediaServerException("媒体服务器直放地址无效")
        val probe = client.config { followRedirects = false }
        try {
            while (true) {
                val (status, location) = probe.prepareGet(chain.url) {
                    header(HttpHeaders.Range, "bytes=0-0")
                    headers.forEach { (name, value) -> header(name, value) }
                }.execute { response ->
                    response.bodyAsChannel().cancel(null)
                    response.status.value to response.headers.getAll(HttpHeaders.Location)?.singleOrNull()
                }
                if (status == 200 || status == 206 || status == 416) {
                    // 部分服务器拒绝 Range，允许 mpv 以禁跳转的普通 GET 再试。
                    return MediaServerPlaybackStream(chain.url, headers)
                }
                if (status !in fileRedirectStatuses) throw MediaServerHttpException("DirectPlay", status)
                chain.follow(location)
                if (!chain.authenticated || Url(chain.url).parameters.names().any { it.lowercase() in SIGNATURES }) {
                    return MediaServerPlaybackStream(chain.url, emptyMap(), HttpRedirectPolicy.FOLLOW_LIMITED)
                }
            }
        } finally {
            probe.close()
        }
    }

    private companion object {
        val ENCODED_BYTE = Regex("%[0-9a-fA-F]{2}")
        val SIGNATURES = setOf("sign", "signature", "sig", "token", "x-amz-signature", "x-goog-signature")
    }
}
