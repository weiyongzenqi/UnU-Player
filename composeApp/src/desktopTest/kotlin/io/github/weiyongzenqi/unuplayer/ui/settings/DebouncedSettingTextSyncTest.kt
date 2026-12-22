package io.github.weiyongzenqi.unuplayer.ui.settings

import kotlin.test.Test
import kotlin.test.assertFalse
import kotlin.test.assertTrue

class DebouncedSettingTextSyncTest {
    @Test
    fun `外部重置只在没有未提交输入时回灌`() {
        val sync = DebouncedSettingTextSync("https://old.example.test")

        assertFalse(sync.onStoredChanged("https://old.example.test", "https://old.example.test"))
        assertTrue(sync.onStoredChanged("https://new.example.test", "https://old.example.test"))
    }

    @Test
    fun `用户尚未提交的新输入不被外部变化覆盖`() {
        val sync = DebouncedSettingTextSync("A")

        assertFalse(sync.onStoredChanged("D", "C"))
        assertTrue(sync.shouldFlush("C", "D"))
    }

    @Test
    fun `迟到的自提交回声不覆盖更新中的输入`() {
        val sync = DebouncedSettingTextSync("A")
        sync.markSubmitted("B")
        sync.markSubmitted("C")

        assertFalse(sync.shouldFlush("C", "B"), "C 已提交，离页不重复提交")
        assertFalse(sync.onStoredChanged("C", "C"), "当前值命中回声时仅由校验 effect 清错")
        assertFalse(sync.onStoredChanged("B", "C"), "更早的 B 迟到回声仍按自己提交记录忽略")
        assertTrue(sync.onStoredChanged("D", "C"), "回声处理完后接受真实外部变化")
        assertTrue(sync.onStoredChanged("B", "D"), "已消费的回声不妨碍后续真实外部变化")
    }

    @Test
    fun `离页提交仅在内容不同于已提交值时执行`() {
        val sync = DebouncedSettingTextSync("A")

        assertTrue(sync.shouldFlush("B", "A"))
        sync.markSubmitted("B")
        assertFalse(sync.shouldFlush("B", "A"))
        assertFalse(sync.shouldFlush("A", "A"))

        sync.markSubmitted("C")
        assertTrue(sync.shouldFlush("B", "A"), "提交 C 后又改回 B 需要重新提交")
    }
}
