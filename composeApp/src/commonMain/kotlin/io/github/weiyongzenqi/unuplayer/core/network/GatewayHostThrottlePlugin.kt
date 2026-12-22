package io.github.weiyongzenqi.unuplayer.core.network

import io.ktor.client.plugins.api.createClientPlugin

/**
 * 严格客户端统一主机退避插件（只安装在 `createStrictHttpClient()`，不装到 WebDAV/媒体流共享客户端）。
 *
 * - 请求前等待目标主机共享退避；
 * - 响应为 429/503、Cloudflare 挑战/52x 或携带 Retry-After 的错误时写入共享退避；
 * - 单次请求总体超时由 OkHttp `callTimeout` 在严格客户端引擎上控制，不污染流式客户端。
 */
internal val GatewayHostThrottlePlugin = createClientPlugin("GatewayHostThrottle") {
    onRequest { request, _ ->
        HostRateLimit.awaitUrl(request.url.toString())
    }
    onResponse { response ->
        val status = response.status.value
        if (HostRateLimit.shouldBackoff(status, response.headers)) {
            HostRateLimit.recordResponse(
                url = response.call.request.url.toString(),
                statusCode = status,
                headers = response.headers,
            )
        }
    }
}
