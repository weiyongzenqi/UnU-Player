package io.github.weiyongzenqi.unuplayer.ui.settings

/** 开启日志必须先有可写输出目录，否则 AppLogger 会静默丢弃所有日志。 */
internal fun logEnableGateMessage(enable: Boolean, logDirUri: String?): String? =
    if (enable && logDirUri.isNullOrBlank()) "请先选择日志输出目录，再启用日志" else null

/** 历史配置可能已开启日志但没有目录；界面必须明确提示当前不会写任何日志。 */
internal fun logMissingDirectoryWarning(logDirUri: String?): String? =
    if (logDirUri.isNullOrBlank()) "日志已开启但未选择输出目录，当前不会写入任何日志，请选择目录或关闭开关。" else null
