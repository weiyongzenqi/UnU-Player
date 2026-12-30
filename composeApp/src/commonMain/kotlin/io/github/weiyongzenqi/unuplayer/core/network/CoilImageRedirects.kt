package io.github.weiyongzenqi.unuplayer.core.network

import io.github.weiyongzenqi.unuplayer.bangumi.ImageKind
import io.github.weiyongzenqi.unuplayer.bangumi.ImageRedirectPolicy
import io.github.weiyongzenqi.unuplayer.webdav.createStrictHttpClient
import io.ktor.client.plugins.api.Send
import io.ktor.client.plugins.api.createClientPlugin
import io.ktor.client.statement.bodyAsChannel
import io.ktor.http.HttpHeaders
import io.ktor.http.HttpMethod
import io.ktor.http.Url
import io.ktor.http.takeFrom

/**
 * Coil 自己管理磁盘缓存和流式解码。只在它使用的严格客户端上接管图片 GET，
 * 让 304 和最终响应体仍交给原抓取器，跳转的中间响应则立即取消。
 */
internal val CoilImageRedirects = createClientPlugin("CoilImageRedirects") {
    on(Send) { request ->
        check(request.method == HttpMethod.Get) { "图片仅支持 GET" }
        val start = request.url.buildString()
        val policy = ImageRedirectPolicy(start, ImageKind.POSTER)
        val chain = FileRedirectChain(start, policy::allowCredentials, policy::allows, maxRedirects = 3)
        request.headers.remove("X-API-Key")
        if (chain.authenticated) {
            policy.headers().forEach { (name, value) -> request.headers.append(name, value) }
        }
        var call = proceed(request)
        while (call.response.status.value in fileRedirectStatuses) {
            call.response.bodyAsChannel().cancel(null)
            chain.follow(call.response.headers.getAll(HttpHeaders.Location)?.singleOrNull())
            // 不能让 URLBuilder 延续上次签名参数，也不能转发条件请求或来源站头到 CDN。
            val key = if (chain.authenticated) request.headers["X-API-Key"] else null
            request.headers.clear()
            request.headers.append(HttpHeaders.Accept, "image/*")
            request.headers.append(HttpHeaders.UserAgent, APP_USER_AGENT)
            key?.let { request.headers.append("X-API-Key", it) }
            request.url.takeFrom(Url(chain.url))
            HostRateLimit.awaitUrl(chain.url)
            call = proceed(request)
        }
        if (call.response.status.value in 200..299 && !call.response.isCompleteFileResponse) {
            call.response.bodyAsChannel().cancel(null)
            throw FileRedirectException("拒绝不完整的图片响应")
        }
        call
    }
}

internal val coilImageHttpClient = lazy {
    createStrictHttpClient().config {
        followRedirects = false
        install(CoilImageRedirects)
    }
}
