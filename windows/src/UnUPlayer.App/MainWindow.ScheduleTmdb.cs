using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using UnUPlayer.App.Library;
using UnUPlayer.App.Schedule;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private TmdbTvDetails? _scheduleDetailTmdb;
    private TmdbTvImagePaths? _scheduleDetailTmdbImages;
    private TmdbSeasonImages? _scheduleDetailTmdbSeason;
    private IReadOnlyDictionary<int, string> _scheduleDetailTmdbStillUrls = new Dictionary<int, string>();
    private ScheduleTmdbThumbnailSession? _scheduleDetailTmdbSession;
    private BitmapImage? _scheduleDetailTmdbFallback;
    private string? _scheduleDetailTmdbNotice;
    private long _scheduleDetailTmdbTvId;
    private int? _scheduleDetailTmdbSeasonNumber;
    private CancellationTokenSource? _scheduleDetailTmdbCts;
    private bool _scheduleDetailTmdbLoading;
    private bool _scheduleDetailTmdbAttempted;
    private bool _scheduleDetailBangumiFinished;
    private bool _scheduleDetailLocalLoadPending;

    private void ResetScheduleDetailTmdbState(bool includeBangumiFinished)
    {
        var cts = _scheduleDetailTmdbCts;
        _scheduleDetailTmdbCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
        _scheduleDetailTmdbLoading = false;
        _scheduleDetailTmdbAttempted = false;
        _scheduleDetailTmdb = null;
        _scheduleDetailTmdbImages = null;
        _scheduleDetailTmdbSeason = null;
        _scheduleDetailTmdbStillUrls = new Dictionary<int, string>();
        _scheduleDetailTmdbSession?.Dispose();
        _scheduleDetailTmdbSession = null;
        _scheduleDetailTmdbFallback = null;
        _scheduleDetailTmdbNotice = null;
        _scheduleDetailTmdbTvId = 0;
        _scheduleDetailTmdbSeasonNumber = null;
        if (includeBangumiFinished) _scheduleDetailBangumiFinished = false;
        _scheduleDetailLocalLoadPending = false;
    }

    private bool IsScheduleDetailTmdbCurrent(long subjectId, int detailGeneration, CancellationToken token) =>
        !token.IsCancellationRequested && IsScheduleDetailCurrent(subjectId, detailGeneration);

    private static int? MapScheduleEpisodeToTmdb(BangumiScrapeEpisode episode, long bangumiOffset) =>
        bangumiOffset == 0
            ? ScheduleTmdb.ScheduleTmdbEpisodeNumber(episode.Sort)
            : ScheduleTmdb.ScheduleMappedTmdbEpisodeNumber(episode.Sort, episode.EpisodeNumber, bangumiOffset, 0);

    private static string? TryBuildScheduleTmdbImageUrl(ITmdbScrapeApi api, string? path, string size)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var url = api.ImageUrl(path, size);
            return string.IsNullOrWhiteSpace(url) ? null : url;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static async Task<string?> DownloadScheduleTmdbImageAsync(
        Func<Task<LibraryPosterDownloadResult>> download,
        string? cachedFallback,
        CancellationToken ct)
    {
        try
        {
            var result = await download();
            if (result.Downloaded && result.Path is not null) return result.Path;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"下载时间表 TMDB 图片失败: {ex.GetType().Name}");
        }
        return cachedFallback;
    }

    private void MaybeStartScheduleDetailTmdb(long subjectId, int detailGeneration)
    {
        if (!_schedulePageReady || _disposed) return;
        if (!IsScheduleDetailCurrent(subjectId, detailGeneration)) return;
        if (!_scheduleDetailBangumiFinished || _scheduleDetailLocalLoadPending) return;
        if (_scheduleDetailTmdbAttempted || _scheduleDetailTmdbLoading) return;
        _scheduleDetailTmdbAttempted = true;
        if (!SettingsStore.Current.Library.RecognizeAnime) return;
        var entry = _scheduleDetailEntry;
        if (entry is null) return;
        var localShow = _scheduleDetailLocalShow;
        long? tvId = localShow?.TmdbId is > 0 ? localShow.TmdbId
            : entry.TmdbId is > 0 ? entry.TmdbId : null;
        if (tvId is not long tmdbId || tmdbId <= 0 || tmdbId > 10_000_000_000) return;
        var confirmedLocalIdentity = localShow?.TmdbId == tmdbId;
        var subject = _scheduleDetailSubject;
        var episodes = _scheduleDetailEpisodes.ToArray();
        var localSeason = _scheduleDetailLocalSeason;
        var cts = new CancellationTokenSource();
        _scheduleDetailTmdbCts = cts;
        _scheduleDetailTmdbLoading = true;
        _ = LoadScheduleDetailTmdbAsync(
            subjectId, detailGeneration, tmdbId, confirmedLocalIdentity,
            entry, subject, episodes, localSeason, cts);
    }

    private void ApplyScheduleDetailTmdbNoticeOnly(long subjectId, int detailGeneration, string notice)
    {
        if (!IsScheduleDetailCurrent(subjectId, detailGeneration)) return;
        _scheduleDetailTmdbNotice = notice;
        RefreshScheduleDetailEpisodesStatusText();
    }

    private async Task LoadScheduleDetailTmdbAsync(
        long subjectId,
        int detailGeneration,
        long tvId,
        bool confirmedLocalIdentity,
        ScheduleEntry entry,
        BangumiScrapeSubject? subject,
        IReadOnlyList<BangumiScrapeEpisode> episodes,
        LibrarySeasonRecord? localSeason,
        CancellationTokenSource cts)
    {
        var token = cts.Token;
        ScheduleTmdbThumbnailSession? session = null;
        try
        {
            using var api = new TmdbGatewayClient();
            var details = await api.FetchTvDetailsAsync(tvId, token);
            if (!IsScheduleDetailTmdbCurrent(subjectId, detailGeneration, token)) return;
            if (details is null)
            {
                ApplyScheduleDetailTmdbNoticeOnly(subjectId, detailGeneration, "TMDB 详情暂时无法确认，已保留 Bangumi 图片。");
                return;
            }
            var bangumiTitle = subject?.Title ?? entry.Title;
            var bangumiOriginal = subject?.OriginalTitle ?? entry.OriginalTitle;
            var bangumiDate = subject?.Date ?? entry.AirDate;
            if (!ScheduleTmdb.IsIdentityCompatible(
                    confirmedLocalIdentity, bangumiTitle, bangumiOriginal, bangumiDate,
                    details.Name, details.OriginalName, details.FirstAirDate))
            {
                ApplyScheduleDetailTmdbNoticeOnly(
                    subjectId, detailGeneration, "TMDB 身份与当前 Bangumi 条目不一致，已保留 Bangumi 图片。");
                return;
            }
            TmdbTvImagePaths? tvImages = null;
            try
            {
                tvImages = await api.FetchTvImagePathsAsync(tvId, token);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (TmdbApiException)
            {
                // 图片列表失败时使用详情自带路径。
            }
            if (!IsScheduleDetailTmdbCurrent(subjectId, detailGeneration, token)) return;

            var confirmedSeason = localSeason is { SeasonNumber: >= 0 } ? localSeason.SeasonNumber : (int?)null;
            var seasonNumber = confirmedSeason ?? ScheduleTmdb.InferSeasonNumber(
                null, bangumiTitle, bangumiOriginal, bangumiDate, details.FirstAirDate);
            string? notice = null;
            TmdbSeasonImages? seasonImages = null;
            if (seasonNumber is int season)
            {
                try
                {
                    seasonImages = await api.FetchSeasonImagesAsync(tvId, season, token);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (TmdbApiException)
                {
                    notice = "TMDB 集照暂时无法加载，已使用 Bangumi 图片补位。";
                }
                if (seasonImages is not null)
                {
                    var offset = localSeason?.BangumiLinkOffset ?? 0;
                    var mappedNumbers = episodes.Select(episode => MapScheduleEpisodeToTmdb(episode, offset))
                        .Where(number => number is not null)
                        .Select(number => number!.Value)
                        .ToHashSet();
                    var covered = mappedNumbers.Count(number => seasonImages.StillPaths.ContainsKey(number));
                    notice = seasonImages.StillPaths.Count == 0
                        ? "TMDB 本季暂未提供逐集剧照，已使用番剧图片补位。"
                        : covered < mappedNumbers.Count
                            ? "TMDB 只提供了部分剧集的剧照，其余使用番剧图片补位。"
                            : null;
                }
            }
            else
            {
                notice = "无法可靠确认 TMDB 季号，为避免错配没有猜测第一季。";
            }
            if (!IsScheduleDetailTmdbCurrent(subjectId, detailGeneration, token)) return;

            session = new ScheduleTmdbThumbnailSession(AppPaths.LibraryPosterCacheDir);
            var cacheDir = AppPaths.LibraryPosterCacheDir;
            var backdropUrl = TryBuildScheduleTmdbImageUrl(
                api, tvImages?.BackdropPath ?? details.BackdropPath, "w1280");
            var backdropLocal = backdropUrl is null
                ? LibraryPosterCache.TryGetCachedTmdbPath(cacheDir, tvId, backdrop: true)
                : await DownloadScheduleTmdbImageAsync(
                    () => session.Cache.DownloadTmdbBackdropAsync(tvId, backdropUrl, token),
                    LibraryPosterCache.TryGetCachedTmdbPath(cacheDir, tvId, backdrop: true), token);
            if (!IsScheduleDetailTmdbCurrent(subjectId, detailGeneration, token)) return;
            var posterUrl = TryBuildScheduleTmdbImageUrl(
                api, tvImages?.PosterPath ?? details.PosterPath, "w500");
            var posterLocal = posterUrl is null
                ? LibraryPosterCache.TryGetCachedTmdbPath(cacheDir, tvId)
                : await DownloadScheduleTmdbImageAsync(
                    () => session.Cache.DownloadTmdbPosterAsync(tvId, posterUrl, token),
                    LibraryPosterCache.TryGetCachedTmdbPath(cacheDir, tvId), token);
            if (!IsScheduleDetailTmdbCurrent(subjectId, detailGeneration, token)) return;
            string? seasonPosterLocal = null;
            if (seasonNumber is int posterSeasonNumber)
            {
                var seasonPosterUrl = TryBuildScheduleTmdbImageUrl(api, seasonImages?.PosterPath, "w500");
                seasonPosterLocal = seasonPosterUrl is null
                    ? LibraryPosterCache.TryGetCachedTmdbPath(cacheDir, tvId, seasonNumber: posterSeasonNumber)
                    : await DownloadScheduleTmdbImageAsync(
                        () => session.Cache.DownloadTmdbSeasonPosterAsync(
                            tvId, posterSeasonNumber, seasonPosterUrl, token),
                        LibraryPosterCache.TryGetCachedTmdbPath(cacheDir, tvId, seasonNumber: posterSeasonNumber),
                        token);
                if (!IsScheduleDetailTmdbCurrent(subjectId, detailGeneration, token)) return;
            }

            BitmapImage? backdropBitmap = null;
            if (backdropLocal is not null)
            {
                try
                {
                    backdropBitmap = await LibraryWallPosters.DecodeAsync(backdropLocal, true, token);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"解码时间表 TMDB 头图失败: {ex.GetType().Name}");
                }
            }
            if (!IsScheduleDetailTmdbCurrent(subjectId, detailGeneration, token)) return;
            BitmapImage? posterBitmap = null;
            if (posterLocal is not null)
            {
                try
                {
                    posterBitmap = await LibraryWallPosters.DecodeAsync(posterLocal, false, token);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"解码时间表 TMDB 海报失败: {ex.GetType().Name}");
                }
            }
            if (!IsScheduleDetailTmdbCurrent(subjectId, detailGeneration, token)) return;
            BitmapImage? fallbackBitmap = null;
            var fallbackPath = backdropLocal ?? seasonPosterLocal ?? posterLocal;
            if (fallbackPath is not null)
            {
                try
                {
                    fallbackBitmap = await LibraryWallPosters.DecodeAsync(
                        fallbackPath, false, token, maxDecodeWidth: 320);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"解码时间表 TMDB 剧集补位图失败: {ex.GetType().Name}");
                }
            }
            if (!IsScheduleDetailTmdbCurrent(subjectId, detailGeneration, token)) return;

            var stillUrls = new Dictionary<int, string>();
            if (seasonImages is not null)
            {
                foreach (var (episodeNumber, stillPath) in seasonImages.StillPaths)
                {
                    var url = TryBuildScheduleTmdbImageUrl(api, stillPath, "w300");
                    if (url is not null) stillUrls[episodeNumber] = url;
                }
            }

            var previousSession = _scheduleDetailTmdbSession;
            _scheduleDetailTmdbSession = session;
            session = null;
            previousSession?.Dispose();
            _scheduleDetailTmdb = details;
            _scheduleDetailTmdbImages = tvImages;
            _scheduleDetailTmdbSeason = seasonImages;
            _scheduleDetailTmdbStillUrls = stillUrls;
            _scheduleDetailTmdbFallback = fallbackBitmap;
            _scheduleDetailTmdbNotice = notice;
            _scheduleDetailTmdbTvId = tvId;
            _scheduleDetailTmdbSeasonNumber = seasonNumber;

            if (posterBitmap is not null && posterLocal is not null)
                ShowDetailPoster(posterBitmap, posterLocal);
            if (backdropBitmap is not null && backdropLocal is not null)
            {
                ScheduleDetailBackdrop.Source = backdropBitmap;
                ScheduleDetailBackdrop.Tag = backdropLocal;
                ScheduleBackdropAction.Visibility = Visibility.Visible;
            }
            if (!string.IsNullOrWhiteSpace(details.Overview) && string.IsNullOrWhiteSpace(_scheduleDetailSubject?.Summary))
                ResetDetailSummary(ScheduleDetailSummary, ScheduleSummaryToggle, details.Overview.Trim());
            if (details.Genres.Count > 0 && ScheduleDetailTags.Visibility != Visibility.Visible)
            {
                ScheduleDetailTags.Text = $"TMDB 类型：{string.Join(" / ", details.Genres.Take(12))}";
                ScheduleDetailTags.Visibility = Visibility.Visible;
            }
            RefreshScheduleDetailStatusUi();
            if (_scheduleDetailEpisodesLoaded)
                ApplyScheduleDetailEpisodes(_scheduleDetailEpisodes, _scheduleDetailEpisodesFailed);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (IsScheduleDetailTmdbCurrent(subjectId, detailGeneration, token))
            {
                AppLog.Warn($"加载时间表 TMDB 详情失败: {ex.GetType().Name}");
                ApplyScheduleDetailTmdbNoticeOnly(subjectId, detailGeneration, "TMDB 详情暂时无法加载，已保留 Bangumi 信息。");
            }
        }
        finally
        {
            session?.Dispose();
            if (ReferenceEquals(_scheduleDetailTmdbCts, cts))
            {
                _scheduleDetailTmdbCts = null;
                _scheduleDetailTmdbLoading = false;
            }
            cts.Dispose();
        }
    }

    private void RefreshScheduleDetailEpisodesStatusText()
    {
        if (!_schedulePageReady || !_scheduleDetailEpisodesLoaded) return;
        string text;
        if (_scheduleDetailEpisodesFailed)
        {
            text = "加载剧集列表失败，请稍后重试";
        }
        else if (_scheduleDetailEpisodes.Count == 0)
        {
            text = "暂无正片剧集";
        }
        else
        {
            var maxEpisodes = BangumiScrapeClient.EpisodePageSize * BangumiScrapeClient.MaxEpisodePages;
            text = _scheduleDetailEpisodes.Count >= maxEpisodes
                ? $"已加载前 {maxEpisodes} 集"
                : $"共 {_scheduleDetailEpisodes.Count} 集";
        }
        if (!string.IsNullOrWhiteSpace(_scheduleDetailTmdbNotice))
            text = $"{text} · {_scheduleDetailTmdbNotice}";
        ScheduleDetailEpisodesStatusText.Text = text;
    }

    private List<DetailEpisodeSummary> BuildScheduleDetailEpisodeRows(IReadOnlyList<BangumiScrapeEpisode> episodes)
    {
        var rows = new List<DetailEpisodeSummary>(episodes.Count);
        var session = _scheduleDetailTmdbSession;
        var fallback = _scheduleDetailTmdbFallback;
        var stillUrls = _scheduleDetailTmdbStillUrls;
        var tvId = _scheduleDetailTmdbTvId;
        var seasonNumber = _scheduleDetailTmdbSeasonNumber;
        var offset = _scheduleDetailLocalSeason?.BangumiLinkOffset ?? 0;
        foreach (var episode in episodes.OrderBy(item => item.Sort).ThenBy(item => item.EpisodeId))
        {
            var mapped = MapScheduleEpisodeToTmdb(episode, offset);
            var stillUrl = mapped is int number && stillUrls.TryGetValue(number, out var url) ? url : null;
            Func<CancellationToken, Task<BitmapImage?>>? loader = null;
            if (session is not null && seasonNumber is int tmdbSeason && (stillUrl is not null || fallback is not null))
            {
                var targetEpisode = mapped;
                var targetUrl = stillUrl;
                var activeSession = session;
                loader = async token =>
                {
                    if (targetUrl is not null && targetEpisode is int episodeNumber)
                    {
                        var path = await activeSession.DownloadStillAsync(tvId, tmdbSeason, episodeNumber, targetUrl, token);
                        if (path is not null && !token.IsCancellationRequested)
                        {
                            var decoded = await LibraryWallPosters.DecodeAsync(
                                path, false, token, maxDecodeWidth: 320);
                            if (decoded is not null) return decoded;
                        }
                    }
                    return token.IsCancellationRequested ? null : fallback;
                };
            }
            rows.Add(new DetailEpisodeSummary(
                $"{episode.EpisodeNumber ?? episode.Sort:00.##}",
                string.IsNullOrWhiteSpace(episode.Title) ? "未命名" : episode.Title.Trim(),
                episode.AirDate?.Trim() ?? string.Empty,
                episode.Plot?.Trim() ?? string.Empty)
            {
                ThumbnailLoader = loader,
            });
        }
        return rows;
    }

    /// <summary>时间表详情 TMDB 剧照会话：共享缓存、限制并发并在关闭详情时取消在途下载。</summary>
    private sealed class ScheduleTmdbThumbnailSession : IDisposable
    {
        private readonly SemaphoreSlim _stillSlots = new(3, 3);
        private readonly CancellationTokenSource _stop = new();
        private int _disposed;

        internal LibraryPosterCache Cache { get; }

        internal ScheduleTmdbThumbnailSession(string cacheDir)
        {
            Cache = new LibraryPosterCache(cacheDir);
        }

        internal async Task<string?> DownloadStillAsync(
            long tvId, int seasonNumber, int episodeNumber, string url, CancellationToken ct)
        {
            if (Volatile.Read(ref _disposed) != 0) return null;
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
                await _stillSlots.WaitAsync(linked.Token).ConfigureAwait(false);
                try
                {
                    if (Volatile.Read(ref _disposed) != 0) return null;
                    var result = await Cache.DownloadTmdbEpisodeStillAsync(
                        tvId, seasonNumber, episodeNumber, url, linked.Token).ConfigureAwait(false);
                    return result.Downloaded && result.Path is not null ? result.Path : null;
                }
                finally
                {
                    _stillSlots.Release();
                }
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try
            {
                _stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            try
            {
                Cache.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
