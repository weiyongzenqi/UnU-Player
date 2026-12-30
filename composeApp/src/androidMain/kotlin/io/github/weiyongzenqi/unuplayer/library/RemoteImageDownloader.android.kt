package io.github.weiyongzenqi.unuplayer.library

import android.content.Context
import io.github.weiyongzenqi.unuplayer.domain.SettingsState
import io.github.weiyongzenqi.unuplayer.platform.AndroidAppLogger
import io.github.weiyongzenqi.unuplayer.platform.AppLogger
import java.io.File

fun ScrapeFactory.createAndroidScraper(
    context: Context,
    settings: SettingsState,
    repository: ScrapedLibraryRepository,
): AnimeScraper = createScraper(
    settings,
    repository,
    AndroidRemoteImageDownloader(
        context.applicationContext,
        cacheMaxSizeBytes = settings.posterWallImageCacheSizeMb.coerceIn(50, 2000).toLong() * 1024L * 1024L,
    ),
)

/**
 * Android 远程图片下载: 经 [PosterCache] 下载到稳定子目录 + 原子发布 + LRU 淘汰。
 * 返回绝对路径, 显示直读(rememberScrapedImageModel 的 isLocalThumbFile 绝对路径分支)。
 */
class AndroidRemoteImageDownloader(
    private val context: Context,
    private val maxImageBytes: Long = 4L * 1024L * 1024L,
    private val cacheMaxSizeBytes: Long = 200L * 1024L * 1024L,
) : RemoteImageDownloader {

    override suspend fun downloadImage(
        libraryId: Long,
        showPath: String,
        fileName: String,
        remoteUrl: String,
    ): String? {
        val showKey = onlineScrapeCacheKey(libraryId, showPath)
        val file = PosterCache.get(context).get(
            showKey = showKey,
            imageBasename = fileName,
            sourceIdentity = remoteUrl,
            maxSizeBytes = cacheMaxSizeBytes,
            maxFileBytes = maxImageBytes,
            downloader = { dest -> writeImageToFile(remoteUrl, dest) },
        ) ?: return null
        return file.absolutePath
    }

    private suspend fun writeImageToFile(remoteUrl: String, dest: File): Boolean {
        val logger: AppLogger? = runCatching { AndroidAppLogger.get(context) }.getOrNull()
        val outcome = RemoteImageFetcher.fetchImageDetailed(remoteUrl, maxImageBytes)
        if (outcome is RemoteImageFetcher.ImageFetchOutcome.Failure) {
            logFetchFailure(logger, outcome.reason, remoteUrl)
            return false
        }
        val bytes = (outcome as RemoteImageFetcher.ImageFetchOutcome.Success).bytes
        return runCatching { dest.writeBytes(bytes); true }.getOrDefault(false)
    }
}
