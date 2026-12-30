package io.github.weiyongzenqi.unuplayer.ui.settings

import io.github.weiyongzenqi.unuplayer.playback.PlaybackHistoryWrites
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.async
import kotlinx.coroutines.runBlocking
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertTrue

class HistoryDeletionTest {
    @Test
    fun `单条确认只删除原媒体键不按标题定位`() = runBlocking {
        val deleted = mutableListOf<String>()
        val request = HistoryDeletion.One(3L, "local:second", "同名视频")
        assertTrue(request.confirm({ key, version ->
            assertEquals(3L, version)
            deleted.add(key)
        }, { error("不应清空") }))
        assertEquals(listOf("local:second"), deleted)
    }

    @Test
    fun `全量确认只调用一次仓库清空事务`() = runBlocking {
        var clears = 0
        val request = HistoryDeletion.All(3L)
        assertTrue(request.confirm({ _, _ -> error("不应逐条删除") }, { version ->
            assertEquals(3L, version)
            clears++
            true
        }))
        assertEquals(1, clears)
    }

    @Test
    fun `最终进度或同步已提交但尚未通知时确认会等待并拒绝旧版本`() = runBlocking {
        val requests = listOf(HistoryDeletion.One(0L, "local:first", "视频"), HistoryDeletion.All(0L))
        for (request in requests) {
            val writes = PlaybackHistoryWrites()
            val result = writes.serialized {
                // 模拟 SQLite 已释放写锁，afterCommit 尚未执行。确认协程立即运行至等待写锁。
                val pending = async(start = CoroutineStart.UNDISPATCHED) {
                    request.confirm(
                        deleteOne = { _, version ->
                            writes.serialized { writes.deleteIfCurrent(version) { error("不应写墓碑") } }
                        },
                        deleteAll = { version ->
                            writes.serialized { writes.deleteIfCurrent(version) { error("不应推进历史代次") } }
                        },
                    )
                }
                assertFalse(pending.isCompleted)
                writes.notifyChanged()
                pending
            }
            assertFalse(result.await())
            assertEquals(1L, writes.changeVersion.value)
        }
    }

    @Test
    fun `同一版本重复确认只有第一次生效`() = runBlocking {
        val writes = PlaybackHistoryWrites()
        var clears = 0
        suspend fun clear() = writes.serialized {
            writes.deleteIfCurrent(0L) {
                clears++
                writes.notifyChanged()
            }
        }
        assertTrue(clear())
        assertFalse(clear())
        assertEquals(1, clears)
        assertEquals(1L, writes.changeVersion.value)
    }
}
