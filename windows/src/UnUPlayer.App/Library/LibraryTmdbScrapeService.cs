using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using UnUPlayer.App.Data;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Library;

/// <summary>
/// 本地番剧 TMDB 在线刮削：保守自动匹配、自动补全（TMDB 身份/头图/缺失海报与季海报）与手动匹配。
/// 自动补全不覆盖已有 Bangumi/本地元数据；手动匹配写回 TMDB 元数据并锁定手动匹配。
/// </summary>
public static class LibraryTmdbScrapeService
{
    public const int AutoMatchThreshold = 80;
    public const long AutoMatchFailureRetryMs = 7L * 24 * 60 * 60 * 1000;
    /// <summary>单季集照列表的刷新窗口：连载番剧照可能晚于刮削生成，超期后重新探测。</summary>
    public const long EpisodeStillRefreshMs = 7L * 24 * 60 * 60 * 1000;
    private const int MaxSearchQueries = 2;
    private static readonly Regex SeasonMarkerRegex = new(
        @"(?:第\s*[0-9一二三四五六七八九十百零〇两]+\s*[季期部]|season\s*\d+|(?<![a-z0-9])s\d+(?![a-z0-9]))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(100));
    private static readonly Regex EmptyWrapperRegex = new(
        @"\(\s*\)|（\s*）|【\s*】|\[\s*]",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(100));
    private static readonly Regex StandaloneYearRegex = new(
        @"(?<![\p{L}\p{N}])(19|20)\d{2}(?![\p{L}\p{N}])",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(100));
    private static readonly Regex WhitespaceRegex = new(
        @"\s+",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(100));

    /// <summary>自动补全：已有 TMDB 身份直接补全，否则按标题/年份保守匹配；只写 TMDB 身份与图片。</summary>
    public static async Task<LibraryTmdbScrapeOutcome> EnrichShowAsync(
        LibraryShowRecord show,
        ITmdbScrapeApi api,
        LibraryPosterCache posterCache,
        CancellationToken ct = default,
        bool uniqueAutoApply = false)
    {
        ArgumentNullException.ThrowIfNull(show);
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(posterCache);
        ct.ThrowIfCancellationRequested();
        try
        {
            var state = await Task.Run(() => SourcesStore.GetLibraryTmdbScrapeState(show.Id), ct).ConfigureAwait(false);
            if (state is null)
            {
                return new LibraryTmdbScrapeOutcome(
                    LibraryScrapeOutcomeKind.NotFound,
                    null,
                    "番剧记录已不存在",
                    false);
            }
            if (state.Locked)
            {
                return new LibraryTmdbScrapeOutcome(
                    LibraryScrapeOutcomeKind.Locked,
                    state.TmdbId,
                    "该番剧已锁定 TMDB 手动匹配，跳过自动补全",
                    false);
            }
            long? tmdbId = state.TmdbId is > 0 ? state.TmdbId : show.TmdbId is > 0 ? show.TmdbId : null;
            if (tmdbId is null)
            {
                var match = await FindAutoMatchAsync(api, show, ct, uniqueAutoApply).ConfigureAwait(false);
                if (match is null)
                {
                    await MarkAutoMatchFailedAsync(show.Id, ct).ConfigureAwait(false);
                    return new LibraryTmdbScrapeOutcome(
                        LibraryScrapeOutcomeKind.NoMatch,
                        null,
                        "未找到匹配的 TMDB 条目",
                        false);
                }
                tmdbId = match.TmdbId;
            }

            var details = await api.FetchTvDetailsAsync(tmdbId.Value, ct).ConfigureAwait(false);
            if (details is null)
            {
                await MarkAutoMatchFailedAsync(show.Id, ct).ConfigureAwait(false);
                return new LibraryTmdbScrapeOutcome(
                    LibraryScrapeOutcomeKind.NotFound,
                    tmdbId,
                    "TMDB 条目不存在",
                    false);
            }

            var artwork = await BuildArtworkAsync(show, api, posterCache, details, manual: false, ct)
                .ConfigureAwait(false);
            var write = await Task.Run(
                () => SourcesStore.ApplyLibraryTmdbEnrichmentChecked(
                    show.Id,
                    details.TmdbId,
                    artwork.PosterPath,
                    artwork.PosterUrl,
                    artwork.FanartPath,
                    artwork.SeasonPosters,
                    artwork.SeasonStills),
                ct).ConfigureAwait(false);
            if (write.Status == LibraryScrapeApplyStatus.NotFound)
            {
                return new LibraryTmdbScrapeOutcome(
                    LibraryScrapeOutcomeKind.NotFound,
                    details.TmdbId,
                    "番剧记录已不存在",
                    false);
            }
            if (write.Status == LibraryScrapeApplyStatus.Locked)
            {
                return new LibraryTmdbScrapeOutcome(
                    LibraryScrapeOutcomeKind.Locked,
                    details.TmdbId,
                    "该番剧已锁定 TMDB 手动匹配，未写入自动补全结果",
                    false);
            }
            var saved = write.Show!;
            var message = $"已补全 TMDB：{saved.Title}";
            if (artwork.PosterError is not null)
            {
                message += $"（{artwork.PosterError}，保留原海报）";
            }
            else if (artwork.PartialImageFailure)
            {
                message += "（部分图片下载失败）";
            }
            return new LibraryTmdbScrapeOutcome(
                LibraryScrapeOutcomeKind.Applied,
                details.TmdbId,
                message,
                artwork.PosterDownloaded);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (TmdbApiException ex)
        {
            return new LibraryTmdbScrapeOutcome(
                LibraryScrapeOutcomeKind.Failed,
                null,
                ex.Message,
                false);
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"TMDB 自动补全失败: {ex.GetType().Name}");
            return new LibraryTmdbScrapeOutcome(
                LibraryScrapeOutcomeKind.Failed,
                null,
                "TMDB 刮削失败",
                false);
        }
    }

    /// <summary>手动匹配：按 TMDB 条目 Id 拉取详情并写回完整元数据与图片，同时锁定手动匹配。</summary>
    public static async Task<LibraryTmdbScrapeOutcome> MatchShowAsync(
        LibraryShowRecord show,
        ITmdbScrapeApi api,
        LibraryPosterCache posterCache,
        long tmdbId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(show);
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(posterCache);
        if (tmdbId is <= 0 or > 10_000_000_000)
        {
            throw new ArgumentException("手动匹配需要有效的 TMDB 条目 Id", nameof(tmdbId));
        }
        ct.ThrowIfCancellationRequested();
        try
        {
            var details = await api.FetchTvDetailsAsync(tmdbId, ct).ConfigureAwait(false);
            if (details is null)
            {
                return new LibraryTmdbScrapeOutcome(
                    LibraryScrapeOutcomeKind.NotFound,
                    tmdbId,
                    "未找到该 TMDB 条目",
                    false);
            }

            var artwork = await BuildArtworkAsync(show, api, posterCache, details, manual: true, ct)
                .ConfigureAwait(false);
            var update = new LibraryTmdbScrapeUpdate(
                TmdbId: details.TmdbId,
                Title: details.Name,
                OriginalTitle: details.OriginalName,
                Year: LibraryScrapeService.ParseYear(details.FirstAirDate),
                Plot: details.Overview,
                Rating: details.VoteAverage,
                ReleaseDate: details.FirstAirDate,
                PosterPath: artwork.PosterPath,
                PosterUrl: artwork.PosterUrl,
                FanartPath: artwork.FanartPath,
                Genres: details.Genres);
            var write = await Task.Run(
                () => SourcesStore.ApplyLibraryTmdbScrapeChecked(show.Id, update, artwork.SeasonPosters, artwork.SeasonStills),
                ct).ConfigureAwait(false);
            if (write.Status == LibraryScrapeApplyStatus.NotFound)
            {
                return new LibraryTmdbScrapeOutcome(
                    LibraryScrapeOutcomeKind.NotFound,
                    tmdbId,
                    "番剧记录已不存在",
                    false);
            }
            if (write.Status == LibraryScrapeApplyStatus.Locked)
            {
                return new LibraryTmdbScrapeOutcome(
                    LibraryScrapeOutcomeKind.Locked,
                    tmdbId,
                    "该番剧已锁定手动匹配，未写入 TMDB 结果",
                    false);
            }
            var saved = write.Show!;
            var message = $"已匹配 TMDB：{saved.Title}";
            if (artwork.PosterError is not null)
            {
                message += $"（{artwork.PosterError}，保留原海报）";
            }
            else if (artwork.PosterPath is null)
            {
                message += "（无海报）";
            }
            else if (artwork.PartialImageFailure)
            {
                message += "（部分图片下载失败）";
            }
            return new LibraryTmdbScrapeOutcome(
                LibraryScrapeOutcomeKind.Applied,
                tmdbId,
                message,
                artwork.PosterDownloaded);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (TmdbApiException ex)
        {
            return new LibraryTmdbScrapeOutcome(
                LibraryScrapeOutcomeKind.Failed,
                null,
                ex.Message,
                false);
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"TMDB 手动匹配失败: {ex.GetType().Name}");
            return new LibraryTmdbScrapeOutcome(
                LibraryScrapeOutcomeKind.Failed,
                null,
                "TMDB 刮削失败",
                false);
        }
    }

    public static async Task<TmdbTvCandidate?> FindAutoMatchAsync(
        ITmdbScrapeApi api,
        LibraryShowRecord show,
        CancellationToken ct = default,
        bool uniqueAutoApply = false)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(show);
        var queries = BuildQueryTitles(show);
        if (queries.Count == 0) return null;
        var year = show.Year ?? LibraryScrapeService.ParseYear(show.ReleaseDate);
        var seen = new Dictionary<long, ScoredCandidate>();
        var rawById = new Dictionary<long, TmdbTvCandidate>();
        foreach (var query in queries)
        {
            ct.ThrowIfCancellationRequested();
            var results = await api.SearchTvAsync(query, year, ct).ConfigureAwait(false);
            foreach (var candidate in results)
            {
                if (candidate is null || candidate.TmdbId <= 0 || string.IsNullOrWhiteSpace(candidate.Name)) continue;
                rawById[candidate.TmdbId] = candidate;
                var score = ScoreCandidate(show, candidate);
                if (score <= 0) continue;
                if (!seen.TryGetValue(candidate.TmdbId, out var existing) || score > existing.Score)
                {
                    seen[candidate.TmdbId] = new ScoredCandidate(candidate, score);
                }
            }
            var best = SelectUniqueBest(seen.Values);
            if (best is not null) return best;
        }
        if (uniqueAutoApply && rawById.Count == 1)
        {
            var only = rawById.Values.First();
            var candidateYear = LibraryScrapeService.ParseYear(only.FirstAirDate);
            if (year is null || candidateYear is null || year == candidateYear) return only;
        }
        return null;
    }

    internal static IReadOnlyList<string> BuildQueryTitles(LibraryShowRecord show)
    {
        var result = new List<string>();
        foreach (var raw in new[] { show.OriginalTitle, show.Title, show.FolderName })
        {
            var cleaned = CleanSearchKeyword(raw);
            if (cleaned.Length == 0) continue;
            if (result.Contains(cleaned, StringComparer.OrdinalIgnoreCase)) continue;
            result.Add(cleaned);
            if (result.Count >= MaxSearchQueries) break;
        }
        return result;
    }

    internal static string CleanSearchKeyword(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var text = raw.Normalize(NormalizationForm.FormKC);
        try
        {
            text = SeasonMarkerRegex.Replace(text, " ");
            text = StandaloneYearRegex.Replace(text, " ");
            text = EmptyWrapperRegex.Replace(text, " ");
            text = WhitespaceRegex.Replace(text, " ");
        }
        catch (RegexMatchTimeoutException)
        {
            // 超过正则预算时按原文清理空白与分隔符。
        }
        return text.Trim().Trim('-', '_', ':', '：', '·', '/', '\\').Trim();
    }

    internal static int ScoreCandidate(LibraryShowRecord show, TmdbTvCandidate candidate)
    {
        if (candidate.TmdbId <= 0 || string.IsNullOrWhiteSpace(candidate.Name)) return 0;
        var queryTitles = new List<string>();
        foreach (var value in new[]
                 {
                     show.OriginalTitle,
                     show.Title,
                     show.FolderName,
                     CleanSearchKeyword(show.OriginalTitle),
                     CleanSearchKeyword(show.Title),
                     CleanSearchKeyword(show.FolderName),
                 })
        {
            var trimmed = (value ?? string.Empty).Trim();
            if (trimmed.Length == 0) continue;
            if (!queryTitles.Contains(trimmed, StringComparer.OrdinalIgnoreCase)) queryTitles.Add(trimmed);
        }
        var candidateTitles = new[] { candidate.Name, candidate.OriginalName }
            .Select(value => (value ?? string.Empty).Trim())
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (queryTitles.Count == 0 || candidateTitles.Count == 0) return 0;
        var score = 0;
        foreach (var query in queryTitles)
        {
            var queryExact = LibraryScrapeService.NormalizeTitle(query, stripSeasonMarkers: false);
            var queryBase = LibraryScrapeService.NormalizeTitle(query, stripSeasonMarkers: true);
            if (queryExact.Length == 0 && queryBase.Length == 0) continue;
            foreach (var title in candidateTitles)
            {
                var candidateExact = LibraryScrapeService.NormalizeTitle(title, stripSeasonMarkers: false);
                var candidateBase = LibraryScrapeService.NormalizeTitle(title, stripSeasonMarkers: true);
                if (queryExact.Length > 0 && queryExact == candidateExact)
                {
                    score = Math.Max(score, 100);
                    continue;
                }
                if (queryBase.Length >= 2 && queryBase == candidateBase)
                {
                    score = Math.Max(score, 80);
                    continue;
                }
                if (queryBase.Length >= 3 && candidateBase.Length >= 3 &&
                    (queryBase.Contains(candidateBase, StringComparison.Ordinal) ||
                     candidateBase.Contains(queryBase, StringComparison.Ordinal)))
                {
                    score = Math.Max(score, 55);
                }
            }
        }
        if (score <= 0) return 0;
        // 标题仅“互相包含”（55 分）绝不参与自动匹配，不叠加年份加成以免越阈。
        if (score < AutoMatchThreshold) return score;
        var showYear = show.Year ?? LibraryScrapeService.ParseYear(show.ReleaseDate);
        var candidateYear = LibraryScrapeService.ParseYear(candidate.FirstAirDate);
        if (showYear is int localYear && candidateYear is int remoteYear)
        {
            var diff = Math.Abs(localYear - remoteYear);
            if (diff > 1) return 0;
            score += diff == 0 ? 20 : 5;
        }
        return score;
    }

    private static async Task<ArtworkResult> BuildArtworkAsync(
        LibraryShowRecord show,
        ITmdbScrapeApi api,
        LibraryPosterCache posterCache,
        TmdbTvDetails details,
        bool manual,
        CancellationToken ct)
    {
        var tvPosterPath = details.PosterPath;
        var backdropPath = details.BackdropPath;
        var partialImageFailure = false;
        var shouldDownloadPoster = manual || string.IsNullOrWhiteSpace(show.PosterPath);
        var shouldDownloadBackdrop = manual ||
            !LocalLibraryScanner.IsLocalFanartPath(show.SourceKind, show.ShowPath, show.FanartPath);
        if (shouldDownloadPoster || shouldDownloadBackdrop)
        {
            try
            {
                var images = await api.FetchTvImagePathsAsync(details.TmdbId, ct).ConfigureAwait(false);
                tvPosterPath = images.PosterPath ?? tvPosterPath;
                backdropPath = images.BackdropPath ?? backdropPath;
            }
            catch (TmdbApiException)
            {
                // 图片列表失败时回落到详情自带的海报/头图路径，不单独视为部分失败。
            }
        }

        string? localPosterPath = null;
        string? posterUrl = null;
        string? posterError = null;
        var posterDownloaded = false;
        if (shouldDownloadPoster && TryBuildImageUrl(api, tvPosterPath, "w500", out var builtPosterUrl))
        {
            posterUrl = builtPosterUrl;
            var downloaded = await DownloadSafelyAsync(
                () => posterCache.DownloadTmdbPosterAsync(details.TmdbId, builtPosterUrl, ct),
                ct).ConfigureAwait(false);
            localPosterPath = downloaded.Path;
            posterDownloaded = downloaded.Downloaded;
            if (!downloaded.Downloaded) posterError = downloaded.Error ?? "海报下载失败";
        }

        string? localFanartPath = null;
        if (shouldDownloadBackdrop && TryBuildImageUrl(api, backdropPath, "w1280", out var builtBackdropUrl))
        {
            var downloaded = await DownloadSafelyAsync(
                () => posterCache.DownloadTmdbBackdropAsync(details.TmdbId, builtBackdropUrl, ct),
                ct).ConfigureAwait(false);
            localFanartPath = downloaded.Path;
            if (!downloaded.Downloaded) partialImageFailure = true;
        }

        var seasonPosters = new List<LibraryTmdbSeasonPosterUpdate>();
        var seasonStills = new List<LibraryTmdbSeasonStillsUpdate>();
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var season in show.Seasons)
        {
            ct.ThrowIfCancellationRequested();
            var seasonNumber = season.SeasonNumber;
            if (seasonNumber is < 0 or > 99) continue;
            var shouldPoster = manual || string.IsNullOrWhiteSpace(season.SeasonPosterPath);
            var shouldStills = ShouldFetchSeasonStills(season, manual, nowMs);
            if (!shouldPoster && !shouldStills) continue;
            TmdbSeasonImages seasonImages;
            try
            {
                seasonImages = await api.FetchSeasonImagesAsync(details.TmdbId, seasonNumber, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (TmdbApiException)
            {
                partialImageFailure = true;
                continue;
            }
            if (shouldPoster && TryBuildImageUrl(api, seasonImages.PosterPath, "w500", out var seasonPosterUrl))
            {
                var downloaded = await DownloadSafelyAsync(
                    () => posterCache.DownloadTmdbSeasonPosterAsync(details.TmdbId, seasonNumber, seasonPosterUrl, ct),
                    ct).ConfigureAwait(false);
                if (downloaded.Downloaded && downloaded.Path is not null)
                {
                    seasonPosters.Add(new LibraryTmdbSeasonPosterUpdate(seasonNumber, downloaded.Path));
                }
                else
                {
                    partialImageFailure = true;
                }
            }
            if (!shouldStills) continue;
            var updates = new List<LibraryTmdbEpisodeStillUpdate>(season.Episodes.Count);
            var sameTmdbId = show.TmdbId == details.TmdbId;
            foreach (var episode in season.Episodes)
            {
                ct.ThrowIfCancellationRequested();
                if (episode.EpisodeNumber is < 0 or > 99_999) continue;
                // 本地 NFO/源端集照优先，已有集照的集不再下载在线剧照，也不改动其字段。
                if (show.SourceKind == "local" && !string.IsNullOrWhiteSpace(episode.ThumbPath)) continue;
                if (sameTmdbId && HasReusableStill(episode))
                {
                    updates.Add(new LibraryTmdbEpisodeStillUpdate(episode.EpisodeNumber, episode.TmdbStillPath));
                    continue;
                }
                if (!seasonImages.StillPaths.TryGetValue(episode.EpisodeNumber, out var still) ||
                    !TryBuildImageUrl(api, still, "w500", out var stillUrl))
                {
                    updates.Add(new LibraryTmdbEpisodeStillUpdate(episode.EpisodeNumber, null));
                    continue;
                }
                var stillDownload = await DownloadSafelyAsync(
                    () => posterCache.DownloadTmdbEpisodeStillAsync(
                        details.TmdbId, seasonNumber, episode.EpisodeNumber, stillUrl, ct),
                    ct).ConfigureAwait(false);
                if (stillDownload.Downloaded && stillDownload.Path is not null)
                {
                    updates.Add(new LibraryTmdbEpisodeStillUpdate(episode.EpisodeNumber, stillDownload.Path));
                }
                else
                {
                    updates.Add(new LibraryTmdbEpisodeStillUpdate(episode.EpisodeNumber, null));
                    partialImageFailure = true;
                }
            }
            seasonStills.Add(new LibraryTmdbSeasonStillsUpdate(seasonNumber, nowMs, updates));
        }

        return new ArtworkResult(
            localPosterPath,
            posterUrl,
            localFanartPath,
            seasonPosters,
            seasonStills,
            posterDownloaded,
            posterError,
            partialImageFailure);
    }

    /// <summary>存在非零 Bangumi 集号偏移的季不做同号映射，避免把 TMDB 剧照错配到先行篇/分段集。</summary>
    private static bool IsStillMappingSafe(LibrarySeasonRecord season) =>
        season.SeasonNumber is >= 0 and <= 99 && season.BangumiLinkOffset == 0;

    private static bool ShouldFetchSeasonStills(LibrarySeasonRecord season, bool manual, long nowMs)
    {
        if (season.Episodes.Count == 0 || !IsStillMappingSafe(season)) return false;
        if (manual || season.TmdbStillCheckedAtMs <= 0) return true;
        return nowMs <= season.TmdbStillCheckedAtMs ||
            nowMs - season.TmdbStillCheckedAtMs >= EpisodeStillRefreshMs;
    }

    private static bool HasReusableStill(LibraryEpisodeRecord episode)
    {
        if (string.IsNullOrWhiteSpace(episode.TmdbStillPath)) return false;
        try
        {
            var file = new FileInfo(episode.TmdbStillPath);
            return file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0 &&
                file.Length is > 0 and <= LibraryPosterCache.MaxPosterBytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static async Task<LibraryPosterDownloadResult> DownloadSafelyAsync(
        Func<Task<LibraryPosterDownloadResult>> action,
        CancellationToken ct)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) throw;
            AppLog.Warn($"下载 TMDB 图片失败: {ex.GetType().Name}");
            return new LibraryPosterDownloadResult(null, false, "海报下载失败");
        }
    }

    private static bool TryBuildImageUrl(ITmdbScrapeApi api, string? path, string size, out string url)
    {
        url = string.Empty;
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            url = api.ImageUrl(path, size);
            return !string.IsNullOrWhiteSpace(url);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static async Task MarkAutoMatchFailedAsync(string showId, CancellationToken ct)
    {
        await Task.Run(
            () => SourcesStore.MarkLibraryTmdbAutoMatchFailed(
                showId,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
            ct).ConfigureAwait(false);
    }

    private static TmdbTvCandidate? SelectUniqueBest(IEnumerable<ScoredCandidate> candidates)
    {
        var eligible = candidates
            .Where(item => item.Score >= AutoMatchThreshold)
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Candidate.TmdbId)
            .ToList();
        if (eligible.Count == 0) return null;
        if (eligible.Count > 1 && eligible[1].Score == eligible[0].Score) return null;
        return eligible[0].Candidate;
    }

    private sealed record ScoredCandidate(TmdbTvCandidate Candidate, int Score);

    private sealed record ArtworkResult(
        string? PosterPath,
        string? PosterUrl,
        string? FanartPath,
        IReadOnlyList<LibraryTmdbSeasonPosterUpdate> SeasonPosters,
        IReadOnlyList<LibraryTmdbSeasonStillsUpdate> SeasonStills,
        bool PosterDownloaded,
        string? PosterError,
        bool PartialImageFailure);
}
