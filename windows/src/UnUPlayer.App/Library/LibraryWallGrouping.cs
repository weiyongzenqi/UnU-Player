namespace UnUPlayer.App.Library;

internal enum LibraryShelf { All, Favorites, Hidden }

internal static class LibraryWallGrouping
{
    // Windows 的 library_id 是连接 ID，一个 WebDAV 连接下可以登记多个根。分组不可跨根。
    private readonly record struct Key(string Source, string Root, long Tmdb, int Season);

    internal static LibraryScanTarget? Owner(IReadOnlyList<LibraryScanTarget> targets, string library, string? path)
    {
        LibraryScanTarget? result = null;
        foreach (var target in targets)
        {
            if (!target.Contains(library, path)) continue;
            if (result is not null) return null;
            result = target;
        }
        return result;
    }

    internal static IEnumerable<(LibraryShowSummary Summary, LibraryShowSummary[]? Parts)> Group(
        IReadOnlyList<LibraryShowSummary> shows, IReadOnlyList<LibraryScanTarget> targets, CancellationToken token)
    {
        var groups = new Dictionary<Key, List<LibraryShowSummary>>();
        foreach (var show in shows)
        {
            token.ThrowIfCancellationRequested();
            // 隐藏页逐个列出物理目录，以便分别查看和恢复。
            if (!show.IsHidden && !show.IsScanPreview && show.SeasonCount == 1 && show.SingleSeason is >= 0 &&
                show.TmdbId is > 0 && Owner(targets, show.LibraryId, show.ShowPath) is { } target)
            {
                var key = new Key(show.LibraryId, target.RootId, show.TmdbId.Value, show.SingleSeason.Value);
                if (!groups.TryGetValue(key, out var group)) groups[key] = group = [];
                group.Add(show);
            }
            else yield return (show, null);
        }
        foreach (var group in groups.Values)
        {
            token.ThrowIfCancellationRequested();
            if (group.Count == 1)
            {
                yield return (group[0], null);
                continue;
            }
            var parts = group.OrderBy(s => s.ReleaseMonth == 0 ? int.MaxValue : s.ReleaseMonth)
                .ThenBy(s => s.ShowPath, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Id, StringComparer.Ordinal).ToArray();
            yield return (parts[0] with
            {
                IsFavorite = parts.Any(p => p.IsFavorite),
                ScannedAtMs = parts.Max(p => p.ScannedAtMs),
            }, parts);
        }
    }
}
