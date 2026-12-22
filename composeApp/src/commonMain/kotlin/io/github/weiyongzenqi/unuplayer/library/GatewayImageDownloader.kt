package io.github.weiyongzenqi.unuplayer.library

import io.github.weiyongzenqi.unuplayer.bangumi.publicImageUrl
import io.github.weiyongzenqi.unuplayer.domain.SettingsState
import io.github.weiyongzenqi.unuplayer.domain.bangumiEndpoints

/** 与 scraper 一起按设置创建，旧记录恢复也走同一规则，不改变媒体源下载器。 */
internal class GatewayImageDownloader(
    private val delegate: RemoteImageDownloader,
    private val settings: SettingsState,
) : RemoteImageDownloader {
    override suspend fun downloadImage(libraryId: Long, showPath: String, fileName: String, remoteUrl: String): String? {
        val url = publicImageUrl(remoteUrl, settings.bangumiEndpoints(), settings.dandanplayUseProxy) ?: return null
        return delegate.downloadImage(libraryId, showPath, fileName, url)
    }
    override suspend fun downloadSeasonPoster(libraryId: Long, showPath: String, seasonNumber: Int, remoteUrl: String): String? {
        val url = publicImageUrl(remoteUrl, settings.bangumiEndpoints(), settings.dandanplayUseProxy) ?: return null
        return delegate.downloadSeasonPoster(libraryId, showPath, seasonNumber, url)
    }
}
