package io.github.weiyongzenqi.unuplayer.core.platform

/** 当前编译目标是否为 Android；用于隐藏仅 Android 有效的设置入口。 */
expect fun isAndroidPlatform(): Boolean
