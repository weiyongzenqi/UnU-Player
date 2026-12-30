using System.Security.Cryptography;
using System.Text;
using UnUPlayer.App.Media;

namespace UnUPlayer.App.Library;

internal sealed record LibraryScanProgress(int Directories, int Shows, int Episodes, LibraryShowSummary? Preview)
{
    // 仅扫描缓冲区借用扫描器已有的只读结果，不在卡片保留完整剧集副本。
    internal int CachedPosters { get; init; }
    internal ScannedShow? Detail { get; init; }
}

/// <summary>将扫描线程和海报线程的回调串行化。远程海报只在缓存发布后更新，计数保持不变。</summary>
internal sealed class LibraryScanReporter(LibraryScanRequest request, Action<LibraryScanProgress> progress)
{
    private readonly object _gate = new();
    private int _directories;
    private int _shows;
    private int _episodes;
    private readonly HashSet<string> _cachedPosters = new(StringComparer.Ordinal);

    internal void DirectoryScanned(int count)
    {
        lock (_gate)
        {
            _directories = count;
            Report(null);
        }
    }

    internal void ShowScanned(ScannedShow show)
    {
        if (!show.Complete) return;
        var episodes = show.Seasons.Sum(season => season.Episodes.Count);
        if (episodes == 0) return;
        // 已入库的卡片仍可播放。只更新识别计数，避免增量预览把旧剧集从详情里挤掉。
        var preview = show.AppendTo is null ?
            Preview(show, episodes, request.SourceKind == MediaSourceKind.Local ? show.PosterPath : null) : null;
        lock (_gate)
        {
            _shows++;
            _episodes += episodes;
            Report(preview, preview is null ? null : show);
        }
    }

    internal void PosterCached(ScannedShow show, string cachedPath)
    {
        if (!show.Complete || show.AppendTo is not null) return;
        var preview = Preview(show, show.Seasons.Sum(season => season.Episodes.Count), cachedPath);
        lock (_gate)
        {
            _cachedPosters.Add(preview.Id);
            Report(preview, show);
        }
    }

    private LibraryShowSummary Preview(ScannedShow show, int episodes, string? poster)
    {
        var kind = request.SourceKind.ToString().ToLowerInvariant();
        var path = show.ShowPath.Trim();
        var key = Encoding.UTF8.GetBytes($"{kind}\n{request.LibraryId}\n{path}");
        var id = "scan:" + Convert.ToHexString(SHA256.HashData(key));
        var title = PreviewText(show.Title, 512) ?? PreviewText(show.FolderName, 512) ?? "未命名番剧";
        var genres = show.Genres.Take(64).Select(value => PreviewText(value, 128)).OfType<string>().ToArray();
        return new LibraryShowSummary(id, request.LibraryId, kind, title, PreviewText(show.OriginalTitle, 512),
            show.Year, show.TmdbId, poster, genres, show.Seasons.Count, episodes, show.ScannedAtMs, null, 0, false)
        {
            IsScanPreview = true,
            SourceNfoTmdbId = show.NfoIdentity?.TmdbId,
            SingleSeason = show.Seasons.Count == 1 ? show.Seasons[0].SeasonNumber : null,
            ReleaseMonth = LibraryWallQuery.Month(show),
            ShowPath = path,
            LocalRoot = request.SourceKind == MediaSourceKind.Local ? request.RootPath : null,
        };
    }

    // 预览先于数据库写入，限制展示字段的长度，防止异常 NFO 撑大墙上的临时记录。
    private static string? PreviewText(string? text, int limit)
    {
        if (string.IsNullOrEmpty(text)) return null;
        if (text.Length > limit) text = text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)];
        if (text.Any(char.IsControl)) text = new string(text.Where(c => !char.IsControl(c)).ToArray());
        text = text.Trim();
        return text.Length == 0 ? null : text;
    }

    private void Report(LibraryShowSummary? preview, ScannedShow? detail = null)
    {
        try
        {
            progress(new LibraryScanProgress(_directories, _shows, _episodes, preview)
                { Detail = detail, CachedPosters = _cachedPosters.Count });
        }
        catch (Exception) { /* 界面可能已关闭。进度回调不能中断扫描或改变发布策略。 */ }
    }
}
