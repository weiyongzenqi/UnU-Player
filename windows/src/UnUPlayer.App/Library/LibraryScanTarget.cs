using UnUPlayer.App.Data;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using UnUPlayer.App.WebDav;

namespace UnUPlayer.App.Library;

/// <summary>一次扫描持有同一份目录配置。版本在编辑或重新添加时更换，防止迟到的扫描覆盖新库。</summary>
internal sealed class LibraryScanTarget
{
    internal const string DefaultAnchors = "poster.jpg,cover.jpg,folder.jpg,poster.png,poster.webp";

    internal string RootId { get; }
    internal string SourceId { get; }
    internal MediaSourceKind Kind { get; }
    internal string RootPath { get; }
    internal string Name { get; }
    internal string DisplayName { get; }
    internal LibraryScanMode Mode { get; }
    internal IReadOnlyList<string> AnchorFilenames { get; }
    internal RemoteLibraryRoot? Remote { get; }

    internal LibraryScanTarget(string id, string sourceId, MediaSourceKind kind, string sourceName,
        string rootPath, string name, LibraryScanMode mode, string anchors)
    {
        RootId = id;
        SourceId = sourceId;
        Kind = kind;
        RootPath = rootPath;
        Name = name;
        Mode = mode;
        AnchorFilenames = Array.AsReadOnly(anchors.Split(',', StringSplitOptions.RemoveEmptyEntries));
        var label = kind switch { MediaSourceKind.Local => "本地", MediaSourceKind.Smb => "SMB", _ => "WebDAV" };
        var path = kind == MediaSourceKind.WebDav ? Uri.UnescapeDataString(rootPath) : rootPath;
        DisplayName = $"{name} · {label}   {path}";
        if (kind != MediaSourceKind.Local)
            Remote = new RemoteLibraryRoot(sourceId, kind, sourceName, rootPath)
                { RootId = id, Mode = mode, Anchors = anchors };
    }

    internal static IReadOnlyList<LibraryScanTarget> Load() => SourcesStore.ListLibraryTargets();

    internal bool IsCurrent() => SourcesStore.IsLibraryTargetCurrent(this);

    internal bool Contains(LibraryShowRecord show) => Contains(show.LibraryId, show.ShowPath);
    internal bool Contains(LibraryShowSummary show) => Contains(show.LibraryId, show.ShowPath);

    internal bool Contains(string sourceId, string? path)
    {
        if (sourceId != SourceId || string.IsNullOrWhiteSpace(path)) return false;
        if (Kind != MediaSourceKind.Local) return RemoteLibraryPath.Contains(Kind, RootPath, path);
        try
        {
            return Path.IsPathFullyQualified(path) && !path.Any(char.IsControl) &&
                string.Equals(path, LocalPathUtil.Normalize(path), StringComparison.OrdinalIgnoreCase) &&
                LocalPathUtil.IsWithinRoot(RootPath, path);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return false; }
    }

    internal static LibraryScanTarget AddLocal(string path, string name, LibraryScanMode mode,
        IReadOnlyList<string> anchorFilenames)
    {
        var anchors = ValidateSettings(name, mode, anchorFilenames);
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.Any(char.IsControl))
            throw new ArgumentException("请选择有效的本地目录");
        return SourcesStore.AddLocalLibraryTarget(LocalPathUtil.Normalize(path), name.Trim(), mode, anchors);
    }

    internal static LibraryScanTarget Add(MediaSourceRecord source, string rootPath, string name,
        LibraryScanMode mode, IReadOnlyList<string> anchorFilenames)
    {
        if (source.Kind == MediaSourceKind.Local)
        {
            if (!Path.IsPathFullyQualified(rootPath) ||
                !string.Equals(LocalPathUtil.Normalize(rootPath), source.Address, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("本地目录与影视源不一致");
            rootPath = source.Address;
        }
        else
        {
            if (source.Kind == MediaSourceKind.WebDav)
            {
                if (string.IsNullOrWhiteSpace(rootPath) || rootPath.Length > 4096 || rootPath.Contains('?') || rootPath.Contains('#') ||
                    rootPath.Contains("%2f", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("WebDAV 路径无效");
                try { rootPath = WebDavUrlPolicy.NormalizeWebDavPath(rootPath); }
                catch (WebDavException) { throw new ArgumentException("WebDAV 路径无效"); }
            }
            rootPath = RemoteLibraryPath.NormalizeRoot(source.Kind, rootPath);
        }
        return SourcesStore.SaveLibraryTarget(source, rootPath, name.Trim(), mode,
            ValidateSettings(name, mode, anchorFilenames), null);
    }

    internal LibraryScanTarget Edit(string name, LibraryScanMode mode, IReadOnlyList<string> anchorFilenames)
    {
        var source = SourcesStore.GetSource(SourceId) ?? throw new InvalidOperationException("影视源已移除");
        return SourcesStore.SaveLibraryTarget(source, RootPath, name.Trim(), mode,
            ValidateSettings(name, mode, anchorFilenames), this);
    }

    internal bool Remove() => SourcesStore.RemoveLibraryTarget(this);

    private static string ValidateSettings(string name, LibraryScanMode mode, IReadOnlyList<string> anchors)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 200 || name.Any(char.IsControl))
            throw new ArgumentException("库名称应为 1 至 200 个字符");
        if (!Enum.IsDefined(mode)) throw new ArgumentException("扫描模式无效");
        if (anchors.Count > 32) throw new ArgumentException("最多可设置 32 个封面文件名");
        var names = anchors.Select(item => item.Trim()).Where(item => item.Length != 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var invalid = Path.GetInvalidFileNameChars();
        foreach (var item in names)
        {
            if (item.Length > 255 || item.IndexOfAny(invalid) >= 0 || item.Contains(',') ||
                Path.GetExtension(item).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png" or ".webp") ||
                string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(item)))
                throw new ArgumentException("请使用 JPG、JPEG、PNG 或 WebP 封面文件名，不能包含路径");
        }
        return string.Join(',', names);
    }

    internal async Task<LocalLibraryScanOutcome> ScanAsync(CancellationToken token, bool incremental = false,
        Action<LibraryScanProgress>? progress = null)
    {
        try
        {
            if (Remote is null)
                return await Task.Run(() => LocalLibraryService.ScanLocalFolderAsync(this, token, incremental, progress), token)
                    .ConfigureAwait(false);

            return await LocalLibraryService.ScanRemoteFolderAsync(Remote, token, incremental, progress).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            AppLog.Warn($"扫描单个番剧目录失败（{ex.GetType().Name}）");
            return new(false, 0, 0, 0, 0, [Remote is null
                ? "本地目录读取失败或配置已变更，已保留原有索引" : "远程目录读取失败，请检查连接和目录权限"], 0);
        }
    }
}
