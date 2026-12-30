using System.Diagnostics;
using System.Text.RegularExpressions;
using UnUPlayer.App.Media;
using UnUPlayer.App.Smb;
using UnUPlayer.App.WebDav;

namespace UnUPlayer.App.Library;

public enum LibraryScanMode
{
    Nfo,
    Anchor,
    Automatic,
}

public sealed record LibraryScanRequest(
    string LibraryId,
    MediaSourceKind SourceKind,
    string? ConnectionId,
    string RootPath,
    LibraryScanMode Mode = LibraryScanMode.Nfo,
    IReadOnlyList<string>? AnchorFilenames = null,
    int MaxDepth = 16,
    int MaxDirectories = 20000,
    TimeSpan? Timeout = null,
    IReadOnlySet<string>? KnownShowPaths = null)
{
    internal LibraryIncrement? Increment { get; init; }
    internal RemoteScanPolicy? RemotePolicy { get; init; }
    internal Func<ScannedShow, CancellationToken, ValueTask>? PreviewPosterAsync { get; init; }
}

public sealed record ScannedEpisode(
    int SeasonNumber,
    int EpisodeNumber,
    string VideoPath,
    string VideoName,
    string? MediaKey,
    string? ThumbPath,
    long FileSize,
    string? Title,
    string? Plot,
    double? Rating,
    int? Year,
    string? Aired,
    int? Runtime);

public sealed record ScannedSeason(
    int SeasonNumber,
    string? Title,
    int? Year,
    string? ReleaseDate,
    string SeasonPath,
    string? SeasonPosterPath,
    BangumiIni? Bangumi,
    IReadOnlyList<ScannedEpisode> Episodes);

public sealed record ScannedShow(
    string ShowPath,
    string FolderName,
    string Title,
    string? OriginalTitle,
    int? Year,
    string? Plot,
    double? Rating,
    string? ReleaseDate,
    long? TmdbId,
    string? PosterPath,
    string? FanartPath,
    string? ClearlogoPath,
    IReadOnlyList<string> Genres,
    IReadOnlyList<string> Studios,
    IReadOnlyList<ScannedSeason> Seasons,
    bool Complete,
    long ScannedAtMs)
{
    // 自动模式会在同一目录树混合两种来源。未知来源不允许扫描后联网。
    internal LibraryScanMode? MetadataMode { get; init; }
    internal SourceNfoIdentity? NfoIdentity { get; init; }
    internal LibraryIncrement.KnownShow? AppendTo { get; init; }
}

public sealed record LibraryScanError(string Message);

public sealed record LibraryScanResult(
    IReadOnlyList<ScannedShow> Shows,
    IReadOnlyList<LibraryScanError> Errors,
    int ScannedDirectories,
    int FoundEpisodes,
    bool Stopped,
    long ElapsedMs)
{
    // 只有明确的单节目元数据错误允许在远程库中追加其他完整新节目。
    internal bool OnlyMetadataErrors { get; init; }
    internal bool DepthExceeded { get; init; }
}

/// <summary>
/// 刮削库扫描器（面向统一 MediaSource，处理本地/WebDAV/SMB）：递归列目录并由调用方放到后台线程执行。
/// NFO 模式以 tvshow.nfo 为番剧锚点解析 tvshow/season/episode NFO、bangumi.ini 与海报文件；
/// ANCHOR 模式以锚点封面/直接视频/显式季目录识别番剧，不读 NFO。所有读取失败跳过并记录，取消继续向上传播。
/// </summary>
public sealed class LocalLibraryScanner
{
    private const int MaxErrors = 100;
    private const int MaxErrorMessageLength = 240;
    private const string FanartFileName = "fanart.jpg";
    private const string IdentityConflict = "节目身份或目录归属已变更或无法确认，请全量扫描";
    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.CultureInvariant);

    private readonly MediaSource _source;
    private readonly LibraryScanRequest _request;
    private readonly LibraryScanReporter? _reporter;
    private readonly List<ScannedShow> _shows = [];
    private readonly List<LibraryScanError> _errors = [];
    private readonly HashSet<string> _visited = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<IReadOnlyList<MediaEntry>>> _lookahead = new(StringComparer.Ordinal);
    private readonly List<string> _anchorNames = [];
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private int _scannedDirectories;
    private int _foundEpisodes;
    private bool _stopped;
    private bool _depthExceeded;
    private bool _directoryLimitReported;
    private bool _hasBlockingError;
    private int _listedDirectories;
    private int _listedEntries;
    private bool Remote => _request.SourceKind is MediaSourceKind.WebDav or MediaSourceKind.Smb;

    private LocalLibraryScanner(MediaSource source, LibraryScanRequest request, LibraryScanReporter? reporter)
    {
        _source = source;
        _request = request;
        _reporter = reporter;
        if (request.AnchorFilenames is not null)
        {
            foreach (var name in request.AnchorFilenames)
            {
                var trimmed = name?.Trim();
                if (!string.IsNullOrEmpty(trimmed)) _anchorNames.Add(trimmed);
            }
        }
    }

    public static Task<LibraryScanResult> ScanAsync(
        MediaSource source,
        LibraryScanRequest request,
        CancellationToken ct = default) => ScanAsync(source, request, ct, null);

    internal static async Task<LibraryScanResult> ScanAsync(MediaSource source, LibraryScanRequest request,
        CancellationToken ct, LibraryScanReporter? reporter)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.RootPath))
        {
            throw new ArgumentException("扫描根路径不能为空", nameof(request));
        }
        ct.ThrowIfCancellationRequested();
        var scanner = new LocalLibraryScanner(source, request, reporter);
        return await scanner.ScanCoreAsync(ct).ConfigureAwait(false);
    }

    private async Task<LibraryScanResult> ScanCoreAsync(CancellationToken ct)
    {
        var rootPath = Remote ? RemoteLibraryPath.NormalizeRoot(_request.SourceKind, _request.RootPath)
            : NormalizeScanRootPath(_request.RootPath);
        var initialInherited = SeasonDirectoryParser.Parse(PathLeafName(rootPath))?.InheritedSeasonNumber;
        var pending = new Stack<ScanTask>();
        pending.Push(new ScanTask(rootPath, 0, initialInherited, null));
        // 仅 WebDAV 预取相邻目录。给当前节目留一个请求槽，限制等待消费的目录响应数量。
        var window = _request.SourceKind == MediaSourceKind.WebDav && _source.Kind == MediaSourceKind.WebDav &&
            _request.RemotePolicy is { Concurrency: > 1 } policy ? Math.Min(2, policy.Concurrency - 1) : 0;
        using var lookaheadCts = window > 0 ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
        try
        {
            while (pending.Count > 0 && !_stopped)
            {
                ct.ThrowIfCancellationRequested();
                if (TimedOut())
                {
                    _stopped = true;
                    break;
                }
                var task = pending.Pop();
                if (IsKnownShow(task.Path)) continue;
                if (task.Depth > Math.Max(0, _request.MaxDepth))
                {
                    if (Remote) { _depthExceeded = _stopped = true; break; }
                    continue;
                }
                if (!_visited.Add(task.Path))
                {
                    continue;
                }
                var maxDirectories = Math.Max(1, _request.MaxDirectories);
                if (_visited.Count > maxDirectories)
                {
                    if (!_directoryLimitReported)
                    {
                        _directoryLimitReported = true;
                        AddError(ScanIssue.Limit, $"扫描目录数量达到 {maxDirectories} 上限，已停止接纳新目录");
                    }
                    _stopped = true;
                    break;
                }
                IReadOnlyList<MediaEntry> entries;
                if (task.PrefetchedEntries is not null)
                {
                    entries = task.PrefetchedEntries;
                }
                else
                {
                    try
                    {
                        var current = ListEntriesAsync(task.Path, ct);
                        if (lookaheadCts is not null && !_stopped && !current.IsCanceled)
                            PrefetchSiblings(pending, task.Depth, window, lookaheadCts.Token);
                        entries = await current.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        AddError(ScanIssue.Directory, $"读取目录 {task.Path} 失败", ex);
                        continue;
                    }
                }
                _scannedDirectories++;
                _reporter?.DirectoryScanned(_scannedDirectories);
                if (entries.Count == 0) continue;
                if (_request.Mode == LibraryScanMode.Anchor || (_request.Mode == LibraryScanMode.Automatic &&
                    (task.DirectVideosConsumed || FindFile(entries, "tvshow.nfo") is null)))
                {
                    await ProcessAnchorDirectoryAsync(task, entries, pending, ct).ConfigureAwait(false);
                }
                else
                {
                    var tvshowEntry = entries.FirstOrDefault(entry =>
                        !entry.IsDirectory && entry.Name.Equals("tvshow.nfo", StringComparison.OrdinalIgnoreCase));
                    if (tvshowEntry is not null)
                    {
                        if (_request.Increment is { } index && index.HasOtherOwner(task.Path, index.Find(task.Path)))
                        {
                            AddMetadataError(ScanIssue.IncrementIdentity, IdentityConflict);
                            continue;
                        }
                        var show = await ProcessNfoShowAsync(task, entries, tvshowEntry, pending, ct).ConfigureAwait(false);
                        if (show is not null) await AddShowAsync(show, ct).ConfigureAwait(false);
                        continue;
                    }
                    PushChildDirectories(entries, pending, task.Depth + 1, task.InheritedSeasonNumber, null);
                }
            }
        }
        finally
        {
            if (_lookahead.Count > 0 && lookaheadCts is not null)
            {
                // 达到上限、取消或提前退出时，等请求释放共享槽后再交还媒体源。
                lookaheadCts.Cancel();
                Task drain = Task.WhenAll(_lookahead.Values);
                await drain.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                _lookahead.Clear();
            }
            _stopwatch.Stop();
        }
        return new LibraryScanResult(
            _shows.ToList(),
            _errors.ToList(),
            _scannedDirectories,
            _foundEpisodes,
            _stopped,
            _stopwatch.ElapsedMilliseconds)
        {
            OnlyMetadataErrors = !_hasBlockingError && _errors.Count != 0,
            DepthExceeded = _depthExceeded,
        };
    }

    private async ValueTask AddShowAsync(ScannedShow show, CancellationToken ct)
    {
        var index = _request.Increment;
        var prior = index?.Find(show.ShowPath);
        if (index is not null && (index.HasOtherOwner(show.ShowPath, prior) ||
            show.Seasons.Any(season => index.HasOtherOwner(season.SeasonPath, prior))))
        {
            AddMetadataError(ScanIssue.IncrementIdentity, IdentityConflict);
            return;
        }
        if (prior is not null)
        {
            if (!show.Complete) return;
            var seasons = show.Seasons.Where(season => season.Episodes.Count > 0).ToArray();
            if (seasons.Length == 0) return;
            if (!prior.SameSource(show.MetadataMode, show.NfoIdentity))
            {
                AddMetadataError(ScanIssue.IncrementIdentity, IdentityConflict);
                return;
            }
            if (seasons.Any(season => !prior.Accepts(season)))
            {
                AddMetadataError(ScanIssue.SeasonConflict, "季号或目录已变化，请全量扫描");
                return;
            }
            // 保留库内已确认的海报、手动匹配和节目身份。已有卡片保持可播放，不用仅含新集的预览覆盖。
            show = show with
            {
                AppendTo = prior, ShowPath = prior.Path, Seasons = seasons,
                PosterPath = null, FanartPath = null, ClearlogoPath = null,
            };
        }
        _foundEpisodes += show.Seasons.Sum(season => season.Episodes.Count);
        _shows.Add(show);
        _reporter?.ShowScanned(show);
        if (show is { Complete: true, AppendTo: null, PosterPath: not null } &&
            _request.PreviewPosterAsync is { } preview && show.Seasons.Any(season => season.Episodes.Count > 0))
        {
            ct.ThrowIfCancellationRequested();
            await preview(show, ct).ConfigureAwait(false);
        }
    }

    private bool IsKnownShow(string path) =>
        _request.KnownShowPaths?.Contains(Remote ? path.TrimEnd('/') : path) == true;

    // 在识别季目录前剪枝，避免预读已入库的“某番 第2季”目录。远程条目仍须先通过挂载边界检查。
    private IReadOnlyList<MediaEntry> ExcludeKnownShows(IReadOnlyList<MediaEntry> entries) =>
        _request.KnownShowPaths is { Count: > 0 }
            ? entries.Where(item => !item.IsDirectory || !IsKnownShow(item.Path)).ToArray() : entries;

    private async Task<string?> ReadMetadataAsync(string path, CancellationToken ct)
    {
        using var slot = _request.RemotePolicy is { } policy ? await policy.BeginRequestAsync(ct).ConfigureAwait(false) : default;
        return await _source.ReadTextFileAsync(path, ct).ConfigureAwait(false);
    }

    private void PrefetchSiblings(Stack<ScanTask> pending, int depth, int window, CancellationToken ct)
    {
        // 临近目录上限时让当前分支优先，至少留出逐层向下读取的配额。
        var reserve = Math.Max(0, _request.MaxDepth - depth);
        var examined = 0;
        foreach (var sibling in pending)
        {
            if (examined++ >= window || _lookahead.Count >= window || sibling.Depth != depth ||
                _request.MaxDirectories - _listedDirectories <= reserve || ct.IsCancellationRequested || TimedOut()) break;
            var path = sibling.Path;
            if (sibling.PrefetchedEntries is not null || _visited.Contains(path) || _lookahead.ContainsKey(path) ||
                IsKnownShow(path) || !RemoteLibraryPath.Contains(_source.Kind, _request.RootPath, path)) continue;
            _listedDirectories++;
            _lookahead.Add(path, FetchDirectoryAsync(path, ct));
        }
    }

    private async Task<IReadOnlyList<MediaEntry>> FetchDirectoryAsync(string path, CancellationToken ct)
    {
        using var slot = _request.RemotePolicy is { } policy ? await policy.BeginRequestAsync(ct).ConfigureAwait(false) : default;
        return await (_source switch
        {
            SmbMediaSource smb => smb.ListForScanAsync(path, 100_000 - _listedEntries, ct),
            WebDavSource web => web.ListForScanAsync(path, ct),
            _ => _source.ListFolderAllAsync(path, ct),
        }).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<MediaEntry>> ListEntriesAsync(string path, CancellationToken ct)
    {
        if (!Remote) return ExcludeKnownShows(await _source.ListFolderAllAsync(path, ct).ConfigureAwait(false));
        // 预取只发请求并占用一次目录配额。错误、条目限额、路径检查和结果发布仍按原深度优先顺序处理。
        if (!_lookahead.Remove(path, out var listing))
        {
            if (++_listedDirectories > Math.Max(1, _request.MaxDirectories) ||
                !RemoteLibraryPath.Contains(_source.Kind, _request.RootPath, path))
            {
                _stopped = true;
                throw new InvalidDataException("远程目录越界或超过扫描上限");
            }
            listing = FetchDirectoryAsync(path, ct);
        }
        var entries = await listing.ConfigureAwait(false);
        if (entries.Count > 100_000 - _listedEntries)
        {
            _stopped = true;
            throw new InvalidDataException("远程目录条目超过扫描上限");
        }
        _listedEntries += entries.Count;
        var prefix = path.TrimEnd('/') + "/";
        foreach (var item in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (!RemoteLibraryPath.Contains(_source.Kind, path, item.Path) ||
                item.Path.TrimEnd('/').Length <= prefix.Length ||
                item.Path.TrimEnd('/').AsSpan(prefix.Length).Contains('/') ||
                item.Name.IndexOfAny(['/', '\\']) >= 0 || item.Name.Any(char.IsControl))
                throw new InvalidDataException("远程目录含无效子项");
        }
        return ExcludeKnownShows(entries);
    }

    // 合集根、节目和季目录须以同一规则判断正片，预告不能独立构成番剧或占用季号。
    private static bool IsVideo(MediaEntry entry) =>
        !entry.IsDirectory && VideoFileFilter.IsVideoFile(entry.Name);

    private static bool IsEpisodeVideo(MediaEntry entry)
    {
        if (!IsVideo(entry)) return false;
        var stem = BeforeLastDot(entry.Name);
        return !stem.Equals("trailer", StringComparison.OrdinalIgnoreCase) &&
            !stem.EndsWith("-trailer", StringComparison.OrdinalIgnoreCase) && stem is not ("预告" or "预告片");
    }

    // 与 Android 媒体库一致，纯数字文件名也有明确集号。缺第二集时不能将 03.mkv 提前编号为 2。
    private static int? EpisodeNumber(string name)
    {
        if (EpisodeNumberExtractor.ExtractEpisode(name) is int number) return number;
        var stem = BeforeLastDot(name);
        return stem.Length is >= 1 and <= 3 && stem.All(char.IsAsciiDigit) && int.TryParse(stem, out number)
            ? number : null;
    }

    private async Task ProcessAnchorDirectoryAsync(
        ScanTask task,
        IReadOnlyList<MediaEntry> entries,
        Stack<ScanTask> pending,
        CancellationToken ct)
    {
        var anchorEntry = FindAnchor(entries);
        List<MediaEntry> directVideos = task.DirectVideosConsumed ? [] : entries
            .Where(IsEpisodeVideo)
            .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var probes = new List<SeasonProbe>();
        var parsedPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var child in entries.Where(entry => entry.IsDirectory)
                     .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (_stopped) return;
            if (_request.Increment?.Find(child.Path) is not null) continue;
            var marker = SeasonDirectoryParser.Parse(child.Name);
            if (marker is null) continue;
            // 季目录会提前探测，不能绕过主遍历栈的最大深度。
            if (Remote && task.Depth >= _request.MaxDepth) { _depthExceeded = _stopped = true; return; }
            parsedPaths.Add(child.Path);
            IReadOnlyList<MediaEntry>? seasonEntries;
            try
            {
                seasonEntries = await ListEntriesAsync(child.Path, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                AddError(ScanIssue.SeasonDirectory, $"读取季度候选目录 {child.Path} 失败", ex);
                seasonEntries = null;
            }
            probes.Add(new SeasonProbe(child, marker, seasonEntries));
        }
        var parentHint = SeasonDirectoryParser.NormalizeTitleHint(PathLeafName(task.Path));
        // 封面和直属视频只描述当前目录，不能把「甲 第2季」之类的独立节目并进上级分类。
        // 两种模式共用季名归属判定。自动模式还要将带独立 NFO 的节目交给下一层。
        var automatic = _request.Mode == LibraryScanMode.Automatic;
        if (automatic && _request.Increment?.Find(task.Path) is { } known &&
            probes.Any(probe => probe.HasShowNfo && known.At(probe.Entry.Path) is not null))
        {
            // 原本属于父节目的季目录有了独立 NFO。连同父节目一起留给全量扫描重新判定。
            AddMetadataError(ScanIssue.IncrementIdentity, IdentityConflict);
            return;
        }
        var selectedSeasonProbes = probes.Where(probe => probe.RepresentsShowSeason &&
            SeasonDirectoryParser.IsLikelySeasonOfShow(parentHint, probe.Marker) &&
            (!automatic || !probe.HasShowNfo)).ToList();
        // 分类目录也常有 folder.jpg，封面或空季目录不能单独认定一个节目。
        var isShow = directVideos.Count > 0 || selectedSeasonProbes.Any(probe => probe.HasEpisodes);
        if (isShow)
        {
            if (probes.Any(probe => probe.Entries is null)) return;
            var show = BuildAnchorShow(
                task.Path, entries, anchorEntry, selectedSeasonProbes, directVideos, task.InheritedSeasonNumber, ct);
            if (show is not null) await AddShowAsync(show, ct).ConfigureAwait(false);
        }
        // 分类目录可能混放预告片和多部番剧。只消费已归入本节目的季，继续下探其余目录。
        var consumed = isShow ? selectedSeasonProbes.Select(probe => probe.Entry.Path).ToHashSet(StringComparer.Ordinal) : null;
        foreach (var probe in probes.OrderByDescending(probe => probe.Entry.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (probe.Entries is null) continue;
            // 上层只收录直属视频。保留本层作为子目录的判断基准，避免加入预告后内层季目录被提升为节目。
            var videosConsumed = consumed?.Contains(probe.Entry.Path) == true;
            var independent = !videosConsumed && (probe.RepresentsShowSeason || (automatic && probe.HasShowNfo));
            if (!probe.HasChildDirectories && !independent) continue;
            var inherited = probe.Marker.InheritedSeasonNumber ?? task.InheritedSeasonNumber;
            pending.Push(new ScanTask(probe.Entry.Path, task.Depth + 1, inherited, probe.Entries, videosConsumed));
        }
        PushChildDirectories(entries, pending, task.Depth + 1, task.InheritedSeasonNumber, parsedPaths);
    }

    private ScannedShow? BuildAnchorShow(
        string showPath,
        IReadOnlyList<MediaEntry> entries,
        MediaEntry? anchorEntry,
        IReadOnlyList<SeasonProbe> seasonProbes,
        IReadOnlyList<MediaEntry> directVideos,
        int? inheritedSeasonNumber,
        CancellationToken ct)
    {
        var folderName = PathLeafName(showPath);
        if (showPath == "/" && Remote) folderName = _source.DisplayName;
        if (string.IsNullOrWhiteSpace(folderName)) folderName = showPath;
        var seasons = new List<ScannedSeason>();
        var seenSeasonNumbers = new HashSet<int>();
        var automatic = _request.Mode == LibraryScanMode.Automatic;
        var prior = _request.Increment?.Find(showPath);
        foreach (var probe in seasonProbes.OrderBy(probe => probe.Entry.Name, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (TimedOut())
            {
                _stopped = true;
                return null;
            }
            var seasonEntries = probe.Entries;
            if (seasonEntries is null) return null;
            var videos = seasonEntries
                .Where(IsEpisodeVideo)
                .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (automatic && LibraryScanRules.ResolveVideoSeason(probe.Marker.SeasonNumber, videos) is null)
            {
                AddMetadataError(ScanIssue.SeasonConflict, $"视频季号与季目录不一致: {probe.Entry.Path}");
                return null;
            }
            var oldSeason = prior?.At(probe.Entry.Path);
            var episodes = BuildAnchorEpisodes(videos, probe.Marker.SeasonNumber, ct, oldSeason);
            if (episodes is null) return null;
            if (!seenSeasonNumbers.Add(probe.Marker.SeasonNumber))
            {
                AddMetadataError(ScanIssue.SeasonConflict, $"跳过重复季目录 {probe.Entry.Path}: 季号 {probe.Marker.SeasonNumber} 已由其他目录提供");
                return null;
            }
            seasons.Add(new ScannedSeason(
                probe.Marker.SeasonNumber,
                null,
                null,
                null,
                probe.Entry.Path,
                oldSeason is null ? FindSeasonPosterPath(entries, seasonEntries, probe.Marker.SeasonNumber) : null,
                null,
                episodes));
        }
        if (directVideos.Count > 0)
        {
            // 锚点模式优先保留显式目录季号；没有目录提示时同样识别文件名中的 SxxExx。
            var resolved = !automatic && inheritedSeasonNumber.HasValue
                ? inheritedSeasonNumber : LibraryScanRules.ResolveVideoSeason(inheritedSeasonNumber, directVideos);
            if (resolved is not int directSeasonNumber)
            {
                AddMetadataError(ScanIssue.SeasonConflict, $"视频季号不一致或与目录冲突: {showPath}");
                return null;
            }
            if (!seenSeasonNumbers.Add(directSeasonNumber))
            {
                // 同一季只有一个目录。不能把缺少直放视频的结果发布为完整快照。
                AddMetadataError(ScanIssue.SeasonConflict, $"直属视频与子目录的季号 {directSeasonNumber} 重复");
                return null;
            }
            var oldSeason = prior?.At(showPath);
            var episodes = BuildAnchorEpisodes(directVideos, directSeasonNumber, ct, oldSeason);
            if (episodes is null) return null;
            seasons.Add(new ScannedSeason(
                directSeasonNumber,
                null,
                null,
                null,
                showPath,
                oldSeason is null ? FindSeasonPosterPath(entries, null, directSeasonNumber) : null,
                null,
                episodes));
        }
        return new ScannedShow(
            ShowPath: showPath,
            FolderName: folderName,
            Title: folderName,
            OriginalTitle: null,
            Year: null,
            Plot: null,
            Rating: null,
            ReleaseDate: null,
            TmdbId: null,
            PosterPath: anchorEntry?.Path,
            FanartPath: FindFile(entries, FanartFileName)?.Path,
            ClearlogoPath: null,
            Genres: [],
            Studios: [],
            Seasons: seasons,
            Complete: true,
            ScannedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) { MetadataMode = LibraryScanMode.Anchor };
    }

    private IReadOnlyList<ScannedEpisode>? BuildAnchorEpisodes(
        IReadOnlyList<MediaEntry> videos,
        int seasonNumber,
        CancellationToken ct,
        LibraryIncrement.KnownSeason? prior)
    {
        var sortedVideos = videos
            .Where(entry => prior?.Episodes.ContainsKey(entry.Path) != true)
            .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (sortedVideos.Count == 0) return [];
        var candidates = sortedVideos.Select(video => EpisodeNumber(video.Name)).ToList();
        var assigned = AssignEpisodeNumbers(candidates, null, prior);
        if (assigned is null) return null;
        var episodes = new List<ScannedEpisode>(sortedVideos.Count);
        for (var i = 0; i < sortedVideos.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (TimedOut())
            {
                _stopped = true;
                return null;
            }
            var video = sortedVideos[i];
            var episodeNumber = assigned[i];
            episodes.Add(new ScannedEpisode(
                SeasonNumber: seasonNumber,
                EpisodeNumber: episodeNumber,
                VideoPath: video.Path,
                VideoName: video.Name,
                MediaKey: LibraryScanRules.ComputeMediaKey(_request.SourceKind, _request.ConnectionId, video.Path),
                ThumbPath: null,
                FileSize: video.Size,
                Title: null,
                Plot: null,
                Rating: null,
                Year: null,
                Aired: null,
                Runtime: null));
        }
        return episodes.OrderBy(episode => episode.EpisodeNumber).ToList();
    }

    private IReadOnlyList<int>? AssignEpisodeNumbers(IReadOnlyList<int?> candidates,
        IReadOnlyList<bool>? preferred, LibraryIncrement.KnownSeason? prior)
    {
        if (prior is null) return LibraryScanRules.AssignStableEpisodeNumbers(candidates, preferred);
        var occupied = prior.Episodes.Values.ToHashSet();
        if (candidates.Any(number => number.HasValue && occupied.Contains(number.Value)))
        {
            // 重命名、替换或同集多版本需要整体重排，不能把新文件当成另一集追加。
            AddMetadataError(ScanIssue.EpisodeConflict, "新文件与已有集号冲突，请全量扫描");
            return null;
        }
        var assigned = LibraryScanRules.AssignStableEpisodeNumbers(
            occupied.Select(number => (int?)number).Concat(candidates).ToArray(),
            Enumerable.Repeat(true, occupied.Count).Concat(preferred ?? new bool[candidates.Count]).ToArray());
        return assigned.Skip(occupied.Count).ToArray();
    }

    private async Task<TvShowNfo?> ReadShowNfoAsync(MediaEntry tvshowEntry, CancellationToken ct)
    {
        string? tvshowXml;
        try
        {
            tvshowXml = await ReadMetadataAsync(tvshowEntry.Path, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AddError(ScanIssue.ShowRead, $"无法读取 {tvshowEntry.Path}", ex);
            return null;
        }
        if (tvshowXml is null)
        {
            AddError(ScanIssue.ShowRead, $"无法读取 {tvshowEntry.Path}");
            return null;
        }
        var tvshow = NfoParser.ParseTvShowNfo(tvshowXml, resolveIdentity: _request.Mode == LibraryScanMode.Automatic);
        if (tvshow is null || string.IsNullOrWhiteSpace(tvshow.Title))
        {
            AddMetadataError(ScanIssue.ShowParse, $"tvshow.nfo 无法解析或缺少标题: {tvshowEntry.Path}");
            return null;
        }
        return tvshow;
    }

    private async Task<ScannedShow?> ProcessNfoShowAsync(
        ScanTask task,
        IReadOnlyList<MediaEntry> entries,
        MediaEntry tvshowEntry,
        Stack<ScanTask> pending,
        CancellationToken ct)
    {
        var showPath = task.Path;
        ct.ThrowIfCancellationRequested();
        if (TimedOut())
        {
            _stopped = true;
            return null;
        }
        var prior = _request.Increment?.Find(showPath);
        TvShowNfo? tvshow = null;
        var parentTitleHints = new List<string>();
        async Task<TvShowNfo?> HeaderAsync()
        {
            if (tvshow is not null) return tvshow;
            tvshow = task.PrefetchedShow ?? await ReadShowNfoAsync(tvshowEntry, ct).ConfigureAwait(false);
            if (tvshow is null) return null;
            if (prior is not null && !prior.SameSource(LibraryScanMode.Nfo, tvshow.SourceIdentity))
            {
                AddMetadataError(ScanIssue.IncrementIdentity, IdentityConflict);
                return null;
            }
            foreach (var candidate in new[] { tvshow.Title, tvshow.OriginalTitle, PathLeafName(showPath) })
            {
                var normalized = SeasonDirectoryParser.NormalizeTitleHint(candidate);
                if (normalized.Length > 0 && !parentTitleHints.Contains(normalized, StringComparer.Ordinal))
                {
                    parentTitleHints.Add(normalized);
                }
            }
            return tvshow;
        }
        if (prior is null && await HeaderAsync().ConfigureAwait(false) is null) return null;
        var posterPath = FindFile(entries, "poster.jpg")?.Path ?? (Remote ? FindAnchor(entries)?.Path : null);
        var fanartPath = FindFile(entries, FanartFileName)?.Path;
        var clearlogoPath = FindFile(entries, "clearlogo.png")?.Path;

        var seasons = new List<ScannedSeason>();
        var seenSeasonNumbers = new HashSet<int>();
        var hadSeasonFailure = false;
        var priorDirect = prior?.At(showPath);
        if (!task.DirectVideosConsumed &&
            entries.Any(entry => IsEpisodeVideo(entry) && priorDirect?.Episodes.ContainsKey(entry.Path) != true))
        {
            if (await HeaderAsync().ConfigureAwait(false) is null) return null;
            var direct = await ProcessNfoSeasonAsync(new MediaEntry(PathLeafName(showPath), showPath, true),
                entries, entries, parentTitleHints, ct, priorDirect, direct: true, inheritedSeasonNumber: task.InheritedSeasonNumber)
                .ConfigureAwait(false);
            if (direct is null) hadSeasonFailure = true;
            else
            {
                seasons.Add(direct);
                seenSeasonNumbers.Add(direct.SeasonNumber);
            }
        }
        foreach (var seasonDir in entries
                     .Where(entry => entry.IsDirectory)
                     .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (_stopped) return null;
            ct.ThrowIfCancellationRequested();
            if (TimedOut())
            {
                _stopped = true;
                return null;
            }
            var marker = SeasonDirectoryParser.Parse(seasonDir.Name);
            if (_request.Increment?.Find(seasonDir.Path) is not null)
            {
                pending.Push(new ScanTask(seasonDir.Path, task.Depth + 1,
                    marker?.InheritedSeasonNumber ?? task.InheritedSeasonNumber, null));
                continue;
            }
            if (marker is null)
            {
                if (_request.Mode == LibraryScanMode.Automatic)
                    pending.Push(new ScanTask(seasonDir.Path, task.Depth + 1, task.InheritedSeasonNumber, null));
                continue;
            }
            if (Remote && task.Depth >= _request.MaxDepth) { _depthExceeded = _stopped = true; return null; }
            IReadOnlyList<MediaEntry> seasonEntries;
            try
            {
                seasonEntries = await ListEntriesAsync(seasonDir.Path, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AddError(ScanIssue.SeasonDirectory, $"读取季度目录 {seasonDir.Path} 失败", ex);
                hadSeasonFailure = true;
                continue;
            }
            var inherited = marker.InheritedSeasonNumber ?? task.InheritedSeasonNumber;
            var probe = new SeasonProbe(seasonDir, marker, seasonEntries);
            var automatic = _request.Mode == LibraryScanMode.Automatic;
            var oldSeason = prior?.At(seasonDir.Path);
            // 已有节目下的纯预告、空季目录也没有可补的新集，避免重复读取节目头与季 NFO。
            if (prior is not null && !seasonEntries.Any(entry =>
                IsEpisodeVideo(entry) && oldSeason?.Episodes.ContainsKey(entry.Path) != true))
            {
                if (probe.HasChildDirectories && (automatic || probe.RepresentsWrapper))
                    pending.Push(new ScanTask(seasonDir.Path, task.Depth + 1, inherited, seasonEntries,
                        DirectVideosConsumed: !probe.RepresentsWrapper));
                continue;
            }
            if (await HeaderAsync().ConfigureAwait(false) is not { } parentShow) return null;
            // 严格 NFO 与 Android 一致，季内冗余的 tvshow.nfo 不应拆散父节目。
            // 自动模式中 season.nfo 只能确定季号，不能证明子节目属于父节目。
            var belongsToParent = parentTitleHints.Any(hint => SeasonDirectoryParser.IsLikelySeasonOfShow(hint, marker));
            var separateShow = automatic && (probe.HasShowNfo ||
                (!probe.HasSeasonNfo && probe.HasEpisodes && !belongsToParent));
            TvShowNfo? childShow = null;
            if (automatic && belongsToParent && probe.ShowNfo is { } childEntry && probe.RepresentsShowSeason)
            {
                // 同一目录增删 season.nfo 前后必须使用相同的节目身份判定。
                // 无法确认归属时保留父子双方的旧索引，避免任一方的记录消失。
                childShow = await ReadShowNfoAsync(childEntry, ct).ConfigureAwait(false);
                if (childShow is null)
                {
                    hadSeasonFailure = true;
                    continue;
                }
                if (parentShow.HasInvalidIdentity || childShow.HasInvalidIdentity)
                {
                    var invalidEntry = parentShow.HasInvalidIdentity ? tvshowEntry : childEntry;
                    AddMetadataError(ScanIssue.ShowIdentity, $"tvshow.nfo 节目身份无效或冲突: {invalidEntry.Path}");
                    hadSeasonFailure = true;
                    continue;
                }
                separateShow = parentShow.TmdbId is > 0 && childShow.TmdbId is > 0
                    ? childShow.TmdbId != parentShow.TmdbId
                    : !parentTitleHints.Contains(SeasonDirectoryParser.NormalizeTitleHint(childShow.Title));
            }
            if (oldSeason is not null && separateShow)
            {
                AddMetadataError(ScanIssue.SeasonConflict, "已入库季度的节目归属改变，请全量扫描");
                hadSeasonFailure = true;
                continue;
            }
            if (probe.RepresentsWrapper || separateShow)
            {
                pending.Push(new ScanTask(seasonDir.Path, task.Depth + 1, inherited, seasonEntries, PrefetchedShow: childShow));
                continue;
            }
            // 只有预告而没有季度元数据时不占用季号。空目录仍须报错，已有的 season.nfo 仍须读取校验。
            if (!probe.HasSeasonNfo && !probe.HasEpisodes && seasonEntries.Any(IsVideo)) continue;
            if (automatic && probe.HasChildDirectories)
                pending.Push(new ScanTask(seasonDir.Path, task.Depth + 1, inherited, seasonEntries, DirectVideosConsumed: true));
            var season = await ProcessNfoSeasonAsync(seasonDir, entries, seasonEntries, parentTitleHints, ct, oldSeason)
                .ConfigureAwait(false);
            if (season is null)
            {
                hadSeasonFailure = true;
                continue;
            }
            if (!seenSeasonNumbers.Add(season.SeasonNumber))
            {
                AddMetadataError(ScanIssue.SeasonConflict, $"跳过重复季目录 {seasonDir.Path}: 季号 {season.SeasonNumber} 已由其他目录提供");
                // 季号冲突时无法确认应保留哪个目录，不得用残缺快照重建原季。
                return null;
            }
            seasons.Add(season);
        }
        if (tvshow is null) return null;
        var folderName = PathLeafName(showPath);
        return new ScannedShow(
            ShowPath: showPath,
            FolderName: folderName,
            Title: tvshow.Title,
            OriginalTitle: tvshow.OriginalTitle,
            Year: tvshow.Year,
            Plot: tvshow.Plot,
            Rating: tvshow.Rating,
            ReleaseDate: tvshow.ReleaseDate,
            TmdbId: tvshow.TmdbId,
            PosterPath: posterPath,
            FanartPath: fanartPath,
            ClearlogoPath: clearlogoPath,
            Genres: tvshow.Genres,
            Studios: tvshow.Studios,
            Seasons: seasons,
            Complete: !hadSeasonFailure,
            ScannedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
        {
            MetadataMode = LibraryScanMode.Nfo,
            NfoIdentity = tvshow.SourceIdentity,
        };
    }

    private async Task<ScannedSeason?> ProcessNfoSeasonAsync(
        MediaEntry seasonDir,
        IReadOnlyList<MediaEntry> showEntries,
        IReadOnlyList<MediaEntry> seasonEntries,
        IReadOnlyList<string> parentTitleHints,
        CancellationToken ct,
        LibraryIncrement.KnownSeason? prior,
        bool direct = false,
        int? inheritedSeasonNumber = null)
    {
        var index = IndexSeasonEntries(seasonEntries);
        var videoFiles = seasonEntries
            .Where(IsEpisodeVideo)
            .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var seasonNfoEntry = FindFile(seasonEntries, "season.nfo");
        SeasonNfo? seasonNfo;
        if (seasonNfoEntry is not null)
        {
            string? seasonXml;
            try
            {
                seasonXml = await ReadMetadataAsync(seasonNfoEntry.Path, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                AddError(ScanIssue.SeasonRead, $"无法读取 {seasonNfoEntry.Path}", ex);
                return null;
            }
            if (seasonXml is null)
            {
                AddError(ScanIssue.SeasonRead, $"无法读取 {seasonNfoEntry.Path}");
                return null;
            }
            seasonNfo = NfoParser.ParseSeasonNfo(seasonXml);
            if (seasonNfo is null)
            {
                AddMetadataError(ScanIssue.SeasonParse, $"season.nfo 无法解析: {seasonNfoEntry.Path}");
                return null;
            }
        }
        else if (direct)
        {
            var automatic = _request.Mode == LibraryScanMode.Automatic;
            var season = LibraryScanRules.ResolveVideoSeason(automatic ? inheritedSeasonNumber : null, videoFiles,
                fallbackSeason: inheritedSeasonNumber ?? prior?.Number ?? 1);
            if (season is null)
            {
                AddMetadataError(ScanIssue.SeasonConflict, $"视频季号不一致或与目录冲突: {seasonDir.Path}");
                return null;
            }
            seasonNfo = new SeasonNfo(season.Value, null, null, null);
        }
        else
        {
            if (!LibraryScanRules.CanInferSeasonNfoForShow(parentTitleHints, seasonDir.Name))
            {
                AddMetadataError(ScanIssue.SeasonMissing, $"缺少 season.nfo，且季目录或视频季号无法唯一确认: {seasonDir.Path}");
                return null;
            }
            seasonNfo = LibraryScanRules.InferSeasonNfoFromDirectoryAndVideos(
                seasonDir.Name, videoFiles, allowMissingVideoSeason: _request.Mode == LibraryScanMode.Automatic);
            if (seasonNfo is null)
            {
                AddMetadataError(ScanIssue.SeasonMissing, $"缺少 season.nfo，且季目录或视频季号无法唯一确认: {seasonDir.Path}");
                return null;
            }
        }

        BangumiIni? bangumi = null;
        var bangumiEntry = FindFile(seasonEntries, "bangumi.ini");
        if (bangumiEntry is not null && prior is null)
        {
            try
            {
                var text = await ReadMetadataAsync(bangumiEntry.Path, ct).ConfigureAwait(false);
                if (text is not null) bangumi = NfoParser.ParseBangumiIni(text);
                else if (Remote) AddError(ScanIssue.BindingRead);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 远程读取失败不能清除旧库中的季度绑定。
                if (Remote) AddError(ScanIssue.BindingRead);
            }
        }
        // 没有季级元数据时，只有未被目录或文件名确定的直属视频才采用单集 NFO 的季号。
        var inferFromEpisodes = direct && seasonNfoEntry is null && !inheritedSeasonNumber.HasValue &&
            !videoFiles.Any(video => EpisodeNumberExtractor.ExtractSeason(video.Name).HasValue);
        int? declaredDirectSeason = null;

        if (prior is not null) videoFiles.RemoveAll(video => prior.Episodes.ContainsKey(video.Path));
        var pending = new List<PendingEpisode>();
        var webDav = _request.SourceKind == MediaSourceKind.WebDav && _source.Kind == MediaSourceKind.WebDav;
        var width = webDav ? _request.RemotePolicy?.Concurrency ?? 4 : 1;
        var reads = new Queue<Task<EpisodeNfoRead>>(width);
        var next = 0;
        var drainBatch = false;
        try
        {
            foreach (var video in videoFiles)
            {
                ct.ThrowIfCancellationRequested();
                if (TimedOut())
                {
                    _stopped = true;
                    return null;
                }
                // 每按序消费一项就补一个请求，预读数量遵循本次扫描的并发上限。
                if (reads.Count == 0) drainBatch = false;
                while (!drainBatch && reads.Count < width && next < videoFiles.Count)
                {
                    ct.ThrowIfCancellationRequested();
                    var name = BeforeLastDot(videoFiles[next++].Name);
                    reads.Enqueue(ReadEpisodeNfoAsync(FindFile(index, $"{name}.nfo"), ct));
                }
                var thumbEntry = FindEpisodeThumbnail(index, video.Name);
                var read = await reads.Dequeue().ConfigureAwait(false);
                if (read.Failed && (Remote || _request.Increment is not null))
                {
                    // 远端报错时先收齐在途结果，避免在紧邻的季号冲突前继续请求。
                    drainBatch = true;
                    AddError(ScanIssue.EpisodeRead, "读取单集 NFO 失败");
                    if (_request.Increment is not null) return null;
                }
                var episodeNfo = read.Nfo;
                if (inferFromEpisodes && episodeNfo?.Season is int evidence)
                {
                    if (evidence is < 0 or > 999 || declaredDirectSeason.HasValue && evidence != declaredDirectSeason)
                    {
                        AddMetadataError(ScanIssue.SeasonConflict, $"直属单集 NFO 季号不一致或无效: {seasonDir.Path}");
                        return null;
                    }
                    declaredDirectSeason = evidence;
                }
                if (_request.Mode == LibraryScanMode.Automatic && (!direct || inheritedSeasonNumber.HasValue) &&
                    seasonNfoEntry is null && episodeNfo?.Season is int declaredSeason && declaredSeason != seasonNfo.SeasonNumber)
                {
                    AddMetadataError(ScanIssue.SeasonConflict, $"单集 NFO 与目录季号不一致: {video.Path}");
                    return null;
                }
                pending.Add(new PendingEpisode(
                    video,
                    episodeNfo,
                    thumbEntry?.Path,
                    episodeNfo?.Episode ?? EpisodeNumber(video.Name),
                    episodeNfo?.Episode is not null));
            }
        }
        finally
        {
            // 目录冲突、超时或取消时，必须等所有预读退出，读取失败仍应阻止远程库部分发布。
            if (reads.Count > 0 && (await Task.WhenAll(reads).ConfigureAwait(false)).Any(item => item.Failed))
                AddError(ScanIssue.EpisodeRead);
        }
        if (declaredDirectSeason.HasValue) seasonNfo = seasonNfo with { SeasonNumber = declaredDirectSeason.Value };
        // 正片直放时 poster.jpg 属于节目，不能再以季海报的缓存键下载一次。
        var seasonPosterPath = prior is null
            ? FindSeasonPosterPath(showEntries, direct ? null : seasonEntries, seasonNfo.SeasonNumber) : null;
        var assigned = AssignEpisodeNumbers(
            pending.Select(item => item.CandidateNumber).ToList(),
            pending.Select(item => item.Preferred).ToList(), prior);
        if (assigned is null) return null;
        var episodes = new List<ScannedEpisode>(pending.Count);
        for (var i = 0; i < pending.Count; i++)
        {
            var item = pending[i];
            var finalNumber = assigned[i];
            var finalNfo = item.ParsedNfo is null ? null : item.ParsedNfo with { Episode = finalNumber };
            episodes.Add(new ScannedEpisode(
                SeasonNumber: seasonNfo.SeasonNumber,
                EpisodeNumber: finalNumber,
                VideoPath: item.Video.Path,
                VideoName: item.Video.Name,
                MediaKey: LibraryScanRules.ComputeMediaKey(_request.SourceKind, _request.ConnectionId, item.Video.Path),
                ThumbPath: item.ThumbPath,
                FileSize: item.Video.Size,
                Title: finalNfo?.Title,
                Plot: finalNfo?.Plot,
                Rating: finalNfo?.Rating,
                Year: finalNfo?.Year,
                Aired: finalNfo?.Aired,
                Runtime: finalNfo?.Runtime));
        }
        episodes.Sort((left, right) => left.EpisodeNumber.CompareTo(right.EpisodeNumber));
        return new ScannedSeason(
            seasonNfo.SeasonNumber,
            seasonNfo.Title,
            seasonNfo.Year,
            seasonNfo.ReleaseDate,
            seasonDir.Path,
            seasonPosterPath,
            bangumi,
            episodes);
    }

    private readonly record struct EpisodeNfoRead(EpisodeNfo? Nfo, bool Failed);

    // 读取任务只返回解析结果，不修改扫描器。缺失或无法解析的可选 NFO 仍回落到文件名集号。
    private async Task<EpisodeNfoRead> ReadEpisodeNfoAsync(MediaEntry? entry, CancellationToken ct)
    {
        if (entry is null) return default;
        ct.ThrowIfCancellationRequested();
        try
        {
            var xml = await ReadMetadataAsync(entry.Path, ct).ConfigureAwait(false);
            return xml is null ? new(null, true) : new(NfoParser.ParseEpisodeNfo(xml), false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return new(null, true); }
    }

    private void PushChildDirectories(
        IReadOnlyList<MediaEntry> entries,
        Stack<ScanTask> pending,
        int depth,
        int? inheritedSeasonNumber,
        HashSet<string>? excludedPaths)
    {
        // 逆序压栈，保证按文件名升序处理。
        foreach (var child in entries
                     .Where(entry => entry.IsDirectory)
                     .OrderByDescending(entry => entry.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (excludedPaths is not null && excludedPaths.Contains(child.Path)) continue;
            var inherited = SeasonDirectoryParser.SeasonNumberHint(child.Name) ?? inheritedSeasonNumber;
            pending.Push(new ScanTask(child.Path, depth, inherited, null));
        }
    }

    private MediaEntry? FindAnchor(IReadOnlyList<MediaEntry> entries)
    {
        // 用户填写顺序决定封面优先级，不依赖本地或远程目录枚举顺序。
        foreach (var name in _anchorNames)
            if (FindFile(entries, name) is { } anchor) return anchor;
        return null;
    }

    private static MediaEntry? FindFile(IReadOnlyList<MediaEntry> entries, string name) =>
        entries.FirstOrDefault(entry =>
            !entry.IsDirectory && entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>仅认本地番剧目录直属的扫描头图，不探测磁盘，不把在线缓存或其它目录的同名文件当成本地图。</summary>
    internal static bool IsLocalFanartPath(string sourceKind, string showPath, string? fanartPath) =>
        string.Equals(sourceKind, "local", StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(fanartPath) &&
        Path.IsPathFullyQualified(showPath) &&
        string.Equals(
            Path.Combine(showPath.Replace('/', '\\'), FanartFileName),
            fanartPath.Replace('/', '\\'),
            StringComparison.OrdinalIgnoreCase);

    private static string? FindSeasonPosterPath(
        IReadOnlyList<MediaEntry> showEntries,
        IReadOnlyList<MediaEntry>? seasonEntries,
        int seasonNumber)
    {
        var seasonPosterName = $"season{seasonNumber:00}-poster.jpg";
        var rootPoster = FindFile(showEntries, seasonPosterName)?.Path;
        if (rootPoster is not null) return rootPoster;
        if (seasonEntries is null) return null;
        return FindFile(seasonEntries, seasonPosterName)?.Path
            ?? FindFile(seasonEntries, "poster.jpg")?.Path;
    }

    private static Dictionary<string, MediaEntry> IndexSeasonEntries(IReadOnlyList<MediaEntry> entries)
    {
        var map = new Dictionary<string, MediaEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            if (entry.IsDirectory) continue;
            map.TryAdd(entry.Name, entry);
        }
        return map;
    }

    private static MediaEntry? FindFile(Dictionary<string, MediaEntry> index, string name) =>
        index.TryGetValue(name, out var entry) ? entry : null;

    internal static MediaEntry? FindEpisodeThumbnail(Dictionary<string, MediaEntry> index, string videoName)
    {
        var stem = BeforeLastDot(videoName) + "-thumb";
        return FindFile(index, stem + ".jpg") ?? FindFile(index, stem + ".jpeg") ??
            FindFile(index, stem + ".png") ?? FindFile(index, stem + ".webp");
    }

    private static string BeforeLastDot(string value)
    {
        var dot = value.LastIndexOf('.');
        return dot < 0 ? value : value[..dot];
    }

    /// <summary>去除扫描根路径末尾分隔符，但保留盘符根（D:\）与根目录（/）语义。</summary>
    internal static string NormalizeScanRootPath(string path)
    {
        var trimmed = (path ?? string.Empty).Trim();
        if (trimmed.Length == 0) return "/";
        var clipped = trimmed.TrimEnd('/', '\\');
        if (clipped.Length == 2 && char.IsLetter(clipped[0]) && clipped[1] == ':')
        {
            // 盘符根（D:、D:\、D://、D:\\）统一补回分隔符，避免退化为驱动器相对路径 D:。
            var separator = trimmed.Length > 2 && trimmed[2] == '/' ? '/' : Path.DirectorySeparatorChar;
            return clipped + separator;
        }
        return clipped.Length == 0 ? "/" : clipped;
    }

    private string PathLeafName(string path)
    {
        var trimmed = path.Trim().TrimEnd('/', '\\');
        if (trimmed.Length == 0) return path;
        var separator = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\'));
        var leaf = separator >= 0 && separator < trimmed.Length - 1 ? trimmed[(separator + 1)..] : trimmed;
        // 远程 WebDAV 路径可能保留 URL 百分号编码；本地与 SMB 路径按字面名称处理。
        if (_request.SourceKind == MediaSourceKind.WebDav)
        {
            try
            {
                leaf = Uri.UnescapeDataString(leaf);
            }
            catch
            {
                // 非法百分号编码时退回原文。
            }
        }
        leaf = leaf.TrimEnd('/', '\\');
        var decodedSeparator = Math.Max(leaf.LastIndexOf('/'), leaf.LastIndexOf('\\'));
        if (decodedSeparator >= 0 && decodedSeparator < leaf.Length - 1)
        {
            leaf = leaf[(decodedSeparator + 1)..];
        }
        return string.IsNullOrWhiteSpace(leaf) ? path : leaf;
    }

    private bool TimedOut()
    {
        var timeout = _request.Timeout;
        return timeout is TimeSpan limit && limit > TimeSpan.Zero && _stopwatch.Elapsed >= limit;
    }

    private enum ScanIssue
    {
        Limit, Directory, SeasonDirectory, ShowRead, ShowParse, ShowIdentity, SeasonRead, SeasonParse,
        SeasonConflict, SeasonMissing, BindingRead, EpisodeRead, EpisodeConflict, IncrementIdentity,
    }

    private void AddError(ScanIssue issue, string context = "", Exception? error = null)
    {
        // 在截断错误列表前记录，不能让大量坏 NFO 掩盖后续的断网或权限错误。
        _hasBlockingError = true;
        RecordError(issue, context, error);
    }

    private void AddMetadataError(ScanIssue issue, string context) => RecordError(issue, context, null);

    private void RecordError(ScanIssue issue, string context, Exception? error)
    {
        if (_errors.Count >= MaxErrors) return;
        if (Remote)
        {
            // 远程错误只公开阶段，既不使用路径、标题和异常内容，也不让重复的坏文件淹没后续类别。
            var reason = issue switch
            {
                ScanIssue.Limit => "远程目录超过扫描上限",
                ScanIssue.Directory => "远程目录读取失败",
                ScanIssue.SeasonDirectory => "远程季目录读取失败",
                ScanIssue.ShowRead => "远程节目文件 tvshow.nfo 读取失败",
                ScanIssue.ShowParse => "远程节目文件 tvshow.nfo 无法解析或缺少标题",
                ScanIssue.ShowIdentity => "远程节目文件 tvshow.nfo 中的节目标识无效或冲突",
                ScanIssue.IncrementIdentity => IdentityConflict,
                ScanIssue.SeasonRead => "远程季文件 season.nfo 读取失败",
                ScanIssue.SeasonParse => "远程季文件 season.nfo 无法解析",
                ScanIssue.SeasonConflict => "远程番剧季号冲突",
                ScanIssue.SeasonMissing => "远程目录缺少 season.nfo，无法确定季号",
                ScanIssue.BindingRead => "远程季度绑定文件 bangumi.ini 读取失败",
                ScanIssue.EpisodeRead => "远程单集 NFO 读取失败",
                ScanIssue.EpisodeConflict => "新文件与已有集号冲突，请全量扫描",
                _ => "远程扫描失败",
            };
            if (!_errors.Any(item => item.Message == reason)) _errors.Add(new LibraryScanError(reason));
            return;
        }
        var normalizedContext = WhitespaceRegex.Replace(context, " ").Trim();
        var detail = error?.Message is string message
            ? WhitespaceRegex.Replace(message, " ").Trim()
            : string.Empty;
        var text = detail.Length > 0 ? $"{normalizedContext}: {detail}" : normalizedContext;
        if (text.Length > MaxErrorMessageLength) text = text[..MaxErrorMessageLength];
        _errors.Add(new LibraryScanError(text));
    }

    private sealed record ScanTask(
        string Path,
        int Depth,
        int? InheritedSeasonNumber,
        IReadOnlyList<MediaEntry>? PrefetchedEntries,
        bool DirectVideosConsumed = false,
        TvShowNfo? PrefetchedShow = null);

    private sealed record PendingEpisode(
        MediaEntry Video,
        EpisodeNfo? ParsedNfo,
        string? ThumbPath,
        int? CandidateNumber,
        bool Preferred);

    private sealed record SeasonProbe(
        MediaEntry Entry,
        SeasonDirectoryMarker Marker,
        IReadOnlyList<MediaEntry>? Entries)
    {
        public bool HasEpisodes { get; } = Entries?.Any(IsEpisodeVideo) == true;
        public bool HasSeasonNfo { get; } = Entries is not null && FindFile(Entries, "season.nfo") is not null;
        public MediaEntry? ShowNfo { get; } = Entries is null ? null : FindFile(Entries, "tvshow.nfo");
        public bool HasShowNfo => ShowNfo is not null;
        public bool HasChildDirectories { get; } = Entries?.Any(entry => entry.IsDirectory) == true;

        public bool RepresentsShowSeason => Entries is not null &&
            (HasEpisodes || HasSeasonNfo || Entries.Count == 0);

        public bool RepresentsWrapper => Entries is not null && !RepresentsShowSeason && HasChildDirectories;
    }
}
