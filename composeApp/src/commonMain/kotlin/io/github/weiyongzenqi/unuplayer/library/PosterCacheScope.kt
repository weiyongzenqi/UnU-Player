package io.github.weiyongzenqi.unuplayer.library

/**
 * 海报缓存的清理范围。设置页把两类缓存分开显示和分别清理：
 *
 * - [POSTERS]：番剧海报、在线刮削下载的季海报/剧照、本地生成的集照缩略图，
 *   目录名是「番剧名-tmdbId」这类 showKey。
 * - [ONLINE_SCRAPE]：刮削时下载的远程图片，单独放在 `online-scrape_` 前缀目录里
 *   （onlineScrapeCacheKey 经过 safeSegment 后 `/` 变成 `_`）。
 * - [ALL]：清空整个海报缓存目录。
 *
 * 判定只看顶层名字前缀，不依赖子目录层级，避免与 safeSegment 的改写规则脱节。
 */
enum class PosterCacheScope { POSTERS, ONLINE_SCRAPE, ALL }

/** onlineScrapeCacheKey 里 `online-scrape/` 经 safeSegment 后的顶层目录前缀。 */
internal const val ONLINE_SCRAPE_DIR_PREFIX = "online-scrape_"
