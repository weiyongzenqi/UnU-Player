using System.Collections.Immutable;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using UnUPlayer.App.Media;
using UnUPlayer.App.MediaServer;

namespace UnUPlayer.App.Services;

/// <summary>
/// 播放记录条目：本地路径使用 Path；WebDAV/Jellyfin/Emby 远程条目以 MediaKey 作为 Path，
/// 并记录 SourceKind/ConnectionId/EntryPath 用于最近播放重开。Title 对远程条目保留可读节目名。
/// </summary>
public sealed class PlaybackHistoryEntry
{
    public string Path { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public double Position { get; set; }
    public double Duration { get; set; }
    public long UpdatedAtMs { get; set; }
    public string? SourceKind { get; set; }
    public string? ConnectionId { get; set; }
    public string? EntryPath { get; set; }
    public string? ShowOverrideKey { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LocalEpisodeKey? EpisodeKey { get; set; }
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    internal bool FromEpisodeArchive { get; set; }

    [JsonIgnore]
    public bool IsWebDav => string.Equals(SourceKind, PlaybackHistoryStore.WebDavSourceKind, StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsSmb => string.Equals(SourceKind, PlaybackHistoryStore.SmbSourceKind, StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsMediaServer =>
        string.Equals(SourceKind, PlaybackHistoryStore.JellyfinSourceKind, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(SourceKind, PlaybackHistoryStore.EmbySourceKind, StringComparison.OrdinalIgnoreCase);
}

public sealed class PlaybackHistoryFile
{
    public int Version { get; set; } = 1;
    [JsonRequired]
    public List<PlaybackHistoryEntry> Entries { get; set; } = [];
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal ImmutableDictionary<string, ArchivedEpisode>? EpisodeProgress { get; set; }
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal EpisodeArchivePointer? EpisodeArchive { get; set; }
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal ImmutableHashSet<string>? RemovedEpisodeHashes { get; set; }
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal ImmutableHashSet<LocalEpisodeKey>? RemovedEpisodeKeys { get; set; }
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal ImmutableDictionary<string, ArchivedEpisode>? DeferredEpisodes { get; set; }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PlaybackHistoryFile))]
internal partial class PlaybackHistoryJsonContext : JsonSerializerContext
{
}

/// <summary>
/// 播放记录存储（与 Android 同步机制解耦的本地基础实现）：
/// 内存快照 + 单后台写循环 + 临时文件原子替换，最近 300 条用于列表，长期剧集进度单独索引。
/// UI 线程只更新内存快照，JSON 序列化与写盘都在后台完成。
/// </summary>
public static class PlaybackHistoryStore
{
    internal const int MaxEntries = 300;
    /// <summary>续播位置与毫秒换算的保守上限，避免异常历史/服务器数值导致整数溢出。</summary>
    public const double MaxResumeSeconds = 30.0 * 24 * 60 * 60;
    public const string WebDavSourceKind = "webdav";
    public const string SmbSourceKind = "smb";
    public const string JellyfinSourceKind = "jellyfin";
    public const string EmbySourceKind = "emby";
    private static readonly object Gate = new();
    private static readonly object WriteGate = new();
    private static readonly List<PlaybackHistoryEntry> Entries = [];
    private static EpisodeProgressArchive _archive = new();
    // 磁盘发布状态只在 WriteGate 内读写。读取失败的归档引用与删除记录随内存快照捕获。
    private static EpisodeArchiveStorage _storage = new();
    private static EpisodeArchivePointer? _unavailableArchive;
    private static ImmutableHashSet<string>? _removedEpisodeHashes;
    private static string _filePath = string.Empty;
    private static long _pendingVersion;
    private static long _writtenVersion;
    private static long _writerEpoch;
    private static long _clearGeneration;
    private static bool _dirty;
    private static bool _writing;
    private static bool _saveBlocked;

    internal static bool IsSaveBlocked
    {
        get { lock (Gate) return _saveBlocked; }
    }

    public static void Load() => LoadFrom(AppPaths.DataRoot);

    public static void LoadFrom(string dataRoot)
    {
        var path = Path.Combine(dataRoot, "playback-history.json");
        // 持有写锁读取并重置 writer 代次，避免旧写循环用旧快照覆盖刚读取的文件。
        lock (WriteGate)
        {
            var loaded = SnapshotFile.Load(path, "播放记录", ReadEntries, out var saveBlocked);
            var ordered = loaded.Entries.OrderByDescending(e => e.UpdatedAtMs).ToList();
            _storage = new();
            var archive = _storage.Load(path, loaded);
            foreach (var entry in ordered.Skip(MaxEntries).Reverse()) archive.Archive(entry);
            foreach (var entry in ordered.Take(MaxEntries))
            {
                archive.Remove(entry.Path)?.RestoreIdentity(entry);
                archive.RemoveEpisode(entry.EpisodeKey);
            }
            lock (Gate)
            {
                _archive = archive;
                _unavailableArchive = loaded.EpisodeArchive;
                _removedEpisodeHashes = loaded.RemovedEpisodeHashes;
                _filePath = path;
                _saveBlocked = saveBlocked;
                Entries.Clear();
                Entries.AddRange(ordered.Take(MaxEntries));
                _writerEpoch++;
                _pendingVersion = 0;
                _writtenVersion = 0;
                _dirty = false;
                _writing = false;
            }
        }
    }

    private static PlaybackHistoryFile ReadEntries(string? json)
    {
        if (json is null) return new();
        var file = JsonSerializer.Deserialize(json, PlaybackHistoryJsonContext.Default.PlaybackHistoryFile);
        if (file is not { Version: 1, Entries: not null }) throw new JsonException();
        var loaded = new List<PlaybackHistoryEntry>();
        foreach (var entry in file.Entries.Where(IsValid))
        {
            if (!entry.IsWebDav && !entry.IsSmb)
            {
                entry.Path = NormalizePath(entry.Path);
            }
            entry.ShowOverrideKey = NormalizeShowOverrideKey(entry.ShowOverrideKey);
            if (entry.IsWebDav || entry.IsSmb)
                entry.ShowOverrideKey = RecentShowIdentity.GroupKey(entry, entry.ShowOverrideKey)?.Key;
            if (entry.EpisodeKey is { } key && (entry.SourceKind is not null || !key.Matches(entry.Path, entry.ShowOverrideKey)))
                entry.EpisodeKey = null;
            loaded.Add(entry);
        }
        file.Entries = loaded;
        return file;
    }

    internal static bool HasHistory
    {
        get { lock (Gate) return Entries.Count != 0 || !_archive.Files.IsEmpty || _unavailableArchive is not null; }
    }

    internal static (IReadOnlyList<PlaybackHistoryEntry> Recent, EpisodeProgressIndex Archive) ProgressSnapshot()
    {
        lock (Gate) return (Entries.Select(Clone).ToList(), _archive.Snapshot());
    }

    public static IReadOnlyList<PlaybackHistoryEntry> Snapshot()
    {
        lock (Gate)
        {
            return Entries.Select(Clone).ToList();
        }
    }

    /// <summary>是否仍有尚未成功写入磁盘的内存更新（诊断与测试用）。</summary>
    public static bool HasUnsavedChanges
    {
        get
        {
            lock (Gate) return _dirty;
        }
    }

    public static PlaybackHistoryEntry? Find(string path)
    {
        var key = NormalizePath(path);
        if (key.Length == 0) return null;
        lock (Gate)
        {
            var entry = Entries.FirstOrDefault(e => SameKey(e.Path, key));
            return entry is null ? _archive.Snapshot().Find(key) : Clone(entry);
        }
    }

    /// <summary>
    /// 计算续播位置: 距开头 ≤5s、已观看 ≥90% 或距结尾 ≤15s 视为看完/无需续播, 返回 0；
    /// 秒数限制在 [0, MaxResumeSeconds] 内避免异常数值溢出。
    /// </summary>
    public static double ComputeResumeSeconds(PlaybackHistoryEntry? entry) =>
        entry is null ? 0 : ComputeResumeSeconds(entry.Position, entry.Duration > 0 ? entry.Duration : null);

    public static double ComputeResumeSeconds(double position, double? duration)
    {
        if (!double.IsFinite(position) || position <= 5) return 0;
        var boundedPosition = Math.Min(position, MaxResumeSeconds);
        if (duration is double rawDuration && double.IsFinite(rawDuration) && rawDuration > 0)
        {
            var boundedDuration = Math.Min(rawDuration, MaxResumeSeconds + 60);
            if (boundedPosition >= boundedDuration * 0.9 || boundedDuration - boundedPosition <= 15) return 0;
            return Math.Min(boundedPosition, Math.Max(0, boundedDuration - 1));
        }
        return boundedPosition;
    }

    /// <summary>将续播秒数安全转换为毫秒（非负且有界）。</summary>
    public static long ToMilliseconds(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0) return 0;
        var bounded = Math.Min(seconds, MaxResumeSeconds);
        return (long)Math.Round(bounded * 1000.0);
    }

    internal static void ResetForTests()
    {
        lock (WriteGate)
        {
            lock (Gate)
            {
                Entries.Clear();
                _archive = new();
                _storage = new();
                _unavailableArchive = null;
                _removedEpisodeHashes = null;
                _filePath = string.Empty;
                _saveBlocked = false;
                _writerEpoch++;
                _pendingVersion = 0;
                _writtenVersion = 0;
                _dirty = false;
                _writing = false;
            }
        }
    }

    /// <summary>校验最近播放页的媒体服务器条目：稳定键、来源、条目 ID 与无连接 ID 必须自洽。</summary>
    internal static bool TryParseRecentMediaServerEntry(PlaybackHistoryEntry entry, out MediaServerHistoryKey key)
    {
        key = null!;
        if (!entry.IsMediaServer) return false;
        var parsed = MediaServerHistoryKeys.Parse(entry.Path);
        var expectedSourceKind = entry.SourceKind?.ToLowerInvariant() switch
        {
            JellyfinSourceKind => MediaSourceKind.Jellyfin,
            EmbySourceKind => MediaSourceKind.Emby,
            _ => (MediaSourceKind?)null,
        };
        if (parsed is null ||
            parsed.StableConnectionKey is null ||
            expectedSourceKind is null ||
            parsed.SourceKind != expectedSourceKind.Value ||
            !string.Equals(entry.EntryPath, parsed.ItemId, StringComparison.Ordinal) ||
            !string.IsNullOrEmpty(entry.ConnectionId))
        {
            return false;
        }
        key = parsed;
        return true;
    }

    internal static PlaybackHistoryEntry? FindLocalEpisode(PlayableMedia media)
    {
        var id = LocalEpisodeKey.From(media);
        if (id is null) return Find(media.Url);
        var path = NormalizePath(media.Url);
        lock (Gate)
        {
            var latest = Entries.FirstOrDefault(e => e.SourceKind is null &&
                (e.EpisodeKey == id || (id.Value.CanUseFile(e) && SameKey(e.Path, path))));
            return latest is null ? _archive.Snapshot().Find(path, id) : Clone(latest);
        }
    }

    public static void Record(string path, double position, double duration, string? showOverrideKey = null,
        LocalEpisodeKey? episodeKey = null)
    {
        var key = NormalizePath(path);
        if (key.Length == 0 || TryParseStableMediaServerKey(key, out _)) return;
        var hasExplicitOverrideKey = !string.IsNullOrWhiteSpace(showOverrideKey);
        var normalizedOverrideKey = NormalizeShowOverrideKey(showOverrideKey);
        lock (Gate)
        {
            var entry = Entries.FirstOrDefault(e => SameKey(e.Path, key));
            if (entry is null)
            {
                entry = _archive.Remove(key)?.ToEntry(key) ?? new PlaybackHistoryEntry { Path = key };
                Entries.Insert(0, entry);
            }
            else
            {
                Entries.Remove(entry);
                Entries.Insert(0, entry);
            }
            entry.Title = BuildTitle(key);
            entry.SourceKind = null;
            entry.ConnectionId = null;
            entry.EntryPath = null;
            // 未显式提供覆盖键时保留已有值，避免从影视源直接重播同一文件抹掉番剧专属设置关联。
            if (hasExplicitOverrideKey)
            {
                entry.ShowOverrideKey = normalizedOverrideKey;
                entry.EpisodeKey = episodeKey is { } episode && episode.Matches(key, normalizedOverrideKey)
                    ? episode : null;
            }
            _archive.RemoveEpisode(entry.EpisodeKey);
            if (double.IsFinite(position) && position >= 0) entry.Position = position;
            if (double.IsFinite(duration) && duration > 0) entry.Duration = duration;
            entry.UpdatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            TrimAndSaveLocked();
        }
    }

    /// <summary>记录 WebDAV 远程播放进度；Path 使用稳定 media_key(不含认证头/临时 URL)。</summary>
    public static void RecordWebDav(string mediaKey, string title, double position, double duration,
        string? showOverrideKey = null)
    {
        var key = NormalizePath(mediaKey);
        if (!MediaKeys.TryParseWebDav(key, out var connectionId, out var entryPath)) return;
        var cleanedTitle = string.IsNullOrWhiteSpace(title) ? entryPath : title.Trim();
        lock (Gate)
        {
            var entry = Entries.FirstOrDefault(e => SameKey(e.Path, key));
            if (entry is null)
            {
                entry = _archive.Remove(key)?.ToEntry(key) ?? new PlaybackHistoryEntry { Path = key };
                Entries.Insert(0, entry);
            }
            else
            {
                Entries.Remove(entry);
                Entries.Insert(0, entry);
            }
            entry.Title = cleanedTitle;
            entry.SourceKind = WebDavSourceKind;
            entry.ConnectionId = connectionId;
            entry.EntryPath = entryPath;
            entry.ShowOverrideKey = RecentShowIdentity.GroupKey(entry, showOverrideKey ?? entry.ShowOverrideKey)?.Key;
            if (double.IsFinite(position) && position >= 0) entry.Position = position;
            if (double.IsFinite(duration) && duration > 0) entry.Duration = duration;
            entry.UpdatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            TrimAndSaveLocked();
        }
    }

    /// <summary>记录 SMB 远程播放进度；Path 使用稳定 media_key(不含密码/UNC 路径)。</summary>
    public static void RecordSmb(string mediaKey, string title, double position, double duration,
        string? showOverrideKey = null)
    {
        var key = NormalizePath(mediaKey);
        if (!MediaKeys.TryParseSmb(key, out var connectionId, out var entryPath)) return;
        var cleanedTitle = SanitizeTitle(title, entryPath);
        lock (Gate)
        {
            var entry = Entries.FirstOrDefault(e => SameKey(e.Path, key));
            if (entry is null)
            {
                entry = _archive.Remove(key)?.ToEntry(key) ?? new PlaybackHistoryEntry { Path = key };
                Entries.Insert(0, entry);
            }
            else
            {
                Entries.Remove(entry);
                Entries.Insert(0, entry);
            }
            entry.Title = cleanedTitle;
            entry.SourceKind = SmbSourceKind;
            entry.ConnectionId = connectionId;
            entry.EntryPath = entryPath;
            entry.ShowOverrideKey = RecentShowIdentity.GroupKey(entry, showOverrideKey ?? entry.ShowOverrideKey)?.Key;
            if (double.IsFinite(position) && position >= 0) entry.Position = position;
            if (double.IsFinite(duration) && duration > 0) entry.Duration = duration;
            entry.UpdatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            TrimAndSaveLocked();
        }
    }

    /// <summary>
    /// 合并导入的 WebDAV/SMB 播放记录：仅在导出时间比目标端现有记录更新时写入，
    /// 保持远程条目结构并沿用历史淘汰/归档规则。返回是否写入。
    /// </summary>
    internal static bool MergeImportedRemote(
        string mediaKey, string title, string sourceKind, string connectionId, string entryPath,
        double positionSeconds, double durationSeconds, long lastPlayedAtMs, string? showOverrideKey)
    {
        var key = NormalizePath(mediaKey);
        var valid = sourceKind == WebDavSourceKind
            ? MediaKeys.TryParseWebDav(key, out var parsedId, out _) && parsedId == connectionId
            : sourceKind == SmbSourceKind && MediaKeys.TryParseSmb(key, out parsedId, out _) && parsedId == connectionId;
        if (!valid) return false;
        var timestamp = Math.Clamp(lastPlayedAtMs, 0, DateTimeOffset.MaxValue.ToUnixTimeMilliseconds());
        if (!double.IsFinite(positionSeconds) || positionSeconds < 0) positionSeconds = 0;
        positionSeconds = Math.Min(positionSeconds, MaxResumeSeconds);
        durationSeconds = double.IsFinite(durationSeconds) && durationSeconds > 0
            ? Math.Min(durationSeconds, MaxResumeSeconds + 60) : 0;
        lock (Gate)
        {
            var entry = Entries.FirstOrDefault(e => SameKey(e.Path, key));
            if (entry is null)
            {
                var archived = _archive.Files.GetValueOrDefault(EpisodeProgressArchive.Hash(key));
                if (archived is not null && archived.UpdatedAtMs >= timestamp) return false;
                _archive.Remove(key);
                entry = archived?.ToEntry(key) ?? new PlaybackHistoryEntry { Path = key };
                Entries.Insert(0, entry);
            }
            else
            {
                if (entry.UpdatedAtMs >= timestamp) return false;
                Entries.Remove(entry);
                Entries.Insert(0, entry);
            }
            entry.Title = SanitizeTitle(title, entryPath);
            entry.SourceKind = sourceKind;
            entry.ConnectionId = connectionId;
            entry.EntryPath = entryPath;
            var normalizedOverride = NormalizeShowOverrideKey(showOverrideKey);
            entry.ShowOverrideKey = RecentShowIdentity.GroupKey(entry, normalizedOverride ?? entry.ShowOverrideKey)?.Key;
            entry.Position = positionSeconds;
            entry.Duration = durationSeconds;
            entry.UpdatedAtMs = timestamp;
            TrimAndSaveLocked();
            return true;
        }
    }

    /// <summary>记录 Jellyfin/Emby 远程播放进度；Path 使用稳定 media_key，不含连接 ID、token 或临时 URL。</summary>
    public static void RecordMediaServer(string mediaKey, string title, double position, double duration)
    {
        var key = NormalizePath(mediaKey);
        if (!TryParseStableMediaServerKey(key, out var parsed)) return;
        var sourceKind = MediaServerSourceKind(parsed.SourceKind);
        if (sourceKind is null) return;
        var cleanedTitle = SanitizeTitle(title, parsed.ItemId);
        lock (Gate)
        {
            var entry = Entries.FirstOrDefault(e => SameKey(e.Path, key));
            if (entry is null)
            {
                entry = new PlaybackHistoryEntry { Path = key };
                Entries.Insert(0, entry);
            }
            else
            {
                Entries.Remove(entry);
                Entries.Insert(0, entry);
            }
            entry.Title = cleanedTitle;
            entry.SourceKind = sourceKind;
            entry.ConnectionId = null;
            entry.EntryPath = parsed.ItemId;
            if (double.IsFinite(position) && position >= 0) entry.Position = position;
            if (double.IsFinite(duration) && duration > 0) entry.Duration = duration;
            entry.UpdatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            TrimAndSaveLocked();
        }
    }

    private static void TrimAndSaveLocked()
    {
        if (Entries.Count > MaxEntries)
        {
            var oldest = Entries[^1];
            Entries.RemoveAt(Entries.Count - 1);
            if (oldest.EpisodeKey is null || !Entries.Any(e => e.EpisodeKey == oldest.EpisodeKey))
                _archive.Archive(oldest);
        }
        ScheduleSaveLocked();
    }

    public static void Remove(string path)
    {
        var key = NormalizePath(path);
        if (key.Length == 0) return;
        lock (Gate)
        {
            var removed = Entries.RemoveAll(e => SameKey(e.Path, key));
            var previous = _archive.Remove(key);
            if (_unavailableArchive is null && previous is null && removed == 0) return;
            if (_unavailableArchive is not null)
            {
                _archive.RemoveEpisode(previous?.EpisodeKey);
                _removedEpisodeHashes = (_removedEpisodeHashes ?? ImmutableHashSet<string>.Empty)
                    .Add(EpisodeProgressArchive.Hash(key));
            }
            ScheduleSaveLocked();
        }
    }

    public static void Clear()
    {
        lock (Gate)
        {
            _clearGeneration++;
            if (Entries.Count == 0 && _archive.Files.IsEmpty && _unavailableArchive is null) return;
            Entries.Clear();
            _archive = new();
            _unavailableArchive = null;
            _removedEpisodeHashes = null;
            ScheduleSaveLocked();
        }
    }

    /// <summary>每次清空历史递增；播放器据此避免清空后当前播放条目在下一次自动保存时复活。</summary>
    public static long ClearGeneration
    {
        get
        {
            lock (Gate) return _clearGeneration;
        }
    }

    /// <summary>同步保存当前快照（用于测试等必须立即落盘的同步路径）。</summary>
    public static void SaveNow()
    {
        PlaybackHistoryFile snapshot;
        long version;
        long epoch;
        string filePath;
        lock (Gate)
        {
            if (_saveBlocked || string.IsNullOrEmpty(_filePath)) return;
            _dirty = false;
            version = ++_pendingVersion;
            epoch = _writerEpoch;
            filePath = _filePath;
            snapshot = CaptureLocked();
        }
        WriteSnapshotToDisk(snapshot, version, epoch, filePath);
    }

    /// <summary>在调用线程捕获内存快照，序列化与原子写盘放到后台线程（退出流程使用）。</summary>
    public static Task SaveNowAsync()
    {
        PlaybackHistoryFile snapshot;
        long version;
        long epoch;
        string filePath;
        lock (Gate)
        {
            if (_saveBlocked || string.IsNullOrEmpty(_filePath)) return Task.CompletedTask;
            _dirty = false;
            version = ++_pendingVersion;
            epoch = _writerEpoch;
            filePath = _filePath;
            snapshot = CaptureLocked();
        }
        return Task.Run(() => WriteSnapshotToDisk(snapshot, version, epoch, filePath));
    }

    private static void WriteSnapshotToDisk(PlaybackHistoryFile snapshot, long version, long epoch, string filePath)
    {
        try
        {
            lock (WriteGate)
            {
                if (epoch == Interlocked.Read(ref _writerEpoch) && version >= _writtenVersion)
                {
                    _storage.Publish(filePath, snapshot);
                    _writtenVersion = version;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"保存播放记录失败: {ex.GetType().Name}");
            lock (WriteGate)
            {
                // 仅当失败版本仍比已成功写入的版本新时才恢复脏标记，避免旧失败把已完成的新状态误标脏。
                if (epoch == Interlocked.Read(ref _writerEpoch) && version > _writtenVersion)
                {
                    lock (Gate)
                    {
                        if (epoch == _writerEpoch) _dirty = true;
                    }
                }
            }
        }
    }

    private static bool IsValid(PlaybackHistoryEntry? entry)
    {
        if (entry is null || string.IsNullOrWhiteSpace(entry.Path) || string.IsNullOrWhiteSpace(entry.Title))
        {
            return false;
        }
        if (TryParseStableMediaServerKey(entry.Path, out var mediaKey))
        {
            var expectedSourceKind = MediaServerSourceKind(mediaKey.SourceKind);
            return expectedSourceKind is not null &&
                   string.Equals(entry.SourceKind, expectedSourceKind, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(entry.EntryPath, mediaKey.ItemId, StringComparison.Ordinal) &&
                   string.IsNullOrEmpty(entry.ConnectionId);
        }
        if (entry.Path.TrimStart().StartsWith("jellyfin:", StringComparison.OrdinalIgnoreCase) ||
            entry.Path.TrimStart().StartsWith("emby:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (MediaKeys.TryParseWebDav(entry.Path, out var connectionId, out var entryPath))
        {
            return entry.IsWebDav &&
                   string.Equals(entry.ConnectionId, connectionId, StringComparison.Ordinal) &&
                   string.Equals(entry.EntryPath, entryPath, StringComparison.Ordinal);
        }
        if (entry.Path.TrimStart().StartsWith("webdav:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (MediaKeys.TryParseSmb(entry.Path, out var smbConnectionId, out var smbEntryPath))
        {
            return entry.IsSmb &&
                   string.Equals(entry.ConnectionId, smbConnectionId, StringComparison.Ordinal) &&
                   string.Equals(entry.EntryPath, smbEntryPath, StringComparison.Ordinal);
        }
        if (entry.Path.TrimStart().StartsWith("smb:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        // 本地历史没有 SourceKind；未知来源类型一律拒绝。
        return string.IsNullOrEmpty(entry.SourceKind);
    }

    private static PlaybackHistoryEntry Clone(PlaybackHistoryEntry entry) => new()
    {
        Path = entry.Path,
        Title = entry.Title,
        Position = entry.Position,
        Duration = entry.Duration,
        UpdatedAtMs = entry.UpdatedAtMs,
        SourceKind = entry.SourceKind,
        ConnectionId = entry.ConnectionId,
        EntryPath = entry.EntryPath,
        ShowOverrideKey = entry.ShowOverrideKey,
        EpisodeKey = entry.EpisodeKey,
        FromEpisodeArchive = entry.FromEpisodeArchive,
    };

    private static PlaybackHistoryFile CaptureLocked() => new()
    {
        Entries = Entries.Select(Clone).ToList(),
        EpisodeProgress = _archive.Files.IsEmpty ? null : _archive.Files,
        EpisodeArchive = _unavailableArchive,
        RemovedEpisodeHashes = _removedEpisodeHashes,
        RemovedEpisodeKeys = _archive.RemovedKeys,
        DeferredEpisodes = _archive.Deferred,
    };

    private static void ScheduleSaveLocked()
    {
        _pendingVersion++;
        _dirty = true;
        if (_saveBlocked || _writing || _filePath.Length == 0) return;
        _writing = true;
        var epoch = _writerEpoch;
        _ = Task.Run(() => WriteLoopAsync(epoch));
    }

    private static async Task WriteLoopAsync(long epoch)
    {
        while (true)
        {
            PlaybackHistoryFile snapshot;
            long version;
            string filePath;
            lock (Gate)
            {
                if (epoch != _writerEpoch) return;
                if (!_dirty)
                {
                    _writing = false;
                    return;
                }
                _dirty = false;
                version = _pendingVersion;
                filePath = _filePath;
                snapshot = CaptureLocked();
            }
            try
            {
                lock (WriteGate)
                {
                    if (epoch != Interlocked.Read(ref _writerEpoch)) return;
                    if (version >= _writtenVersion)
                    {
                        _storage.Publish(filePath, snapshot);
                        _writtenVersion = version;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn($"保存播放记录失败: {ex.GetType().Name}");
                lock (WriteGate)
                {
                    if (epoch == Interlocked.Read(ref _writerEpoch) && version > _writtenVersion)
                    {
                        lock (Gate)
                        {
                            if (epoch == _writerEpoch)
                            {
                                // 保留脏标记，下一次 Record/SaveNow 会重新写入。
                                _dirty = true;
                            }
                        }
                    }
                }
                lock (Gate)
                {
                    if (epoch == _writerEpoch) _writing = false;
                }
                return;
            }
            await Task.Yield();
        }
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        var trimmed = path.Trim();
        if (MediaKeys.TryParseWebDav(trimmed, out _, out _))
        {
            return trimmed;
        }
        if (MediaKeys.TryParseSmb(trimmed, out _, out _))
        {
            return trimmed;
        }
        if (TryParseStableMediaServerKey(trimmed, out _))
        {
            return trimmed;
        }
        if (trimmed.StartsWith("webdav:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("smb:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("jellyfin:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("emby:", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }
        if (trimmed.Contains("://", StringComparison.Ordinal))
        {
            return trimmed;
        }
        try
        {
            return Path.GetFullPath(trimmed);
        }
        catch
        {
            return trimmed;
        }
    }

    private static bool SameKey(string first, string second) =>
        MediaKeys.TryParseWebDav(first, out _, out _) ||
        MediaKeys.TryParseWebDav(second, out _, out _) ||
        MediaKeys.TryParseSmb(first, out _, out _) ||
        MediaKeys.TryParseSmb(second, out _, out _) ||
        TryParseStableMediaServerKey(first, out _) ||
        TryParseStableMediaServerKey(second, out _)
            ? string.Equals(first, second, StringComparison.Ordinal)
            : string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    private static bool TryParseStableMediaServerKey(string? value, out MediaServerHistoryKey key)
    {
        key = null!;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var parsed = MediaServerHistoryKeys.Parse(value.Trim());
        if (parsed is null || parsed.StableConnectionKey is null) return false;
        key = parsed;
        return true;
    }

    private static string? NormalizeShowOverrideKey(string? value)
    {
        var key = (value ?? string.Empty).Trim();
        if (key.Length == 0) return null;
        if (key.Length > 4096 || key.Any(char.IsControl)) return null;
        return key;
    }

    private static string SanitizeTitle(string? title, string fallback)
    {
        var source = string.IsNullOrWhiteSpace(title) ? fallback : title;
        var chars = source.Where(ch => !char.IsControl(ch)).ToArray();
        var cleaned = new string(chars).Trim();
        if (cleaned.Length == 0) cleaned = fallback;
        return cleaned.Length > 512 ? cleaned[..512] : cleaned;
    }

    private static string? MediaServerSourceKind(MediaSourceKind sourceKind) => sourceKind switch
    {
        MediaSourceKind.Jellyfin => JellyfinSourceKind,
        MediaSourceKind.Emby => EmbySourceKind,
        _ => null,
    };

    private static string BuildTitle(string path)
    {
        if (path.Contains("://", StringComparison.Ordinal))
        {
            try
            {
                var uri = new Uri(path);
                var name = Path.GetFileName(uri.AbsolutePath);
                return string.IsNullOrWhiteSpace(name) ? uri.Host : name;
            }
            catch
            {
                return path;
            }
        }
        var fileName = Path.GetFileNameWithoutExtension(path);
        return string.IsNullOrWhiteSpace(fileName) ? path : fileName;
    }
}
