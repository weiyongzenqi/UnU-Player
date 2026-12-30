package io.github.weiyongzenqi.unuplayer.library

import io.github.weiyongzenqi.unuplayer.core.media.MediaEntry
import io.github.weiyongzenqi.unuplayer.core.media.MediaSource
import io.github.weiyongzenqi.unuplayer.core.media.MediaSourceKind
import io.github.weiyongzenqi.unuplayer.core.media.PlayableMedia
import java.lang.reflect.Proxy
import java.util.concurrent.atomic.AtomicInteger
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertTrue
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.delay
import kotlinx.coroutines.withTimeout

/** 与 Windows 的 LibraryCrossPlatformTests、LibraryScanParityTests 使用相同的文件名及元数据。 */
class ScraperWindowsParityTest {
    @Test
    fun premieredIsFallbackOnlyWhenReleaseDateMissingOrBlank() {
        val show = NfoParser.parseTvShowNfo(
            "<tvshow><title>春日</title><premiered>2026-07-01</premiered><releasedate/></tvshow>",
        )
        val season = NfoParser.parseSeasonNfo(
            "<season><seasonnumber>2</seasonnumber><releasedate>2026-07-08</releasedate><premiered>2025-01-01</premiered></season>",
        )
        assertEquals("2026-07-01", show?.releaseDate)
        assertEquals("2026-07-08", season?.releaseDate)
    }

    @Test
    fun flatShowIncludesSeasonFromEpisodeMetadataAndUsesMatchingArtwork() = runBlocking {
        val show = scan(ScanMode.NFO, mapOf(
            "春日/tvshow.nfo" to "<tvshow><title>春日</title></tvshow>",
            "春日/season02-poster.jpg" to "",
            "春日/01.mkv" to "",
            "春日/02.mkv" to "",
            "春日/02.nfo" to "<episodedetails><season>2</season><episode>2</episode></episodedetails>",
            "春日/02-thumb.png" to "",
        ))
        val season = show.seasons.single()
        assertEquals(2, season.nfo.seasonNumber)
        assertEquals(listOf(2, 2), season.episodes.map { it.first.season })
        assertEquals(listOf(1, 2), season.episodes.map { it.first.episode })
        assertEquals("root/春日/season02-poster.jpg", season.seasonPosterPath)
        assertEquals("root/春日/02-thumb.png", season.episodes.last().second.thumbPath)
    }

    @Test
    fun forceRefreshKeepsDirectSeasonAlongsideNewSeasonAndRejectsDuplicate() = runBlocking {
        for (mode in listOf(ScanMode.NFO, ScanMode.ANCHOR)) {
            val files = mutableMapOf(
                "春日/tvshow.nfo" to "<tvshow><title>春日</title></tvshow>",
                "春日/S01E01.mkv" to "",
                "春日/trailer.mkv" to "",
            )
            val saved = mutableListOf<SavedShow>()
            assertEquals(0, runScan(mode, files, saved).errors)
            assertEquals(1, saved.single().seasons.single().nfo.seasonNumber)
            files["春日/Season 02/season.nfo"] = "<season><seasonnumber>2</seasonnumber></season>"
            files["春日/Season 02/S02E01.mkv"] = ""
            assertEquals(0, runScan(mode, files, saved, force = true).errors)
            assertEquals(2, saved.size)
            val seasons = saved.last().seasons.associateBy { it.nfo.seasonNumber }
            assertEquals(setOf(1, 2), seasons.keys)
            assertEquals("S01E01.mkv", seasons.getValue(1).episodes.single().second.videoName)
            assertEquals("S02E01.mkv", seasons.getValue(2).episodes.single().second.videoName)

            files["春日/Season 01/season.nfo"] = "<season><seasonnumber>1</seasonnumber></season>"
            files["春日/Season 01/S01E02.mkv"] = ""
            val conflict = runScan(mode, files, saved, force = true)
            assertTrue(conflict.errors > 0)
            assertEquals(0, conflict.foundShows)
            assertEquals(2, saved.size, "不能用目录顺序决定保留哪个同号季")
        }
    }

    @Test
    fun directEpisodeCannotReplaceExistingSeasonWhenItsDirectoryOrNfoCannotBeRead() = runBlocking {
        val folder = "春日/Season 01"
        val seasonXml = "<season><seasonnumber>1</seasonnumber></season>"
        val files = mutableMapOf<String, String?>(
            "春日/tvshow.nfo" to "<tvshow><title>春日</title></tvshow>",
            "$folder/season.nfo" to seasonXml,
        )
        for (episode in 1..12) files["$folder/S01E${episode.toString().padStart(2, '0')}.mkv"] = ""
        val saved = mutableListOf<SavedShow>()
        assertEquals(0, runScan(ScanMode.NFO, files, saved).errors)
        assertEquals(12, saved.single().seasons.single().episodes.size)

        files["春日/S01E13.mkv"] = ""
        for (listingFails in listOf(false, true)) {
            files["$folder/season.nfo"] = if (listingFails) seasonXml else null
            val result = runScan(ScanMode.NFO, files, saved, force = true, onList = { path ->
                if (listingFails && path == "root/$folder") error("模拟季度目录列举失败")
            })
            assertTrue(result.errors > 0)
            assertEquals(0, result.foundShows)
            assertEquals(1, saved.size, "不能用直属第 13 集部分覆盖读取失败的第一季")
            assertEquals((1..12).toList(), saved.single().seasons.single().episodes.map { it.first.episode })
        }
    }

    @Test
    fun listedEpisodeNfoReadFailureNeverOverwritesStoredTitle() = runBlocking {
        val files = mutableMapOf<String, String?>(
            "春日/tvshow.nfo" to "<tvshow><title>春日</title></tvshow>",
            "春日/S01E01.mkv" to "",
            "春日/Season 02/season.nfo" to "<season><seasonnumber>2</seasonnumber></season>",
            "春日/Season 02/S02E01.mkv" to "",
            "春日/Season 02/S02E02.mkv" to "",
            "春日/Season 02/S02E01.nfo" to "<episodedetails><title>花开</title></episodedetails>",
        )
        val saved = mutableListOf<SavedShow>()
        assertEquals(0, runScan(ScanMode.NFO, files, saved).errors)
        val second = saved.single().seasons.single { it.nfo.seasonNumber == 2 }
        assertEquals("花开", second.episodes.first().first.title)
        files["春日/Season 02/S02E01.nfo"] = null
        for (throws in listOf(false, true)) {
            val failure = runScan(ScanMode.NFO, files, saved, force = true, concurrency = 4) { path ->
                if (throws && path.endsWith("S02E01.nfo")) error("模拟连接中断")
            }
            assertTrue(failure.errors > 0)
            assertEquals(0, failure.foundShows)
            assertEquals(1, saved.size, "已列出却读取失败的 NFO 不可当作缺失来写库")
        }
    }

    @Test
    fun flatAnchorAndNfoUseSeasonTwoFromFileRatherThanQuarterOrDefault() = runBlocking {
        for (mode in listOf(ScanMode.NFO, ScanMode.ANCHOR)) {
            val show = scan(mode, mapOf(
                "2026年第3季度新番/春日/tvshow.nfo" to "<tvshow><title>春日</title></tvshow>",
                "2026年第3季度新番/春日/S02E01.mkv" to "",
            ))
            assertEquals(2, show.seasons.single().nfo.seasonNumber)
        }
    }

    @Test
    fun specialsUseNfoAndCaseInsensitiveSidecars() = runBlocking {
        val show = scan(ScanMode.NFO, mapOf(
            "TVSHOW.NFO" to """
                <tvshow><actor><title>演员</title><tmdbid>9</tmdbid></actor>
                <title>春日 &amp; 秋日</title><tmdbid>123</tmdbid><originaltitle>四季</originaltitle></tvshow>
            """.trimIndent(),
            "Season 00/SEASON.NFO" to "<season><seasonnumber>0</seasonnumber><title>特别篇</title></season>",
            "Season 00/Bangumi.INI" to "[Bangumi]\nid=456\noffset=-1",
            "Season 00/春日.第 3 話.mkv" to "",
            "Season 00/春日.第 3 話.NFO" to
                "<episodedetails><title>花开</title><episode>7</episode><runtime>24</runtime></episodedetails>",
            "Season 00/春日.【12】.mp4" to "",
        ))
        assertEquals("春日 & 秋日", show.title)
        assertEquals(123L, show.tmdbId)
        val season = show.seasons.single()
        assertEquals(0, season.nfo.seasonNumber)
        assertEquals("特别篇", season.nfo.title)
        assertEquals(BangumiIni(456, -1), season.bangumi)
        assertEquals(listOf(7, 12), season.episodes.map { it.first.episode })
        assertEquals("花开", season.episodes.first().first.title)
        assertEquals(24, season.episodes.first().first.runtime)
        assertEquals("root/Season 00/春日.第 3 話.mkv", season.episodes.first().second.videoPath)
    }

    @Test
    fun anchorUsesDirectoryTitleAndDirectEpisodes() = runBlocking {
        val folder = "B The Beginning"
        val videos = listOf("$folder/$folder - 01.mkv", "$folder/$folder - 02.mkv")
        val files = (videos + "$folder/COVER.JPG").associateWith { "" }
        val show = scan(ScanMode.ANCHOR, files)
        assertEquals(folder, show.title)
        assertEquals("root/$folder/COVER.JPG", show.posterPath)
        val season = show.seasons.single()
        assertEquals(1, season.nfo.seasonNumber)
        assertEquals(listOf(1, 2), season.episodes.map { it.first.episode })
        assertEquals(videos.map { "root/$it" }, season.episodes.map { it.second.videoPath })
    }

    @Test
    fun decoratedSeasonUsesAllVideoExtensionsInBothModes() = runBlocking {
        val extensions = listOf(
            "MP4", "mkv", "WebM", "avi", "mov", "flv", "m4v", "mpg", "mpeg",
            "M2TS", "ts", "mts", "vob", "ogv", "3gp", "wmv", "rm", "rmvb",
        )
        val seasonPath = "春日/[字幕组] 春日 第二季 [1080p]"
        val videos = extensions.mapIndexed { index, ext ->
            "$seasonPath/春日.S02E${(index + 1).toString().padStart(2, '0')}.$ext"
        }
        val files = buildMap {
            put("春日/TVSHOW.NFO", "<tvshow><title>春日</title></tvshow>")
            videos.forEach { put(it, "") }
            put("$seasonPath/字幕组.tv", "")
            put("$seasonPath/春日.S02E01.ass", "")
        }
        for (mode in listOf(ScanMode.NFO, ScanMode.ANCHOR)) {
            val show = scan(mode, files)
            assertEquals("春日", show.title)
            val season = show.seasons.single()
            assertEquals(2, season.nfo.seasonNumber)
            assertEquals((1..18).toList(), season.episodes.map { it.first.episode })
            assertEquals(videos.map { "root/$it" }, season.episodes.map { it.second.videoPath })
        }
    }

    @Test
    fun androidCurrentlyCountsNumberedTrailerAsVideoAndKeepsSeasonOne() = runBlocking {
        val show = scan(ScanMode.NFO, mapOf(
            "春日/tvshow.nfo" to "<tvshow><title>春日</title></tvshow>",
            "春日/Season 1/S01E01.mkv" to "",
            "春日/Season 2/S02E01-trailer.mkv" to "",
        ))
        // Windows 忽略预告，两端都必须保留第一季正片。
        val seasons = show.seasons.associateBy { it.nfo.seasonNumber }
        assertEquals("S01E01.mkv", seasons.getValue(1).episodes.single().second.videoName)
        assertEquals("S02E01-trailer.mkv", seasons.getValue(2).episodes.single().second.videoName)
    }

    private data class SavedShow(
        val title: String,
        val tmdbId: Long?,
        val posterPath: String?,
        val seasons: List<SeasonScanData>,
    )

    @Test
    fun webDavSeasonUsesBoundedReadsAndPreservesEpisodeOrder() = runBlocking {
        val files = buildMap {
            put("tvshow.nfo", "<tvshow><title>春日</title></tvshow>")
            put("Season 01/season.nfo", "<season><seasonnumber>1</seasonnumber></season>")
            for (index in 1..9) {
                put("Season 01/S01E0$index.mkv", "")
                put("Season 01/S01E0$index.nfo", "<episodedetails><title>第${index}集</title><episode>$index</episode></episodedetails>")
            }
        }
        for (concurrency in listOf(2, 8)) {
            val active = AtomicInteger()
            val peak = AtomicInteger()
            val reached = CompletableDeferred<Unit>()
            val expected = minOf(concurrency, 4)
            val show = scan(ScanMode.NFO, files, concurrency) { path ->
                if ("/S01E" in path) {
                    val current = active.incrementAndGet()
                    try {
                        peak.updateAndGet { maxOf(current, it) }
                        if (current == expected) reached.complete(Unit)
                        withTimeout(5_000) { reached.await() }
                        if (path.endsWith("01.nfo")) delay(10)
                    } finally {
                        active.decrementAndGet()
                    }
                }
            }
            assertEquals(expected, peak.get())
            assertEquals((1..9).map { "第${it}集" }, show.seasons.single().episodes.map { it.first.title })
        }
    }

    private suspend fun scan(
        mode: ScanMode,
        files: Map<String, String>,
        concurrency: Int = 1,
        onRead: suspend (String) -> Unit = {},
    ): SavedShow {
        val saved = mutableListOf<SavedShow>()
        val result = runScan(mode, files, saved, concurrency = concurrency, onRead = onRead)
        assertEquals(0, result.errors, result.firstErrorMessage.orEmpty())
        assertEquals(1, result.foundShows)
        return saved.single()
    }

    private suspend fun runScan(
        mode: ScanMode,
        files: Map<String, String?>,
        saved: MutableList<SavedShow>,
        force: Boolean = false,
        concurrency: Int = 1,
        onList: suspend (String) -> Unit = {},
        onRead: suspend (String) -> Unit = {},
    ): ScanResult {
        val repo = Proxy.newProxyInstance(
            ScrapedLibraryRepository::class.java.classLoader,
            arrayOf(ScrapedLibraryRepository::class.java),
        ) { _, method, args ->
            when (method.name) {
                "listShowPaths" -> emptyList<String>()
                "isBlocked" -> false
                "showExists" -> saved.isNotEmpty()
                "upsertShow" -> {
                    // 按 upsertShow 的形参顺序记录实际写入的标题、身份、封面和季度。
                    val values = checkNotNull(args)
                    val seasons = (values[17] as List<*>).map { it as SeasonScanData }
                    saved += SavedShow(values[5] as String, values[2] as Long?, values[13] as String?, seasons)
                    1L
                }
                "reapplyOnlineMeta" -> Unit
                else -> error("未配置仓库调用 ${method.name}")
            }
        } as ScrapedLibraryRepository
        val source = TreeSource(files, onList, onRead)
        val library = LibraryConfig(
            id = 1, name = "对照", sourceKind = source.kind, connectionId = "test", localUri = null,
            rootPath = "root", scanDepth = 8, scanMode = mode, anchorFilenames = listOf("cover.jpg"),
            lastScannedAt = null, createdAt = 0,
        )
        val config = ScanConfig(requestIntervalMs = 0, concurrency = concurrency, depth = 8, timeoutSeconds = 30)
        return ScrapedLibraryScanner(source, library, repo, config).scan(force = force)
    }

    private class TreeSource(
        private val files: Map<String, String?>,
        private val onList: suspend (String) -> Unit,
        private val onRead: suspend (String) -> Unit,
    ) : MediaSource {
        override val kind = MediaSourceKind.WEBDAV
        override val displayName = "对照"

        override suspend fun listFolderAll(path: String): List<MediaEntry> {
            onList(path)
            val prefix = "$path/"
            return files.keys.mapNotNull { file ->
                val fullPath = "root/$file"
                if (!fullPath.startsWith(prefix)) return@mapNotNull null
                val rest = fullPath.removePrefix(prefix)
                val name = rest.substringBefore('/')
                MediaEntry(name, prefix + name, '/' in rest)
            }.distinctBy { it.path }
        }

        override suspend fun listFolder(path: String) = listFolderAll(path)
        override suspend fun readTextFile(path: String): String? {
            onRead(path)
            return files[path.removePrefix("root/")]
        }
        override suspend fun resolvePlayMedia(entry: MediaEntry): PlayableMedia = error("扫描不播放媒体")
        override suspend fun testConnection() = true
        override fun close() = Unit
    }
}
