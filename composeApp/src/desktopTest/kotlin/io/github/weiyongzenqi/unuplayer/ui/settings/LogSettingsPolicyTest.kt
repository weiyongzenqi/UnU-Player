package io.github.weiyongzenqi.unuplayer.ui.settings

import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertNull

class LogSettingsPolicyTest {
    @Test
    fun `无日志目录时禁止开启日志并提示历史遗留状态`() {
        assertEquals("请先选择日志输出目录，再启用日志", logEnableGateMessage(true, null))
        assertEquals("请先选择日志输出目录，再启用日志", logEnableGateMessage(true, "   "))
        assertNull(logEnableGateMessage(true, "content://logs/tree"))
        assertNull(logEnableGateMessage(false, null))

        assertNull(logMissingDirectoryWarning("content://logs/tree"))
        assertEquals(
            "日志已开启但未选择输出目录，当前不会写入任何日志，请选择目录或关闭开关。",
            logMissingDirectoryWarning(null),
        )
        assertEquals(
            "日志已开启但未选择输出目录，当前不会写入任何日志，请选择目录或关闭开关。",
            logMissingDirectoryWarning(""),
        )
    }
}
