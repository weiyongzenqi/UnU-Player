package io.github.weiyongzenqi.unuplayer.domain

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitCancellation
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import kotlinx.coroutines.withTimeoutOrNull
import io.github.weiyongzenqi.unuplayer.core.platform.Storage
import io.github.weiyongzenqi.unuplayer.core.platform.StorageBatch
import io.github.weiyongzenqi.unuplayer.core.platform.StorageSnapshot
import io.github.weiyongzenqi.unuplayer.core.security.DesktopCredentialCipher
import io.github.weiyongzenqi.unuplayer.core.security.EncryptedSecretStorage
import io.github.weiyongzenqi.unuplayer.core.security.PROTECTED_CREDENTIAL_PREFIX
import io.github.weiyongzenqi.unuplayer.core.security.SecretStorage
import io.github.weiyongzenqi.unuplayer.bangumi.BangumiSourcePreset
import io.github.weiyongzenqi.unuplayer.bangumi.resolveBangumiEndpoints
import io.github.weiyongzenqi.unuplayer.danmaku.source.DanmakuMatchMethod
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertTrue

class SettingsRepositoryImplTest {

    @Test
    fun `设置加载只读取一次平台快照`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            val storage = SnapshotStorage()
            val repository = repository(storage, scope)
            repository.awaitLoaded()

            assertEquals(1, storage.snapshotReadCount)
            assertEquals(2, storage.fieldReadCount, "弹弹 AppSecret 与网关密钥独立读取，普通设置不得逐字段读取")
            assertFalse(repository.state.value.darkTheme)
            assertEquals(64, repository.state.value.cacheSize)
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `已移除的预留匹配设置不再读取或写回`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            val storage = InMemoryStorage()
            val repository = repository(storage, scope)
            repository.awaitLoaded()

            repository.update { it.copy(darkTheme = true) }

            assertEquals(null, repository.writeFailure.value)
            assertEquals("tmdb(id)?[=-](\\d+)", repository.state.value.tmdbIdMatchPattern)
            assertEquals(null, storage.raw("bgmIdQuickMatch"))
            assertEquals(null, storage.raw("bgmIdMatchPattern"))
            assertEquals(null, storage.raw("episodeOffsetEnabled"))
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `后台设置提交脱离页面作用域仍落库`() = runBlocking {
        val appScope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        val editGate = CompletableDeferred<Unit>()
        try {
            val storage = InMemoryStorage(editGate = editGate)
            val repository = repository(storage, appScope)
            repository.awaitLoaded()
            val pageScope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
            val launched = CompletableDeferred<Unit>()
            pageScope.launch {
                repository.updateInBackground { it.copy(webdavDefaultDirectory = "/flush-on-exit") }
                launched.complete(Unit)
                awaitCancellation()
            }
            launched.await()
            withTimeout(3_000L) { storage.deferredEditStarted.await() }
            pageScope.cancel()
            editGate.complete(Unit)

            withTimeout(3_000L) {
                while (repository.state.value.webdavDefaultDirectory != "/flush-on-exit") delay(10)
            }
            assertEquals("/flush-on-exit", storage.raw("webdavDefaultDirectory"))
            assertEquals("/flush-on-exit", repository.state.value.webdavDefaultDirectory)
        } finally {
            editGate.complete(Unit)
            appScope.cancel()
        }
    }

    @Test
    fun `后台提交校验失败会暴露写失败且不污染当前设置`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            val storage = InMemoryStorage()
            val repository = repository(storage, scope)
            repository.awaitLoaded()

            repository.updateInBackground { it.copy(gatewayBaseUrl = "http://insecure.example.test") }

            withTimeout(3_000L) {
                while (repository.writeFailure.value == null) delay(10)
            }
            assertFalse(repository.writeFailure.value?.retryAvailable == true)
            assertEquals("", repository.state.value.gatewayBaseUrl)
            assertEquals(null, storage.raw("gatewayBaseUrl"))
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `弹幕匹配优先级默认全启用且旧开关状态迁移进新列表`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            val defaults = repository(InMemoryStorage(), scope)
            defaults.awaitLoaded()
            assertEquals(DEFAULT_DANMAKU_MATCH_PRIORITY, defaults.state.value.danmakuMatchPriority)

            // 旧键迁移: tmdbIdQuickMatch=false -> 剔除 TMDB_PATH; danmakuHashFallback=false -> 剔除 HASH。
            val stored = repository(
                InMemoryStorage(
                    initialValues = mapOf(
                        "tmdbIdQuickMatch" to false,
                        "danmakuHashFallback" to false,
                    ),
                ),
                scope,
            )
            stored.awaitLoaded()
            assertEquals(
                listOf(DanmakuMatchMethod.TMDB_DATABASE.name),
                stored.state.value.danmakuMatchPriority,
            )

            // 新键已存在时以新键为准(旧键不再参与)。
            val explicit = repository(
                InMemoryStorage(
                    initialValues = mapOf(
                        "danmakuMatchPriority" to "HASH,TMDB_DATABASE",
                        "tmdbIdQuickMatch" to false,
                    ),
                ),
                scope,
            )
            explicit.awaitLoaded()
            assertEquals(
                listOf(DanmakuMatchMethod.HASH.name, DanmakuMatchMethod.TMDB_DATABASE.name),
                explicit.state.value.danmakuMatchPriority,
            )
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `弹幕匹配优先级空串存储保持全部禁用不回落迁移`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            // 用户在设置页全部关闭后持久化为空串; 重启加载不得把空串当作"从未存过"
            // 走旧开关迁移(会静默恢复默认全启用, 违背用户显式选择)。
            val stored = repository(
                InMemoryStorage(initialValues = mapOf("danmakuMatchPriority" to "")),
                scope,
            )
            stored.awaitLoaded()
            assertEquals(emptyList(), stored.state.value.danmakuMatchPriority)
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `自动生成集照默认关闭但保留已有显式开启`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            val defaults = repository(InMemoryStorage(), scope)
            defaults.awaitLoaded()
            assertFalse(defaults.state.value.posterWallAutoEpisodeThumb)

            val stored = repository(
                InMemoryStorage(initialValues = mapOf("posterWallAutoEpisodeThumb" to true)),
                scope,
            )
            stored.awaitLoaded()
            assertTrue(stored.state.value.posterWallAutoEpisodeThumb)
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `默认值翻转迁移_旧默认升级显式值保留且标记落库后不再翻转`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            // 全新安装: 直接是新默认(同屏上限自动/季度海报开)
            val fresh = repository(InMemoryStorage(), scope)
            fresh.awaitLoaded()
            assertEquals(0, fresh.state.value.danmakuMaxOnScreen)
            assertTrue(fresh.state.value.posterWallDetailUseSeasonPoster)

            // 老库旧默认(150/false): 加载即翻转为新默认, 首次保存的同一事务落迁移标记
            val legacyStorage = InMemoryStorage(
                initialValues = mapOf(
                    "danmakuMaxOnScreen" to "150",
                    "posterWallDetailUseSeasonPoster" to false,
                ),
            )
            val legacy = repository(legacyStorage, scope)
            legacy.awaitLoaded()
            assertEquals(0, legacy.state.value.danmakuMaxOnScreen, "旧默认 150 翻转为自动(0)")
            assertTrue(legacy.state.value.posterWallDetailUseSeasonPoster, "旧默认 false 翻转为开")
            legacy.update { it.copy(cacheSize = 96) }
            assertEquals(true, legacyStorage.raw("flippedDefaultsMigrationV021"), "迁移标记随首次保存落库")
            assertEquals("0", legacyStorage.raw("danmakuMaxOnScreen"), "翻转值随全量保存落库")

            // 用户显式改过的非旧默认值不被迁移覆盖
            val explicit = repository(
                InMemoryStorage(initialValues = mapOf("danmakuMaxOnScreen" to "200")),
                scope,
            )
            explicit.awaitLoaded()
            assertEquals(200, explicit.state.value.danmakuMaxOnScreen, "显式 200 保留")

            // 标记已存在: 用户显式改回 150 也不再被翻转
            val reverted = repository(
                InMemoryStorage(
                    initialValues = mapOf(
                        "flippedDefaultsMigrationV021" to true,
                        "danmakuMaxOnScreen" to "150",
                    ),
                ),
                scope,
            )
            reverted.awaitLoaded()
            assertEquals(150, reverted.state.value.danmakuMaxOnScreen, "迁移完成后用户显式改回 150 不再翻转")
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `海报墙竖屏详情默认开启且评论默认展示并持久化显式选择`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            val storage = InMemoryStorage()
            val defaults = repository(storage, scope)
            defaults.awaitLoaded()
            assertTrue(defaults.state.value.animePortraitPlaybackEnabled)
            assertFalse(defaults.state.value.animePortraitCommentsHiddenByDefault)

            defaults.update {
                it.copy(
                    animePortraitPlaybackEnabled = false,
                    animePortraitCommentsHiddenByDefault = true,
                )
            }

            val reloaded = repository(storage, scope)
            reloaded.awaitLoaded()
            assertFalse(reloaded.state.value.animePortraitPlaybackEnabled)
            assertTrue(reloaded.state.value.animePortraitCommentsHiddenByDefault)
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `播完策略与时间表搜索历史可持久化并清理异常输入`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            val storage = InMemoryStorage()
            val repository = repository(storage, scope)
            repository.awaitLoaded()
            assertEquals(PlaybackEndBehavior.AUTO_NEXT, repository.state.value.playbackEndBehavior)
            assertEquals(emptyList(), repository.state.value.scheduleSearchHistory)

            repository.update {
                it.copy(
                    playbackEndBehavior = PlaybackEndBehavior.PAUSE,
                    scheduleSearchHistory = listOf(" 葬送的芙莉莲 ", "葬送的芙莉莲", "迷宫饭\n第二季"),
                )
            }

            val reloaded = repository(storage, scope)
            reloaded.awaitLoaded()
            assertEquals(PlaybackEndBehavior.PAUSE, reloaded.state.value.playbackEndBehavior)
            assertEquals(listOf("葬送的芙莉莲", "迷宫饭 第二季"), reloaded.state.value.scheduleSearchHistory)
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `Bangumi 数据源缺失时默认自建网关且自定义设置可完整重载`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            val storage = InMemoryStorage()
            val repository = repository(storage, scope)
            repository.awaitLoaded()
            assertEquals(BangumiSourcePreset.GATEWAY, repository.state.value.bangumiDataSource.preset)

            val customEndpoints = resolveBangumiEndpoints(
                preset = BangumiSourcePreset.CUSTOM,
                customSiteBaseUrl = "https://site.example.test",
                customApiBaseUrl = "https://api.example.test",
                customNextApiBaseUrl = "https://next.example.test/p1",
                customImageBaseUrl = "https://image.example.test",
            )
            val custom = BangumiDataSourceSettings(
                preset = BangumiSourcePreset.CUSTOM,
                customSiteBaseUrl = customEndpoints.siteBaseUrl,
                customApiBaseUrl = customEndpoints.apiBaseUrl,
                customNextApiBaseUrl = customEndpoints.nextApiBaseUrl,
                customImageBaseUrl = customEndpoints.imageBaseUrl,
                thirdPartyDisclaimerAcceptedFor = customEndpoints.identity,
            )
            repository.update { it.copy(bangumiDataSource = custom) }

            val reloaded = repository(storage, scope)
            reloaded.awaitLoaded()
            assertEquals(custom, reloaded.state.value.bangumiDataSource)

            reloaded.update {
                it.copy(
                    bangumiDataSource = it.bangumiDataSource.copy(
                        customApiBaseUrl = "https://changed-api.example.test",
                    ),
                )
            }
            assertEquals(BangumiSourcePreset.GATEWAY, reloaded.state.value.bangumiDataSource.preset)
            assertEquals(
                "https://changed-api.example.test",
                reloaded.state.value.bangumiDataSource.customApiBaseUrl,
            )
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `损坏的自定义 Bangumi 地址恢复为网关且不丢弃用户字段`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            val repository = repository(
                InMemoryStorage(
                    initialValues = mapOf(
                        "bangumiSourcePreset" to BangumiSourcePreset.CUSTOM.name,
                        "bangumiCustomSiteBaseUrl" to "https://site.example.test",
                        "bangumiCustomApiBaseUrl" to "http://unsafe.example.test",
                        "bangumiCustomNextApiBaseUrl" to "https://next.example.test/p1",
                        "bangumiCustomImageBaseUrl" to "https://image.example.test",
                    ),
                ),
                scope,
            )

            repository.awaitLoaded()

            assertEquals(BangumiSourcePreset.GATEWAY, repository.state.value.bangumiDataSource.preset)
            assertEquals("http://unsafe.example.test", repository.state.value.bangumiDataSource.customApiBaseUrl)
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `未确认的第三方镜像在加载和运行时更新时都回落网关`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            val customUrls = mapOf(
                "bangumiCustomApiBaseUrl" to "https://mirror.example.test/api",
                "bangumiCustomNextApiBaseUrl" to "https://mirror.example.test/next",
                "bangumiCustomImageBaseUrl" to "https://mirror.example.test/img",
            )
            val repository = repository(
                InMemoryStorage(initialValues = mapOf("bangumiSourcePreset" to BangumiSourcePreset.CUSTOM.name) + customUrls),
                scope,
            )
            repository.awaitLoaded()
            assertEquals(BangumiSourcePreset.GATEWAY, repository.state.value.bangumiDataSource.preset)

            repository.update {
                it.copy(bangumiDataSource = it.bangumiDataSource.copy(preset = BangumiSourcePreset.CUSTOM))
            }
            assertEquals(BangumiSourcePreset.GATEWAY, repository.state.value.bangumiDataSource.preset)

            val confirmedIdentity = io.github.weiyongzenqi.unuplayer.bangumi.resolveBangumiEndpoints(
                preset = BangumiSourcePreset.CUSTOM,
                customSiteBaseUrl = "https://bgm.tv",
                customApiBaseUrl = "https://mirror.example.test/api",
                customNextApiBaseUrl = "https://mirror.example.test/next",
                customImageBaseUrl = "https://mirror.example.test/img",
            ).identity
            repository.update {
                it.copy(
                    bangumiDataSource = it.bangumiDataSource.copy(
                        preset = BangumiSourcePreset.CUSTOM,
                        thirdPartyDisclaimerAcceptedFor = confirmedIdentity,
                    ),
                )
            }
            assertEquals(BangumiSourcePreset.CUSTOM, repository.state.value.bangumiDataSource.preset)
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `bangumi lol 预设已退役, 存量选择迁移到自建网关`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            val repository = repository(
                InMemoryStorage(initialValues = mapOf("bangumiSourcePreset" to "BANGUMI_LOL")),
                scope,
            )
            repository.awaitLoaded()
            assertEquals(BangumiSourcePreset.GATEWAY, repository.state.value.bangumiDataSource.preset)
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `无存储值时 Bangumi 默认来源为自建网关`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            val repository = repository(InMemoryStorage(), scope)
            repository.awaitLoaded()
            assertEquals(BangumiSourcePreset.GATEWAY, repository.state.value.bangumiDataSource.preset)
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `一次设置更新只请求一次批量事务`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            val storage = InMemoryStorage()
            val repository = repository(storage, scope)
            repository.awaitLoaded()

            repository.update { it.copy(cacheSize = 64) }

            assertEquals(1, storage.editCallCount)
            assertEquals(64, repository.state.value.cacheSize)
            assertEquals(64, storage.getInt("cacheSize"))
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `设置写失败保留旧状态并可统一重试`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            val storage = InMemoryStorage()
            val repository = repository(storage, scope)
            repository.awaitLoaded()
            storage.failNextEdit()

            repository.update { it.copy(cacheSize = 64) }

            assertEquals(32, repository.state.value.cacheSize)
            assertEquals(32, storage.getInt("cacheSize", 32))
            assertTrue(repository.writeFailure.value?.retryAvailable == true)

            repository.retryLastUpdate()

            assertEquals(64, repository.state.value.cacheSize)
            assertEquals(64, storage.getInt("cacheSize", 32))
            assertEquals(null, repository.writeFailure.value)
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `AppSecret 与普通设置同一事务失败时不会留下新密文`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            val storage = InMemoryStorage()
            val secrets = EncryptedSecretStorage(storage, DesktopCredentialCipher())
            val repository = SettingsRepositoryImpl(storage, scope, secrets)
            repository.awaitLoaded()
            repository.update { it.copy(dandanplayAppSecret = "old-secret", cacheSize = 48) }
            storage.failNextEdit()

            repository.update { it.copy(dandanplayAppSecret = "new-secret", cacheSize = 64) }

            assertEquals("old-secret", repository.state.value.dandanplayAppSecret)
            assertEquals(48, repository.state.value.cacheSize)
            assertEquals("old-secret", secrets.getString("dandanplayAppSecret"))
            assertEquals(48, storage.getInt("cacheSize", 32))
            assertTrue(repository.writeFailure.value != null)
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `独立 SecretStorage 写后取消会补偿恢复旧值`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            val storage = InMemoryStorage()
            val secrets = FailAfterWriteSecretStorage()
            val repository = SettingsRepositoryImpl(storage, scope, secrets)
            repository.awaitLoaded()
            repository.update { it.copy(dandanplayAppSecret = "old-secret", cacheSize = 48) }
            secrets.cancelAfterNextPut = true

            kotlin.test.assertFailsWith<kotlinx.coroutines.CancellationException> {
                repository.update { it.copy(dandanplayAppSecret = "new-secret", cacheSize = 64) }
            }

            assertEquals("old-secret", repository.state.value.dandanplayAppSecret)
            assertEquals("old-secret", secrets.getString("dandanplayAppSecret"))
            assertEquals(48, storage.getInt("cacheSize", 32))
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `并发修改不同字段不会丢失`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            val storage = InMemoryStorage(delayFirstEdit = true)
            val repository = repository(storage, scope)
            repository.awaitLoaded()

            val first = async {
                repository.update { it.copy(darkTheme = false) }
            }
            withTimeout(2_000) { storage.firstEditStarted.await() }
            val second = async {
                repository.update { it.copy(cacheSize = 64) }
            }
            first.await()
            second.await()

            assertFalse(repository.state.value.darkTheme)
            assertEquals(64, repository.state.value.cacheSize)

            val reloaded = repository(storage, scope)
            reloaded.awaitLoaded()
            assertFalse(reloaded.state.value.darkTheme)
            assertEquals(64, reloaded.state.value.cacheSize)
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `重试读取旧快照与并发 update 串行后以内存和磁盘新值收尾`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            val storage = InMemoryStorage(initialValues = mapOf("cacheSize" to 32))
            val repository = repository(storage, scope)
            repository.awaitLoaded()
            storage.coordinateNextSnapshotReadWithConcurrentEdit()

            val retry = async { repository.retryLoad() }
            withTimeout(2_000) { storage.coordinatedSnapshotReadStarted.await() }
            val update = async { repository.update { it.copy(cacheSize = 64) } }
            retry.await()
            update.await()

            assertEquals(SettingsLoadState.Loaded, repository.loadState.value)
            assertEquals(64, repository.state.value.cacheSize)
            assertEquals(64, storage.getInt("cacheSize", 0))
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `重试读取旧快照与并发 retryLastUpdate 串行后保留待写目标`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            val storage = InMemoryStorage(initialValues = mapOf("cacheSize" to 32))
            val repository = repository(storage, scope)
            repository.awaitLoaded()
            storage.failNextEdit()
            repository.update { it.copy(cacheSize = 72) }
            assertTrue(repository.writeFailure.value?.retryAvailable == true)
            storage.coordinateNextSnapshotReadWithConcurrentEdit()

            val retryLoad = async { repository.retryLoad() }
            withTimeout(2_000) { storage.coordinatedSnapshotReadStarted.await() }
            val retryUpdate = async { repository.retryLastUpdate() }
            retryLoad.await()
            retryUpdate.await()

            assertEquals(SettingsLoadState.Loaded, repository.loadState.value)
            assertEquals(72, repository.state.value.cacheSize)
            assertEquals(72, storage.getInt("cacheSize", 0))
            assertEquals(null, repository.writeFailure.value)
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `桌面GPU渲染开关可在启动前持久恢复`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            val storage = InMemoryStorage(initialValues = mapOf(DESKTOP_GPU_RENDERING_KEY to true))
            val repository = repository(storage, scope)
            repository.awaitLoaded()

            assertTrue(repository.state.value.desktopGpuRendering)
            repository.update { it.copy(desktopGpuRendering = false) }

            val reloaded = repository(storage, scope)
            reloaded.awaitLoaded()
            assertFalse(reloaded.state.value.desktopGpuRendering)
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `首次读取异常会结束等待并暴露错误`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            val storage = InMemoryStorage(failFirstRead = true)
            val repository = repository(storage, scope)

            withTimeout(2_000) { repository.awaitLoaded() }

            val failed = repository.loadState.value
            assertTrue(failed is SettingsLoadState.Failed)
            assertEquals(
                "设置读取失败（IllegalStateException）",
                failed.message,
            )
            assertEquals(SettingsState().darkTheme, repository.state.value.darkTheme)
            assertEquals(SettingsState().cacheSize, repository.state.value.cacheSize)

            repository.useDefaultsAfterLoadFailure()
            assertEquals(SettingsLoadState.Loaded, repository.loadState.value)
            assertEquals(0, storage.editCallCount)
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `加载失败后可重试并恢复持久化设置`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            val storage = InMemoryStorage(
                initialValues = mapOf(
                    "darkTheme" to false,
                    "cacheSize" to 64,
                ),
                failFirstRead = true,
            )
            val repository = repository(storage, scope)
            withTimeout(2_000) { repository.awaitLoaded() }
            assertTrue(repository.loadState.value is SettingsLoadState.Failed)

            repository.retryLoad()

            assertEquals(SettingsLoadState.Loaded, repository.loadState.value)
            assertFalse(repository.state.value.darkTheme)
            assertEquals(64, repository.state.value.cacheSize)
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `加载失败后update不落盘_避免默认值覆盖用户设置`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            val storage = InMemoryStorage(
                initialValues = mapOf("cacheSize" to 64),
                failFirstRead = true,
            )
            val repository = repository(storage, scope)
            withTimeout(2_000) { repository.awaitLoaded() }
            assertTrue(repository.loadState.value is SettingsLoadState.Failed)

            // P3⑫: 加载失败态下 update() 应静默返回, 不写存储(否则 ~80 键默认值覆盖用户设置)
            repository.update { it.copy(cacheSize = 99) }
            assertEquals(0, storage.editCallCount, "Failed 态 update() 不得触发存储写入")
            assertEquals(64, storage.getInt("cacheSize"), "用户原有设置不得被默认值覆盖")

            // 恢复路径不受 guard 影响: useDefaults 切换为 Loaded 后 update 正常落盘
            repository.useDefaultsAfterLoadFailure()
            assertEquals(SettingsLoadState.Loaded, repository.loadState.value)
            repository.update { it.copy(cacheSize = 48) }
            assertEquals(1, storage.editCallCount)
            assertEquals(48, repository.state.value.cacheSize)
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `旧版 AppSecret 首次加载后迁移为密文且更新不回写明文`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            val storage = InMemoryStorage(
                initialValues = mapOf("dandanplayAppSecret" to "旧版-secret-秘密"),
            )
            val repository = repository(storage, scope)
            repository.awaitLoaded()

            assertEquals("旧版-secret-秘密", repository.state.value.dandanplayAppSecret)
            assertEquals(null, storage.raw("dandanplayAppSecret"))
            assertTrue((storage.raw("credential.dandanplayAppSecret") as String).startsWith(PROTECTED_CREDENTIAL_PREFIX))

            repository.update { it.copy(dandanplayAppSecret = "更新-secret") }

            assertEquals(null, storage.raw("dandanplayAppSecret"))
            assertFalse((storage.raw("credential.dandanplayAppSecret") as String).contains("更新-secret"))
            val reloaded = repository(storage, scope)
            reloaded.awaitLoaded()
            assertEquals("更新-secret", reloaded.state.value.dandanplayAppSecret)
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `Gateway接管后加载设置会清理旧TMDB官方令牌`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            val storage = InMemoryStorage(
                initialValues = mapOf("tmdbAccessToken" to "legacy-plain-token"),
            )
            val secretStorage = EncryptedSecretStorage(storage, DesktopCredentialCipher())
            secretStorage.putString("tmdbAccessToken", "legacy-protected-token")

            val repository = SettingsRepositoryImpl(storage, scope, secretStorage)
            repository.awaitLoaded()

            assertEquals(SettingsLoadState.Loaded, repository.loadState.value)
            assertEquals(null, storage.raw("tmdbAccessToken"))
            assertEquals(null, storage.raw("credential.tmdbAccessToken"))
            assertEquals(true, storage.raw("tmdbGatewayCredentialMigrationCompleted"))

            val mutationsAfterMigration = storage.mutationCallCount
            val reloaded = SettingsRepositoryImpl(storage, scope, secretStorage)
            reloaded.awaitLoaded()
            assertEquals(mutationsAfterMigration, storage.mutationCallCount, "迁移完成后不得重复执行凭据清理写入")
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun `AppSecret 密文损坏后明确使用默认值会清除坏密文`() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        try {
            val storage = InMemoryStorage(
                initialValues = mapOf(
                    "credential.dandanplayAppSecret" to PROTECTED_CREDENTIAL_PREFIX + "invalid-dpapi",
                ),
            )
            val repository = repository(storage, scope)
            repository.awaitLoaded()

            assertTrue(repository.loadState.value is SettingsLoadState.Failed)
            repository.useDefaultsAfterLoadFailure()

            assertEquals(SettingsLoadState.Loaded, repository.loadState.value)
            assertEquals(null, storage.raw("credential.dandanplayAppSecret"))
            val reloaded = repository(storage, scope)
            reloaded.awaitLoaded()
            assertEquals(SettingsLoadState.Loaded, reloaded.loadState.value)
        } finally {
            scope.cancel()
        }
    }

    private fun repository(storage: Storage, scope: CoroutineScope) = SettingsRepositoryImpl(
        storage,
        scope,
        EncryptedSecretStorage(storage, DesktopCredentialCipher()),
    )

    private class FailAfterWriteSecretStorage : SecretStorage {
        private val values = mutableMapOf<String, String>()
        var cancelAfterNextPut = false

        override suspend fun getString(key: String): String? = values[key]

        override suspend fun putString(key: String, value: String) {
            values[key] = value
            if (cancelAfterNextPut) {
                cancelAfterNextPut = false
                throw kotlinx.coroutines.CancellationException("模拟 secret 写后取消")
            }
        }

        override suspend fun remove(key: String) {
            values.remove(key)
        }
    }

    private class InMemoryStorage(
        private val delayFirstEdit: Boolean = false,
        initialValues: Map<String, Any> = emptyMap(),
        failFirstRead: Boolean = false,
        private val editGate: CompletableDeferred<Unit>? = null,
    ) : Storage {
        private val values = initialValues.toMutableMap()
        private var firstEditDelayed = false
        private var shouldFailRead = failFirstRead
        private var editsToFail = 0
        @Volatile private var coordinateNextSnapshotRead = false
        @Volatile private var waitingForConcurrentEdit = false

        var editCallCount: Int = 0
            private set
        var mutationCallCount: Int = 0
            private set

        val firstEditStarted = CompletableDeferred<Unit>()
        val deferredEditStarted = CompletableDeferred<Unit>()
        val coordinatedSnapshotReadStarted = CompletableDeferred<Unit>()
        private val concurrentEditObserved = CompletableDeferred<Unit>()

        fun raw(key: String): Any? = values[key]

        fun failNextEdit() {
            editsToFail++
        }

        fun coordinateNextSnapshotReadWithConcurrentEdit() {
            coordinateNextSnapshotRead = true
        }

        override suspend fun readSnapshot(): StorageSnapshot? {
            if (!coordinateNextSnapshotRead) return null
            coordinateNextSnapshotRead = false
            val captured = StorageSnapshot(values.toMap())
            waitingForConcurrentEdit = true
            coordinatedSnapshotReadStarted.complete(Unit)
            val editRanConcurrently = withTimeoutOrNull(250) {
                concurrentEditObserved.await()
                true
            } == true
            waitingForConcurrentEdit = false
            if (editRanConcurrently) delay(50)
            return captured
        }

        override suspend fun getString(key: String, default: String?): String? {
            failReadIfRequested()
            return values[key] as? String ?: default
        }

        override suspend fun putString(key: String, value: String) {
            mutationCallCount++
            values[key] = value
        }

        override suspend fun getBoolean(key: String, default: Boolean): Boolean {
            failReadIfRequested()
            return values[key] as? Boolean ?: default
        }

        override suspend fun putBoolean(key: String, value: Boolean) {
            mutationCallCount++
            values[key] = value
        }

        override suspend fun getInt(key: String, default: Int): Int {
            failReadIfRequested()
            return values[key] as? Int ?: default
        }

        override suspend fun putInt(key: String, value: Int) {
            mutationCallCount++
            values[key] = value
        }

        override suspend fun remove(key: String) {
            mutationCallCount++
            values.remove(key)
        }

        override suspend fun edit(block: StorageBatch.() -> Unit) {
            editCallCount += 1
            if (editsToFail > 0) {
                editsToFail--
                throw IllegalStateException("模拟设置写入失败")
            }
            if (delayFirstEdit && !firstEditDelayed) {
                firstEditDelayed = true
                firstEditStarted.complete(Unit)
                delay(100)
            }
            if (editGate != null) {
                deferredEditStarted.complete(Unit)
                editGate.await()
            }
            super<Storage>.edit(block)
            if (waitingForConcurrentEdit) concurrentEditObserved.complete(Unit)
        }

        private fun failReadIfRequested() {
            if (!shouldFailRead) return
            shouldFailRead = false
            throw IllegalStateException("模拟设置读取失败")
        }
    }

    private class SnapshotStorage : Storage {
        var snapshotReadCount = 0
            private set
        var fieldReadCount = 0
            private set

        override suspend fun readSnapshot(): StorageSnapshot {
            snapshotReadCount++
            return StorageSnapshot(
                mapOf(
                    "darkTheme" to false,
                    "cacheSize" to 64,
                ),
            )
        }

        override suspend fun getString(key: String, default: String?): String? {
            fieldReadCount++
            return default
        }

        override suspend fun getBoolean(key: String, default: Boolean): Boolean {
            fieldReadCount++
            return default
        }

        override suspend fun getInt(key: String, default: Int): Int {
            fieldReadCount++
            return default
        }

        override suspend fun putString(key: String, value: String) = Unit
        override suspend fun putBoolean(key: String, value: Boolean) = Unit
        override suspend fun putInt(key: String, value: Int) = Unit
        override suspend fun remove(key: String) = Unit
    }
}
