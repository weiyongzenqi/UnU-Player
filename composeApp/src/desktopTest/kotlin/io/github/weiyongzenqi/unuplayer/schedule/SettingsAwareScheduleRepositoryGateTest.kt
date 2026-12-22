package io.github.weiyongzenqi.unuplayer.schedule

import io.github.weiyongzenqi.unuplayer.domain.RECOGNIZE_ANIME_DISABLED_MESSAGE
import io.github.weiyongzenqi.unuplayer.domain.SettingsLoadState
import io.github.weiyongzenqi.unuplayer.domain.SettingsRepository
import io.github.weiyongzenqi.unuplayer.domain.SettingsState
import io.github.weiyongzenqi.unuplayer.domain.SettingsWriteFailure
import io.github.weiyongzenqi.unuplayer.library.ScrapedLibraryRepository
import java.lang.reflect.Proxy
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.runBlocking
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertTrue
import kotlin.test.fail

/**
 * 关闭番剧识别(纯播放器模式)时, 时间表在线入口必须在触达仓库/网络之前直接拒绝。
 * 用动态代理作为"禁止被调用"的仓库替身, 任何仓库方法被接入即失败。
 */
class SettingsAwareScheduleRepositoryGateTest {

    @Test
    fun `关闭番剧识别后时间表在线入口全部拒绝且不触碰仓库`() = runBlocking {
        val repository = SettingsAwareScheduleRepository(
            settingsRepository = DisabledSettingsRepository(),
            scrapedRepository = unusedScrapedRepository(),
        )

        assertEquals(RECOGNIZE_ANIME_DISABLED_MESSAGE, rejectMessage { repository.load() })
        assertEquals(RECOGNIZE_ANIME_DISABLED_MESSAGE, rejectMessage { repository.load(forceRefresh = true) })
        assertEquals(RECOGNIZE_ANIME_DISABLED_MESSAGE, rejectMessage { repository.loadSeason(2026, 1, forceRefresh = false) })
        assertEquals(RECOGNIZE_ANIME_DISABLED_MESSAGE, rejectMessage { repository.searchAnime("frieren") })
        assertEquals(RECOGNIZE_ANIME_DISABLED_MESSAGE, rejectMessage { repository.resolveAnime(1L) })
    }

    @Test
    fun `重新开启番剧识别后在线入口恢复并触达仓库`() = runBlocking {
        val settings = DisabledSettingsRepository()
        val repository = SettingsAwareScheduleRepository(
            settingsRepository = settings,
            scrapedRepository = unusedScrapedRepository(),
        )
        assertEquals(RECOGNIZE_ANIME_DISABLED_MESSAGE, rejectMessage { repository.load() })

        settings.mutableState.value = SettingsState(recognizeAnime = true)
        val failure = runCatching { repository.load() }.exceptionOrNull()
        // 通过开关闸门后才会进入 ScheduleRepositoryImpl 并触达仓库(代理立即抛 AssertionError)。
        assertTrue(failure is AssertionError, "重新开启后应恢复在线入口, 实际: $failure")
    }

    private suspend fun rejectMessage(block: suspend () -> Any?): String = try {
        block()
        fail("关闭番剧识别后不应执行在线入口")
    } catch (error: IllegalStateException) {
        error.message.orEmpty()
    }

    private fun unusedScrapedRepository(): ScrapedLibraryRepository {
        val loader = ScrapedLibraryRepository::class.java.classLoader
        return Proxy.newProxyInstance(loader, arrayOf(ScrapedLibraryRepository::class.java)) { _, method, _ ->
            throw AssertionError("关闭番剧识别后不应触碰仓库方法: ${method.name}")
        } as ScrapedLibraryRepository
    }

    private class DisabledSettingsRepository : SettingsRepository {
        val mutableState = MutableStateFlow(SettingsState(recognizeAnime = false))
        override val state = mutableState
        override val loadState = MutableStateFlow<SettingsLoadState>(SettingsLoadState.Loaded)
        override val writeFailure = MutableStateFlow<SettingsWriteFailure?>(null)

        override suspend fun update(transform: (SettingsState) -> SettingsState) {
            mutableState.value = transform(mutableState.value)
        }

        override suspend fun retryLastUpdate() = Unit
        override suspend fun dismissWriteFailure() = Unit
        override suspend fun retryLoad() = Unit
        override suspend fun useDefaultsAfterLoadFailure() = Unit
        override suspend fun awaitLoaded() = Unit
    }
}
