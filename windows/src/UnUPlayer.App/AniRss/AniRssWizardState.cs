using System.Globalization;

namespace UnUPlayer.App.AniRss;

/// <summary>
/// Ani-RSS 添加向导的纯状态与校验逻辑：维护 Mikan 候选、字幕组选择、资源筛选与高级设置，
/// 生成经统一校验的创建请求，并判断当前配置是否仍与已生成预览一致。
/// </summary>
public sealed class AniRssWizardState
{
    public const int MaxCustomPathChars = 512;
    public const int MaxPriorityKeywords = 100;
    public const int MaxPriorityKeywordChars = 128;
    public const int MaxPriorityTextChars = 2000;
    public const int MaxOffsetValue = 100000;
    public const int MaxDisplayedCandidates = 100;
    public const int MaxDisplayedPreviewItems = 200;

    public long SubjectId { get; private set; }
    public string Title { get; private set; } = string.Empty;
    public string Query { get; set; } = string.Empty;

    public IReadOnlyList<AniRssMikanCandidate> Candidates { get; private set; } = [];
    public AniRssMikanCandidate? SelectedCandidate { get; private set; }
    public bool UnverifiedConfirmed { get; set; }
    public IReadOnlyList<AniRssGroup> Groups { get; private set; } = [];
    public AniRssGroup? PrimaryGroup { get; private set; }
    public List<AniRssGroup> StandbyGroups { get; private set; } = [];
    public Dictionary<string, AniRssFilterCombination> FilterCombinationsByRss { get; } = new(StringComparer.Ordinal);

    public bool AdvancedExpanded { get; set; }
    public bool CustomPathEnabled { get; set; }
    public string CustomPath { get; set; } = string.Empty;
    public bool PriorityEnabled { get; set; }
    public string PriorityText { get; set; } = string.Empty;
    public bool OffsetEnabled { get; set; }
    public string OffsetText { get; set; } = "0";

    public AniRssCreateRequest? PreviewRequest { get; private set; }
    public AniRssPreparedSubscription? Prepared { get; private set; }
    public AniRssPreview? Preview { get; private set; }
    public bool HasPreview => Preview is not null && Prepared is not null && PreviewRequest is not null;

    /// <summary>切换番剧时重置查询词和全部选择，保留高级设置以外不相关的旧状态不泄漏。</summary>
    public void Reset(long subjectId, string title)
    {
        SubjectId = subjectId;
        Title = (title ?? string.Empty).Trim();
        Query = Title;
        Candidates = [];
        SelectedCandidate = null;
        UnverifiedConfirmed = false;
        Groups = [];
        PrimaryGroup = null;
        StandbyGroups = [];
        FilterCombinationsByRss.Clear();
        AdvancedExpanded = false;
        CustomPathEnabled = false;
        CustomPath = string.Empty;
        PriorityEnabled = false;
        PriorityText = string.Empty;
        OffsetEnabled = false;
        OffsetText = "0";
        InvalidatePreview();
    }

    public void ApplySearchResults(IReadOnlyList<AniRssMikanCandidate>? candidates)
    {
        Candidates = candidates ?? [];
        SelectedCandidate = null;
        UnverifiedConfirmed = false;
        Groups = [];
        PrimaryGroup = null;
        StandbyGroups = [];
        FilterCombinationsByRss.Clear();
        InvalidatePreview();
    }

    public void SelectCandidate(AniRssMikanCandidate? candidate)
    {
        SelectedCandidate = candidate;
        UnverifiedConfirmed = false;
        Groups = [];
        PrimaryGroup = null;
        StandbyGroups = [];
        FilterCombinationsByRss.Clear();
        InvalidatePreview();
    }

    public void ApplyGroups(IReadOnlyList<AniRssGroup>? groups)
    {
        Groups = groups ?? [];
        PrimaryGroup = Groups.FirstOrDefault();
        StandbyGroups = [];
        FilterCombinationsByRss.Clear();
        InvalidatePreview();
    }

    public void SelectPrimary(AniRssGroup? group)
    {
        if (group is null || !Groups.Any(existing => string.Equals(existing.Rss, group.Rss, StringComparison.Ordinal)))
        {
            return;
        }
        if (PrimaryGroup is not null && string.Equals(PrimaryGroup.Rss, group.Rss, StringComparison.Ordinal))
        {
            return;
        }
        PrimaryGroup = group;
        StandbyGroups.RemoveAll(existing => string.Equals(existing.Rss, group.Rss, StringComparison.Ordinal));
    }

    public bool SetStandby(AniRssGroup group, bool selected)
    {
        if (PrimaryGroup is null || !Groups.Any(existing => string.Equals(existing.Rss, group.Rss, StringComparison.Ordinal)))
        {
            return false;
        }
        if (string.Equals(group.Rss, PrimaryGroup.Rss, StringComparison.Ordinal))
        {
            return false;
        }
        var existingIndex = StandbyGroups.FindIndex(item => string.Equals(item.Rss, group.Rss, StringComparison.Ordinal));
        if (selected)
        {
            if (existingIndex >= 0) return false;
            StandbyGroups.Add(group);
        }
        else
        {
            if (existingIndex < 0) return false;
            StandbyGroups.RemoveAt(existingIndex);
            FilterCombinationsByRss.Remove(group.Rss);
        }
        return true;
    }

    public bool MoveStandby(string rss, int delta)
    {
        var index = StandbyGroups.FindIndex(item => string.Equals(item.Rss, rss, StringComparison.Ordinal));
        if (index < 0) return false;
        var target = index + delta;
        if (target < 0 || target >= StandbyGroups.Count) return false;
        (StandbyGroups[index], StandbyGroups[target]) = (StandbyGroups[target], StandbyGroups[index]);
        return true;
    }

    public bool SelectFilter(AniRssGroup group, AniRssFilterCombination? combination)
    {
        if (PrimaryGroup is null || !IsSelectedGroup(group))
        {
            return false;
        }
        if (combination is null)
        {
            FilterCombinationsByRss.Remove(group.Rss);
            return true;
        }
        if (!group.FilterCombinations.Any(existing => SameCombination(existing, combination)))
        {
            return false;
        }
        FilterCombinationsByRss[group.Rss] = combination;
        return true;
    }

    /// <summary>显式清除已生成的预览；选择/排序/高级设置变化时保留旧预览，由 IsPreviewCurrent 判定为陈旧。</summary>
    public void InvalidatePreview()
    {
        PreviewRequest = null;
        Prepared = null;
        Preview = null;
    }

    public void ApplyPreview(AniRssCreateRequest request, AniRssPreparedSubscription prepared, AniRssPreview preview)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(preview);
        PreviewRequest = request;
        Prepared = prepared;
        Preview = preview;
    }

    public bool IsPreviewCurrent(AniRssCreateRequest? request) =>
        request is not null &&
        HasPreview &&
        PreviewRequest is not null &&
        RequestsEqual(PreviewRequest, request);

    public bool TryBuildRequest(out AniRssCreateRequest? request, out string? error)
    {
        request = null;
        error = null;
        if (SubjectId <= 0)
        {
            error = "Bangumi subject ID 无效";
            return false;
        }
        if (string.IsNullOrWhiteSpace(Title))
        {
            error = "番剧标题不能为空";
            return false;
        }
        if (PrimaryGroup is null)
        {
            error = "请先选择主字幕组";
            return false;
        }
        var selected = new List<AniRssGroup>(StandbyGroups.Count + 1) { PrimaryGroup };
        selected.AddRange(StandbyGroups);
        if (!UnverifiedConfirmed && selected.Any(group => !group.IdentityVerified))
        {
            error = "所选字幕组缺少可核对的 Bangumi 身份，请先明确确认";
            return false;
        }
        string? customPath = null;
        if (CustomPathEnabled)
        {
            customPath = (CustomPath ?? string.Empty).Trim();
            if (customPath.Length == 0)
            {
                error = "请填写自定义下载路径";
                return false;
            }
            if (customPath.Length > MaxCustomPathChars)
            {
                error = $"自定义下载路径不能超过 {MaxCustomPathChars} 个字符";
                return false;
            }
            if (customPath.Any(char.IsControl))
            {
                error = "自定义下载路径不能包含控制字符";
                return false;
            }
        }
        IReadOnlyList<string>? keywords = null;
        if (PriorityEnabled)
        {
            if (!TryParsePriorityKeywords(PriorityText, out keywords, out var priorityError))
            {
                error = priorityError;
                return false;
            }
            if (keywords is { Count: 0 }) keywords = null;
        }
        int? offset = null;
        if (OffsetEnabled)
        {
            var raw = (OffsetText ?? string.Empty).Trim();
            if (!int.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed) ||
                parsed < -MaxOffsetValue || parsed > MaxOffsetValue)
            {
                error = $"剧集偏移必须是 -{MaxOffsetValue} 到 {MaxOffsetValue} 之间的整数";
                return false;
            }
            offset = parsed;
        }
        var filters = new Dictionary<string, AniRssFilterCombination>(StringComparer.Ordinal);
        foreach (var group in selected)
        {
            if (!FilterCombinationsByRss.TryGetValue(group.Rss, out var combination)) continue;
            if (!group.FilterCombinations.Any(existing => SameCombination(existing, combination))) continue;
            filters[group.Rss] = combination;
        }
        var candidate = new AniRssCreateRequest(
            SubjectId,
            Title,
            PrimaryGroup,
            selected.Skip(1).ToArray(),
            filters,
            UnverifiedConfirmed,
            customPath,
            keywords,
            offset);
        try
        {
            AniRssPolicy.ValidateCreateRequest(candidate);
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return false;
        }
        request = candidate;
        return true;
    }

    public static bool TryParsePriorityKeywords(
        string? text,
        out IReadOnlyList<string> keywords,
        out string? error)
    {
        keywords = [];
        error = null;
        var raw = text ?? string.Empty;
        if (raw.Length > MaxPriorityTextChars)
        {
            error = $"优先关键词文本不能超过 {MaxPriorityTextChars} 个字符";
            return false;
        }
        var values = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in raw.Split([',', '，', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            var keyword = part.Trim();
            if (keyword.Length == 0) continue;
            if (keyword.Length > MaxPriorityKeywordChars)
            {
                error = $"单个优先关键词不能超过 {MaxPriorityKeywordChars} 个字符";
                return false;
            }
            if (keyword.Any(char.IsControl))
            {
                error = "优先关键词不能包含控制字符";
                return false;
            }
            if (!seen.Add(keyword)) continue;
            values.Add(keyword);
            if (values.Count > MaxPriorityKeywords)
            {
                error = $"优先关键词不能超过 {MaxPriorityKeywords} 个";
                return false;
            }
        }
        keywords = values;
        return true;
    }

    public static bool RequestsEqual(AniRssCreateRequest? left, AniRssCreateRequest? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null) return false;
        if (left.SubjectId != right.SubjectId ||
            !string.Equals(left.Title, right.Title, StringComparison.Ordinal) ||
            left.UnverifiedIdentityConfirmed != right.UnverifiedIdentityConfirmed ||
            !string.Equals(left.CustomDownloadPath, right.CustomDownloadPath, StringComparison.Ordinal) ||
            left.EpisodeOffset != right.EpisodeOffset)
        {
            return false;
        }
        if (!SameGroup(left.PrimaryGroup, right.PrimaryGroup)) return false;
        var leftStandby = left.StandbyGroups ?? [];
        var rightStandby = right.StandbyGroups ?? [];
        if (leftStandby.Count != rightStandby.Count) return false;
        for (var i = 0; i < leftStandby.Count; i++)
        {
            if (!SameGroup(leftStandby[i], rightStandby[i])) return false;
        }
        var leftKeywords = left.CustomPriorityKeywords ?? [];
        var rightKeywords = right.CustomPriorityKeywords ?? [];
        if (!leftKeywords.SequenceEqual(rightKeywords, StringComparer.Ordinal)) return false;
        var leftFilters = left.FilterCombinationsByRss ?? new Dictionary<string, AniRssFilterCombination>();
        var rightFilters = right.FilterCombinationsByRss ?? new Dictionary<string, AniRssFilterCombination>();
        if (leftFilters.Count != rightFilters.Count) return false;
        foreach (var (rss, combination) in leftFilters)
        {
            if (!rightFilters.TryGetValue(rss, out var other) || !SameCombination(combination, other)) return false;
        }
        return true;
    }

    private bool IsSelectedGroup(AniRssGroup group) =>
        PrimaryGroup is not null &&
        (string.Equals(PrimaryGroup.Rss, group.Rss, StringComparison.Ordinal) ||
         StandbyGroups.Any(item => string.Equals(item.Rss, group.Rss, StringComparison.Ordinal)));

    private static bool SameGroup(AniRssGroup? left, AniRssGroup? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null) return false;
        return string.Equals(left.Rss, right.Rss, StringComparison.Ordinal) &&
               string.Equals(left.Label, right.Label, StringComparison.Ordinal) &&
               string.Equals(left.BangumiUrl, right.BangumiUrl, StringComparison.Ordinal);
    }

    private static bool SameCombination(AniRssFilterCombination? left, AniRssFilterCombination? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null) return false;
        var leftOptions = left.Options ?? [];
        var rightOptions = right.Options ?? [];
        if (leftOptions.Count != rightOptions.Count) return false;
        for (var i = 0; i < leftOptions.Count; i++)
        {
            if (!string.Equals(leftOptions[i].Label, rightOptions[i].Label, StringComparison.Ordinal) ||
                !string.Equals(leftOptions[i].Regex, rightOptions[i].Regex, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }
}
