using System.Collections.Immutable;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace UnUPlayer.App.Services;

internal sealed record EpisodeArchivePointer(int Slot, Guid Revision);
internal sealed record EpisodeArchiveData(Guid Revision, ImmutableDictionary<string, ArchivedEpisode> Files);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(EpisodeArchiveData))]
internal partial class EpisodeArchiveJsonContext : JsonSerializerContext
{
}

/// <summary>
/// 播放记录是唯一提交点。归档更新先写非当前槽，再原子替换主文件，最后回收旧槽。
/// 只读主文件明确指向的代次，不能在清空或中断后自动回退到旧进度。调用方持有 WriteGate。
/// </summary>
internal sealed class EpisodeArchiveStorage
{
    private EpisodeArchivePointer? _active;
    private ImmutableDictionary<string, ArchivedEpisode>? _published;

    private static string SlotPath(string path, EpisodeArchivePointer pointer) =>
        Path.Combine(Path.GetDirectoryName(path) ?? "", $"episode-progress-{pointer.Slot}.json");

    internal EpisodeProgressArchive Load(string path, PlaybackHistoryFile history)
    {
        var archive = new EpisodeProgressArchive();
        if (history.EpisodeArchive is { } pointer)
        {
            try
            {
                if (pointer.Slot is not (0 or 1) || pointer.Revision == Guid.Empty) throw new JsonException();
                // 只有主文件完成替换才能释放受保护槽。读取暂时失败不代表可以覆盖它。
                _active = pointer;
                using var input = File.OpenRead(SlotPath(path, pointer));
                var data = JsonSerializer.Deserialize(input, EpisodeArchiveJsonContext.Default.EpisodeArchiveData);
                if (data?.Files is null || data.Revision != pointer.Revision) throw new JsonException();
                var removed = history.RemovedEpisodeHashes;
                archive.Merge(removed is null ? data.Files : data.Files.RemoveRange(removed.Where(hash => hash is not null)));
                if (removed is null && archive.Files.Count == data.Files.Count)
                    _published = archive.Files;
                archive.RestoreDeferred(history);
                history.EpisodeArchive = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // 不牺牲正常的最近记录。保留指针，暂存新增的进度和删除摘要，下一次加载成功时再合并。
                archive.BeginDeferred(history);
                AppLog.Warn($"读取长期剧集进度失败，保留原归档: {ex.GetType().Name}");
            }
        }
        if (history.EpisodeArchive is null) history.RemovedEpisodeHashes = null;
        if (history.EpisodeProgress is { } inline) archive.Merge(inline);
        return archive;
    }

    internal void Publish(string path, PlaybackHistoryFile history)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } directory) Directory.CreateDirectory(directory);
        var files = history.EpisodeProgress;
        var next = history.EpisodeArchive;
        var unavailable = next is not null;
        if (!unavailable && files is not null)
        {
            if (_active is not null && ReferenceEquals(files, _published) && File.Exists(SlotPath(path, _active)))
                next = _active;
            else
            {
                var pointer = new EpisodeArchivePointer(_active?.Slot == 0 ? 1 : 0, Guid.NewGuid());
                try
                {
                    WriteAtomic(SlotPath(path, pointer), new EpisodeArchiveData(pointer.Revision, files),
                        EpisodeArchiveJsonContext.Default.EpisodeArchiveData);
                    next = pointer;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    AppLog.Warn($"保存长期剧集进度失败，本次随播放记录保存: {ex.GetType().Name}");
                }
            }
            if (next is not null) history.EpisodeProgress = null;
        }
        history.EpisodeArchive = next;
        try
        {
            WriteAtomic(path, history, PlaybackHistoryJsonContext.Default.PlaybackHistoryFile);
        }
        catch
        {
            if (!unavailable && next is not null && next != _active) Retire(path, next);
            throw;
        }

        if (unavailable) return;
        var previous = _active;
        _active = next;
        _published = next is not null && history.EpisodeProgress is null ? files : null;
        if (previous is not null && previous != next) Retire(path, previous);
    }

    private static void Retire(string path, EpisodeArchivePointer pointer)
    {
        try { File.Delete(SlotPath(path, pointer)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"旧剧集进度已解除引用，回收失败: {ex.GetType().Name}");
        }
    }

    private static void WriteAtomic<T>(string path, T snapshot, JsonTypeInfo<T> type)
    {
        var temp = path + ".part";
        try
        {
            using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, snapshot, type);
                output.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
