using System.Globalization;
using System.Text;
using System.Text.Json;

namespace UnUPlayer.App.Schedule;

/// <summary>与 Android 一致，只按 Bangumi 条目 ID 合并放送时刻。缺失时保留日历星期，不猜测时区。</summary>
internal static class ScheduleBroadcastTimes
{
    internal static Dictionary<long, DateTimeOffset> Parse(ReadOnlyMemory<byte> json, CancellationToken token)
    {
        var result = new Dictionary<long, DateTimeOffset>();
        if (json.IsEmpty || json.Length > ScheduleCacheStore.MaxCacheBytes) return result;
        if (json.Span.StartsWith(Encoding.UTF8.Preamble)) json = json[Encoding.UTF8.Preamble.Length..];
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return result;
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (result.Count >= ScheduleCalendarParser.MaxEntries) break;
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("broadcast", out var field) || field.ValueKind != JsonValueKind.String ||
                !TryReadInstant(field.GetString(), out var instant) ||
                !item.TryGetProperty("sites", out var sites) || sites.ValueKind != JsonValueKind.Array) continue;
            foreach (var site in sites.EnumerateArray())
            {
                if (site.ValueKind != JsonValueKind.Object ||
                    !site.TryGetProperty("site", out var name) || name.ValueKind != JsonValueKind.String ||
                    !name.ValueEquals("bangumi"u8) || !site.TryGetProperty("id", out var id)) continue;
                if (id.ValueKind is JsonValueKind.Number or JsonValueKind.String &&
                    long.TryParse(id.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0)
                    result[value] = instant;
                break;
            }
        }
        return result;
    }

    internal static bool TryReadInstant(string? value, out DateTimeOffset instant)
    {
        instant = default;
        if (value is not { Length: > 0 and <= 128 }) return false;
        var iso = value.AsSpan().Trim();
        if (iso.StartsWith("R/")) iso = iso[2..];
        if (iso.IndexOf('/') is >= 0 and var separator) iso = iso[..separator];
        if (iso.Length < 17 || iso[10] != 'T' ||
            iso[^1] != 'Z' && !(iso[^6] is '+' or '-' && iso[^3] == ':')) return false;
        return DateTimeOffset.TryParseExact(iso, ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mmK"],
                   CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out instant) &&
               instant.Year is >= ScheduleSeason.MinYear and <= ScheduleSeason.MaxYear;
    }

    internal static IReadOnlyList<ScheduleEntry> Apply(IReadOnlyList<ScheduleEntry> entries,
        IReadOnlyDictionary<long, DateTimeOffset> times, TimeZoneInfo zone, bool keepOrder = false)
    {
        if (times.Count == 0) return entries;
        List<ScheduleEntry>? updated = null;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (!times.TryGetValue(entry.SubjectId, out var instant)) continue;
            var local = TimeZoneInfo.ConvertTime(instant, zone);
            if (entry.BroadcastAt is { } old && old.EqualsExact(local)) continue;
            updated ??= new List<ScheduleEntry>(entries);
            updated[i] = entry with { Weekday = ScheduleTime.CurrentWeekday(local), BroadcastAt = local };
        }
        return updated is null ? entries : keepOrder ? updated : ScheduleCalendarParser.Order(updated);
    }
}
