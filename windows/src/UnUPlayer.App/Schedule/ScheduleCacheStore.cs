using System.Text;
using System.Text.Json;
using System.Globalization;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Schedule;

/// <summary>时间表日历缓存读取结果；仅表示文件存在且内容在大小上限内，JSON 合法性由解析器校验。</summary>
public sealed record ScheduleCacheRead(bool Loaded, string? Json, long SavedAtMs);

internal readonly record struct ScheduleCalendarSnapshot(IReadOnlyList<ScheduleEntry> Entries, long SavedAtMs)
{
    // 仅补全中断时保留原始日历，完成后不在内存中常驻整份 JSON。
    internal string? PendingCalendar { get; init; }
}

/// <summary>
/// 时间表日历快照缓存：冷启动先展示最近一次成功解析的日历，过期再刷新，刷新失败保留旧结果。
/// 写入同目录唯一 .part 后原子替换，并按进程内单调写序号避免旧加载覆盖新快照；限制单文件大小，读写失败仅记录类型不阻断页面流程。
/// </summary>
public static class ScheduleCacheStore
{
    public const int MaxCacheBytes = 4 * 1024 * 1024;
    private const string FileName = "calendar.json";
    private static readonly object WriteGate = new();
    private static readonly Dictionary<string, long> LastWriteOrders = new(StringComparer.OrdinalIgnoreCase);

    internal const long FreshForMs = 60L * 60L * 1000L;

    internal static bool IsFresh(long savedAtMs, long nowMs) =>
        savedAtMs > 0 && nowMs - savedAtMs is >= 0 and < FreshForMs;

    internal static ScheduleCalendarSnapshot? ReadCalendar(string cacheDir)
    {
        var cached = TryRead(cacheDir);
        if (!cached.Loaded || cached.Json is null) return null;
        try
        {
            var entries = ReadEntries(cached.Json, out var pending);
            return entries.Count > 0 ? new ScheduleCalendarSnapshot(entries, cached.SavedAtMs)
                { PendingCalendar = pending } : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            AppLog.Warn("时间表缓存无效，重新加载日历");
            return null;
        }
    }

    // 已有的数组快照继续可读。扩展格式只存命中本周的 UTC 时间，换时区后重新计算当地星期。
    private static IReadOnlyList<ScheduleEntry> ReadEntries(string json, out string? pending)
    {
        pending = null;
        if (!json.StartsWith('{')) return ScheduleCalendarParser.Parse(json);
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 18 });
        if (!document.RootElement.TryGetProperty("calendar", out var week)) return [];
        var calendar = week.GetRawText();
        var entries = ScheduleCalendarParser.Parse(calendar);
        if (document.RootElement.TryGetProperty("broadcastPending", out var marker) && marker.ValueKind == JsonValueKind.True)
            pending = calendar;
        if (!document.RootElement.TryGetProperty("broadcast", out var times) || times.ValueKind != JsonValueKind.Object)
            return entries;
        var byId = new Dictionary<long, DateTimeOffset>();
        foreach (var pair in times.EnumerateObject())
        {
            if (byId.Count == ScheduleCalendarParser.MaxEntries) break;
            if (long.TryParse(pair.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 &&
                pair.Value.ValueKind == JsonValueKind.String &&
                ScheduleBroadcastTimes.TryReadInstant(pair.Value.GetString(), out var time)) byId[id] = time;
        }
        return ScheduleBroadcastTimes.Apply(entries, byId, TimeZoneInfo.Local);
    }

    internal static bool WriteCalendar(string cacheDir, string calendar, IReadOnlyList<ScheduleEntry> entries, long order,
        long? refreshedAtMs = null, bool broadcastPending = false)
    {
        if (!broadcastPending && !entries.Any(item => item.BroadcastAt.HasValue))
            return TryWrite(cacheDir, calendar, order, refreshedAtMs);
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("calendar");
            writer.WriteRawValue(calendar);
            if (broadcastPending) writer.WriteBoolean("broadcastPending", true);
            writer.WriteStartObject("broadcast");
            foreach (var entry in entries)
            {
                if (entry.BroadcastAt is { } instant)
                    writer.WriteString(entry.SubjectId.ToString(CultureInfo.InvariantCulture), instant.UtcDateTime);
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        // 精确时刻是附加信息，若封装后过大，优先保留原始日历。
        return TryWrite(cacheDir, output.Length > MaxCacheBytes ? calendar
            : Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length), order, refreshedAtMs);
    }

    public static string GetCacheFilePath(string cacheDir)
    {
        if (string.IsNullOrWhiteSpace(cacheDir)) throw new ArgumentException("缓存目录不能为空", nameof(cacheDir));
        return Path.Combine(Path.GetFullPath(cacheDir.Trim()), FileName);
    }

    /// <summary>无写序号重载用于直接覆盖/测试；生产加载请使用带单调写序号的重载。</summary>
    public static bool TryWrite(string cacheDir, string json) => TryWrite(cacheDir, json, 0);

    /// <summary>按规范化缓存文件路径维护单调写序号；旧/重复序号晚到时跳过，负序号拒绝。</summary>
    public static bool TryWrite(string cacheDir, string json, long writeOrder) => TryWrite(cacheDir, json, writeOrder, null);

    private static bool TryWrite(string cacheDir, string json, long writeOrder, long? refreshedAtMs)
    {
        if (writeOrder < 0) return false;
        if (string.IsNullOrWhiteSpace(cacheDir) || string.IsNullOrWhiteSpace(json)) return false;
        string? tempPath = null;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            if (bytes.Length == 0 || bytes.Length > MaxCacheBytes) return false;
            lock (WriteGate)
            {
                var destination = GetCacheFilePath(cacheDir);
                if (writeOrder > 0 &&
                    LastWriteOrders.TryGetValue(destination, out var lastOrder) &&
                    writeOrder <= lastOrder)
                {
                    return false;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                tempPath = destination + "." + Guid.NewGuid().ToString("N") + ".part";
                File.WriteAllBytes(tempPath, bytes);
                // 附加请求可能晚于日历几十分钟完成。原子发布之前恢复主日历时间，不能续长缓存寿命。
                if (refreshedAtMs is { } saved)
                    File.SetLastWriteTimeUtc(tempPath, DateTimeOffset.FromUnixTimeMilliseconds(saved).UtcDateTime);
                File.Move(tempPath, destination, overwrite: true);
                tempPath = null;
                if (writeOrder > 0) LastWriteOrders[destination] = writeOrder;
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            AppLog.Warn($"写入时间表缓存失败: {ex.GetType().Name}");
            return false;
        }
        finally
        {
            if (tempPath is not null)
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    AppLog.Warn($"清理时间表缓存临时文件失败: {ex.GetType().Name}");
                }
            }
        }
    }

    public static ScheduleCacheRead TryRead(string cacheDir)
    {
        if (string.IsNullOrWhiteSpace(cacheDir)) return new ScheduleCacheRead(false, null, 0);
        try
        {
            lock (WriteGate)
            {
                var path = GetCacheFilePath(cacheDir);
                var info = new FileInfo(path);
                if (!info.Exists) return new ScheduleCacheRead(false, null, 0);
                if (info.Length <= 0 || info.Length > MaxCacheBytes) return new ScheduleCacheRead(false, null, 0);
                var bytes = File.ReadAllBytes(path);
                if (bytes.Length <= 0 || bytes.Length > MaxCacheBytes) return new ScheduleCacheRead(false, null, 0);
                var json = Encoding.UTF8.GetString(bytes).Trim().TrimStart('\uFEFF').Trim();
                if (json.Length == 0) return new ScheduleCacheRead(false, null, 0);
                var savedAtMs = new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds();
                return new ScheduleCacheRead(true, json, savedAtMs);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            AppLog.Warn($"读取时间表缓存失败: {ex.GetType().Name}");
            return new ScheduleCacheRead(false, null, 0);
        }
    }
}
