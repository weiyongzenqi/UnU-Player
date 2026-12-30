using System.IO.Enumeration;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.WebDav;

internal enum DavNavigation { Exact, Open, Search }

/// <summary>只在成功发布新目录后记录手动导航。自动进入的中间目录不入栈。</summary>
internal sealed class WebDavBrowserHistory
{
    private readonly List<string> _previous = [];
    public string? Previous => _previous.Count > 0 ? _previous[^1] : null;

    public void Clear() => _previous.Clear();

    public void Commit(string? previous, string current, DavNavigation navigation)
    {
        previous ??= "/";
        if (previous == current) return;
        var existing = _previous.LastIndexOf(current);
        if (existing >= 0)
        {
            _previous.RemoveRange(existing, _previous.Count - existing);
            return;
        }
        if (navigation == DavNavigation.Exact)
        {
            // 面包屑或上级目录可停在自动经过的中间层，保留仍然适用的祖先。
            while (Previous is { } path && !current.StartsWith(path, StringComparison.Ordinal))
                _previous.RemoveAt(_previous.Count - 1);
            return;
        }
        if (_previous.Count >= 64) _previous.RemoveAt(0);
        _previous.Add(previous);
    }
}

internal static class WebDavSeasonNavigation
{
    internal sealed record Listing(string Path, IReadOnlyList<MediaEntry> Entries, string? Warning = null);

    internal static string? AutoPattern(NetworkSettings settings, DavNavigation navigation, string? locateFile) =>
        navigation == DavNavigation.Open && locateFile is null && settings.WebDavAutoEnterSeasonFolder &&
        !string.IsNullOrEmpty(settings.WebDavSeasonFolderPattern) ? settings.WebDavSeasonFolderPattern : null;

    internal static async Task<Listing> ResolveAsync(
        string path, IReadOnlyList<MediaEntry> entries, string pattern,
        Func<string, CancellationToken, Task<IReadOnlyList<MediaEntry>>> list, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(pattern) || pattern.Length > 128 ||
            !RemoteLibraryPath.Contains(MediaSourceKind.WebDav, "/", path)) return new(path, entries);

        // 只认 * 和 ? 两种通配符。FileSystemName 还支持反斜杠转义，须先按字面量处理。
        var expression = pattern.Replace("\\", "\\\\", StringComparison.Ordinal);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            for (int hops = 0; hops < 10 && path.Count(ch => ch == '/') <= 15; hops++)
            {
                var matches = new List<MediaEntry>();
                foreach (var entry in entries)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    if (!entry.IsDirectory || !FileSystemName.MatchesSimpleExpression(expression, entry.Name, ignoreCase: true) ||
                        !entry.Path.EndsWith('/') || WebDavUrlPolicy.GetParentWebDavPath(entry.Path) != path ||
                        !RemoteLibraryPath.Contains(MediaSourceKind.WebDav, path, entry.Path)) continue;
                    matches.Add(entry);
                }
                if (matches.Count == 0) break;
                // 自然排序沿用目录列表的数字、前导零及中文比较规则，与用户当前的列表排序无关。
                var next = new BrowserDirectory(matches).Project("name_asc", "", timeout.Token).Visible[0].Path;
                var children = await list(next, timeout.Token).ConfigureAwait(false);
                timeout.Token.ThrowIfCancellationRequested();
                path = next;
                entries = children;
            }
        }
        catch (Exception error) when (error is WebDavException or HttpRequestException or IOException or
                                       TimeoutException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            return new(path, entries, $"已停在可访问的目录 · {BrowserDirectory.WebDavFailure(error)}");
        }
        ct.ThrowIfCancellationRequested();
        return new(path, entries);
    }
}
