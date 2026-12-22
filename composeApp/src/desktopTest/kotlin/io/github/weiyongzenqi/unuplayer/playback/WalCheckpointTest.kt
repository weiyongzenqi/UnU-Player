package io.github.weiyongzenqi.unuplayer.playback

import app.cash.sqldelight.db.SqlDriver
import app.cash.sqldelight.driver.jdbc.asJdbcDriver
import kotlinx.coroutines.runBlocking
import org.sqlite.SQLiteConfig
import org.sqlite.SQLiteDataSource
import java.nio.file.Files
import java.nio.file.Path
import java.sql.DriverManager
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertTrue

/**
 * `PRAGMA wal_checkpoint(TRUNCATE)` 的返回行语义：库空闲时 busy=0（真截断），
 * 被其它写连接占用时 busy=1 且**不抛异常**；非 WAL 库则是 no-op（busy=0、log=-1）。
 * 旧实现只 try/catch 异常，于是把"库被占用、什么都没做"报成"已压缩数据库 WAL"。
 */
class WalCheckpointTest {

    @Test
    fun `空闲库上截断成功`() = runBlocking {
        withTempDriver { driver, _ ->
            // 先断言 PRAGMA 的原始列，避免实现变成"永远返回 false"时靠异常也蒙混过关。
            val outcome = walCheckpoint(driver).getOrThrow()
            assertEquals(0L, outcome.busy)
            assertTrue(outcome.log >= 0L, "WAL 库的 log 列必须有效，实际 ${outcome.log}")
            assertTrue(truncateWalCheckpoint(driver), "空闲 WAL 库应返回 true")
            // 再跑一次也要稳定返回 true（截断后 WAL 已空）。
            assertTrue(truncateWalCheckpoint(driver))
        }
    }

    @Test
    fun `另一连接持有写事务时截断返回 false`() = runBlocking {
        withTempDriver { driver, databaseFile ->
            val blocker = DriverManager.getConnection("jdbc:sqlite:${databaseFile.toAbsolutePath()}")
            try {
                blocker.autoCommit = false
                blocker.createStatement().use { it.execute("CREATE TABLE IF NOT EXISTS wal_blocker(x INTEGER)") }
                blocker.createStatement().use { it.execute("INSERT INTO wal_blocker VALUES (1)") }
                // busy=1 是"库被占用"的确定信号；只断言 Boolean 会让"PRAGMA 抛异常被吞成 false"
                // 和真正的忙混在一起，测不出回归。
                assertEquals(1L, walCheckpoint(driver).getOrThrow().busy)
                assertFalse(truncateWalCheckpoint(driver), "库被占用时 busy=1，必须报失败")
            } finally {
                runCatching { blocker.rollback() }
                runCatching { blocker.close() }
            }
            // 释放占用后应恢复成功，确认上面的 false 来自忙而不是永久损坏。
            assertTrue(truncateWalCheckpoint(driver))
        }
    }

    @Test
    fun `非 WAL 库不会把 no-op 报成截断成功`() = runBlocking {
        withTempDriver(wal = false) { driver, _ ->
            // 非 WAL 库上 PRAGMA 返回 (0, -1, -1)：busy=0 看起来"成功"，实际什么都没做。
            val outcome = walCheckpoint(driver).getOrThrow()
            assertEquals(0L, outcome.busy)
            assertEquals(-1L, outcome.log, "非 WAL 库的 log 列应为 -1")
            assertFalse(truncateWalCheckpoint(driver), "非 WAL 库必须报失败，不能假报已压缩")
        }
    }

    private suspend fun withTempDriver(
        wal: Boolean = true,
        block: (driver: SqlDriver, databaseFile: Path) -> Unit,
    ) {
        val directory = Files.createTempDirectory("unu-wal-test-")
        val databaseFile = directory.resolve("wal.db")
        // 生产桌面用 WAL；busy timeout 缩短到 250ms，让"库被占用"的用例快速返回。
        // 非 WAL 用例走默认 rollback-journal，验证 PRAGMA 的 no-op 语义。
        val config = SQLiteConfig().apply {
            if (wal) setJournalMode(SQLiteConfig.JournalMode.WAL)
            setBusyTimeout(250)
        }
        val dataSource = configuredDesktopDataSource(
            SQLiteDataSource(config).apply { url = "jdbc:sqlite:${databaseFile.toAbsolutePath()}" },
        )
        val driver = dataSource.asJdbcDriver()
        try {
            UnuDatabase.Schema.create(driver)
            block(driver, databaseFile)
        } finally {
            runCatching { driver.close() }
            // Windows 上偶发文件锁未释放会删除失败；清理是尽力而为，不影响断言结果。
            runCatching { directory.toFile().deleteRecursively() }
        }
    }
}
