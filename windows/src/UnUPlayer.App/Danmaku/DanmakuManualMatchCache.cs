using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Danmaku;

/// <summary>手动匹配结果缓存条目：按媒体稳定键记住用户选择的弹弹play 剧集，下次播放同一文件自动复用。</summary>
public sealed class DanmakuManualMatchCacheEntry
{
    public long EpisodeId { get; set; }
    public long AnimeId { get; set; }
    public string AnimeTitle { get; set; } = string.Empty;
    public string EpisodeTitle { get; set; } = string.Empty;
    public long UpdatedAtMs { get; set; }
    public string MatchMethod { get; set; } = "manual";
    public int Shift { get; set; }
}

public sealed class DanmakuManualMatchCacheFile
{
    public int Version { get; set; } = 1;
    public Dictionary<string, DanmakuManualMatchCacheEntry> Entries { get; set; } = new(StringComparer.Ordinal);
}

[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DanmakuManualMatchCacheFile))]
internal partial class DanmakuManualMatchCacheJsonContext : JsonSerializerContext
{
}

/// <summary>
/// 手动匹配结果持久化：JSON 整表读写、按最近写入时间保留上限 200 条、临时文件原子替换。
/// 文件只包含用户选择的弹幕条目元数据，不保存任何凭证；读写由调用方放在后台线程。
/// </summary>
public sealed class DanmakuManualMatchCache
{
    public const int MaxEntries = 200;

    /// <summary>明确的条目级永久失败（条目已删除/参数无效等）应清除对应缓存，避免每次播放重复失败请求。</summary>
    public static bool IsPermanentFailure(int? statusCode) =>
        statusCode is 400 or 404 or 410 or 422;
    private const int MaxKeyLength = 8192;
    private const int MaxTitleLength = 256;
    private static readonly object Gate = new();
    private readonly string _filePath;

    public DanmakuManualMatchCache(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = filePath;
    }

    public static string GetPath(string dataRoot) =>
        Path.Combine(dataRoot, "manual-match-cache.json");

    public DanmakuManualMatchCacheEntry? Load(string? key)
    {
        if (!TryNormalizeKey(key, out var normalizedKey)) return null;
        lock (Gate)
        {
            var entries = ReadAllLocked();
            return entries.TryGetValue(normalizedKey, out var entry) ? Clone(entry) : null;
        }
    }

    public void Save(string? key, DanmakuManualMatchCacheEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!TryNormalizeKey(key, out var normalizedKey)) return;
        var normalized = NormalizeEntry(entry);
        if (normalized is null) return;
        lock (Gate)
        {
            var entries = ReadAllLocked();
            entries[normalizedKey] = normalized;
            if (entries.Count > MaxEntries)
            {
                var retained = entries
                    .OrderByDescending(pair => pair.Value.UpdatedAtMs)
                    .Take(MaxEntries)
                    .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
                entries = retained;
            }
            WriteAllLocked(entries);
        }
    }

    public void Clear(string? key)
    {
        if (!TryNormalizeKey(key, out var normalizedKey)) return;
        lock (Gate)
        {
            var entries = ReadAllLocked();
            if (entries.Remove(normalizedKey))
            {
                WriteAllLocked(entries);
            }
        }
    }

    private Dictionary<string, DanmakuManualMatchCacheEntry> ReadAllLocked()
    {
        var result = new Dictionary<string, DanmakuManualMatchCacheEntry>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(_filePath) || new FileInfo(_filePath).Length > 16 * 1024 * 1024) return result;
            var json = File.ReadAllText(_filePath);
            var file = JsonSerializer.Deserialize(json, DanmakuManualMatchCacheJsonContext.Default.DanmakuManualMatchCacheFile);
            if (file?.Entries is null) return result;
            var ordered = file.Entries
                .Select(pair => (pair.Key, Entry: NormalizeEntry(pair.Value)))
                .Where(pair => pair.Entry is not null && TryNormalizeKey(pair.Key, out _))
                .OrderByDescending(pair => pair.Entry!.UpdatedAtMs)
                .Take(MaxEntries);
            foreach (var (key, entry) in ordered)
            {
                if (TryNormalizeKey(key, out var normalizedKey))
                {
                    result[normalizedKey] = entry!;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"读取手动匹配缓存失败，使用空缓存: {ex.GetType().Name}");
        }
        return result;
    }

    private void WriteAllLocked(Dictionary<string, DanmakuManualMatchCacheEntry> entries)
    {
        var directory = Path.GetDirectoryName(_filePath);
        var temp = _filePath + ".tmp";
        try
        {
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var file = new DanmakuManualMatchCacheFile
            {
                Version = 1,
                Entries = new Dictionary<string, DanmakuManualMatchCacheEntry>(entries, StringComparer.Ordinal),
            };
            var json = JsonSerializer.Serialize(file, DanmakuManualMatchCacheJsonContext.Default.DanmakuManualMatchCacheFile);
            File.WriteAllText(temp, json, new UTF8Encoding(false));
            File.Move(temp, _filePath, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"写入手动匹配缓存失败: {ex.GetType().Name}");
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            catch
            {
            }
        }
    }

    private static DanmakuManualMatchCacheEntry? NormalizeEntry(DanmakuManualMatchCacheEntry? entry)
    {
        if (entry is null || entry.EpisodeId <= 0) return null;
        return new DanmakuManualMatchCacheEntry
        {
            EpisodeId = entry.EpisodeId,
            AnimeId = entry.AnimeId > 0 ? entry.AnimeId : 0,
            AnimeTitle = SanitizeText(entry.AnimeTitle, MaxTitleLength),
            EpisodeTitle = SanitizeText(entry.EpisodeTitle, MaxTitleLength),
            UpdatedAtMs = entry.UpdatedAtMs > 0
                ? entry.UpdatedAtMs
                : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            MatchMethod = string.IsNullOrWhiteSpace(entry.MatchMethod) ? "manual" : SanitizeText(entry.MatchMethod, 32),
            Shift = entry.Shift,
        };
    }

    private static DanmakuManualMatchCacheEntry Clone(DanmakuManualMatchCacheEntry entry) =>
        new()
        {
            EpisodeId = entry.EpisodeId,
            AnimeId = entry.AnimeId,
            AnimeTitle = entry.AnimeTitle,
            EpisodeTitle = entry.EpisodeTitle,
            UpdatedAtMs = entry.UpdatedAtMs,
            MatchMethod = entry.MatchMethod,
            Shift = entry.Shift,
        };

    private static bool TryNormalizeKey(string? key, out string normalized)
    {
        normalized = string.Empty;
        var raw = (key ?? string.Empty).Trim();
        if (raw.Length == 0 || raw.Length > MaxKeyLength || raw.Any(char.IsControl)) return false;
        normalized = raw;
        return true;
    }

    private static string SanitizeText(string? value, int maxLength)
    {
        if (maxLength <= 0) return string.Empty;
        var raw = (value ?? string.Empty).Trim();
        if (raw.Length == 0) return string.Empty;
        var builder = new StringBuilder(raw.Length);
        foreach (var rune in raw.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category == System.Globalization.UnicodeCategory.Control ||
                category == System.Globalization.UnicodeCategory.Format)
            {
                continue;
            }
            builder.Append(rune.ToString());
        }
        var trimmed = builder.ToString().Trim();
        if (trimmed.Length == 0) return string.Empty;
        if (trimmed.Length <= maxLength) return trimmed;
        var cut = maxLength;
        if (char.IsHighSurrogate(trimmed[cut - 1])) cut--;
        return cut <= 0 ? string.Empty : trimmed[..cut];
    }
}
