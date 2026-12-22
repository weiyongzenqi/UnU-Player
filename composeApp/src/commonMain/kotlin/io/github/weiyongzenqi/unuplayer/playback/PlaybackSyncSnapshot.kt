package io.github.weiyongzenqi.unuplayer.playback

/**
 * 本机同步状态的一致性快照(push 用)。
 *
 * 五个维度必须来自同一个数据库读事务: 分开读时, `history_epoch` 与记录/墓碑之间可能夹进一次
 * 清空历史(epoch+1 + 删表)或一次本地合并, 推上去的文件就会出现"新 epoch + 旧记录"或
 * "旧 epoch + 新墓碑"的组合, 对端按旧 epoch 过滤后把已删除的进度重新灌回来。
 *
 * 只有 [PlaybackRecordRepository.readSyncSnapshot] 的默认实现(逐项读)不保证原子性;
 * 生产实现(Android/桌面 SQLDelight)必须在单个事务内取齐全部字段。
 */
data class PlaybackSyncSnapshot(
    val records: List<PlaybackRecord> = emptyList(),
    val episodeProgress: List<EpisodeProgress> = emptyList(),
    val historyEpoch: Long = 0L,
    val recordDeletions: List<PlaybackRecordDeletion> = emptyList(),
    val progressDeletions: List<EpisodeProgressDeletion> = emptyList(),
)
