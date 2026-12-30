using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using UnUPlayer.App.AniRss;
using UnUPlayer.App.Schedule;
using UnUPlayer.App.Services;
using Windows.System;

namespace UnUPlayer.App;

/// <summary>
/// 时间表 Ani-RSS 添加向导：Mikan 候选搜索、字幕组选择/排序、资源筛选、高级设置、
/// 预览与确认添加；所有网络请求异步执行，关闭/导航/隐藏/退出时取消并忽略旧代次结果。
/// </summary>
public sealed partial class MainWindow
{
    private const int AniRssWizardMaxGroups = 100;
    private const int AniRssWizardMaxDisplayedFilterOptions = 200;

    private sealed record AniRssWizardFilterTag(AniRssGroup Group, AniRssFilterCombination? Combination);
    private sealed record AniRssWizardMoveTag(AniRssGroup Group, int Delta);

    private readonly AniRssWizardState _aniRssWizardState = new();
    private bool _aniRssWizardOpen;
    private bool _aniRssWizardBusy;
    private bool _aniRssWizardSyncingUi;
    private int _aniRssWizardGeneration;
    private CancellationTokenSource? _aniRssWizardCts;
    private ScheduleEntry? _aniRssWizardEntry;
    private AniRssServerProfile? _aniRssWizardProfile;
    private bool _aniRssWizardAlreadySubscribed;
    private string? _aniRssWizardConnectionError;
    private string? _aniRssWizardSubscriptionCheckWarning;
    private string? _aniRssWizardError;
    private string? _aniRssWizardNotice;
    private string? _aniRssWizardBusyText;
    private bool _aniRssWizardSearchCompleted;
    private bool _aniRssWizardCandidatesTruncated;
    private bool _aniRssWizardGroupsTruncated;
    private bool _aniRssWizardGroupsLoadFailed;
    private long _aniRssWizardFocusReturnSubjectId;

    private static readonly Windows.UI.Color AniRssWizardErrorColor = ThemePresets.ParseColor("#F07178");
    private static readonly Windows.UI.Color AniRssWizardWarningColor = ThemePresets.ParseColor("#F2B36B");

    private bool IsAniRssWizardCurrent(int generation) =>
        _aniRssWizardOpen &&
        !_disposed &&
        generation == _aniRssWizardGeneration &&
        IsSchedulePageActive();

    private bool TryGetAniRssWizardContext(out AniRssRequestContext? context, out string? error)
    {
        context = null;
        error = null;
        if (!SettingsStore.Current.Library.RecognizeAnime)
        {
            error = "番剧识别总开关已关闭，Ani-RSS 已停用";
            return false;
        }
        if (!TryResolveAniRssContext(out context, out error) || context is null)
        {
            error ??= "Ani-RSS 尚未连接";
            return false;
        }
        return true;
    }

    private void OpenAniRssWizard(ScheduleEntry entry)
    {
        if (_disposed || !_schedulePageReady || !IsSchedulePageActive() || entry.SubjectId <= 0) return;
        if (ScheduleDetailOverlay.Visibility == Visibility.Visible)
        {
            CloseScheduleDetail(restoreFocus: false);
        }
        CloseAniRssWizard(restoreFocus: false);
        _aniRssWizardFocusReturnSubjectId = entry.SubjectId;
        _aniRssWizardEntry = entry;
        _aniRssWizardProfile = null;
        _aniRssWizardAlreadySubscribed = false;
        _aniRssWizardConnectionError = null;
        _aniRssWizardSubscriptionCheckWarning = null;
        _aniRssWizardError = null;
        _aniRssWizardNotice = null;
        _aniRssWizardBusyText = null;
        _aniRssWizardSearchCompleted = false;
        _aniRssWizardCandidatesTruncated = false;
        _aniRssWizardGroupsTruncated = false;
        _aniRssWizardGroupsLoadFailed = false;
        _aniRssWizardState.Reset(entry.SubjectId, entry.Title);
        SyncAniRssWizardInputsFromState();
        _aniRssWizardOpen = true;
        AniRssWizardOverlay.Visibility = Visibility.Visible;
        SuppressScheduleBackgroundControls();
        StyleAniRssWizardUi();
        RenderAniRssWizard();
        AniRssWizardCancelButton.Focus(FocusState.Programmatic);
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            if (_aniRssWizardOpen && !_disposed)
            {
                AniRssWizardCancelButton.Focus(FocusState.Programmatic);
            }
        });
        _ = RunAniRssWizardInitializationAsync(entry);
    }

    private void CloseAniRssWizard(bool restoreFocus = true)
    {
        if (!_aniRssWizardOpen) return;
        var focusReturnSubjectId = _aniRssWizardFocusReturnSubjectId;
        _aniRssWizardFocusReturnSubjectId = 0;
        _aniRssWizardOpen = false;
        CancelAniRssWizardCoverLoading();
        _aniRssWizardCoverMemo.Clear();
        CancelAniRssWizardOperation();
        _aniRssWizardEntry = null;
        _aniRssWizardProfile = null;
        _aniRssWizardAlreadySubscribed = false;
        _aniRssWizardConnectionError = null;
        _aniRssWizardSubscriptionCheckWarning = null;
        _aniRssWizardError = null;
        _aniRssWizardNotice = null;
        _aniRssWizardSearchCompleted = false;
        _aniRssWizardCandidatesTruncated = false;
        _aniRssWizardGroupsTruncated = false;
        _aniRssWizardGroupsLoadFailed = false;
        _aniRssWizardState.Reset(0, string.Empty);
        if (_schedulePageReady)
        {
            AniRssWizardOverlay.Visibility = Visibility.Collapsed;
            ClearAniRssWizardDynamicPanels();
            RestoreScheduleBackgroundControls();
            UpdateScheduleViewUi();
        }
        if (restoreFocus && IsSchedulePageActive())
        {
            RestoreAniRssWizardFocus(focusReturnSubjectId);
        }
    }

    private void RestoreAniRssWizardFocus(long subjectId)
    {
        if (subjectId > 0)
        {
            if (_scheduleSubscribeButtons.TryGetValue(subjectId, out var subscribeButton) &&
                subscribeButton.XamlRoot is not null &&
                subscribeButton.Focus(FocusState.Programmatic))
            {
                return;
            }
            if (_scheduleDetailButtons.TryGetValue(subjectId, out var detailButton) &&
                detailButton.XamlRoot is not null &&
                detailButton.Focus(FocusState.Programmatic))
            {
                return;
            }
        }
        var fallback = _scheduleView == "marked" && ScheduleMarkedViewButton.IsEnabled
            ? ScheduleMarkedViewButton
            : _scheduleView == AniRssScheduleView && ScheduleAniRssViewButton.IsEnabled
                ? ScheduleAniRssViewButton
                : ScheduleWeekViewButton;
        fallback.Focus(FocusState.Programmatic);
    }

    /// <summary>退出流程调用：只失效向导代次并取消在途请求，不触碰界面控件。</summary>
    public void PrepareAniRssWizardForExit()
    {
        _aniRssWizardOpen = false;
        _aniRssWizardEntry = null;
        _aniRssWizardSubscriptionCheckWarning = null;
        CancelAniRssWizardCoverLoading();
        _aniRssWizardCoverMemo.Clear();
        CancelAniRssWizardOperation();
    }

    private void CancelAniRssWizardOperation()
    {
        _aniRssWizardGeneration++;
        var cts = _aniRssWizardCts;
        _aniRssWizardCts = null;
        _aniRssWizardBusy = false;
        _aniRssWizardBusyText = null;
        if (cts is null) return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn($"取消 Ani-RSS 向导操作失败: {ex.GetType().Name}");
        }
    }

    private (int Generation, CancellationTokenSource Cts) BeginAniRssWizardOperation(string busyText)
    {
        _aniRssWizardGeneration++;
        var cts = new CancellationTokenSource();
        _aniRssWizardCts = cts;
        _aniRssWizardBusy = true;
        _aniRssWizardBusyText = busyText;
        _aniRssWizardError = null;
        RenderAniRssWizard();
        return (_aniRssWizardGeneration, cts);
    }

    private void CompleteAniRssWizardOperation(int generation, CancellationTokenSource cts)
    {
        cts.Dispose();
        if (!IsAniRssWizardCurrent(generation)) return;
        _aniRssWizardBusy = false;
        _aniRssWizardBusyText = null;
        if (ReferenceEquals(_aniRssWizardCts, cts)) _aniRssWizardCts = null;
        RenderAniRssWizard();
    }

    private void SyncAniRssWizardInputsFromState()
    {
        _aniRssWizardSyncingUi = true;
        try
        {
            AniRssWizardQueryBox.Text = _aniRssWizardState.Query;
            AniRssWizardCustomPathBox.Text = _aniRssWizardState.CustomPath;
            AniRssWizardPriorityBox.Text = _aniRssWizardState.PriorityText;
            AniRssWizardOffsetBox.Text = _aniRssWizardState.OffsetText;
            AniRssWizardUnverifiedCheck.IsChecked = false;
            AniRssWizardCustomPathCheck.IsChecked = false;
            AniRssWizardPriorityCheck.IsChecked = false;
            AniRssWizardOffsetCheck.IsChecked = false;
        }
        finally
        {
            _aniRssWizardSyncingUi = false;
        }
    }

    private void ClearAniRssWizardDynamicPanels()
    {
        AniRssWizardCandidatesPanel.Children.Clear();
        AniRssWizardPrimaryGroupsPanel.Children.Clear();
        AniRssWizardStandbyGroupsPanel.Children.Clear();
        AniRssWizardFiltersPanel.Children.Clear();
        AniRssWizardPreviewItemsPanel.Children.Clear();
    }

    private void StyleAniRssWizardUi()
    {
        if (!_schedulePageReady) return;
        AniRssWizardCard.Background = new SolidColorBrush(_themeCardColor);
        AniRssWizardCard.BorderBrush = new SolidColorBrush(_themeStrokeColor);
        AniRssWizardTitleText.Foreground = new SolidColorBrush(_textColor);
        AniRssWizardSubtitleText.Foreground = new SolidColorBrush(_themeDimColor);
        AniRssWizardConnectionText.Foreground = new SolidColorBrush(_themeDimColor);
        AniRssWizardNoticeText.Foreground = new SolidColorBrush(_accentColor);
        AniRssWizardWarningText.Foreground = new SolidColorBrush(AniRssWizardWarningColor);
        AniRssWizardCandidatesStatusText.Foreground = new SolidColorBrush(_themeDimColor);
        AniRssWizardGroupsHintText.Foreground = new SolidColorBrush(_themeDimColor);
        AniRssWizardFiltersHintText.Foreground = new SolidColorBrush(_themeDimColor);
        AniRssWizardUnverifiedPanel.Background = new SolidColorBrush(_themeSurface2Color);
        AniRssWizardUnverifiedPanel.BorderBrush = new SolidColorBrush(_themeStrokeColor);
        AniRssWizardUnverifiedText.Foreground = new SolidColorBrush(_textColor);
        AniRssWizardStandbyHintText.Foreground = new SolidColorBrush(_themeDimColor);
        AniRssWizardPreviewSummaryText.Foreground = new SolidColorBrush(_textColor);
        AniRssWizardPreviewOmittedText.Foreground = new SolidColorBrush(AniRssWizardErrorColor);
        AniRssWizardStaleText.Foreground = new SolidColorBrush(_accent2Color);
        AniRssWizardBusyText.Foreground = new SolidColorBrush(_themeDimColor);
        AniRssWizardErrorText.Foreground = new SolidColorBrush(AniRssWizardErrorColor);
    }

    private void RenderAniRssWizard()
    {
        if (!_schedulePageReady || !_aniRssWizardOpen) return;
        var state = _aniRssWizardState;
        var entry = _aniRssWizardEntry;
        var recognizeAnime = SettingsStore.Current.Library.RecognizeAnime;
        var connected = _aniRssWizardProfile is not null && string.IsNullOrEmpty(_aniRssWizardConnectionError);
        var busy = _aniRssWizardBusy;
        var title = CleanAniRssText(entry?.Title, 200);
        AniRssWizardTitleText.Text = "添加 Ani-RSS 订阅";
        AniRssWizardSubtitleText.Text = entry is null
            ? string.Empty
            : $"{(title.Length > 0 ? title : "未命名番剧")} · Bangumi #{entry.SubjectId}";

        if (!recognizeAnime)
        {
            AniRssWizardConnectionText.Text = "番剧识别总开关已关闭，Ani-RSS 已停用。请先在设置中开启番剧识别。";
        }
        else if (_aniRssWizardProfile is not null && string.IsNullOrEmpty(_aniRssWizardConnectionError))
        {
            var version = _aniRssWizardProfile.Version.TrimStart('v', 'V');
            AniRssWizardConnectionText.Text =
                $"已连接 Ani-RSS · v{CleanAniRssText(version, 40)} · 备用 RSS {(_aniRssWizardProfile.StandbyRssEnabled ? "已开启" : "未开启")}";
        }
        else if (!string.IsNullOrEmpty(_aniRssWizardConnectionError))
        {
            AniRssWizardConnectionText.Text =
                $"Ani-RSS 尚未连接：{CleanAniRssText(_aniRssWizardConnectionError, 160)}。请先前往 设置 → Ani-RSS 完成连接验证。";
        }
        else
        {
            AniRssWizardConnectionText.Text = "正在检查 Ani-RSS 连接…";
        }

        var noticeText = _aniRssWizardAlreadySubscribed
            ? "Ani-RSS 中已存在这部番剧的订阅，已停止重复添加。"
            : _aniRssWizardNotice;
        var notice = CleanAniRssText(noticeText, 300);
        AniRssWizardNoticeText.Text = notice;
        AniRssWizardNoticeText.Visibility = notice.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var warning = CleanAniRssText(_aniRssWizardSubscriptionCheckWarning, 300);
        AniRssWizardWarningText.Text = warning;
        AniRssWizardWarningText.Visibility = warning.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        var showSearch = connected && !_aniRssWizardAlreadySubscribed;
        AniRssWizardSearchSection.Visibility = showSearch ? Visibility.Visible : Visibility.Collapsed;
        AniRssWizardQueryBox.IsEnabled = showSearch && !busy;
        AniRssWizardSearchButton.IsEnabled = showSearch && !busy;

        AniRssWizardCandidatesPanel.Children.Clear();
        var coverTargets = new List<AniRssCoverTarget>();
        if (showSearch)
        {
            foreach (var candidate in state.Candidates)
            {
                AniRssWizardCandidatesPanel.Children.Add(BuildAniRssWizardCandidateCard(candidate, busy, entry, coverTargets));
            }
        }
        AniRssWizardCandidatesStatusText.Text = BuildAniRssWizardCandidatesStatus(showSearch, busy);
        var missingCoverTargets = coverTargets.Count == 0
            ? new List<AniRssCoverTarget>()
            : ApplyAniRssCoverMemo(coverTargets, _aniRssWizardCoverMemo);
        if (!showSearch || coverTargets.Count == 0)
        {
            CancelAniRssWizardCoverLoading();
        }
        else if (!busy)
        {
            StartAniRssWizardCoverLoading(missingCoverTargets);
        }

        var selected = state.SelectedCandidate;
        var showUnverified = showSearch && selected is not null && !selected.IdentityVerified;
        AniRssWizardUnverifiedPanel.Visibility = showUnverified ? Visibility.Visible : Visibility.Collapsed;
        if (showUnverified && selected is not null)
        {
            var entryTitle = CleanAniRssText(entry?.Title, 120);
            AniRssWizardUnverifiedText.Text =
                $"此候选没有可核对的 Bangumi 身份。请确认它确实对应「{(entryTitle.Length > 0 ? entryTitle : "当前番剧")}」（Bangumi #{state.SubjectId}）。";
            _aniRssWizardSyncingUi = true;
            try
            {
                AniRssWizardUnverifiedCheck.IsChecked = state.UnverifiedConfirmed;
            }
            finally
            {
                _aniRssWizardSyncingUi = false;
            }
            AniRssWizardUnverifiedCheck.IsEnabled = !busy;
            AniRssWizardLoadGroupsButton.Content = _aniRssWizardGroupsLoadFailed
                ? "重试读取字幕组"
                : "读取字幕组";
            AniRssWizardLoadGroupsButton.IsEnabled = state.UnverifiedConfirmed && !busy;
        }
        var showRetryGroups = showSearch &&
                              selected is not null &&
                              selected.IdentityVerified &&
                              state.Groups.Count == 0 &&
                              _aniRssWizardGroupsLoadFailed;
        AniRssWizardRetryGroupsButton.Visibility = showRetryGroups ? Visibility.Visible : Visibility.Collapsed;
        AniRssWizardRetryGroupsButton.IsEnabled = !busy;

        RenderAniRssWizardGroups(showSearch, busy);
        RenderAniRssWizardPreview();
        UpdateAniRssWizardAdvancedUi(busy);
        UpdateAniRssWizardButtons();

        AniRssWizardBusyText.Text = _aniRssWizardBusyText ?? string.Empty;
        AniRssWizardBusyText.Visibility = busy && !string.IsNullOrEmpty(_aniRssWizardBusyText)
            ? Visibility.Visible
            : Visibility.Collapsed;
        AniRssWizardErrorText.Text = _aniRssWizardError ?? string.Empty;
        AniRssWizardErrorText.Visibility = !string.IsNullOrEmpty(_aniRssWizardError)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private string BuildAniRssWizardCandidatesStatus(bool showSearch, bool busy)
    {
        if (!showSearch || busy) return string.Empty;
        if (_aniRssWizardSearchCompleted)
        {
            if (_aniRssWizardState.Candidates.Count == 0) return "没有候选。可调整搜索标题后重试。";
            if (_aniRssWizardCandidatesTruncated)
            {
                return $"候选较多，仅显示前 {AniRssWizardState.MaxDisplayedCandidates} 个，可调整搜索标题缩小范围。";
            }
        }
        return string.Empty;
    }

    private Button BuildAniRssWizardCandidateCard(
        AniRssMikanCandidate candidate,
        bool busy,
        ScheduleEntry? entry,
        List<AniRssCoverTarget> coverTargets)
    {
        var selected = ReferenceEquals(_aniRssWizardState.SelectedCandidate, candidate) ||
                       (candidate.PageUrl.Length > 0 &&
                        string.Equals(_aniRssWizardState.SelectedCandidate?.PageUrl, candidate.PageUrl, StringComparison.Ordinal));
        var card = new Button
        {
            Tag = candidate,
            IsEnabled = !busy && !candidate.AlreadyExists,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(
                candidate.AlreadyExists
                    ? _themeSurface2Color
                    : selected
                        ? ThemePresets.WithAlpha(_accentColor.ToStringHex(), 0x33)
                        : _themeSurface3Color),
            BorderBrush = new SolidColorBrush(selected ? _accentColor : _themeStrokeColor),
            BorderThickness = new Thickness(1),
        };
        var title = CleanAniRssText(candidate.Title, 240);
        var content = new Grid { ColumnSpacing = 10 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(66) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var cover = BuildAniRssCoverPlaceholder(title, 66, 90, out var coverImage);
        Grid.SetColumn(cover, 0);
        content.Children.Add(cover);
        var candidateTitle = candidate.Title.Trim();
        var entryTitle = entry?.Title?.Trim();
        var originalTitle = entry?.OriginalTitle?.Trim();
        var titleMatches = candidateTitle.Length > 0 &&
                           (string.Equals(candidateTitle, entryTitle, StringComparison.OrdinalIgnoreCase) ||
                            (originalTitle is { Length: > 0 } &&
                             string.Equals(candidateTitle, originalTitle, StringComparison.OrdinalIgnoreCase)));
        if (entry is not null &&
            AniRssCoverPolicy.ForCandidate(
                entry.SubjectId,
                candidate,
                entry.PosterUrl,
                fallbackAllowed: candidate.IdentityVerified || titleMatches) is { } coverRequest)
        {
            coverTargets.Add(new AniRssCoverTarget(
                AniRssCoverKey(coverRequest.SubjectId, coverRequest.PosterUrl),
                coverRequest.SubjectId,
                coverRequest.PosterUrl,
                coverImage));
        }
        var texts = new StackPanel { Spacing = 4 };
        Grid.SetColumn(texts, 1);
        content.Children.Add(texts);
        texts.Children.Add(new TextBlock
        {
            Text = title.Length > 0 ? title : "（未命名候选）",
            FontSize = 13.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(_textColor),
            TextWrapping = TextWrapping.Wrap,
        });
        var badges = new List<string>
        {
            candidate.AlreadyExists ? "已订阅" : candidate.IdentityVerified ? "身份已核对" : "身份待确认",
        };
        if (candidate.BangumiSubjectId is long subjectId) badges.Add($"Bangumi #{subjectId}");
        badges.Add($"Mikan #{candidate.MikanId}");
        if (!string.IsNullOrWhiteSpace(candidate.WeekLabel)) badges.Add(CleanAniRssText(candidate.WeekLabel, 40));
        if (candidate.Score is double score && double.IsFinite(score) && score > 0)
        {
            badges.Add($"Mikan {score.ToString("0.0", CultureInfo.InvariantCulture)} 分");
        }
        texts.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", badges),
            FontSize = 11.5,
            Foreground = new SolidColorBrush(
                candidate.IdentityVerified || candidate.AlreadyExists ? _accentColor : _themeDimColor),
            TextWrapping = TextWrapping.Wrap,
        });
        card.Content = content;
        card.Click += AniRssWizardCandidate_Click;
        return card;
    }

    private void RenderAniRssWizardGroups(bool showSearch, bool busy)
    {
        var state = _aniRssWizardState;
        AniRssWizardPrimaryGroupsPanel.Children.Clear();
        AniRssWizardStandbyGroupsPanel.Children.Clear();
        AniRssWizardFiltersPanel.Children.Clear();
        var hasGroups = showSearch && state.Groups.Count > 0;
        AniRssWizardGroupsSection.Visibility = hasGroups ? Visibility.Visible : Visibility.Collapsed;
        if (!hasGroups)
        {
            AniRssWizardGroupsHintText.Text = string.Empty;
            AniRssWizardGroupsHintText.Visibility = Visibility.Collapsed;
            AniRssWizardFiltersHintText.Text = string.Empty;
            AniRssWizardFiltersHintText.Visibility = Visibility.Collapsed;
            return;
        }
        var groupHints = new List<string>();
        if (_aniRssWizardGroupsTruncated)
        {
            groupHints.Add($"字幕组较多，仅显示前 {AniRssWizardMaxGroups} 个。");
        }
        if (state.Groups.Any(group => group.FilterCombinationsTruncated || group.FilterOptionsTruncated))
        {
            groupHints.Add(BuildAniRssFilterTruncationHint(
                state.Groups.Any(group => group.FilterCombinationsTruncated),
                state.Groups.Any(group => group.FilterOptionsTruncated)));
        }
        AniRssWizardGroupsHintText.Text = string.Join(" ", groupHints);
        AniRssWizardGroupsHintText.Visibility = groupHints.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var group in state.Groups)
        {
            AniRssWizardPrimaryGroupsPanel.Children.Add(BuildAniRssWizardGroupRow(
                group,
                "AniRssWizardPrimary",
                state.PrimaryGroup is not null &&
                string.Equals(state.PrimaryGroup.Rss, group.Rss, StringComparison.Ordinal),
                busy,
                AniRssWizardPrimaryGroup_Click));
        }

        var showStandby = state.Groups.Count > 1;
        AniRssWizardStandbySection.Visibility = showStandby ? Visibility.Visible : Visibility.Collapsed;
        if (showStandby)
        {
            var standbyEnabled = _aniRssWizardProfile?.StandbyRssEnabled == true;
            AniRssWizardStandbyHintText.Text = standbyEnabled
                ? "可选备用字幕组，按下列顺序参与匹配。"
                : "服务端未开启备用 RSS，本次只会使用主字幕组。";
            if (standbyEnabled)
            {
                foreach (var group in state.Groups)
                {
                    if (state.PrimaryGroup is not null &&
                        string.Equals(group.Rss, state.PrimaryGroup.Rss, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    AniRssWizardStandbyGroupsPanel.Children.Add(BuildAniRssWizardStandbyRow(group, busy));
                }
            }
        }

        var filterGroups = new List<AniRssGroup>();
        if (state.PrimaryGroup is not null) filterGroups.Add(state.PrimaryGroup);
        filterGroups.AddRange(state.StandbyGroups);
        var anyFilters = filterGroups.Any(group => group.FilterCombinations.Count > 0);
        var filtersTruncated = filterGroups.Any(group => group.FilterCombinationsTruncated);
        var optionsSkipped = filterGroups.Any(group => group.FilterOptionsTruncated);
        var showFiltersSection = anyFilters || filtersTruncated || optionsSkipped;
        AniRssWizardFiltersSection.Visibility = showFiltersSection ? Visibility.Visible : Visibility.Collapsed;
        if (!showFiltersSection)
        {
            AniRssWizardFiltersHintText.Text = string.Empty;
            AniRssWizardFiltersHintText.Visibility = Visibility.Collapsed;
            return;
        }
        if (!anyFilters)
        {
            // 仅存在超限被跳过的组合时仍显示提示，避免用户误以为没有发生截断。
            AniRssWizardFiltersHintText.Text = BuildAniRssFilterTruncationHint(filtersTruncated, optionsSkipped);
            AniRssWizardFiltersHintText.Visibility = Visibility.Visible;
            return;
        }
        var renderedCombinations = 0;
        var displayTruncated = false;
        var filterIndex = 0;
        foreach (var group in filterGroups)
        {
            if (group.FilterCombinations.Count == 0) continue;
            if (renderedCombinations >= AniRssWizardMaxDisplayedFilterOptions)
            {
                displayTruncated = true;
                break;
            }
            var groupName = $"AniRssWizardFilter-{filterIndex++}";
            var groupPanel = new StackPanel { Spacing = 4 };
            groupPanel.Children.Add(new TextBlock
            {
                Text = CleanAniRssText(group.Label, 120),
                FontSize = 12.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(_textColor),
                TextWrapping = TextWrapping.Wrap,
            });
            var current = state.FilterCombinationsByRss.TryGetValue(group.Rss, out var selectedFilter)
                ? selectedFilter
                : null;
            groupPanel.Children.Add(BuildAniRssWizardFilterOption(
                group,
                null,
                "使用服务端默认匹配",
                current is null,
                groupName,
                busy));
            foreach (var combination in group.FilterCombinations)
            {
                if (renderedCombinations >= AniRssWizardMaxDisplayedFilterOptions)
                {
                    displayTruncated = true;
                    break;
                }
                groupPanel.Children.Add(BuildAniRssWizardFilterOption(
                    group,
                    combination,
                    BuildAniRssWizardFilterLabel(combination),
                    current is not null && SameFilterCombination(current, combination),
                    groupName,
                    busy));
                renderedCombinations++;
            }
            AniRssWizardFiltersPanel.Children.Add(groupPanel);
            if (displayTruncated) break;
        }
        var filterHints = new List<string>();
        if (displayTruncated)
        {
            filterHints.Add($"筛选组合较多，仅显示前 {AniRssWizardMaxDisplayedFilterOptions} 个；其余未展开。");
        }
        if (filtersTruncated || optionsSkipped)
        {
            filterHints.Add(BuildAniRssFilterTruncationHint(filtersTruncated, optionsSkipped));
        }
        AniRssWizardFiltersHintText.Text = string.Join(" ", filterHints);
        AniRssWizardFiltersHintText.Visibility = filterHints.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string BuildAniRssFilterTruncationHint(bool combinationsTruncated, bool optionsTruncated)
    {
        var parts = new List<string>();
        if (optionsTruncated)
        {
            parts.Add($"超过 {AniRssPolicy.MaxFilterOptionsPerCombination} 项的单个组合已跳过");
        }
        if (combinationsTruncated)
        {
            parts.Add($"每组最多保留前 {AniRssPolicy.MaxFilterCombinationsPerGroup} 个组合");
        }
        return parts.Count == 0 ? string.Empty : "部分字幕组的筛选组合过多：" + string.Join("；", parts) + "。";
    }

    private RadioButton BuildAniRssWizardGroupRow(
        AniRssGroup group,
        string groupName,
        bool isChecked,
        bool busy,
        RoutedEventHandler clickHandler)
    {
        var row = new RadioButton
        {
            GroupName = groupName,
            IsChecked = isChecked,
            IsEnabled = !busy,
            Tag = group,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Foreground = new SolidColorBrush(_textColor),
        };
        var content = new StackPanel { Spacing = 2 };
        var label = CleanAniRssText(group.Label, 160);
        content.Children.Add(new TextBlock
        {
            Text = label.Length > 0 ? label : "（未命名字幕组）",
            FontSize = 12.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(_textColor),
            TextWrapping = TextWrapping.Wrap,
        });
        var metaParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(group.UpdateDay)) metaParts.Add(CleanAniRssText(group.UpdateDay, 40));
        if (group.Resources.Count > 0)
        {
            metaParts.Add($"{group.Resources.Count} 条近期资源");
            if (!string.IsNullOrWhiteSpace(group.Resources[0].FormatSize))
            {
                metaParts.Add(CleanAniRssText(group.Resources[0].FormatSize, 40));
            }
        }
        if (group.Tags.Count > 0)
        {
            metaParts.Add(string.Join(" · ", group.Tags.Take(4).Select(tag => CleanAniRssText(tag, 30))));
        }
        if (metaParts.Count > 0)
        {
            content.Children.Add(new TextBlock
            {
                Text = string.Join(" · ", metaParts),
                FontSize = 11,
                Foreground = new SolidColorBrush(_themeDimColor),
                TextWrapping = TextWrapping.Wrap,
            });
        }
        row.Content = content;
        row.Click += clickHandler;
        return row;
    }

    private Grid BuildAniRssWizardStandbyRow(AniRssGroup group, bool busy)
    {
        var selectedIndex = _aniRssWizardState.StandbyGroups.FindIndex(
            item => string.Equals(item.Rss, group.Rss, StringComparison.Ordinal));
        var selected = selectedIndex >= 0;
        var row = new Grid { ColumnSpacing = 6 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var check = new CheckBox
        {
            IsChecked = selected,
            IsEnabled = !busy,
            Tag = group,
            Content = CleanAniRssText(group.Label, 160),
            Foreground = new SolidColorBrush(_textColor),
            MinWidth = 0,
        };
        check.Click += AniRssWizardStandbyCheck_Click;
        Grid.SetColumn(check, 0);
        row.Children.Add(check);
        var up = new Button
        {
            Content = "↑",
            IsEnabled = !busy && selected && selectedIndex > 0,
            Tag = new AniRssWizardMoveTag(group, -1),
            Padding = new Thickness(8, 3, 8, 3),
            MinWidth = 0,
            MinHeight = 0,
            CornerRadius = new CornerRadius(7),
            FontSize = 11,
        };
        ApplyScheduleStatusButtonStyle(up, false);
        up.Click += AniRssWizardStandbyMove_Click;
        Grid.SetColumn(up, 1);
        row.Children.Add(up);
        var down = new Button
        {
            Content = "↓",
            IsEnabled = !busy && selected && selectedIndex < _aniRssWizardState.StandbyGroups.Count - 1,
            Tag = new AniRssWizardMoveTag(group, 1),
            Padding = new Thickness(8, 3, 8, 3),
            MinWidth = 0,
            MinHeight = 0,
            CornerRadius = new CornerRadius(7),
            FontSize = 11,
        };
        ApplyScheduleStatusButtonStyle(down, false);
        down.Click += AniRssWizardStandbyMove_Click;
        Grid.SetColumn(down, 2);
        row.Children.Add(down);
        return row;
    }

    private RadioButton BuildAniRssWizardFilterOption(
        AniRssGroup group,
        AniRssFilterCombination? combination,
        string label,
        bool isChecked,
        string groupName,
        bool busy)
    {
        var option = new RadioButton
        {
            GroupName = groupName,
            IsChecked = isChecked,
            IsEnabled = !busy,
            Tag = new AniRssWizardFilterTag(group, combination),
            Content = CleanAniRssText(label, 240),
            Foreground = new SolidColorBrush(_textColor),
            MinWidth = 0,
        };
        option.Click += AniRssWizardFilter_Click;
        return option;
    }

    private static string BuildAniRssWizardFilterLabel(AniRssFilterCombination combination)
    {
        var labels = combination.Options
            .Select(option => AniRssPolicy.TruncateSafe(option.Label, 80))
            .Where(label => label.Length > 0)
            .ToList();
        return labels.Count == 0 ? "自定义匹配组合" : string.Join(" · ", labels);
    }

    private static bool SameFilterCombination(AniRssFilterCombination left, AniRssFilterCombination right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left.Options.Count != right.Options.Count) return false;
        for (var i = 0; i < left.Options.Count; i++)
        {
            if (!string.Equals(left.Options[i].Label, right.Options[i].Label, StringComparison.Ordinal) ||
                !string.Equals(left.Options[i].Regex, right.Options[i].Regex, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private void UpdateAniRssWizardAdvancedUi(bool busy)
    {
        var state = _aniRssWizardState;
        AniRssWizardAdvancedToggleButton.Content = state.AdvancedExpanded ? "收起高级设置" : "展开高级设置";
        AniRssWizardAdvancedToggleButton.IsEnabled = !busy;
        AniRssWizardAdvancedPanel.Visibility = state.AdvancedExpanded ? Visibility.Visible : Visibility.Collapsed;
        AniRssWizardCustomPathCheck.IsChecked = state.CustomPathEnabled;
        AniRssWizardPriorityCheck.IsChecked = state.PriorityEnabled;
        AniRssWizardOffsetCheck.IsChecked = state.OffsetEnabled;
        AniRssWizardCustomPathCheck.IsEnabled = !busy;
        AniRssWizardPriorityCheck.IsEnabled = !busy;
        AniRssWizardOffsetCheck.IsEnabled = !busy;
        AniRssWizardCustomPathBox.Visibility = state.CustomPathEnabled ? Visibility.Visible : Visibility.Collapsed;
        AniRssWizardPriorityBox.Visibility = state.PriorityEnabled ? Visibility.Visible : Visibility.Collapsed;
        AniRssWizardOffsetBox.Visibility = state.OffsetEnabled ? Visibility.Visible : Visibility.Collapsed;
        AniRssWizardCustomPathBox.IsEnabled = !busy;
        AniRssWizardPriorityBox.IsEnabled = !busy;
        AniRssWizardOffsetBox.IsEnabled = !busy;
    }

    private void RenderAniRssWizardPreview()
    {
        var state = _aniRssWizardState;
        AniRssWizardPreviewItemsPanel.Children.Clear();
        if (!state.HasPreview || state.Preview is null)
        {
            AniRssWizardPreviewSection.Visibility = Visibility.Collapsed;
            return;
        }
        AniRssWizardPreviewSection.Visibility = Visibility.Visible;
        var preview = state.Preview;
        var downloadPath = CleanAniRssText(preview.DownloadPath, 500);
        var summary = $"下载路径：{(downloadPath.Length > 0 ? downloadPath : "服务端未返回")} · 命中 {preview.Items.Count} 个资源";
        if (preview.Items.Count > AniRssWizardState.MaxDisplayedPreviewItems)
        {
            summary += $"（仅显示前 {AniRssWizardState.MaxDisplayedPreviewItems} 个）";
        }
        AniRssWizardPreviewSummaryText.Text = summary;
        if (preview.OmittedEpisodes.Count > 0)
        {
            var shown = preview.OmittedEpisodes.Take(100).Select(item => CleanAniRssText(item, 40));
            var omitted = string.Join("、", shown);
            if (preview.OmittedEpisodes.Count > 100) omitted += "…";
            AniRssWizardPreviewOmittedText.Text =
                $"缺少集数（共 {preview.OmittedEpisodes.Count} 集）：{omitted}";
            AniRssWizardPreviewOmittedText.Visibility = Visibility.Visible;
        }
        else
        {
            AniRssWizardPreviewOmittedText.Text = string.Empty;
            AniRssWizardPreviewOmittedText.Visibility = Visibility.Collapsed;
        }
        foreach (var item in preview.Items.Take(AniRssWizardState.MaxDisplayedPreviewItems))
        {
            AniRssWizardPreviewItemsPanel.Children.Add(BuildAniRssWizardPreviewItemCard(item));
        }
    }

    private Border BuildAniRssWizardPreviewItemCard(AniRssPreviewItem item)
    {
        var renamed = CleanAniRssText(item.RenamedTitle, 240);
        var rawTitle = CleanAniRssText(item.Title, 240);
        var title = renamed.Length > 0 ? renamed : rawTitle.Length > 0 ? rawTitle : "（未命名资源）";
        var meta = new List<string>();
        if (item.Episode is double episode && double.IsFinite(episode))
        {
            meta.Add($"E{episode.ToString("0.##", CultureInfo.InvariantCulture)}");
        }
        if (!string.IsNullOrWhiteSpace(item.FormatSize)) meta.Add(CleanAniRssText(item.FormatSize, 40));
        if (!string.IsNullOrWhiteSpace(item.Subgroup)) meta.Add(CleanAniRssText(item.Subgroup, 80));
        if (item.AlreadyDownloaded) meta.Add("已下载");
        var panel = new StackPanel { Spacing = 2 };
        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12,
            Foreground = new SolidColorBrush(_textColor),
            TextWrapping = TextWrapping.Wrap,
        });
        if (meta.Count > 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = string.Join(" · ", meta),
                FontSize = 10.5,
                Foreground = new SolidColorBrush(_themeDimColor),
                TextWrapping = TextWrapping.Wrap,
            });
        }
        return new Border
        {
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(9, 7, 9, 7),
            Background = new SolidColorBrush(_themeSurface2Color),
            BorderBrush = new SolidColorBrush(_themeStrokeColor),
            BorderThickness = new Thickness(1),
            Child = panel,
        };
    }

    private void UpdateAniRssWizardButtons()
    {
        if (!_schedulePageReady || !_aniRssWizardOpen) return;
        var state = _aniRssWizardState;
        var recognizeAnime = SettingsStore.Current.Library.RecognizeAnime;
        var connected = _aniRssWizardProfile is not null && string.IsNullOrEmpty(_aniRssWizardConnectionError);
        var busy = _aniRssWizardBusy;
        var canOperate = recognizeAnime && connected && !_aniRssWizardAlreadySubscribed && !busy;
        AniRssCreateRequest? currentRequest = null;
        var hasRequest = state.PrimaryGroup is not null &&
                         state.SelectedCandidate is not null &&
                         state.TryBuildRequest(out currentRequest, out _) &&
                         currentRequest is not null;
        var previewCurrent = hasRequest && state.IsPreviewCurrent(currentRequest);
        AniRssWizardCancelButton.IsEnabled = true;
        AniRssWizardPreviewButton.Content = state.HasPreview ? "重新预览" : "生成预览";
        AniRssWizardPreviewButton.IsEnabled = canOperate && hasRequest;
        AniRssWizardAddButton.IsEnabled = canOperate && previewCurrent && state.Prepared is not null;
        AniRssWizardStaleText.Visibility = state.HasPreview && !previewCurrent
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async Task RunAniRssWizardInitializationAsync(ScheduleEntry entry)
    {
        var (generation, cts) = BeginAniRssWizardOperation("正在检查 Ani-RSS 连接…");
        var shouldSearch = false;
        var query = string.Empty;
        try
        {
            if (!TryGetAniRssWizardContext(out var context, out var contextError) || context is null)
            {
                if (IsAniRssWizardCurrent(generation))
                {
                    _aniRssWizardConnectionError = contextError ?? "Ani-RSS 尚未连接";
                }
                return;
            }
            using var client = CreateAniRssClient();
            var profile = await client.GetProfileAsync(context.BaseUrl, context.ApiKey, cts.Token);
            if (!IsAniRssWizardCurrent(generation)) return;
            _aniRssWizardProfile = profile;
            _aniRssWizardConnectionError = null;
            try
            {
                var subscribed = await client.IsSubscribedAsync(context.BaseUrl, context.ApiKey, entry.SubjectId, cts.Token);
                if (!IsAniRssWizardCurrent(generation)) return;
                _aniRssWizardAlreadySubscribed = subscribed;
                if (subscribed)
                {
                    _aniRssWizardNotice = "Ani-RSS 中已存在这部番剧的订阅，已停止重复添加。";
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (SecretProtectionException ex)
            {
                if (IsAniRssWizardCurrent(generation))
                {
                    _aniRssWizardSubscriptionCheckWarning = ex.Message + "；可继续搜索，添加时服务端会拒绝重复订阅。";
                }
            }
            catch (AniRssException ex)
            {
                // 连接本身已验证成功，仅重复订阅检查失败：使用独立警告字段，避免被随后的自动搜索清除。
                if (IsAniRssWizardCurrent(generation))
                {
                    _aniRssWizardSubscriptionCheckWarning =
                        "检查是否已订阅失败：" + ex.Message + "。可继续搜索；添加时服务端会拒绝重复订阅。";
                    AppLog.Warn("Ani-RSS 向导检查是否已订阅失败");
                }
            }
            catch (Exception ex)
            {
                if (IsAniRssWizardCurrent(generation))
                {
                    _aniRssWizardSubscriptionCheckWarning =
                        "检查是否已订阅失败，可继续搜索；添加时服务端会拒绝重复订阅。";
                    AppLog.Warn($"Ani-RSS 向导检查是否已订阅异常: {ex.GetType().Name}");
                }
            }
            query = _aniRssWizardState.Query;
            shouldSearch = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (SecretProtectionException ex)
        {
            if (IsAniRssWizardCurrent(generation)) _aniRssWizardConnectionError = ex.Message;
        }
        catch (AniRssException ex)
        {
            if (IsAniRssWizardCurrent(generation))
            {
                _aniRssWizardConnectionError = "Ani-RSS 连接检查失败：" + ex.Message;
                AppLog.Warn("Ani-RSS 向导连接检查失败");
            }
        }
        catch (Exception ex)
        {
            if (IsAniRssWizardCurrent(generation))
            {
                _aniRssWizardConnectionError = "Ani-RSS 连接检查失败，请稍后重试";
                AppLog.Warn($"Ani-RSS 向导连接检查异常: {ex.GetType().Name}");
            }
        }
        finally
        {
            CompleteAniRssWizardOperation(generation, cts);
        }
        if (shouldSearch && IsAniRssWizardCurrent(generation))
        {
            _ = RunAniRssWizardSearchAsync(query);
        }
    }

    private async Task RunAniRssWizardSearchAsync(string? keywordOverride = null)
    {
        if (_disposed || !_aniRssWizardOpen || _aniRssWizardBusy) return;
        if (!TryGetAniRssWizardContext(out var context, out var contextError) || context is null)
        {
            _aniRssWizardError = contextError ?? "Ani-RSS 尚未连接";
            RenderAniRssWizard();
            return;
        }
        string keyword;
        try
        {
            keyword = AniRssPolicy.RequireSearchKeyword(keywordOverride ?? _aniRssWizardState.Query);
        }
        catch (ArgumentException ex)
        {
            _aniRssWizardError = ex.Message;
            RenderAniRssWizard();
            return;
        }
        _aniRssWizardState.Query = keyword;
        if (!string.Equals(AniRssWizardQueryBox.Text, keyword, StringComparison.Ordinal))
        {
            _aniRssWizardSyncingUi = true;
            try
            {
                AniRssWizardQueryBox.Text = keyword;
            }
            finally
            {
                _aniRssWizardSyncingUi = false;
            }
        }
        _aniRssWizardState.ApplySearchResults([]);
        _aniRssWizardSearchCompleted = false;
        _aniRssWizardCandidatesTruncated = false;
        _aniRssWizardGroupsTruncated = false;
        _aniRssWizardGroupsLoadFailed = false;
        _aniRssWizardNotice = null;
        var (generation, cts) = BeginAniRssWizardOperation("正在搜索 Mikan…");
        try
        {
            using var client = CreateAniRssClient();
            var candidates = await client.SearchMikanAsync(
                context.BaseUrl,
                context.ApiKey,
                _aniRssWizardState.SubjectId,
                keyword,
                cts.Token);
            if (!IsAniRssWizardCurrent(generation)) return;
            _aniRssWizardError = null;
            _aniRssWizardNotice = null;
            ApplyAniRssWizardCandidates(candidates);
            _aniRssWizardSearchCompleted = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (SecretProtectionException ex)
        {
            if (IsAniRssWizardCurrent(generation)) _aniRssWizardError = ex.Message;
        }
        catch (AniRssException ex)
        {
            if (IsAniRssWizardCurrent(generation))
            {
                _aniRssWizardError = "Mikan 搜索失败：" + ex.Message;
                AppLog.Warn("Mikan 搜索失败");
            }
        }
        catch (Exception ex)
        {
            if (IsAniRssWizardCurrent(generation))
            {
                _aniRssWizardError = "Mikan 搜索失败，请稍后重试";
                AppLog.Warn($"Mikan 搜索异常: {ex.GetType().Name}");
            }
        }
        finally
        {
            CompleteAniRssWizardOperation(generation, cts);
        }
    }

    private void ApplyAniRssWizardCandidates(IReadOnlyList<AniRssMikanCandidate> candidates)
    {
        var limited = new List<AniRssMikanCandidate>(AniRssWizardState.MaxDisplayedCandidates);
        var truncated = false;
        foreach (var candidate in candidates)
        {
            if (limited.Count >= AniRssWizardState.MaxDisplayedCandidates)
            {
                truncated = true;
                break;
            }
            limited.Add(candidate);
        }
        _aniRssWizardCandidatesTruncated = truncated;
        _aniRssWizardState.ApplySearchResults(limited);
    }

    private async Task RunAniRssWizardLoadGroupsAsync(AniRssMikanCandidate candidate)
    {
        if (_disposed || !_aniRssWizardOpen || _aniRssWizardBusy) return;
        var state = _aniRssWizardState;
        if (!candidate.IdentityVerified && !state.UnverifiedConfirmed)
        {
            _aniRssWizardError = "此候选缺少可核对的 Bangumi 身份，请先勾选人工核对确认。";
            RenderAniRssWizard();
            return;
        }
        if (!TryGetAniRssWizardContext(out var context, out var contextError) || context is null)
        {
            _aniRssWizardError = contextError ?? "Ani-RSS 尚未连接";
            RenderAniRssWizard();
            return;
        }
        _aniRssWizardGroupsLoadFailed = false;
        var (generation, cts) = BeginAniRssWizardOperation("正在读取字幕组…");
        try
        {
            using var client = CreateAniRssClient();
            var groups = await client.LoadMikanGroupsAsync(
                context.BaseUrl,
                context.ApiKey,
                state.SubjectId,
                candidate,
                state.UnverifiedConfirmed,
                cts.Token);
            if (!IsAniRssWizardCurrent(generation)) return;
            var limited = new List<AniRssGroup>(AniRssWizardMaxGroups);
            var truncated = false;
            foreach (var group in groups)
            {
                if (limited.Count >= AniRssWizardMaxGroups)
                {
                    truncated = true;
                    break;
                }
                limited.Add(group);
            }
            _aniRssWizardGroupsTruncated = truncated;
            state.ApplyGroups(limited);
            _aniRssWizardGroupsLoadFailed = false;
            _aniRssWizardError = null;
            _aniRssWizardNotice = limited.Count == 0
                ? "该候选没有返回可用于当前番剧的字幕组。"
                : null;
        }
        catch (OperationCanceledException)
        {
        }
        catch (SecretProtectionException ex)
        {
            if (IsAniRssWizardCurrent(generation)) _aniRssWizardError = ex.Message;
        }
        catch (AniRssException ex)
        {
            if (IsAniRssWizardCurrent(generation))
            {
                _aniRssWizardGroupsLoadFailed = true;
                _aniRssWizardError = "读取字幕组失败：" + ex.Message;
                AppLog.Warn("读取 Mikan 字幕组失败");
            }
        }
        catch (Exception ex)
        {
            if (IsAniRssWizardCurrent(generation))
            {
                _aniRssWizardGroupsLoadFailed = true;
                _aniRssWizardError = "读取字幕组失败，请稍后重试";
                AppLog.Warn($"读取 Mikan 字幕组异常: {ex.GetType().Name}");
            }
        }
        finally
        {
            CompleteAniRssWizardOperation(generation, cts);
        }
    }

    private async Task RunAniRssWizardPreviewAsync()
    {
        if (_disposed || !_aniRssWizardOpen || _aniRssWizardBusy || _aniRssWizardAlreadySubscribed) return;
        var state = _aniRssWizardState;
        if (!state.TryBuildRequest(out var request, out var buildError) || request is null)
        {
            _aniRssWizardError = buildError ?? "订阅配置无效";
            RenderAniRssWizard();
            return;
        }
        if (!TryGetAniRssWizardContext(out var context, out var contextError) || context is null)
        {
            _aniRssWizardError = contextError ?? "Ani-RSS 尚未连接";
            RenderAniRssWizard();
            return;
        }
        var (generation, cts) = BeginAniRssWizardOperation("正在生成并预览订阅…");
        try
        {
            using var client = CreateAniRssClient();
            var prepared = await client.PrepareSubscriptionAsync(
                context.BaseUrl,
                context.ApiKey,
                request,
                cts.Token);
            var preview = await client.PreviewAsync(
                context.BaseUrl,
                context.ApiKey,
                prepared,
                cts.Token);
            if (!IsAniRssWizardCurrent(generation)) return;
            state.ApplyPreview(request, prepared, preview);
            _aniRssWizardError = null;
            _aniRssWizardNotice = null;
        }
        catch (OperationCanceledException)
        {
        }
        catch (SecretProtectionException ex)
        {
            if (IsAniRssWizardCurrent(generation)) _aniRssWizardError = ex.Message;
        }
        catch (AniRssException ex)
        {
            if (IsAniRssWizardCurrent(generation))
            {
                _aniRssWizardError = "生成订阅预览失败：" + ex.Message;
                AppLog.Warn("生成 Ani-RSS 订阅预览失败");
            }
        }
        catch (Exception ex)
        {
            if (IsAniRssWizardCurrent(generation))
            {
                _aniRssWizardError = "生成订阅预览失败，请稍后重试";
                AppLog.Warn($"生成 Ani-RSS 订阅预览异常: {ex.GetType().Name}");
            }
        }
        finally
        {
            CompleteAniRssWizardOperation(generation, cts);
        }
    }

    private async Task RunAniRssWizardAddAsync()
    {
        if (_disposed || !_aniRssWizardOpen || _aniRssWizardBusy || _aniRssWizardAlreadySubscribed) return;
        var state = _aniRssWizardState;
        if (!state.TryBuildRequest(out var request, out var buildError) || request is null)
        {
            _aniRssWizardError = buildError ?? "订阅配置无效";
            RenderAniRssWizard();
            return;
        }
        if (!state.IsPreviewCurrent(request) || state.Prepared is null)
        {
            _aniRssWizardError = "配置已经变化，请重新生成预览后再添加。";
            RenderAniRssWizard();
            return;
        }
        var prepared = state.Prepared;
        if (!TryGetAniRssWizardContext(out var context, out var contextError) || context is null)
        {
            _aniRssWizardError = contextError ?? "Ani-RSS 尚未连接";
            RenderAniRssWizard();
            return;
        }
        _aniRssSubscriptionsLoaded = false;
        var (generation, cts) = BeginAniRssWizardOperation("正在添加订阅…");
        var added = false;
        try
        {
            using var client = CreateAniRssClient();
            await client.AddAsync(context.BaseUrl, context.ApiKey, prepared, cts.Token);
            if (!IsAniRssWizardCurrent(generation)) return;
            added = true;
            _aniRssWizardError = null;
            _aniRssWizardNotice = null;
        }
        catch (OperationCanceledException)
        {
        }
        catch (SecretProtectionException ex)
        {
            if (IsAniRssWizardCurrent(generation)) _aniRssWizardError = ex.Message;
        }
        catch (AniRssConflictException ex)
        {
            if (IsAniRssWizardCurrent(generation))
            {
                _aniRssWizardAlreadySubscribed = true;
                _aniRssWizardNotice = ex.Message;
                _aniRssWizardSubscriptionCheckWarning = null;
                _aniRssWizardError = null;
            }
        }
        catch (AniRssException ex)
        {
            if (IsAniRssWizardCurrent(generation))
            {
                _aniRssWizardError = "添加订阅失败：" + ex.Message;
                AppLog.Warn("添加 Ani-RSS 订阅失败");
            }
        }
        catch (Exception ex)
        {
            if (IsAniRssWizardCurrent(generation))
            {
                _aniRssWizardError = "添加订阅失败，请稍后重试";
                AppLog.Warn($"添加 Ani-RSS 订阅异常: {ex.GetType().Name}");
            }
        }
        finally
        {
            CompleteAniRssWizardOperation(generation, cts);
        }
        if (added && IsAniRssWizardCurrent(generation))
        {
            _aniRssSubscriptionsLoaded = false;
            _aniRssSubscriptionsNotice = "已添加 Ani-RSS 订阅";
            CloseAniRssWizard(restoreFocus: true);
            if (_currentPage == "schedule" && _scheduleView == AniRssScheduleView && IsSchedulePageActive())
            {
                _ = LoadAniRssSubscriptionsAsync(forceRefresh: true);
            }
        }
    }

    private void ScheduleCardAniRssButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ScheduleEntry entry }) return;
        var current = FindScheduleEntry(entry.SubjectId) ?? entry;
        OpenAniRssWizard(current);
    }

    private void ScheduleDetailAniRssButton_Click(object sender, RoutedEventArgs e)
    {
        if (_scheduleDetailEntry is not ScheduleEntry entry) return;
        var current = FindScheduleEntry(entry.SubjectId) ?? entry;
        CloseScheduleDetail(restoreFocus: false);
        OpenAniRssWizard(current);
    }

    private void AniRssWizardOverlay_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape) return;
        CloseAniRssWizard();
        e.Handled = true;
    }

    private void AniRssWizardCancelButton_Click(object sender, RoutedEventArgs e)
    {
        // 操作进行中同样允许取消并关闭，CloseAniRssWizard 会取消在途请求并按代次丢弃旧结果。
        CloseAniRssWizard();
    }

    private void AniRssWizardRetryGroupsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_aniRssWizardBusy || _aniRssWizardState.SelectedCandidate is not AniRssMikanCandidate candidate) return;
        if (!candidate.IdentityVerified && !_aniRssWizardState.UnverifiedConfirmed) return;
        _ = RunAniRssWizardLoadGroupsAsync(candidate);
    }

    private void AniRssWizardQueryBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        if (_aniRssWizardBusy) return;
        _ = RunAniRssWizardSearchAsync();
    }

    private void AniRssWizardQueryBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_aniRssWizardSyncingUi || !_aniRssWizardOpen) return;
        _aniRssWizardState.Query = AniRssWizardQueryBox.Text ?? string.Empty;
        if (!string.IsNullOrEmpty(_aniRssWizardError))
        {
            _aniRssWizardError = null;
            AniRssWizardErrorText.Text = string.Empty;
            AniRssWizardErrorText.Visibility = Visibility.Collapsed;
        }
    }

    private void AniRssWizardSearchButton_Click(object sender, RoutedEventArgs e)
    {
        if (_aniRssWizardBusy) return;
        _ = RunAniRssWizardSearchAsync();
    }

    private void AniRssWizardCandidate_Click(object sender, RoutedEventArgs e)
    {
        if (_aniRssWizardBusy || sender is not Button { Tag: AniRssMikanCandidate candidate }) return;
        if (candidate.AlreadyExists) return;
        _aniRssWizardState.SelectCandidate(candidate);
        _aniRssWizardGroupsLoadFailed = false;
        _aniRssWizardError = null;
        _aniRssWizardNotice = null;
        RenderAniRssWizard();
        if (candidate.IdentityVerified)
        {
            _ = RunAniRssWizardLoadGroupsAsync(candidate);
        }
    }

    private void AniRssWizardUnverifiedCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_aniRssWizardBusy || _aniRssWizardSyncingUi) return;
        _aniRssWizardState.UnverifiedConfirmed = AniRssWizardUnverifiedCheck.IsChecked == true;
        RenderAniRssWizard();
    }

    private void AniRssWizardLoadGroupsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_aniRssWizardBusy || _aniRssWizardState.SelectedCandidate is not AniRssMikanCandidate candidate) return;
        _ = RunAniRssWizardLoadGroupsAsync(candidate);
    }

    private void AniRssWizardPrimaryGroup_Click(object sender, RoutedEventArgs e)
    {
        if (_aniRssWizardBusy || sender is not RadioButton { Tag: AniRssGroup group }) return;
        _aniRssWizardState.SelectPrimary(group);
        RenderAniRssWizard();
    }

    private void AniRssWizardStandbyCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_aniRssWizardBusy || sender is not CheckBox { Tag: AniRssGroup group } check) return;
        _aniRssWizardState.SetStandby(group, check.IsChecked == true);
        RenderAniRssWizard();
    }

    private void AniRssWizardStandbyMove_Click(object sender, RoutedEventArgs e)
    {
        if (_aniRssWizardBusy || sender is not Button { Tag: AniRssWizardMoveTag move }) return;
        if (_aniRssWizardState.MoveStandby(move.Group.Rss, move.Delta))
        {
            RenderAniRssWizard();
        }
    }

    private void AniRssWizardFilter_Click(object sender, RoutedEventArgs e)
    {
        if (_aniRssWizardBusy || sender is not RadioButton { Tag: AniRssWizardFilterTag filter }) return;
        _aniRssWizardState.SelectFilter(filter.Group, filter.Combination);
        RenderAniRssWizard();
    }

    private void AniRssWizardAdvancedToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_aniRssWizardBusy) return;
        _aniRssWizardState.AdvancedExpanded = !_aniRssWizardState.AdvancedExpanded;
        RenderAniRssWizard();
    }

    private void AniRssWizardAdvancedOption_Click(object sender, RoutedEventArgs e)
    {
        if (_aniRssWizardBusy || _aniRssWizardSyncingUi) return;
        _aniRssWizardState.CustomPathEnabled = AniRssWizardCustomPathCheck.IsChecked == true;
        _aniRssWizardState.PriorityEnabled = AniRssWizardPriorityCheck.IsChecked == true;
        _aniRssWizardState.OffsetEnabled = AniRssWizardOffsetCheck.IsChecked == true;
        UpdateAniRssWizardAdvancedUi(_aniRssWizardBusy);
        UpdateAniRssWizardButtons();
    }

    private void AniRssWizardAdvancedTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_aniRssWizardBusy || _aniRssWizardSyncingUi || !_aniRssWizardOpen) return;
        var state = _aniRssWizardState;
        state.CustomPath = AniRssWizardCustomPathBox.Text ?? string.Empty;
        state.PriorityText = AniRssWizardPriorityBox.Text ?? string.Empty;
        state.OffsetText = AniRssWizardOffsetBox.Text ?? string.Empty;
        UpdateAniRssWizardButtons();
    }

    private void AniRssWizardPreviewButton_Click(object sender, RoutedEventArgs e)
    {
        if (_aniRssWizardBusy) return;
        _ = RunAniRssWizardPreviewAsync();
    }

    private void AniRssWizardAddButton_Click(object sender, RoutedEventArgs e)
    {
        if (_aniRssWizardBusy) return;
        _ = RunAniRssWizardAddAsync();
    }
}
