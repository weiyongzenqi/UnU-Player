package io.github.weiyongzenqi.unuplayer.bangumi

/**
 * 仅对网关 `/i` 图片（`BangumiGatewayConfig.imageBaseUrl` 后接 `pic/` 或 `img/`）生成缩略图地址：
 * `/.../bgm/i/pic/...` -> `/.../bgm/i/r/<width>/pic/...`，保留 query、跳过已有 `/r/`。
 *
 * 官方 `lain.bgm.tv` 直连、TMDB `/asset`、Ani-RSS 自定义源与其他外链原样返回，避免改写不受管主机。
 */
internal fun gatewayThumbnailUrl(url: String?, width: Int = DEFAULT_SCHEDULE_THUMBNAIL_WIDTH): String? {
    val raw = url?.trim()?.takeIf { it.isNotEmpty() } ?: return null
    if (width !in MIN_THUMBNAIL_WIDTH..MAX_THUMBNAIL_WIDTH) return raw
    if ('#' in raw) return raw
    val imageBase = BangumiGatewayConfig.imageBaseUrl().trimEnd('/')
    val prefix = "$imageBase/"
    if (!raw.startsWith(prefix)) return raw
    val remainder = raw.removePrefix(prefix)
    val queryIndex = remainder.indexOf('?')
    val path = if (queryIndex >= 0) remainder.substring(0, queryIndex) else remainder
    val query = if (queryIndex >= 0) remainder.substring(queryIndex) else ""
    if (path.startsWith("r/")) return raw
    if (!path.startsWith("pic/") && !path.startsWith("img/")) return raw
    return "$imageBase/r/$width/$path$query"
}

internal const val DEFAULT_SCHEDULE_THUMBNAIL_WIDTH = 400
private const val MIN_THUMBNAIL_WIDTH = 64
private const val MAX_THUMBNAIL_WIDTH = 2000
