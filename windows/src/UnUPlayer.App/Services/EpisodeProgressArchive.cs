using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;

namespace UnUPlayer.App.Services;

/// <summary>仅保存番剧库进度。键为规范化路径或远程稳定键的摘要，不留标题、目录、连接信息。</summary>
internal sealed record ArchivedEpisode(double Position, double Duration, long UpdatedAtMs,
    long? TmdbId, LocalEpisodeKey? EpisodeKey)
{
    internal bool Valid => double.IsFinite(Position) && Position >= 0 && double.IsFinite(Duration) && Duration >= 0 &&
        UpdatedAtMs >= 0 && UpdatedAtMs <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() &&
        TmdbId is null or > 0 &&
        (EpisodeKey is null || EpisodeKey is { Season: > 0 and <= 99, Episode: > 0 and <= 999 } id && id.TmdbId == TmdbId);

    internal PlaybackHistoryEntry ToEntry(string path) => new()
    {
        Path = path, Position = Position, Duration = Duration, UpdatedAtMs = UpdatedAtMs,
        ShowOverrideKey = TmdbId is { } id ? ShowOverrideIdentity.Tmdb(id) : null,
        EpisodeKey = EpisodeKey,
        FromEpisodeArchive = true,
    };

    // 归档恢复时，近期同一文件的播放位置优先。仅补回已验证且未被用户另行指定的归属。
    internal void RestoreIdentity(PlaybackHistoryEntry entry)
    {
        entry.FromEpisodeArchive = true;
        if (entry.Duration <= 0) entry.Duration = Duration;
        if (entry.ShowOverrideKey is not null || TmdbId is not { } tmdb) return;
        entry.ShowOverrideKey = RecentShowIdentity.GroupKey(entry, ShowOverrideIdentity.Tmdb(tmdb))?.Key;
        if (entry.SourceKind is null && EpisodeKey is { } key && key.Matches(entry.Path, entry.ShowOverrideKey))
            entry.EpisodeKey = key;
    }
}

/// <summary>只在最近记录淘汰时归档，按文件及已确认的剧集身份索引。由播放记录锁保护变更。</summary>
internal sealed class EpisodeProgressArchive
{
    internal const int Capacity = 10000;
    private readonly SortedSet<(long Time, string Hash)> _age = [];
    internal ImmutableDictionary<string, ArchivedEpisode> Files { get; private set; } =
        ImmutableDictionary<string, ArchivedEpisode>.Empty;
    private ImmutableDictionary<LocalEpisodeKey, string> _episodes = ImmutableDictionary<LocalEpisodeKey, string>.Empty;
    // 只在旧槽不可读时暂存。候选项和已确认的归档分开限量，不能进入正常的续播查询。
    private EpisodeProgressArchive? _deferred;
    internal ImmutableDictionary<string, ArchivedEpisode>? Deferred =>
        _deferred is { Files.IsEmpty: false } ? _deferred.Files : null;
    internal ImmutableHashSet<LocalEpisodeKey>? RemovedKeys { get; private set; }

    internal EpisodeProgressArchive(ImmutableDictionary<string, ArchivedEpisode>? files = null)
    {
        if (files is not null) Merge(files);
    }

    internal void Merge(ImmutableDictionary<string, ArchivedEpisode> files)
    {
        foreach (var (hash, value) in files)
            if (hash.Length == 64 && hash.All(char.IsAsciiHexDigitUpper) && value is { Valid: true })
                Add(hash, value);
    }

    internal void BeginDeferred(PlaybackHistoryFile history)
    {
        _deferred = new EpisodeProgressArchive(history.DeferredEpisodes);
        RemovedKeys = history.RemovedEpisodeKeys;
    }

    internal void RestoreDeferred(PlaybackHistoryFile history)
    {
        if (history.RemovedEpisodeKeys is { } removed)
            foreach (var key in removed) RemoveEpisode(key);
        if (history.DeferredEpisodes is not { } deferred) return;
        foreach (var (hash, update) in deferred)
        {
            // 只有原归档中相同文件的摘要能确认资格。普通文件及候选项中的身份字段一律不采用。
            // 暂存项一定发生在旧槽被占用之后。系统时间回拨时仍应采用最近一次实际播放的位置。
            if (update is not { Valid: true } || RemoveHash(hash) is not { } old) continue;
            Add(hash, old with
            {
                Position = update.Position,
                Duration = update.Duration > 0 ? update.Duration : old.Duration,
                UpdatedAtMs = update.UpdatedAtMs,
            });
        }
    }

    internal void Archive(PlaybackHistoryEntry entry)
    {
        var group = RecentShowIdentity.GroupKey(entry, entry.ShowOverrideKey);
        // 按文件重播时只能恢复过去的归档资格，不能从摘要反推目录或凭空补一个覆盖键。
        if (group is null && !entry.FromEpisodeArchive)
        {
            if (_deferred is not null && (entry.IsWebDav || entry.IsSmb ||
                entry.SourceKind is null && Path.IsPathFullyQualified(entry.Path)))
            {
                var update = new ArchivedEpisode(entry.Position, entry.Duration, entry.UpdatedAtMs, null, null);
                if (update.Valid) _deferred.Add(Hash(entry.Path), update);
            }
            return;
        }
        long? tmdb = group is { } id && id.Key.StartsWith("tmdb:", StringComparison.Ordinal)
            ? long.Parse(id.Key.AsSpan(5), CultureInfo.InvariantCulture) : null;
        var value = new ArchivedEpisode(entry.Position, entry.Duration, entry.UpdatedAtMs, tmdb, entry.EpisodeKey);
        if (value.Valid) Add(Hash(entry.Path), value);
    }

    private void Add(string hash, ArchivedEpisode value)
    {
        // 同一三元组只保留最近一次归档，防止删除较新的进度后旧进度重现。
        if (value.EpisodeKey is { } key && _episodes.TryGetValue(key, out var previous))
        {
            if (Files[previous].UpdatedAtMs > value.UpdatedAtMs) return;
            RemoveHash(previous);
        }
        RemoveHash(hash);
        Files = Files.Add(hash, value);
        _age.Add((value.UpdatedAtMs, hash));
        if (value.EpisodeKey is { } id) _episodes = _episodes.Add(id, hash);
        if (Files.Count > Capacity) RemoveHash(_age.Min.Hash);
    }

    private ArchivedEpisode? RemoveHash(string hash)
    {
        if (!Files.TryGetValue(hash, out var old)) return null;
        Files = Files.Remove(hash);
        _age.Remove((old.UpdatedAtMs, hash));
        if (old.EpisodeKey is { } id) _episodes = _episodes.Remove(id);
        return old;
    }

    internal ArchivedEpisode? Remove(string path)
    {
        if (Files.IsEmpty && _deferred is null) return null;
        var hash = Hash(path);
        _deferred?.RemoveHash(hash);
        return RemoveHash(hash);
    }

    internal void RemoveEpisode(LocalEpisodeKey? key)
    {
        if (key is not { } id) return;
        if (_episodes.TryGetValue(id, out var hash)) RemoveHash(hash);
        // 同一集从新路径播放后，即使新记录被删除，也不能再从不可读的旧槽恢复旧文件进度。
        if (_deferred is not null)
            RemovedKeys = (RemovedKeys ?? ImmutableHashSet<LocalEpisodeKey>.Empty).Add(id);
    }

    // 两个索引均为不可变快照，切季和退出时不复制全部历史。
    internal EpisodeProgressIndex Snapshot() => new(Files, _episodes);

    internal static string Hash(string path)
    {
        // 本地路径按 Windows 规则忽略大小写，远程键区分大小写并包含来源及连接。
        var key = Path.IsPathFullyQualified(path) ? path.Replace('/', '\\').ToUpperInvariant() : path;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }
}

internal readonly record struct EpisodeProgressIndex(ImmutableDictionary<string, ArchivedEpisode> Files,
    ImmutableDictionary<LocalEpisodeKey, string> Episodes)
{
    internal PlaybackHistoryEntry? FindRemote(string path, string source, string libraryId)
    {
        var valid = source switch
        {
            PlaybackHistoryStore.WebDavSourceKind => MediaKeys.TryParseWebDav(path, out var webDav, out _) && webDav == libraryId,
            PlaybackHistoryStore.SmbSourceKind => MediaKeys.TryParseSmb(path, out var smb, out _) && smb == libraryId,
            _ => false,
        };
        return valid ? Find(path) : null;
    }

    internal PlaybackHistoryEntry? Find(string path, LocalEpisodeKey? key = null)
    {
        if (Files.IsEmpty) return null;
        var file = Files.GetValueOrDefault(EpisodeProgressArchive.Hash(path));
        if (key is { } id)
        {
            if (file is not null && (file.TmdbId is { } tmdb && tmdb != id.TmdbId ||
                file.EpisodeKey is { } previous && previous != id)) file = null;
            if (Episodes.TryGetValue(id, out var hash) &&
                (file is null || file.UpdatedAtMs <= Files[hash].UpdatedAtMs)) file = Files[hash];
        }
        return file?.ToEntry(path);
    }
}
