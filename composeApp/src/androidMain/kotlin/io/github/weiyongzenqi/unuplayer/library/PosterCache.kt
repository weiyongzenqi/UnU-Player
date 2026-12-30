package io.github.weiyongzenqi.unuplayer.library

import android.content.Context
import io.github.weiyongzenqi.unuplayer.util.Crypto
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import java.io.File
import java.io.FileOutputStream
import java.io.IOException
import java.nio.file.AtomicMoveNotSupportedException
import java.nio.file.FileVisitResult
import java.nio.file.Files
import java.nio.file.LinkOption
import java.nio.file.Path
import java.nio.file.SimpleFileVisitor
import java.nio.file.StandardCopyOption
import java.nio.file.attribute.BasicFileAttributes

/** Android 海报/缩略图缓存：按目标 single-flight、临时文件原子发布、近似 LRU 容量淘汰。 */
class PosterCache internal constructor(
    private val cacheDir: File,
    private val trimIntervalMillis: Long = TRIM_INTERVAL_MILLIS,
    private val createTempFile: (Path, String, String) -> Path = { parent, prefix, suffix ->
        Files.createTempFile(parent, prefix, suffix)
    },
) {
    private data class KeyLock(val mutex: Mutex = Mutex(), var users: Int = 0)
    private class ShowGenerationState(var generation: Long = 0L, var activeSlots: Int = 0)
    internal data class ImportedFile(val file: File, val created: Boolean)

    private val rootFile: File by lazy {
        cacheDir.absoluteFile.apply { mkdirs() }.canonicalFile.also { root ->
            // 清理旧版直接放在 postercache 根目录中的 md5 flat 文件。
            runCatching { root.listFiles()?.filter { it.isFile }?.forEach { it.delete() } }
        }
    }
    private val rootPath: Path by lazy { rootFile.toPath().normalize() }
    private val stateMutex = Mutex()
    private val keyLocks = mutableMapOf<String, KeyLock>()
    private val maintenanceMutex = Mutex()
    private var globalGeneration = 0L
    private val showGenerations = mutableMapOf<String, ShowGenerationState>()
    private var lastTrimAt = 0L
    private var orphanCleanupDone = false

    @Volatile
    private var maxSizeLimit = DEFAULT_MAX_SIZE_BYTES

    suspend fun get(
        showKey: String,
        imageBasename: String,
        sourceIdentity: String,
        maxSizeBytes: Long,
        maxFileBytes: Long = MAX_POSTER_IMAGE_BYTES,
        downloader: suspend (File) -> Boolean,
    ): File? = withContext(Dispatchers.IO) {
        require(maxFileBytes > 0L) { "单文件缓存上限必须为正数" }
        applyMaxSize(maxSizeBytes)
        val showSegment = safeSegment(showKey)
        val target = targetPath(showSegment, imageBasename, sourceIdentity)
        val key = target.toString()
        val keyLock = acquireKeyLock(key)
        try {
            keyLock.mutex.withLock keyLock@ {
                val now = System.currentTimeMillis()
                val slot = maintenanceMutex.withLock maintenance@ {
                    cleanupOrphanPartsLocked()
                    try {
                        ensureSafeShowDirectory(target.parent)
                    } catch (_: Exception) {
                        return@maintenance null
                    }
                    if (isCompleteFile(target, maxFileBytes)) {
                        touchIfStale(target, now)
                        return@withContext target.toFile()
                    }
                    val part = try {
                        createTempFile(target.parent, ".${target.fileName}.", ".part")
                    } catch (_: Exception) {
                        return@maintenance null
                    }
                    try {
                        val showState = showGenerations.getOrPut(showSegment) { ShowGenerationState() }
                        showState.activeSlots++
                        DownloadSlot(
                            part = part,
                            globalGeneration = globalGeneration,
                            showState = showState,
                            showGeneration = showState.generation,
                        )
                    } catch (error: Throwable) {
                        runCatching { Files.deleteIfExists(part) }
                        throw error
                    }
                } ?: return@keyLock null

                try {
                    val downloaded = downloader(slot.part.toFile())
                    if (!downloaded || !isCompleteFile(slot.part, maxFileBytes)) return@keyLock null

                    val published = maintenanceMutex.withLock maintenance@ {
                        val generationMatches = globalGeneration == slot.globalGeneration &&
                            showGenerationMatchesLocked(showSegment, slot.showState, slot.showGeneration)
                        if (!generationMatches) return@maintenance false
                        ensureSafeShowDirectory(target.parent)
                        moveAtomically(slot.part, target)
                        true
                    }
                    if (!published) return@keyLock null

                    trimIfNeeded(force = false)
                    target.toFile().takeIf { isCompleteFile(target, maxFileBytes) }
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (_: Throwable) {
                    null
                } finally {
                    runCatching { Files.deleteIfExists(slot.part) }
                    releaseShowGeneration(showSegment, slot.showState)
                }
            }
        } finally {
            releaseKeyLock(key, keyLock)
        }
    }

    suspend fun clear() = withContext(Dispatchers.IO) {
        maintenanceMutex.withLock {
            globalGeneration++
            cleanupOrphanPartsLocked()
            deleteTreeLocked(rootPath, keepRoot = true)
            showGenerations.clear()
            lastTrimAt = 0L
        }
    }

    suspend fun clearShow(showKey: String) = withContext(Dispatchers.IO) {
        val showSegment = safeSegment(showKey)
        maintenanceMutex.withLock {
            val showState = showGenerations.getOrPut(showSegment) { ShowGenerationState() }
            showState.generation++
            cleanupOrphanPartsLocked()
            deleteTreeLocked(safeShowDirectory(showSegment), keepRoot = false)
            // 有在途 slot 时保留 state，避免清理后重建的默认 generation 重新接纳旧任务。
            if (showState.activeSlots == 0 && showGenerations[showSegment] === showState) {
                showGenerations.remove(showSegment)
            }
        }
    }

    /**
     * 按范围统计缓存占用。设置页要把「番剧海报与集照」和「在线刮削图片」分开显示。
     * 在线刮削的目录名是 onlineScrapeCacheKey 经 safeSegment 后的结果（`/` 被替换成 `_`），
     * 因此表现为顶层的 `online-scrape_` 前缀目录，而不是嵌套子目录。
     */
    suspend fun sizeBytes(scope: PosterCacheScope): Long = withContext(Dispatchers.IO) {
        maintenanceMutex.withLock {
            cleanupOrphanPartsLocked()
            cacheFilesLocked()
                .filter { scope == PosterCacheScope.ALL || scopeMatches(scope, relativePathOf(it)) }
                .sumOf { fileSize(it) }
        }
    }

    /**
     * 只清指定范围。提升 generation 让在途下载的发布被丢弃，避免清理后又被旧任务写回；
     * 全量清理直接委托 [clear]。
     */
    suspend fun clear(scope: PosterCacheScope) = withContext(Dispatchers.IO) {
        if (scope == PosterCacheScope.ALL) return@withContext clear()
        maintenanceMutex.withLock {
            cleanupOrphanPartsLocked()
            // 只让命中范围的在途下载失效：走 showGenerations 的逐 key 版本，
            // 不动 globalGeneration，避免清在线刮削图时把正在下载的番剧海报一起丢掉。
            // 顶层条目逐个判定：命中范围的目录整棵删掉，根目录下的散落文件按文件名判定。
            runCatching {
                rootFile.listFiles()?.forEach { child ->
                    if (scopeMatches(scope, child.name)) {
                        if (child.isDirectory) {
                            deleteTreeLocked(child.toPath().toAbsolutePath().normalize(), keepRoot = false)
                        } else {
                            runCatching { child.delete() }
                        }
                    }
                }
            }
            showGenerations.keys.filter { scopeMatches(scope, it) }.forEach { key ->
                showGenerations.getOrPut(key) { ShowGenerationState() }.generation++
            }
            lastTrimAt = 0L
        }
    }

    /** 相对 root 的路径(统一 / 分隔), 用于范围判定。 */
    private fun relativePathOf(path: Path): String =
        runCatching { rootPath.relativize(path.toAbsolutePath().normalize()).toString().replace('\\', '/') }
            .getOrDefault("")

    private fun scopeMatches(scope: PosterCacheScope, relative: String): Boolean {
        val top = relative.trimStart('/').substringBefore('/')
        val online = top.startsWith(ONLINE_SCRAPE_DIR_PREFIX)
        return if (scope == PosterCacheScope.ONLINE_SCRAPE) online else !online
    }

    /**
     * 集照本地生成文件路径: <rootFile>/<showKey>/ep<episodeId>.jpg。
     * 目录自动创建(经 [ensureSafeShowDirectory], 含越界/符号链接校验); 文件在 showKey 目录内,
     * [clearShow] 自动删除。调用方([AndroidEpisodeThumbGenerator])负责写 JPEG。
     */
    fun episodeThumbFile(showKey: String, episodeId: Long): File {
        val showSegment = safeSegment(showKey)
        val dir = safeShowDirectory(showSegment)
        ensureSafeShowDirectory(dir)
        return dir.resolve("ep$episodeId.jpg").toFile()
    }

    /** 导入在线图片：复用完整既有目标；新文件经同目录 part 原子发布；发布前回调仅用于并发测试。 */
    internal suspend fun importShowImage(
        showKey: String,
        imageBasename: String,
        sourceIdentity: String,
        bytes: ByteArray,
        beforePublishForTest: suspend () -> Unit = {},
    ): ImportedFile? {
        val showSegment = safeSegment(showKey)
        val target = targetPath(showSegment, imageBasename, sourceIdentity)
        return importFile(
            showSegment,
            target,
            replaceExisting = false,
            bytes = bytes,
            beforePublishForTest = beforePublishForTest,
        )
    }

    /** 导入本地集照：始终以 part 原子替换；写入或发布失败时保留既有目标。 */
    internal suspend fun importEpisodeThumb(
        showKey: String,
        episodeId: Long,
        bytes: ByteArray,
    ): ImportedFile? {
        val showSegment = safeSegment(showKey)
        val target = safeShowDirectory(showSegment).resolve("ep$episodeId.jpg").normalize()
        require(isWithinRoot(target) && target != rootPath) { "缓存目标越界" }
        return importFile(
            showSegment,
            target,
            replaceExisting = true,
            bytes = bytes,
            beforePublishForTest = {},
        )
    }

    /** 列某 showKey 子目录下的文件(媒体库导出图片收集用; 目录不存在返回空)。 */
    internal suspend fun listShowFiles(showKey: String): List<File> = withContext(Dispatchers.IO) {
        runCatching {
            safeShowDirectory(safeSegment(showKey)).toFile().listFiles()?.filter { it.isFile }.orEmpty()
        }.getOrDefault(emptyList())
    }

    suspend fun sizeBytes(): Long = withContext(Dispatchers.IO) {
        maintenanceMutex.withLock {
            cleanupOrphanPartsLocked()
            cacheFilesLocked().sumOf { path -> fileSize(path) }
        }
    }

    internal suspend fun updateMaxSizeBytes(maxSizeBytes: Long) = withContext(Dispatchers.IO) {
        applyMaxSize(maxSizeBytes)
    }

    /** 导入结束后的强制容量整理；只消费当前配置，不改变 [maxSizeLimit]。 */
    internal suspend fun trimToCurrentLimit() = withContext(Dispatchers.IO) {
        trimIfNeeded(force = true)
    }

    internal suspend fun generationStateCountForTest(): Int = maintenanceMutex.withLock { showGenerations.size }

    private data class DownloadSlot(
        val part: Path,
        val globalGeneration: Long,
        val showState: ShowGenerationState,
        val showGeneration: Long,
    )

    private data class ImportSlot(
        val part: Path,
        val globalGeneration: Long,
        val showState: ShowGenerationState,
        val showGeneration: Long,
        val targetExisted: Boolean,
    )

    private suspend fun importFile(
        showSegment: String,
        target: Path,
        replaceExisting: Boolean,
        bytes: ByteArray,
        beforePublishForTest: suspend () -> Unit,
    ): ImportedFile? = withContext(Dispatchers.IO) {
        val key = target.toString()
        val keyLock = acquireKeyLock(key)
        try {
            keyLock.mutex.withLock {
                val (existing, slot) = maintenanceMutex.withLock {
                    cleanupOrphanPartsLocked()
                    ensureSafeShowDirectory(target.parent)
                    val targetExisted = isCompleteFile(target)
                    if (targetExisted && !replaceExisting) {
                        target.toFile() to null
                    } else {
                        val part = createTempFile(target.parent, ".${target.fileName}.", ".part")
                        try {
                            val showState = showGenerations.getOrPut(showSegment) { ShowGenerationState() }
                            showState.activeSlots++
                            null to ImportSlot(
                                part = part,
                                globalGeneration = globalGeneration,
                                showState = showState,
                                showGeneration = showState.generation,
                                targetExisted = targetExisted,
                            )
                        } catch (error: Throwable) {
                            runCatching { Files.deleteIfExists(part) }
                            throw error
                        }
                    }
                }
                if (existing != null) return@withLock ImportedFile(existing, created = false)
                val writeSlot = requireNotNull(slot)
                try {
                    FileOutputStream(writeSlot.part.toFile()).use { output ->
                        output.write(bytes)
                        output.fd.sync()
                    }
                    if (!isCompleteFile(writeSlot.part)) return@withLock null

                    beforePublishForTest()
                    val published = maintenanceMutex.withLock {
                        val generationMatches = globalGeneration == writeSlot.globalGeneration &&
                            showGenerationMatchesLocked(
                                showSegment,
                                writeSlot.showState,
                                writeSlot.showGeneration,
                            )
                        if (!generationMatches) return@withLock false
                        ensureSafeShowDirectory(target.parent)
                        moveAtomicallyStrict(writeSlot.part, target)
                        true
                    }
                    if (!published) return@withLock null
                    ImportedFile(target.toFile(), created = !writeSlot.targetExisted)
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (_: Throwable) {
                    null
                } finally {
                    runCatching { Files.deleteIfExists(writeSlot.part) }
                    releaseShowGeneration(showSegment, writeSlot.showState)
                }
            }
        } finally {
            releaseKeyLock(key, keyLock)
        }
    }

    private suspend fun acquireKeyLock(key: String): KeyLock = stateMutex.withLock {
        keyLocks.getOrPut(key) { KeyLock() }.also { it.users++ }
    }

    private suspend fun releaseKeyLock(key: String, lock: KeyLock) = stateMutex.withLock {
        lock.users--
        if (lock.users == 0 && keyLocks[key] === lock) keyLocks.remove(key)
    }

    private fun showGenerationMatchesLocked(
        showSegment: String,
        showState: ShowGenerationState,
        showGeneration: Long,
    ): Boolean {
        val current = showGenerations[showSegment]
        return current === showState && current.generation == showGeneration
    }

    private suspend fun releaseShowGeneration(showSegment: String, showState: ShowGenerationState) {
        withContext(NonCancellable) {
            maintenanceMutex.withLock {
                if (showState.activeSlots > 0) showState.activeSlots--
                if (showState.activeSlots == 0 && showGenerations[showSegment] === showState) {
                    showGenerations.remove(showSegment)
                }
            }
        }
    }

    private suspend fun applyMaxSize(maxSizeBytes: Long) {
        if (maxSizeBytes <= 0L) return
        val lowered = maintenanceMutex.withLock {
            cleanupOrphanPartsLocked()
            val wasLowered = maxSizeBytes < maxSizeLimit
            maxSizeLimit = maxSizeBytes
            wasLowered
        }
        if (lowered) trimIfNeeded(force = true)
    }

    private suspend fun trimIfNeeded(force: Boolean) {
        val now = System.currentTimeMillis()
        if (!force && trimIntervalMillis > 0L && now - lastTrimAt < trimIntervalMillis) return
        maintenanceMutex.withLock {
            cleanupOrphanPartsLocked()
            if (!force && trimIntervalMillis > 0L && now - lastTrimAt < trimIntervalMillis) return@withLock
            trimLocked()
            lastTrimAt = now
        }
    }

    private fun trimLocked() {
        // 遍历时直接复用文件属性。未超限无需排序，超限时比较器也不再反复访问存储。
        data class Entry(val path: Path, val size: Long, val modified: Long)
        val files = mutableListOf<Entry>()
        var total = 0L
        try {
            Files.walkFileTree(rootPath, object : SimpleFileVisitor<Path>() {
                override fun visitFile(file: Path, attrs: BasicFileAttributes): FileVisitResult {
                    if (attrs.isRegularFile && isWithinRoot(file) && !file.fileName.toString().endsWith(".part")) {
                        files.add(Entry(file, attrs.size(), attrs.lastModifiedTime().toMillis()))
                        total += attrs.size()
                    }
                    return FileVisitResult.CONTINUE
                }

                override fun visitFileFailed(file: Path, exc: IOException): FileVisitResult = FileVisitResult.CONTINUE
            })
        } catch (_: IOException) {
            return
        }
        val limit = maxSizeLimit.coerceAtLeast(1L)
        if (total <= limit) return
        files.sortBy { it.modified }
        val targetSize = (limit * 9L / 10L).coerceAtLeast(0L)
        for (file in files) {
            if (total <= targetSize) break
            if (runCatching { Files.deleteIfExists(file.path) }.getOrDefault(false)) total -= file.size
        }
        deleteEmptyDirectoriesLocked()
    }

    private fun cleanupOrphanPartsLocked() {
        if (orphanCleanupDone) return
        orphanCleanupDone = true
        runCatching {
            Files.walk(rootPath).use { paths ->
                paths.filter { candidate ->
                    isWithinRoot(candidate) &&
                        candidate != rootPath &&
                        candidate.fileName.toString().endsWith(".part") &&
                        Files.isRegularFile(candidate, LinkOption.NOFOLLOW_LINKS)
                }.forEach { candidate ->
                    runCatching { Files.deleteIfExists(candidate) }
                }
            }
        }
    }

    private fun cacheFilesLocked(): List<Path> = runCatching {
        val files = mutableListOf<Path>()
        Files.walk(rootPath).use { paths ->
            paths.filter { candidate ->
                isWithinRoot(candidate) &&
                    Files.isRegularFile(candidate, LinkOption.NOFOLLOW_LINKS) &&
                    !candidate.fileName.toString().endsWith(".part")
            }.forEach { candidate -> files.add(candidate) }
        }
        files
    }.getOrDefault(emptyList())

    private fun deleteTreeLocked(path: Path, keepRoot: Boolean) {
        val normalized = path.toAbsolutePath().normalize()
        if (!isWithinRoot(normalized) || (normalized == rootPath && !keepRoot)) return
        runCatching {
            Files.walk(normalized).use { paths ->
                paths.sorted(Comparator.reverseOrder()).forEach { candidate ->
                    if ((!keepRoot || candidate != normalized) && isWithinRoot(candidate)) {
                        runCatching { Files.deleteIfExists(candidate) }
                    }
                }
            }
        }
    }

    private fun deleteEmptyDirectoriesLocked() {
        runCatching {
            Files.walk(rootPath).use { paths ->
                paths.filter { candidate ->
                    candidate != rootPath &&
                        isWithinRoot(candidate) &&
                        Files.isDirectory(candidate, LinkOption.NOFOLLOW_LINKS)
                }.sorted(Comparator.reverseOrder()).forEach { directory ->
                    runCatching { Files.deleteIfExists(directory) }
                }
            }
        }
    }

    private fun targetPath(showSegment: String, imageBasename: String, sourceIdentity: String): Path {
        val showDir = safeShowDirectory(showSegment)
        val rawName = imageBasename.substringAfterLast('/').substringAfterLast('\\')
        val cleanedName = safeSegment(rawName)
        val dot = cleanedName.lastIndexOf('.')
        val rawExtension = if (dot in 1 until cleanedName.lastIndex) cleanedName.substring(dot + 1) else ""
        val extension = rawExtension.lowercase()
            .takeIf { it != "part" && it.matches(Regex("[a-z0-9]{1,8}")) }
            ?: "img"
        val rawStem = if (dot > 0) cleanedName.substring(0, dot) else cleanedName
        val stem = rawStem.trimEnd(' ', '.').ifBlank { "image" }.take(80)
        val target = showDir.resolve("$stem-${sha256(sourceIdentity).take(12)}.$extension").normalize()
        require(isWithinRoot(target) && target != rootPath) { "缓存目标越界" }
        return target
    }

    private fun safeShowDirectory(showSegment: String): Path {
        val path = rootPath.resolve(showSegment).normalize()
        require(isWithinRoot(path) && path != rootPath) { "缓存目录越界" }
        return path
    }

    private fun ensureSafeShowDirectory(path: Path) {
        require(isWithinRoot(path) && path.parent == rootPath) { "缓存目录越界" }
        if (Files.exists(path, LinkOption.NOFOLLOW_LINKS)) {
            require(!Files.isSymbolicLink(path) && Files.isDirectory(path, LinkOption.NOFOLLOW_LINKS)) {
                "缓存目录不是安全目录"
            }
        } else {
            Files.createDirectory(path)
        }
        val canonical = path.toFile().canonicalFile.toPath().normalize()
        require(canonical.startsWith(rootPath) && canonical != rootPath) { "缓存目录越界" }
    }

    private fun safeSegment(raw: String): String {
        val withoutControls = raw.replace(Regex("[\\x00-\\x1F\\x7F]"), "_")
        val sanitized = sanitizeFileName(withoutControls).trimEnd(' ', '.')
        val base = sanitized.takeIf { it.isNotBlank() && it != "." && it != ".." } ?: "unknown"
        val needsHash = base != raw || base.length > 112
        return if (needsHash) "${base.take(96)}-${sha256(raw).take(12)}" else base
    }

    private fun isCompleteFile(path: Path, maxBytes: Long = Long.MAX_VALUE): Boolean =
        Files.isRegularFile(path, LinkOption.NOFOLLOW_LINKS) && fileSize(path) in 1L..maxBytes

    private fun fileSize(path: Path): Long =
        runCatching { Files.size(path) }.getOrDefault(0L)

    private fun touchIfStale(path: Path, now: Long) {
        val file = path.toFile()
        if (now - file.lastModified() >= TOUCH_INTERVAL_MILLIS) file.setLastModified(now)
    }

    private fun moveAtomically(part: Path, target: Path) {
        try {
            Files.move(
                part,
                target,
                StandardCopyOption.ATOMIC_MOVE,
                StandardCopyOption.REPLACE_EXISTING,
            )
        } catch (_: AtomicMoveNotSupportedException) {
            Files.move(part, target, StandardCopyOption.REPLACE_EXISTING)
        }
    }

    private fun moveAtomicallyStrict(part: Path, target: Path) {
        Files.move(
            part,
            target,
            StandardCopyOption.ATOMIC_MOVE,
            StandardCopyOption.REPLACE_EXISTING,
        )
    }

    private fun isWithinRoot(path: Path): Boolean =
        path.toAbsolutePath().normalize().startsWith(rootPath)

    private fun sha256(value: String): String = Crypto.sha256Hex(value)

    companion object {
        private const val MIB = 1024L * 1024L
        private const val DEFAULT_MAX_SIZE_BYTES = 200L * MIB
        private const val TOUCH_INTERVAL_MILLIS = 60L * 60L * 1000L
        private const val TRIM_INTERVAL_MILLIS = 30_000L

        @Volatile
        private var instance: PosterCache? = null

        fun get(context: Context): PosterCache = instance ?: synchronized(this) {
            instance ?: PosterCache(
                File(
                    context.applicationContext.getExternalFilesDir(null)
                        ?: context.applicationContext.filesDir,
                    "postercache",
                ),
            ).also { instance = it }
        }
    }
}
