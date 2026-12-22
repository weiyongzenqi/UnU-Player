package io.github.weiyongzenqi.unuplayer.library

import io.github.weiyongzenqi.unuplayer.bangumi.BangumiSourcePreset
import io.github.weiyongzenqi.unuplayer.bangumi.TmdbGatewayConfig
import io.github.weiyongzenqi.unuplayer.bangumi.gatewayAssetUrl
import io.github.weiyongzenqi.unuplayer.domain.SettingsState
import kotlinx.coroutines.runBlocking
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertNull

class GatewayImageDownloaderTest {
    @Test
    fun `旧图片在下载边界改写并保留季海报专用实现`() = runBlocking {
        val calls = mutableListOf<String>()
        val delegate = object : RemoteImageDownloader {
            override suspend fun downloadImage(libraryId: Long, showPath: String, fileName: String, remoteUrl: String): String {
                calls += "image:$fileName:$remoteUrl"
                return "local-image"
            }
            override suspend fun downloadSeasonPoster(libraryId: Long, showPath: String, seasonNumber: Int, remoteUrl: String): String {
                calls += "season:$seasonNumber:$remoteUrl"
                return "local-season"
            }
        }
        val downloader = GatewayImageDownloader(delegate, SettingsState())
        val raw = "https://image.tmdb.org/t/p/original/a.jpg"
        val routed = gatewayAssetUrl("tmdb", "/t/p/original/a.jpg", TmdbGatewayConfig.baseUrl())
        assertEquals("local-image", downloader.downloadImage(1, "show", "backdrop.jpg", raw))
        assertEquals("local-season", downloader.downloadSeasonPoster(1, "show", 2, raw))
        assertNull(downloader.downloadImage(1, "show", "x.jpg", "https://untrusted.example.test/x.jpg"))
        assertEquals(listOf("image:backdrop.jpg:$routed", "season:2:$routed"), calls)
        val direct = GatewayImageDownloader(delegate, SettingsState(dandanplayUseProxy = false))
        val dd = "https://cdn.dandanplay.net/img/a.jpg"
        direct.downloadImage(1, "show", "dd.jpg", dd)
        assertEquals("image:dd.jpg:$dd", calls.last())
    }
}
