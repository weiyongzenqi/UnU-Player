package io.github.weiyongzenqi.unuplayer.library

import coil3.memory.MemoryCache

/**
 * 桌面 Coil 内存缓存上限（128 MiB）。
 *
 * Coil 默认按 `Runtime.maxMemory()` 的固定比例分配缓存：JVM 没有 `-Xmx` 时该值等于物理内存的
 * 1/4，大内存机器上就是 GB 级缓存，海报墙漫游会一路把位图堆进内存且不会被主动回收。
 * 表面占用因此表现为"用得越多越高"。海报缩略图几百 KB 级，128 MiB 足够整墙滚动的命中率，
 * 超出的走磁盘缓存与重新解码。
 *
 * 桌面有两处 `SingletonImageLoader.setSafe`（本文件与 GatewayConnectionOptions），先注册者生效，
 * 两处必须用同一份上限，否则谁先跑谁决定内存表现。
 */
internal fun desktopImageMemoryCache(): MemoryCache =
    MemoryCache.Builder().maxSizeBytes(128L * 1024 * 1024).build()
