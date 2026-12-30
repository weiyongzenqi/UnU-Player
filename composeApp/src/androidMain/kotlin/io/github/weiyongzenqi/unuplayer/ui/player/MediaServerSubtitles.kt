package io.github.weiyongzenqi.unuplayer.ui.player

import io.github.weiyongzenqi.unuplayer.core.media.MAX_EXTERNAL_SUBTITLE_BYTES
import io.github.weiyongzenqi.unuplayer.core.platform.PlatformFile
import io.github.weiyongzenqi.unuplayer.mediaserver.MediaServerPreparedPlayback
import io.github.weiyongzenqi.unuplayer.mediaserver.downloadFile
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext

/**
 * 外挂字幕仍属于原站。即使视频使用匿名 CDN 地址，也要从计划内的字幕地址重新取文件。
 * 与同目录字幕共用会话租约，避免 HDR 重建复用已过期链接，退出时一并清理。
 */
internal suspend fun MediaServerPreparedPlayback.loadServerSubtitles(
    session: PlaybackTempFileSession,
    add: (String, String?) -> Unit,
) {
    var remaining = 4L * MAX_EXTERNAL_SUBTITLE_BYTES
    val tracks = plan.externalSubtitles.sortedByDescending { it.streamIndex == plan.defaultSubtitleStreamIndex }
    for (subtitle in tracks.distinctBy { it.streamIndex }.take(32)) {
        if (remaining == 0L) break
        val extension = subtitle.codec ?: subtitle.url.substringBefore('?').substringAfterLast('.', "srt")
        val lease = session.newFile("sub_auto", extension)
        val size = try {
            withContext(Dispatchers.IO) {
                val success = resourcePolicy.downloadFile(
                    subtitle.url, plan.headers, PlatformFile(lease.file.path),
                    minOf(MAX_EXTERNAL_SUBTITLE_BYTES, remaining),
                )
                if (success) lease.file.length() else 0L
            }
        } finally {
            lease.close()
        }
        if (size > 0L) {
            remaining -= size
            add(lease.file.absolutePath, subtitle.title ?: subtitle.language)
        }
    }
}
