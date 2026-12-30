using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using UnUPlayer.App.Media;

namespace UnUPlayer.App.Danmaku;

public enum DanmakuMatchMethod
{
    BangumiDatabase,
    DandanplayDatabase,
    TmdbDatabase,
    TmdbPath,
    TmdbQuick,
    Hash,
    FilenameSearch,
    Manual,
    None,
}

/// <summary>弹幕匹配配置：按顺序尝试启用的方式；空列表表示用户显式全部禁用。</summary>
public sealed record DanmakuMatchConfig(
    IReadOnlyList<DanmakuMatchMethod> MatchOrder,
    string TmdbIdPattern = DanmakuMatcher.DefaultTmdbIdPattern);

/// <summary>弹幕匹配结果：episodeId 拉取弹幕，shift 为弹弹play 返回的时间偏移秒数。</summary>
public sealed record DanmakuMatchResult(
    long EpisodeId,
    long AnimeId,
    string AnimeTitle,
    string EpisodeTitle,
    int Shift,
    DanmakuMatchMethod MatchMethod = DanmakuMatchMethod.None)
{
    // 只在服务端首次匹配后携带。缓存命中时不续期，且等弹幕可用后才写入索引。
    internal string? NewHashKey { get; init; }
}

/// <summary>
/// 弹幕匹配协调器：支持 TMDB 结构化 ID/路径正则、文件哈希与文件名搜索回落；
/// 季号按标题明确季标保守仲裁，集内定位支持权威集号、偏移换算、条目内顺序号与文件名提取。
/// 网络异常通过本次匹配的回调记录，继续尝试其他启用方式，取消向上传播。
/// </summary>
public sealed class DanmakuMatcher
{
    public const string DefaultTmdbIdPattern = @"tmdb(id)?[=-](\d+)";
    public const int MaxTmdbPatternLength = 64;
    public const string DefaultMatchOrderText = "TMDB_DATABASE,TMDB_PATH,HASH";
    private const int MaxTmdbInputLength = 256;
    private const int MaxBangumiSearchKeywords = 3;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "mkv", "mp4", "avi", "ts", "m2ts", "webm", "flv", "mov", "wmv", "rmvb", "rm", "m4v", "mpg", "mpeg", "3gp",
    };
    private static readonly Regex BracketedRegex = new(@"\[[^\]]*\]|【[^】]*】", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex QualityRegex = new(@"(?i)\d{3,4}p|\b4k\b|\b\d{2,3}fps\b", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex EpisodeMarkerRegex = new(
        @"(?i)S\d{1,2}\s*E\d{1,3}|\bEP?\s*\d{1,3}\b|第\s*\d{1,3}\s*[话話集]|[-\s]\d{1,3}\b",
        RegexOptions.CultureInvariant,
        RegexTimeout);
    private static readonly Regex SeparatorRegex = new(@"[-_·]", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex SeasonPattern1 = new(@"(?i)\bseason\s*[-_. ]*(\d{1,2})\b", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex SeasonPattern2 = new(@"(?i)\b(\d{1,2})(?:st|nd|rd|th)\s+season\b", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex SeasonPattern3 = new(@"(?i)(?:^|[\s._-])s(\d{1,2})(?:$|[\s._-])", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex SeasonPattern4 = new(@"第\s*(\d{1,2})\s*[季期]", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex ChineseSeasonRegex = new(@"第\s*([一二三四五六七八九十两]{1,3})\s*[季期]", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex LooseShortSeasonRegex = new(@"(?i)\bs\s*(\d{1,2})\b", RegexOptions.CultureInvariant, RegexTimeout);

    private readonly DandanplayClient _api;
    private readonly DanmakuCache? _cache;
    internal Action<DanmakuLoadFailure>? ReportFailure { get; init; }

    public DanmakuMatcher(DandanplayClient api, DanmakuCache? cache = null)
    {
        ArgumentNullException.ThrowIfNull(api);
        _api = api;
        _cache = cache;
    }

    public static IReadOnlyList<DanmakuMatchMethod> ParseMatchOrder(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var result = new List<DanmakuMatchMethod>();
        foreach (var part in text.Split([',', ';', '|', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            DanmakuMatchMethod? parsed = part.Trim().Replace("_", string.Empty).ToUpperInvariant() switch
            {
                "TMDBDATABASE" => DanmakuMatchMethod.TmdbDatabase,
                "TMDBPATH" => DanmakuMatchMethod.TmdbPath,
                "HASH" => DanmakuMatchMethod.Hash,
                "FILENAMESEARCH" => DanmakuMatchMethod.FilenameSearch,
                _ => null,
            };
            if (parsed is not null && !result.Contains(parsed.Value)) result.Add(parsed.Value);
        }
        return result;
    }

    public async Task<DanmakuMatchResult?> MatchAsync(
        string fileName,
        string urlOrPath,
        DanmakuMatchConfig config,
        Func<CancellationToken, Task<(long FileSize, string FileHash)?>>? hashProvider = null,
        long? databaseTmdbId = null,
        int? seasonHint = null,
        int? episodeHint = null,
        int? episodeOrdinalHint = null,
        long bangumiEpisodeOffset = 0,
        bool preferHash = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        var byPriority = await MatchByPriorityAsync(
            fileName,
            urlOrPath,
            config,
            hashProvider,
            databaseTmdbId,
            seasonHint,
            episodeHint,
            episodeOrdinalHint,
            bangumiEpisodeOffset,
            preferHash,
            ct).ConfigureAwait(false);
        if (byPriority is not null) return byPriority;
        if (preferHash) return null;
        return await MatchByFileNameAsync(fileName, ct).ConfigureAwait(false);
    }

    public async Task<DanmakuMatchResult?> MatchByPriorityAsync(
        string fileName,
        string urlOrPath,
        DanmakuMatchConfig config,
        Func<CancellationToken, Task<(long FileSize, string FileHash)?>>? hashProvider = null,
        long? databaseTmdbId = null,
        int? seasonHint = null,
        int? episodeHint = null,
        int? episodeOrdinalHint = null,
        long bangumiEpisodeOffset = 0,
        bool preferHash = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (preferHash)
        {
            if (hashProvider is null) return null;
            var hashOnly = await TryHashMatchAsync(hashProvider, fileName, ct).ConfigureAwait(false);
            return hashOnly;
        }
        var season = seasonHint ?? EpisodeNumberExtractor.ExtractSeason(fileName);
        foreach (var method in config.MatchOrder)
        {
            switch (method)
            {
                case DanmakuMatchMethod.TmdbDatabase:
                    if (databaseTmdbId is long databaseId && databaseId > 0)
                    {
                        var matchedDatabase = await MatchByTmdbAsync(
                            databaseId,
                            fileName,
                            season,
                            episodeHint,
                            episodeOrdinalHint,
                            bangumiEpisodeOffset,
                            DanmakuMatchMethod.TmdbDatabase,
                            ct).ConfigureAwait(false);
                        if (matchedDatabase is not null) return matchedDatabase;
                    }
                    break;
                case DanmakuMatchMethod.TmdbPath:
                    var pathTmdbId = ExtractTmdbId(urlOrPath, config.TmdbIdPattern);
                    var databaseWillTry = config.MatchOrder.Contains(DanmakuMatchMethod.TmdbDatabase);
                    if (pathTmdbId is long pathId &&
                        (pathId != databaseTmdbId || !databaseWillTry))
                    {
                        var matchedPath = await MatchByTmdbAsync(
                            pathId,
                            fileName,
                            season,
                            episodeHint,
                            episodeOrdinalHint,
                            bangumiEpisodeOffset,
                            DanmakuMatchMethod.TmdbPath,
                            ct).ConfigureAwait(false);
                        if (matchedPath is not null) return matchedPath;
                    }
                    break;
                case DanmakuMatchMethod.Hash:
                    if (hashProvider is not null)
                    {
                        var matchedHash = await TryHashMatchAsync(hashProvider, fileName, ct).ConfigureAwait(false);
                        if (matchedHash is not null) return matchedHash;
                    }
                    break;
            }
        }
        return null;
    }

    public async Task<DanmakuMatchResult?> MatchByTmdbAsync(
        long tmdbId,
        string fileName,
        int? season,
        int? episodeHint = null,
        int? episodeOrdinalHint = null,
        long bangumiEpisodeOffset = 0,
        DanmakuMatchMethod matchMethod = DanmakuMatchMethod.TmdbQuick,
        CancellationToken ct = default)
    {
        if (tmdbId <= 0) return null;
        var search = await TryCallAsync(() => _api.SearchEpisodesByTmdbAsync(tmdbId, ct), ct).ConfigureAwait(false);
        if (search is null) return null;
        var anime = SelectAnimeForSeason(search.Animes, season);
        var hasSeriesOffset = bangumiEpisodeOffset != 0;
        if (anime is not null)
        {
            var located = await LocateEpisodeAsync(
                anime.AnimeId,
                fileName,
                episodeHint,
                episodeOrdinalHint,
                bangumiEpisodeOffset,
                allowReverseOffset: false,
                allowFileNameFallback: !hasSeriesOffset,
                ct).ConfigureAwait(false);
            if (located is not null)
            {
                return new DanmakuMatchResult(
                    located.EpisodeId,
                    anime.AnimeId,
                    anime.AnimeTitle,
                    located.EpisodeTitle,
                    0,
                    matchMethod);
            }
        }
        if (episodeHint is null || bangumiEpisodeOffset == 0) return null;
        var candidate = await LocateCoveringAnimeAsync(
            search.Animes,
            anime?.AnimeId,
            episodeHint.Value,
            bangumiEpisodeOffset,
            ct).ConfigureAwait(false);
        if (candidate is null) return null;
        var fallback = await LocateEpisodeAsync(
            candidate.AnimeId,
            fileName,
            episodeHint,
            episodeOrdinalHint: null,
            bangumiEpisodeOffset,
            allowReverseOffset: true,
            allowFileNameFallback: true,
            ct).ConfigureAwait(false);
        if (fallback is null) return null;
        return new DanmakuMatchResult(
            fallback.EpisodeId,
            candidate.AnimeId,
            candidate.AnimeTitle,
            fallback.EpisodeTitle,
            0,
            matchMethod);
    }

    public async Task<DanmakuMatchResult?> MatchByAnimeIdAsync(
        long animeId,
        string fileName,
        int? episodeHint = null,
        int? episodeOrdinalHint = null,
        long bangumiEpisodeOffset = 0,
        DanmakuMatchMethod matchMethod = DanmakuMatchMethod.DandanplayDatabase,
        CancellationToken ct = default)
    {
        if (animeId <= 0) return null;
        var bangumi = await TryGetBangumiAsync(animeId, ct).ConfigureAwait(false);
        if (bangumi is null || bangumi.AnimeId <= 0 || bangumi.AnimeId != animeId) return null;
        var episode = LocateEpisode(
            bangumi.Episodes,
            fileName,
            episodeHint,
            episodeOrdinalHint,
            bangumiEpisodeOffset,
            allowReverseOffset: false,
            allowFileNameFallback: bangumiEpisodeOffset == 0);
        if (episode is null) return null;
        return new DanmakuMatchResult(
            episode.EpisodeId,
            animeId,
            bangumi.AnimeTitle,
            episode.EpisodeTitle,
            0,
            matchMethod);
    }

    public async Task<long?> ResolveAnimeIdByBangumiSubjectAsync(
        long subjectId,
        IReadOnlyList<string> keywords,
        int? seasonHint = null,
        CancellationToken ct = default)
    {
        if (subjectId <= 0 || keywords is null) return null;
        var candidates = new Dictionary<long, DandanplayAnimeSummary>();
        var normalizedKeywords = keywords
            .Select(item => (item ?? string.Empty).Trim())
            .Where(item => item.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxBangumiSearchKeywords)
            .ToList();
        foreach (var keyword in normalizedKeywords)
        {
            var search = await TryCallAsync(() => _api.SearchAnimeAsync(keyword, ct), ct).ConfigureAwait(false);
            if (search is null) continue;
            foreach (var anime in search.Animes)
            {
                if (anime.AnimeId > 0) candidates.TryAdd(anime.AnimeId, anime);
            }
        }
        if (candidates.Count == 0) return null;
        var bridged = candidates.Values
            .Where(item => long.TryParse(item.BangumiId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
                id == subjectId)
            .ToList();
        if (bridged.Count == 1) return bridged[0].AnimeId;
        var forArbitration = candidates.Values
            .Select(item => new DandanplayAnime(item.AnimeId, item.AnimeTitle, item.Type, []))
            .ToList();
        return SelectAnimeForSeason(forArbitration, seasonHint)?.AnimeId;
    }

    public static long? ExtractTmdbId(string? urlOrPath, string? pattern)
    {
        if (string.IsNullOrWhiteSpace(urlOrPath) || string.IsNullOrWhiteSpace(pattern)) return null;
        if (pattern.Length > MaxTmdbPatternLength) return null;
        try
        {
            var regex = new Regex(
                pattern,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
                RegexTimeout);
            var input = urlOrPath.Length > MaxTmdbInputLength ? urlOrPath[..MaxTmdbInputLength] : urlOrPath;
            var match = regex.Match(input);
            if (!match.Success) return null;
            for (var i = match.Groups.Count - 1; i >= 1; i--)
            {
                var value = match.Groups[i].Value;
                if (value.Length == 0) continue;
                if (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
                {
                    return id;
                }
                return null;
            }
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    public static bool IsValidTmdbMatchPattern(string? pattern)
    {
        if (string.IsNullOrEmpty(pattern) || pattern.Length > MaxTmdbPatternLength) return false;
        try
        {
            _ = new Regex(
                pattern,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
                RegexTimeout);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    public static string CleanSearchKeyword(string? fileName)
    {
        var source = (fileName ?? string.Empty).Trim();
        if (source.Length == 0) return string.Empty;
        try
        {
            var text = LastSegmentIsMediaExtension(source)
                ? source[..source.LastIndexOf('.')]
                : source;
            text = BracketedRegex.Replace(text, " ");
            text = QualityRegex.Replace(text, " ");
            var marker = EpisodeMarkerRegex.Match(text);
            if (marker.Success) text = text[..marker.Index];
            text = SeparatorRegex.Replace(text, " ");
            text = WhitespaceRegex.Replace(text, " ").Trim();
            return text.Length > 40 ? text[..40].Trim() : text;
        }
        catch (RegexMatchTimeoutException)
        {
            return string.Empty;
        }
    }

    public static DandanplayAnime? SelectAnimeForSeason(IReadOnlyList<DandanplayAnime> animes, int? season)
    {
        var valid = animes.Where(item => item.AnimeId > 0).ToList();
        if (valid.Count == 0) return null;
        if (valid.Count == 1)
        {
            var only = valid[0];
            var targetSeason = season is > 0 ? season : null;
            if (targetSeason is null) return only;
            var explicitSeason = ExtractExplicitSeason(only.AnimeTitle);
            if (explicitSeason is not null) return explicitSeason == targetSeason ? only : null;
            return targetSeason == 1 ? only : null;
        }
        var target = season is > 0 ? season : null;
        if (target is null) return null;
        var exact = valid.Where(item => ExtractExplicitSeason(item.AnimeTitle) == target).ToList();
        if (exact.Count == 1) return exact[0];
        if (exact.Count > 1 || target != 1) return null;
        var unmarked = valid.Where(item => ExtractExplicitSeason(item.AnimeTitle) is null).ToList();
        if (unmarked.Count != 1) return null;
        var firstSeason = unmarked[0];
        return valid
            .Where(item => !ReferenceEquals(item, firstSeason))
            .Select(item => ExtractExplicitSeason(item.AnimeTitle))
            .All(candidateSeason => candidateSeason is > 1)
            ? firstSeason
            : null;
    }

    public static int? ExtractExplicitSeason(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        try
        {
            foreach (var regex in new[] { SeasonPattern1, SeasonPattern2, SeasonPattern3, SeasonPattern4 })
            {
                var match = regex.Match(title);
                if (match.Success &&
                    int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
                    number > 0)
                {
                    return number;
                }
            }
            var chinese = ChineseSeasonRegex.Match(title);
            if (chinese.Success && ParseChineseSeason(chinese.Groups[1].Value) is int chineseSeason)
            {
                return chineseSeason;
            }
            var loose = LooseShortSeasonRegex.Match(title);
            if (loose.Success &&
                int.TryParse(loose.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var looseNumber) &&
                looseNumber > 0)
            {
                return looseNumber;
            }
            return null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    internal static DandanplayEpisode? LocateEpisode(
        IReadOnlyList<DandanplayEpisode> episodes,
        string fileName,
        int? episodeHint = null,
        int? episodeOrdinalHint = null,
        long bangumiEpisodeOffset = 0,
        bool allowReverseOffset = false,
        bool allowFileNameFallback = true)
    {
        if (episodeHint is int hint)
        {
            var exact = FindByNumber(episodes, hint);
            if (exact is not null) return exact;
        }
        int? offset = bangumiEpisodeOffset is >= int.MinValue and <= int.MaxValue
            ? (int)bangumiEpisodeOffset
            : null;
        if (offset is int seriesOffset && seriesOffset != 0 && episodeHint is int localHint)
        {
            var seriesNumber = localHint - seriesOffset;
            if (seriesNumber > 0)
            {
                var forward = FindByNumber(episodes, seriesNumber);
                if (forward is not null) return forward;
            }
        }
        if (episodeOrdinalHint is int ordinal)
        {
            var byOrdinal = LocateEpisodeByOrdinal(episodes, ordinal);
            if (byOrdinal is not null) return byOrdinal;
        }
        if (offset is int reverseOffset && reverseOffset != 0 && episodeHint is int reverseHint &&
            allowReverseOffset)
        {
            var withinNumber = reverseHint + reverseOffset;
            if (withinNumber > 0)
            {
                var reverse = FindByNumber(episodes, withinNumber);
                if (reverse is not null) return reverse;
            }
        }
        if (!allowFileNameFallback) return null;
        var extracted = EpisodeNumberExtractor.ExtractEpisode(fileName);
        return extracted is int epNumber ? FindByNumber(episodes, epNumber) : null;
    }

    private static DandanplayEpisode? FindByNumber(IReadOnlyList<DandanplayEpisode> episodes, int number)
    {
        foreach (var episode in episodes)
        {
            if (int.TryParse(episode.EpisodeNumber, NumberStyles.None, CultureInfo.InvariantCulture, out var value) &&
                value == number)
            {
                return episode;
            }
        }
        return null;
    }

    private static DandanplayEpisode? LocateEpisodeByOrdinal(IReadOnlyList<DandanplayEpisode> episodes, int ordinal)
    {
        if (ordinal <= 0) return null;
        var numbered = new List<(int Number, DandanplayEpisode Episode)>();
        foreach (var episode in episodes)
        {
            if (int.TryParse(episode.EpisodeNumber, NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
                number > 0)
            {
                numbered.Add((number, episode));
            }
        }
        if (numbered.Count == 0) return null;
        numbered.Sort(static (left, right) => left.Number.CompareTo(right.Number));
        for (var i = 1; i < numbered.Count; i++)
        {
            if ((long)numbered[i].Number != (long)numbered[i - 1].Number + 1) return null;
        }
        return ordinal <= numbered.Count ? numbered[ordinal - 1].Episode : null;
    }

    private async Task<DanmakuMatchResult?> TryHashMatchAsync(
        Func<CancellationToken, Task<(long FileSize, string FileHash)?>> hashProvider,
        string fileName,
        CancellationToken ct)
    {
        (long FileSize, string FileHash)? hash;
        try
        {
            hash = await hashProvider(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
        if (hash is null) return null;
        var (fileSize, fileHash) = hash.Value;
        ct.ThrowIfCancellationRequested();
        string? key = null;
        if (_cache is not null)
        {
            // 只有优先级实际走到 HASH 才查索引。哈希匹配也包含文件名，改名、换网关均重新匹配。
            var input = FormattableString.Invariant($"{_api.MatchEndpoint}\n{fileSize}\n{fileHash}\n{fileName}");
            key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(input)));
            if (_cache.FindHashMatch(key) is { } cached) return cached;
        }
        var response = await TryCallAsync(() => _api.MatchAsync(fileName, fileHash, fileSize, ct), ct, retryHash: true)
            .ConfigureAwait(false);
        if (response is null || !response.IsMatched || response.Matches.Count == 0) return null;
        var match = response.Matches[0];
        return new DanmakuMatchResult(
            match.EpisodeId,
            match.AnimeId,
            match.AnimeTitle,
            match.EpisodeTitle,
            match.Shift,
            DanmakuMatchMethod.Hash) { NewHashKey = key };
    }

    private async Task<DanmakuMatchResult?> MatchByFileNameAsync(string fileName, CancellationToken ct)
    {
        var keyword = CleanSearchKeyword(fileName);
        if (keyword.Length == 0) return null;
        var search = await TryCallAsync(() => _api.SearchAnimeAsync(keyword, ct), ct).ConfigureAwait(false);
        var anime = search?.Animes.FirstOrDefault();
        if (anime is null) return null;
        var episode = await LocateEpisodeAsync(
            anime.AnimeId,
            fileName,
            episodeHint: null,
            episodeOrdinalHint: null,
            bangumiEpisodeOffset: 0,
            allowReverseOffset: false,
            allowFileNameFallback: true,
            ct).ConfigureAwait(false);
        if (episode is null) return null;
        return new DanmakuMatchResult(
            episode.EpisodeId,
            anime.AnimeId,
            anime.AnimeTitle,
            episode.EpisodeTitle,
            0,
            DanmakuMatchMethod.FilenameSearch);
    }

    private async Task<DandanplayEpisode?> LocateEpisodeAsync(
        long animeId,
        string fileName,
        int? episodeHint,
        int? episodeOrdinalHint,
        long bangumiEpisodeOffset,
        bool allowReverseOffset,
        bool allowFileNameFallback,
        CancellationToken ct)
    {
        var bangumi = await TryGetBangumiAsync(animeId, ct).ConfigureAwait(false);
        if (bangumi is null) return null;
        return LocateEpisode(
            bangumi.Episodes,
            fileName,
            episodeHint,
            episodeOrdinalHint,
            bangumiEpisodeOffset,
            allowReverseOffset,
            allowFileNameFallback);
    }

    private async Task<DandanplayBangumi?> TryGetBangumiAsync(long animeId, CancellationToken ct)
    {
        var response = await TryCallAsync(() => _api.GetBangumiAsync(animeId, ct), ct).ConfigureAwait(false);
        return response?.Bangumi;
    }

    private async Task<DandanplayAnime?> LocateCoveringAnimeAsync(
        IReadOnlyList<DandanplayAnime> animes,
        long? excludedAnimeId,
        int episodeHint,
        long bangumiEpisodeOffset,
        CancellationToken ct)
    {
        if (bangumiEpisodeOffset == 0) return null;
        if (bangumiEpisodeOffset is < int.MinValue or > int.MaxValue) return null;
        var offset = (int)bangumiEpisodeOffset;
        var probes = new[] { episodeHint, episodeHint - offset, episodeHint + offset }
            .Where(value => value > 0)
            .Distinct()
            .ToList();
        if (probes.Count == 0) return null;
        var coveringByProbe = new Dictionary<int, DandanplayAnime>();
        var ambiguousProbes = new HashSet<int>();
        foreach (var candidate in animes)
        {
            ct.ThrowIfCancellationRequested();
            if (candidate.AnimeId <= 0 || candidate.AnimeId == excludedAnimeId) continue;
            var episodes = await TryGetBangumiAsync(candidate.AnimeId, ct).ConfigureAwait(false);
            if (episodes is null) continue;
            var numbers = new HashSet<int>();
            foreach (var episode in episodes.Episodes)
            {
                if (int.TryParse(episode.EpisodeNumber, NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
                    number > 0)
                {
                    numbers.Add(number);
                }
            }
            if (numbers.Count == 0) continue;
            foreach (var probe in probes)
            {
                if (!numbers.Contains(probe)) continue;
                if (!coveringByProbe.TryAdd(probe, candidate))
                {
                    ambiguousProbes.Add(probe);
                }
            }
        }
        var unique = probes
            .Where(probe => !ambiguousProbes.Contains(probe) && coveringByProbe.ContainsKey(probe))
            .Select(probe => coveringByProbe[probe])
            .GroupBy(anime => anime.AnimeId)
            .ToList();
        return unique.Count == 1 ? unique[0].First() : null;
    }

    private async Task<T?> TryCallAsync<T>(Func<Task<T>> action, CancellationToken ct, bool retryHash = false)
        where T : class
    {
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await action().ConfigureAwait(false);
            }
            catch (DandanplayApiException ex) when (retryHash && attempt == 0 && ex.Transient)
            {
                // 只重发相同的幂等匹配请求，不重复读取文件。客户端仍会执行网关退避及间隔限制。
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
            catch (DandanplayApiException ex)
            {
                ct.ThrowIfCancellationRequested();
                ReportFailure?.Invoke(new DanmakuLoadFailure(ex.Message, ex.StatusCode));
                return null;
            }
            catch
            {
                ct.ThrowIfCancellationRequested();
                ReportFailure?.Invoke(new DanmakuLoadFailure("弹幕匹配请求未完成"));
                return null;
            }
        }
    }

    private static bool LastSegmentIsMediaExtension(string name)
    {
        var dot = name.LastIndexOf('.');
        if (dot <= 0 || dot == name.Length - 1) return false;
        return MediaExtensions.Contains(name[(dot + 1)..]);
    }

    private static int? ParseChineseSeason(string value)
    {
        static int? Digit(char ch) => ch switch
        {
            '一' => 1,
            '二' or '两' => 2,
            '三' => 3,
            '四' => 4,
            '五' => 5,
            '六' => 6,
            '七' => 7,
            '八' => 8,
            '九' => 9,
            _ => null,
        };
        var tenIndex = value.IndexOf('十');
        if (tenIndex >= 0)
        {
            var tens = tenIndex > 0 ? Digit(value[tenIndex - 1]) ?? 1 : 1;
            var ones = tenIndex + 1 < value.Length ? Digit(value[tenIndex + 1]) ?? 0 : 0;
            var total = tens * 10 + ones;
            return total is >= 1 and <= 99 ? total : null;
        }
        return value.Length == 1 ? Digit(value[0]) : null;
    }
}
