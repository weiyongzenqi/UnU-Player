using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using UnUPlayer.App.Data;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Library;

/// <summary>
/// 本地番剧在线刮削编排：按标题/年份/集数保守匹配 Bangumi 条目，下载海报到本地缓存并写回 library.db。
/// 自动匹配接受规范化标题精确命中（含去除季标记后的精确命中），开启唯一结果自动应用时也接受年份相符的单一候选；
/// 存在并列候选时放弃等待手动匹配。
/// </summary>
public static class LibraryScrapeService
{
    private const int AutoMatchThreshold = 80;
    private const int MaxSearchQueries = 2;
    private const int SearchLimit = 10;
    private static readonly Regex SeasonMarkerRegex = new(
        @"(?:第\s*[0-9一二三四五六七八九十百零〇两]+\s*[季期部]|season\s*\d+|(?<![a-z0-9])s\d+(?![a-z0-9]))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(100));

    public static async Task<BangumiScrapeSubject?> FindAutoMatchAsync(
        IBangumiScrapeApi api,
        LibraryShowRecord show,
        CancellationToken ct = default,
        bool uniqueAutoApply = false)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(show);
        var queries = BuildQueryTitles(show);
        if (queries.Count == 0) return null;
        var seen = new Dictionary<long, ScoredCandidate>();
        var rawById = new Dictionary<long, BangumiScrapeSubject>();
        foreach (var query in queries)
        {
            ct.ThrowIfCancellationRequested();
            var results = await api.SearchAsync(query, SearchLimit, ct).ConfigureAwait(false);
            foreach (var candidate in results)
            {
                if (candidate is null || candidate.SubjectId <= 0 || string.IsNullOrWhiteSpace(candidate.Title)) continue;
                rawById[candidate.SubjectId] = candidate;
                var score = ScoreCandidate(show, candidate);
                if (score <= 0) continue;
                if (!seen.TryGetValue(candidate.SubjectId, out var existing) || score > existing.Score)
                {
                    seen[candidate.SubjectId] = new ScoredCandidate(candidate, score);
                }
            }
            var best = SelectUniqueBest(seen.Values);
            if (best is not null) return best;
        }
        if (uniqueAutoApply && rawById.Count == 1)
        {
            var only = rawById.Values.First();
            if (YearCompatible(show, ParseYear(only.Date))) return only;
        }
        return null;
    }

    public static async Task<LibraryScrapeOutcome> ScrapeShowAsync(
        LibraryShowRecord show,
        IBangumiScrapeApi api,
        LibraryPosterCache posterCache,
        bool manual,
        long? manualSubjectId = null,
        CancellationToken ct = default,
        bool uniqueAutoApply = false)
    {
        ArgumentNullException.ThrowIfNull(show);
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(posterCache);
        if (manual && (manualSubjectId is null or <= 0))
        {
            throw new ArgumentException("手动匹配需要有效的 Bangumi 条目 Id", nameof(manualSubjectId));
        }
        if (!manual && show.MatchLocked)
        {
            return new LibraryScrapeOutcome(
                LibraryScrapeOutcomeKind.Locked,
                show.BangumiSubjectId,
                "该番剧已锁定手动匹配，跳过自动刮削",
                false);
        }
        ct.ThrowIfCancellationRequested();
        try
        {
            BangumiScrapeSubject? subject;
            if (manual)
            {
                subject = await api.GetSubjectAsync(manualSubjectId!.Value, ct).ConfigureAwait(false);
                if (subject is null)
                {
                    return new LibraryScrapeOutcome(
                        LibraryScrapeOutcomeKind.NotFound,
                        manualSubjectId,
                        "未找到该 Bangumi 条目",
                        false);
                }
            }
            else
            {
                var match = await FindAutoMatchAsync(api, show, ct, uniqueAutoApply).ConfigureAwait(false);
                if (match is null)
                {
                    return new LibraryScrapeOutcome(
                        LibraryScrapeOutcomeKind.NoMatch,
                        null,
                        "未找到匹配的 Bangumi 条目",
                        false);
                }
                subject = await api.GetSubjectAsync(match.SubjectId, ct).ConfigureAwait(false);
                if (subject is null)
                {
                    return new LibraryScrapeOutcome(
                        LibraryScrapeOutcomeKind.NotFound,
                        match.SubjectId,
                        "Bangumi 条目不存在",
                        false);
                }
            }

            var poster = await DownloadPosterAsync(posterCache, subject, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var update = new LibraryScrapeUpdate(
                BangumiSubjectId: subject.SubjectId,
                Title: subject.Title,
                OriginalTitle: subject.OriginalTitle,
                Year: ParseYear(subject.Date),
                Plot: subject.Summary,
                Rating: subject.Rating,
                ReleaseDate: subject.Date,
                PosterPath: poster.Path,
                PosterUrl: subject.PosterUrl,
                Genres: subject.Tags,
                Studios: subject.Studios,
                ManualMatch: manual);
            var write = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                return SourcesStore.ApplyLibraryScrapeChecked(show.Id, update);
            }, ct).ConfigureAwait(false);
            if (write.Status == LibraryScrapeApplyStatus.NotFound)
            {
                return new LibraryScrapeOutcome(
                    LibraryScrapeOutcomeKind.NotFound,
                    subject.SubjectId,
                    "番剧记录已不存在",
                    poster.Downloaded);
            }
            if (write.Status == LibraryScrapeApplyStatus.Locked)
            {
                return new LibraryScrapeOutcome(
                    LibraryScrapeOutcomeKind.Locked,
                    subject.SubjectId,
                    "该番剧已锁定手动匹配，未写入自动刮削结果",
                    false);
            }
            var saved = write.Show!;
            var message = $"已匹配：{saved.Title}";
            if (poster.Error is not null) message += $"（{poster.Error}，保留原海报）";
            else if (!poster.Downloaded && string.IsNullOrWhiteSpace(subject.PosterUrl)) message += "（无海报）";
            return new LibraryScrapeOutcome(
                LibraryScrapeOutcomeKind.Applied,
                subject.SubjectId,
                message,
                poster.Downloaded);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (BangumiApiException ex)
        {
            return new LibraryScrapeOutcome(LibraryScrapeOutcomeKind.Failed, null, ex.Message, false);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"在线刮削失败: {ex.GetType().Name}");
            return new LibraryScrapeOutcome(LibraryScrapeOutcomeKind.Failed, null, "在线刮削失败", false);
        }
    }

    internal static IReadOnlyList<string> BuildQueryTitles(LibraryShowRecord show)
    {
        var result = new List<string>();
        foreach (var raw in new[] { show.OriginalTitle, show.Title, show.FolderName })
        {
            var trimmed = (raw ?? string.Empty).Trim();
            if (trimmed.Length == 0) continue;
            if (result.Contains(trimmed, StringComparer.OrdinalIgnoreCase)) continue;
            result.Add(trimmed);
            if (result.Count >= MaxSearchQueries) break;
        }
        return result;
    }

    internal static int ScoreCandidate(LibraryShowRecord show, BangumiScrapeSubject candidate)
    {
        if (candidate.SubjectId <= 0 || string.IsNullOrWhiteSpace(candidate.Title)) return 0;
        var queryTitles = new[] { show.OriginalTitle, show.Title, show.FolderName }
            .Select(value => (value ?? string.Empty).Trim())
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var candidateTitles = new[] { candidate.Title, candidate.OriginalTitle }
            .Select(value => (value ?? string.Empty).Trim())
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (queryTitles.Count == 0 || candidateTitles.Count == 0) return 0;
        var score = 0;
        foreach (var query in queryTitles)
        {
            var queryExact = NormalizeTitle(query, stripSeasonMarkers: false);
            var queryBase = NormalizeTitle(query, stripSeasonMarkers: true);
            if (queryExact.Length == 0 && queryBase.Length == 0) continue;
            foreach (var title in candidateTitles)
            {
                var candidateExact = NormalizeTitle(title, stripSeasonMarkers: false);
                var candidateBase = NormalizeTitle(title, stripSeasonMarkers: true);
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
        // 标题仅“互相包含”（55 分）绝不参与自动匹配，不叠加年份/集数加成以免越阈。
        if (score < AutoMatchThreshold) return score;
        var showYear = show.Year ?? ParseYear(show.ReleaseDate);
        var candidateYear = ParseYear(candidate.Date);
        if (showYear is int localYear && candidateYear is int remoteYear)
        {
            var diff = Math.Abs(localYear - remoteYear);
            if (diff > 1) return 0;
            score += diff == 0 ? 20 : 5;
        }
        var localEpisodes = show.Seasons.Sum(season => season.Episodes.Count);
        if (localEpisodes > 0 && candidate.EpisodeCount is int remoteEpisodes && remoteEpisodes > 0 &&
            localEpisodes == remoteEpisodes)
        {
            score += 10;
        }
        return score;
    }

    private static bool YearCompatible(LibraryShowRecord show, int? candidateYear)
    {
        var localYear = show.Year ?? ParseYear(show.ReleaseDate);
        return localYear is null || candidateYear is null || localYear == candidateYear;
    }

    internal static int? ParseYear(string? date)
    {
        if (string.IsNullOrWhiteSpace(date)) return null;
        var trimmed = date.Trim();
        if (trimmed.Length < 4) return null;
        if (!int.TryParse(trimmed[..4], NumberStyles.None, CultureInfo.InvariantCulture, out var year)) return null;
        return year is >= 1800 and <= 2200 ? year : null;
    }

    internal static string NormalizeTitle(string? value, bool stripSeasonMarkers)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var text = value.Normalize(NormalizationForm.FormKC);
        if (stripSeasonMarkers)
        {
            try
            {
                text = SeasonMarkerRegex.Replace(text, " ");
            }
            catch (RegexMatchTimeoutException)
            {
                // 极端输入超过正则预算时按原文继续做字符归一。
            }
        }
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (!char.IsLetterOrDigit(ch)) continue;
            builder.Append(char.ToLowerInvariant(ch));
        }
        return builder.ToString();
    }

    private static BangumiScrapeSubject? SelectUniqueBest(IEnumerable<ScoredCandidate> candidates)
    {
        var eligible = candidates
            .Where(item => item.Score >= AutoMatchThreshold)
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Subject.SubjectId)
            .ToList();
        if (eligible.Count == 0) return null;
        if (eligible.Count > 1 && eligible[1].Score == eligible[0].Score) return null;
        return eligible[0].Subject;
    }

    private static async Task<LibraryPosterDownloadResult> DownloadPosterAsync(
        LibraryPosterCache posterCache,
        BangumiScrapeSubject subject,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(subject.PosterUrl))
        {
            return new LibraryPosterDownloadResult(null, false, null);
        }
        try
        {
            return await posterCache.DownloadAsync(subject.SubjectId, subject.PosterUrl, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"下载番剧海报失败: {ex.GetType().Name}");
            return new LibraryPosterDownloadResult(null, false, "海报下载失败");
        }
    }

    private sealed record ScoredCandidate(BangumiScrapeSubject Subject, int Score);
}
