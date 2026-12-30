using System.Globalization;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;

namespace UnUPlayer.App.Services;

internal readonly record struct RecentHistoryRow(PlaybackHistoryEntry Latest, int RecordCount);

/// <summary>只切分当前内存快照，不改变记录的保留上限、顺序或续播判定。</summary>
internal readonly record struct RecentHistoryPage(int Index, int PageCount, int Offset, int Count)
{
    private const int PageSize = 20;

    /// <summary>整份快照先按标题筛选，再合并、分页。播放和移除都指向匹配项中最新的文件。</summary>
    internal static IReadOnlyList<RecentHistoryRow> Rows(IReadOnlyList<PlaybackHistoryEntry> entries, bool byShow,
        string query = "", Func<PlaybackHistoryEntry, string?>? libraryTitle = null)
    {
        var keyword = query.Trim();
        var matches = keyword.Length == 0 ? entries :
            entries.Where(entry => entry.Title.Trim().Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                (byShow && libraryTitle?.Invoke(entry)?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true));
        if (!byShow) return matches.Select(entry => new RecentHistoryRow(entry, 1)).ToList();
        var rows = new List<RecentHistoryRow>(entries.Count);
        var groups = new Dictionary<(string Source, string Connection, string Key), int>();
        foreach (var entry in matches.OrderByDescending(entry => entry.UpdatedAtMs))
        {
            if (RecentShowIdentity.GroupKey(entry, entry.ShowOverrideKey) is { } group && !groups.TryAdd(group, rows.Count))
            {
                var index = groups[group];
                var row = rows[index];
                rows[index] = row with { RecordCount = row.RecordCount + 1 };
            }
            else rows.Add(new RecentHistoryRow(entry, 1));
        }
        return rows;
    }

    public static RecentHistoryPage For(int total, int index)
    {
        if (total <= 0) return default;
        var pages = 1 + (total - 1) / PageSize;
        index = Math.Clamp(index, 0, pages - 1);
        var offset = index * PageSize;
        return new(index, pages, offset, Math.Min(total - offset, PageSize));
    }

    public static double? ProgressPercent(double position, double duration) =>
        double.IsFinite(position) && double.IsFinite(duration) && duration > 0
            ? Math.Clamp(position / duration, 0, 1) * 100
            : null;

    public static string LastPlayed(long milliseconds) =>
        milliseconds <= 0 || milliseconds > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            ? string.Empty
            : DateTimeOffset.FromUnixTimeMilliseconds(milliseconds).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}

internal static class RecentShowIdentity
{
    internal static (string Source, string Connection, string Key)? GroupKey(PlaybackHistoryEntry entry, string? key)
    {
        // 达到长度上限的锚点可能已截断。标题、文件名、集号或同名单集不能作为整剧标识。
        if (string.IsNullOrWhiteSpace(key) || key.Length >= ShowOverrideIdentity.MaxKeyLength ||
            key.Any(char.IsControl)) return null;
        var local = string.IsNullOrEmpty(entry.SourceKind);
        string source, connection, path;
        if (local)
        {
            if (!Path.IsPathFullyQualified(entry.Path) || !string.IsNullOrEmpty(entry.ConnectionId)) return null;
            source = "local";
            connection = Path.GetPathRoot(entry.Path) ?? "";
            path = entry.Path;
        }
        else
        {
            if (entry.IsWebDav && MediaKeys.TryParseWebDav(entry.Path, out connection, out path))
                source = PlaybackHistoryStore.WebDavSourceKind;
            else if (entry.IsSmb && MediaKeys.TryParseSmb(entry.Path, out connection, out path))
                source = PlaybackHistoryStore.SmbSourceKind;
            else return null;
            if (connection != entry.ConnectionId || path != entry.EntryPath) return null;
        }
        if (key.StartsWith("tmdb:", StringComparison.Ordinal) &&
            long.TryParse(key.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
            id > 0 && key == ShowOverrideIdentity.Tmdb(id))
            return (source, connection, key);
        if (!key.StartsWith("show:", StringComparison.Ordinal)) return null;
        var separator = key.IndexOf(':', 5);
        if (separator <= 5 || string.IsNullOrWhiteSpace(key[5..separator])) return null;
        var folder = key[(separator + 1)..];
        if (local)
        {
            if (!Path.IsPathFullyQualified(folder) || !path.Replace('/', '\\').StartsWith(
                    folder.Replace('/', '\\').TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return null;
        }
        else if (key[5..separator] != connection ||
            !RemoteLibraryPath.Contains(entry.IsWebDav ? MediaSourceKind.WebDav : MediaSourceKind.Smb, folder, path))
            return null;
        return (source, connection, key);
    }

}
