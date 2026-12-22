package io.github.weiyongzenqi.unuplayer.playback

import app.cash.sqldelight.db.QueryResult
import app.cash.sqldelight.db.SqlDriver

/** `PRAGMA wal_checkpoint(TRUNCATE)` 返回行的前两列。 */
internal data class WalCheckpointOutcome(
    /** 0 = 没有其他连接占用；1 = 库被占用，截断被推迟。 */
    val busy: Long,
    /** WAL 中尚未并回主库的页数；**非 WAL 库返回 -1**，此时 PRAGMA 是 no-op。 */
    val log: Long,
)

/**
 * 执行 `PRAGMA wal_checkpoint(TRUNCATE)`，返回结果行的 `(busy, log)`。
 *
 * `wal_checkpoint` 在库被其他连接占用时不会抛异常，而是返回 `busy=1` 并把截断推迟到以后；
 * 只 try/catch 异常会把"什么都没做"当成成功。无结果行或执行异常用 [Result.failure] 表达，
 * 不要混成 0。
 */
internal fun walCheckpoint(driver: SqlDriver): Result<WalCheckpointOutcome> = runCatching {
    var busy = -1L
    var log = -1L
    driver.executeQuery(
        identifier = null,
        sql = "PRAGMA wal_checkpoint(TRUNCATE)",
        mapper = { cursor ->
            if (cursor.next().value) {
                busy = cursor.getLong(0) ?: -1L
                log = cursor.getLong(1) ?: -1L
            }
            QueryResult.Unit
        },
        parameters = 0,
        binders = null,
    )
    check(busy >= 0L) { "wal_checkpoint 未返回结果行" }
    WalCheckpointOutcome(busy = busy, log = log)
}

/**
 * [walCheckpoint] 的布尔门面：是否**真的截断成功**。
 *
 * 只有 `busy == 0` 还不够：非 WAL 库（例如 `enableWriteAheadLogging()` 失败、文件系统不支持）
 * 上 PRAGMA 是 no-op，同样返回 `busy=0` 但 `log=-1`。必须同时要求 `log >= 0`，否则设置页
 * 会把"根本没开 WAL"报成"已压缩"。执行异常或无结果行同样返回 false。两端
 * `UnuDatabaseProvider.checkpointTruncate()` 共用这一实现；driver 未初始化的分支在 provider 内。
 */
internal fun truncateWalCheckpoint(driver: SqlDriver): Boolean {
    val outcome = walCheckpoint(driver).getOrNull() ?: return false
    return outcome.busy == 0L && outcome.log >= 0L
}
