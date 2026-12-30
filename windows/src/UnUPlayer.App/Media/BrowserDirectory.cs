using System.Globalization;
using UnUPlayer.App.Services;
using UnUPlayer.App.Smb;
using UnUPlayer.App.WebDav;

namespace UnUPlayer.App.Media;

/// <summary>目录原始顺序与排序结果分开保存，筛选时复用已有顺序，不复制媒体对象。</summary>
internal sealed class BrowserDirectory
{
    private static readonly CompareInfo Chinese = CultureInfo.GetCultureInfo("zh-CN").CompareInfo;
    private static readonly IComparer<string> NameComparer = Comparer<string>.Create(CompareNames);
    private readonly IReadOnlyList<MediaEntry> _original;
    public int Count => _original.Count;
    public string Sort { get; private init; } = "default";
    public string Filter { get; private init; } = "";
    private IReadOnlyList<MediaEntry> Sorted { get; init; }
    public IReadOnlyList<MediaEntry> Visible { get; private init; }

    // 不将服务端响应、包含用户路径的地址或内层异常文本传到界面。
    internal static string WebDavFailure(Exception error) => error switch
    {
        WebDavException { StatusCode: 401 } => "WebDAV 认证失败，请检查用户名和密码",
        WebDavException { StatusCode: 403 } => "没有访问此目录的权限",
        WebDavException { StatusCode: 404 } => "目录不存在或已移动",
        WebDavException { IsSecurityViolation: true } => "服务器返回的路径不安全，已停止访问",
        WebDavException { StatusCode: >= 500 and <= 599 } => "WebDAV 服务暂时不可用，请稍后重试",
        OperationCanceledException or TimeoutException or WebDavException { InnerException: OperationCanceledException }
            => "WebDAV 请求超时，请检查网络后重试",
        _ => "无法读取 WebDAV 目录，请检查服务器地址和网络连接",
    };

    public BrowserDirectory(IReadOnlyList<MediaEntry> original)
    {
        _original = Sorted = Visible = original;
    }

    public BrowserDirectory Project(string sort, string filter, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        filter = filter.Trim();
        var sorted = Sort == sort ? Sorted : SortEntries(sort, token);
        var visible = sorted;
        if (filter.Length != 0)
        {
            var matches = new List<MediaEntry>();
            foreach (var entry in sorted)
            {
                token.ThrowIfCancellationRequested();
                if (entry.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)) matches.Add(entry);
            }
            visible = matches;
        }
        return new BrowserDirectory(_original) { Sort = sort, Sorted = sorted, Filter = filter, Visible = visible };
    }

    private IReadOnlyList<MediaEntry> SortEntries(string sort, CancellationToken token)
    {
        if (_original.Count < 2 || sort == "default") return _original;
        string Name(MediaEntry entry)
        {
            token.ThrowIfCancellationRequested();
            return entry.Name;
        }
        var ordered = sort switch
        {
            "name_asc" => _original.OrderBy(Name, NameComparer),
            "name_desc" => _original.OrderByDescending(Name, NameComparer),
            "modified_desc" => _original.OrderByDescending(e => e.LastModified).ThenBy(Name, NameComparer),
            "modified_asc" => _original.OrderBy(e => e.LastModified).ThenBy(Name, NameComparer),
            "size_desc" => _original.OrderByDescending(e => e.Size).ThenBy(Name, NameComparer),
            "size_asc" => _original.OrderBy(e => e.Size).ThenBy(Name, NameComparer),
            _ => null,
        };
        return ordered?.ToArray() ?? _original;
    }

    // 数字段比较有效位数和数字本身，避免长编号溢出。相同数值先排短的，如 2、02、10。
    private static int CompareNames(string left, string right)
    {
        var a = left.AsSpan();
        var b = right.AsSpan();
        while (!a.IsEmpty && !b.IsEmpty)
        {
            var numeric = char.IsAsciiDigit(a[0]);
            if (numeric != char.IsAsciiDigit(b[0])) return numeric ? -1 : 1;
            var i = 1;
            var j = 1;
            while (i < a.Length && char.IsAsciiDigit(a[i]) == numeric) i++;
            while (j < b.Length && char.IsAsciiDigit(b[j]) == numeric) j++;
            int result;
            if (numeric)
            {
                var x = a[..i].TrimStart('0');
                var y = b[..j].TrimStart('0');
                result = x.Length.CompareTo(y.Length);
                if (result == 0) result = x.SequenceCompareTo(y);
                if (result == 0) result = i.CompareTo(j);
            }
            else result = Chinese.Compare(a[..i], b[..j], CompareOptions.IgnoreCase);
            if (result != 0) return result;
            a = a[i..];
            b = b[j..];
        }
        return a.Length.CompareTo(b.Length);
    }
}

public sealed record BrowserCrumb(string Label, string Path)
{
    public static IReadOnlyList<BrowserCrumb> Build(MediaSourceKind kind, string root, string current)
    {
        if (kind == MediaSourceKind.Local)
        {
            current = LocalPathUtil.Normalize(current);
            root = LocalPathUtil.Normalize(root);
            if (!LocalPathUtil.IsWithinRoot(root, current)) return [];
        }
        else
        {
            if (root != "/" || !current.StartsWith('/') || current.StartsWith("//", StringComparison.Ordinal)) return [];
            if (kind == MediaSourceKind.Smb)
            {
                if (!SmbPathPolicy.TryNormalizeMountPath(current, out current)) return [];
            }
            else if (kind == MediaSourceKind.WebDav)
            {
                // 只显示规范化挂载路径，不接受服务器地址、查询串或上级路径段。
                try
                {
                    if (WebDavUrlPolicy.NormalizeWebDavPath(current) != current) return [];
                }
                catch (WebDavException) { return []; }
            }
            else return [];
        }
        var result = new List<BrowserCrumb> { new("根目录", root) };
        var start = root.Length;
        var separator = kind == MediaSourceKind.Local ? System.IO.Path.DirectorySeparatorChar : '/';
        if (start < current.Length && current[start] == separator) start++;
        while (start < current.Length)
        {
            var end = current.IndexOf(separator, start);
            if (end < 0) end = current.Length;
            if (end == start) return [];
            var label = current[start..end];
            var pathEnd = end;
            if (kind == MediaSourceKind.WebDav)
            {
                label = Uri.UnescapeDataString(label);
                if (end < current.Length) pathEnd++;
            }
            result.Add(new(label, current[..pathEnd]));
            start = end + 1;
        }
        return result;
    }
}

/// <summary>播放记录已在内存中，按来源筛出本次浏览能使用的路径。不解析播放地址、不探测远端。</summary>
internal sealed class BrowserProgress
{
    private readonly Dictionary<string, string> _labels;

    private readonly MediaSourceKind _kind;
    private readonly string _connection;
    private readonly EpisodeProgressIndex? _archive;

    public BrowserProgress(MediaSourceKind kind, string connectionId, IReadOnlyList<PlaybackHistoryEntry> history,
        EpisodeProgressIndex? archive = null)
    {
        _kind = kind;
        _connection = connectionId;
        _archive = archive is { Files.Count: > 0 } ? archive : null;
        _labels = new(kind == MediaSourceKind.Local ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var item in history)
        {
            var path = item.Path;
            if (kind == MediaSourceKind.WebDav)
            {
                if (!MediaKeys.TryParseWebDav(item.Path, out var id, out path) || id != connectionId) continue;
            }
            else if (kind == MediaSourceKind.Smb)
            {
                if (!MediaKeys.TryParseSmb(item.Path, out var id, out path) || id != connectionId) continue;
            }
            else if (kind != MediaSourceKind.Local || item.IsWebDav || item.IsSmb || item.IsMediaServer) continue;
            _labels.TryAdd(path, Format(item));
        }
    }

    private static string Format(PlaybackHistoryEntry? item)
    {
        if (item is null || !double.IsFinite(item.Position) || item.Position <= 5) return "";
        var position = PlaybackHistoryStore.ComputeResumeSeconds(item);
        return position == 0 ? "已看完"
            : item.Duration > 0 && double.IsFinite(item.Duration)
                ? $"已看 {Math.Floor(position / item.Duration * 100):0}%"
                : $"看到 {Player.PlaybackTimelineState.FormatTime((long)position)}";
    }

    // 只在可见行按需查归档，不按整个目录生成摘要，也不把远程地址当成本地路径。
    public string Label(MediaEntry entry)
    {
        if (entry.IsDirectory) return "";
        if (_labels.TryGetValue(entry.Path, out var label)) return label;
        if (_archive is not { } archive) return "";
        var archived = _kind switch
        {
            MediaSourceKind.Local when System.IO.Path.IsPathFullyQualified(entry.Path) => archive.Find(entry.Path),
            MediaSourceKind.WebDav => archive.FindRemote(MediaKeys.WebDav(_connection, entry.Path),
                PlaybackHistoryStore.WebDavSourceKind, _connection),
            MediaSourceKind.Smb => archive.FindRemote(MediaKeys.Smb(_connection, entry.Path),
                PlaybackHistoryStore.SmbSourceKind, _connection),
            _ => null,
        };
        return Format(archived);
    }
}
