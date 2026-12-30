package io.github.weiyongzenqi.unuplayer.danmaku.source

import io.ktor.client.HttpClient
import kotlinx.coroutines.CancellationException
import io.github.weiyongzenqi.unuplayer.core.network.hashRemotePrefix
import io.github.weiyongzenqi.unuplayer.webdav.createHttpClient

/**
 * 远程文件(WebDAV/HTTP)前 16MB 哈希: Range GET 拉 16MB + 流式分块 MD5(不整块分配 16MB)。
 * 用于 WebDAV 视频的弹幕哈希匹配回落(本地文件用 [calcDanmakuHash])。
 *
 * @param url 完整 URL(如 WebDAV 播放 URL)
 * @param authHeader Authorization 头(如 "Basic xxx"), 空=匿名
 * @return (fileSize, fileHash); null=失败
 */
suspend fun remoteHashForUrl(url: String, authHeader: String): Pair<Long, String>? =
    remoteHashForUrl(url, authHeader, createHttpClient())

/** 哈希始终从稳定地址独立获取签名，跳出媒体服务器认证范围后只能匿名取样。 */
suspend fun remoteHashForMediaServer(
    url: String,
    headers: Map<String, String>,
    allowCredentials: (String) -> Boolean = { true },
    guard: (String) -> Boolean = { true },
): Pair<Long, String>? = remoteHashForUrl(url, headers, createHttpClient(), allowCredentials, guard)

internal suspend fun remoteHashForUrl(
    url: String,
    authHeader: String,
    httpClient: HttpClient,
): Pair<Long, String>? = remoteHashForUrl(
    url = url,
    headers = if (authHeader.isEmpty()) emptyMap() else mapOf("Authorization" to authHeader),
    httpClient = httpClient,
)

internal suspend fun remoteHashForUrl(
    url: String,
    headers: Map<String, String>,
    httpClient: HttpClient,
    allowCredentials: (String) -> Boolean = { true },
    guard: (String) -> Boolean = { true },
): Pair<Long, String>? = try {
    httpClient.hashRemotePrefix(url, headers, allowCredentials, guard)
} catch (cancelled: CancellationException) {
    throw cancelled
} catch (_: Throwable) {
    null
}
