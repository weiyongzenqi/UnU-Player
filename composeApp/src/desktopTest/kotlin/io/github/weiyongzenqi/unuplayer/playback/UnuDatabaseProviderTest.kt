package io.github.weiyongzenqi.unuplayer.playback

import app.cash.sqldelight.driver.jdbc.asJdbcDriver
import org.sqlite.SQLiteDataSource
import java.nio.file.Files
import kotlin.io.path.deleteIfExists
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertTrue

class UnuDatabaseProviderTest {

    @Test
    fun `每个 JDBC 连接都启用外键和 WAL 自动 checkpoint`() {
        withTempDataSource { raw, _ ->
            val configured = configuredDesktopDataSource(raw)
            repeat(2) {
                configured.connection.use { connection ->
                    connection.createStatement().use { statement ->
                        statement.executeQuery("PRAGMA foreign_keys").use { rows ->
                            assertTrue(rows.next())
                            assertEquals(1, rows.getInt(1))
                        }
                        statement.executeQuery("PRAGMA wal_autocheckpoint").use { rows ->
                            assertTrue(rows.next())
                            assertEquals(500, rows.getInt(1))
                        }
                    }
                }
            }
        }
    }

    @Test
    fun `历史数据库可幂等补齐字段表和索引`() {
        withTempDataSource { raw, _ ->
            val configured = configuredDesktopDataSource(raw)
            configured.connection.use { connection ->
                connection.createStatement().use { statement ->
                    statement.execute("CREATE TABLE ScrapedLibrary (id INTEGER PRIMARY KEY)")
                    statement.execute("CREATE TABLE ScrapedShow (id INTEGER PRIMARY KEY)")
                }
            }

            ensureCurrentDesktopSchema(configured)
            ensureCurrentDesktopSchema(configured)

            configured.connection.use { connection ->
                fun columns(table: String): Set<String> = connection.createStatement().use { statement ->
                    statement.executeQuery("PRAGMA table_info($table)").use { rows ->
                        buildSet {
                            while (rows.next()) add(rows.getString("name"))
                        }
                    }
                }
                assertTrue(
                    setOf("is_favorite", "favorited_at", "favorite_sort_order", "is_hidden")
                        .all { it in columns("ScrapedShow") },
                )
                assertTrue(setOf("scan_mode", "anchor_filename").all { it in columns("ScrapedLibrary") })
                assertTrue("tmdb_mapping_evidence" in columns("ScrapedOnlineMeta"))
                assertTrue(
                    setOf(
                        "id", "vendor", "name", "base_url", "server_id", "server_version",
                        "user_id", "username", "access_token", "device_id", "sort_order",
                    ).all { it in columns("MediaServerConnectionEntity") },
                )
                assertTrue(
                    setOf(
                        "identity_key", "bangumi_subject_id", "state", "source",
                        "evidence", "updated_at", "verified_at",
                    ).all { it in columns("BangumiSeasonLinkEntity") },
                )
                assertTrue(
                    setOf("library_id", "show_path", "failed_at", "prompt_suppressed")
                        .all { it in columns("TmdbAutoMatchFailure") },
                )
                assertTrue(
                    setOf("subject_id", "title", "air_weekday", "anime_id", "tmdb_id", "watched_at", "sync_version")
                        .all { it in columns("ScheduleWatch") },
                )
                assertTrue(
                    setOf("subject_id", "deleted_at", "sync_version")
                        .all { it in columns("ScheduleWatchTombstone") },
                )
                connection.createStatement().use { statement ->
                    statement.executeQuery(
                        "SELECT name FROM sqlite_master WHERE type='index' AND name='idx_blocked_library'",
                    ).use { rows -> assertTrue(rows.next()) }
                    statement.executeQuery(
                        "SELECT name FROM sqlite_master WHERE type='index' AND name='idx_bangumi_season_subject'",
                    ).use { rows -> assertTrue(rows.next()) }
                    statement.executeQuery(
                        "SELECT name FROM sqlite_master WHERE type='index' AND name='idx_online_meta_bangumi'",
                    ).use { rows -> assertTrue(rows.next()) }
                    statement.executeQuery(
                        "SELECT name FROM sqlite_master WHERE type='index' AND name='idx_online_meta_dandanplay'",
                    ).use { rows -> assertTrue(rows.next()) }
                }
            }
        }
    }

    @Test
    fun `迁移补齐已完成记录的 EpisodeProgress 且不复活墓碑`() {
        withTempDataSource { raw, _ ->
            val configured = configuredDesktopDataSource(raw)
            val driver = configured.asJdbcDriver()
            try {
                UnuDatabase.Schema.create(driver)
                configured.connection.use { connection ->
                    connection.prepareStatement(
                        """INSERT INTO PlaybackRecord(
                            media_key, source_kind, url, title, is_completed,
                            tmdb_id, season_number, episode_number, last_played_at, sync_version
                        ) VALUES ('legacy-completed', 'LOCAL', 'legacy', '旧已完成', 1, 12, 1, 3, 99, 5)""",
                    ).use { it.executeUpdate() }
                }

                ensureCurrentDesktopSchema(configured)

                fun progressRow(): Pair<Long, Long>? = configured.connection.use { connection ->
                    connection.createStatement().use { statement ->
                        statement.executeQuery(
                            "SELECT is_completed, sync_version FROM EpisodeProgress WHERE tmdb_id = 12 AND season_number = 1 AND episode_number = 3",
                        ).use { rows ->
                            if (rows.next()) rows.getLong(1) to rows.getLong(2) else null
                        }
                    }
                }
                assertEquals(1L to 0L, progressRow(), "旧库已完成主记录应补齐已完成进度行且不复制主行版本")

                configured.connection.use { connection ->
                    connection.createStatement().use { statement ->
                        statement.execute("DELETE FROM EpisodeProgress")
                        statement.execute(
                            """INSERT INTO EpisodeProgressTombstone(
                                tmdb_id, season_number, episode_number, deleted_at, sync_version
                            ) VALUES (12, 1, 3, 100, 6)""",
                        )
                    }
                }
                ensureCurrentDesktopSchema(configured)
                assertEquals(null, progressRow(), "迁移不得复活已 tombstone 的进度行")
            } finally {
                runCatching { driver.close() }
            }
        }
    }

    private fun withTempDataSource(block: (SQLiteDataSource, java.nio.file.Path) -> Unit) {
        val file = Files.createTempFile("unu-old-schema-", ".db")
        val dataSource = SQLiteDataSource().apply { url = "jdbc:sqlite:${file.toAbsolutePath()}" }
        try {
            block(dataSource, file)
        } finally {
            file.deleteIfExists()
            file.resolveSibling("${file.fileName}-wal").deleteIfExists()
            file.resolveSibling("${file.fileName}-shm").deleteIfExists()
        }
    }
}
