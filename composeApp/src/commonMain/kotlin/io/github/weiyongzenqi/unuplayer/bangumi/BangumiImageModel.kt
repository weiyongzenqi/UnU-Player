package io.github.weiyongzenqi.unuplayer.bangumi

import coil3.PlatformContext
import coil3.network.NetworkHeaders
import coil3.network.httpHeaders
import coil3.request.ImageRequest
import io.github.weiyongzenqi.unuplayer.core.network.APP_USER_AGENT

/**
 * 模型只包含公开 UA。密钥由受控图片客户端发送时附加，防止旧模型或默认网络工厂转发密钥。
 */
fun bangumiImageModel(context: PlatformContext, url: String): Any {
    return ImageRequest.Builder(context)
        .data(url)
        .httpHeaders(
            NetworkHeaders.Builder().apply {
                set("User-Agent", APP_USER_AGENT)
            }.build(),
        )
        .build()
}
