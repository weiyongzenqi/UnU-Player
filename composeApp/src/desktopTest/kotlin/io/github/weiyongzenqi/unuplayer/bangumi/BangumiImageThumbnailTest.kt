package io.github.weiyongzenqi.unuplayer.bangumi

import io.github.weiyongzenqi.unuplayer.core.network.GatewayConnectionOptions
import io.github.weiyongzenqi.unuplayer.core.network.GatewayConnectionPolicy
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertNull

class BangumiImageThumbnailTest {
    @Test
    fun `仅改写当前网关 i 路由的 pic 和 img 路径并保留 query`() {
        try {
            GatewayConnectionPolicy.configure(GatewayConnectionOptions(), "")
            val base = BangumiGatewayConfig.imageBaseUrl().trimEnd('/')
            assertEquals(
                "$base/r/400/pic/a.jpg?x=1",
                gatewayThumbnailUrl("$base/pic/a.jpg?x=1"),
            )
            assertEquals(
                "$base/r/180/img/b.png",
                gatewayThumbnailUrl("$base/img/b.png", 180),
            )
            assertEquals(
                "$base/r/180/pic/a.jpg",
                gatewayThumbnailUrl("$base/r/180/pic/a.jpg", 400),
                "已有 r 前缀不重复插入",
            )
            assertEquals(
                "$base/pic/a.jpg",
                gatewayThumbnailUrl("$base/pic/a.jpg", 10),
                "越界宽度不改写",
            )
            assertEquals(
                "https://lain.bgm.tv/pic/a.jpg",
                gatewayThumbnailUrl("https://lain.bgm.tv/pic/a.jpg"),
            )
            assertEquals(
                "$base/avatar/a.jpg",
                gatewayThumbnailUrl("$base/avatar/a.jpg"),
            )
            assertEquals(
                "$base/pic/a.jpg#frag",
                gatewayThumbnailUrl("$base/pic/a.jpg#frag"),
            )
            assertNull(gatewayThumbnailUrl("  "))
        } finally {
            GatewayConnectionPolicy.configure(GatewayConnectionOptions(), "")
        }
    }

    @Test
    fun `自定义网关前缀参与缩略图路由`() {
        try {
            GatewayConnectionPolicy.configure(
                GatewayConnectionOptions(gatewayBaseUrl = "https://gw.example.test/prefix"),
                "",
            )
            assertEquals(
                "https://gw.example.test/prefix/bgm/i/r/200/pic/a.jpg?v=2",
                gatewayThumbnailUrl("https://gw.example.test/prefix/bgm/i/pic/a.jpg?v=2", 200),
            )
        } finally {
            GatewayConnectionPolicy.configure(GatewayConnectionOptions(), "")
        }
    }
}
