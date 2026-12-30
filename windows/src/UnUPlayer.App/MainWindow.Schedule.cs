using System.Collections.ObjectModel;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using UnUPlayer.App.AniRss;
using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Schedule;
using UnUPlayer.App.Network;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private const int ExactSubjectSearchWaitMs = 2000;
    private readonly ScheduleSearchCache _scheduleSearchCache = new();

    private SchedulePosterLoader? _schedulePosterLoader;
    private List<SchedulePosterTarget> _schedulePosterTargets = [];
    private ObservableCollection<ScheduleEntry> _scheduleCardOrder = [];
    private ScheduleLibraryIndex _scheduleLibraryIndex = ScheduleLibraryIndex.Empty;
    private int _scheduleLibraryIndexLoadGeneration;
    private int _scheduleLibraryIndexAppliedGeneration;
    private long _scheduleCacheWriteSequence;
    private IReadOnlyList<ScheduleWatch> _scheduleWatches = [];
    private IReadOnlyList<ScheduleEntry> _scheduleMarkedEntries = [];
    private IReadOnlyList<ScheduleEntry> _scheduleSearchResults = [];
    private string _scheduleView = "week";
    private string _scheduleSearchQuery = string.Empty;
    private bool _scheduleSearchBusy;
    private bool _scheduleSearchFailed;
    private bool _scheduleSearchCanceled;
    private CancellationTokenSource? _scheduleSearchCts;
    private int _scheduleSearchGeneration;
    private bool _scheduleWatchesBusy;
    private int _scheduleWatchesGeneration;
    private bool? _scheduleRecognizeAnimeApplied;
    private bool _scheduleRenderOnResume;
    private bool _scheduleLoadWasCanceled;
    private string? _schedulePendingCalendar;
    private bool _scheduleStatusUiDirty;
    private string? _scheduleWeekNotice;
    private string? _scheduleSearchNotice;
    private string? _scheduleMarkedNotice;
    private string? _scheduleSaveNotice;
    private readonly Dictionary<int, long> _scheduleActiveWriteReads = [];
    private int _scheduleWriteReadSequence;
    private readonly Dictionary<ScheduleStatus, Button> _scheduleDetailStatusButtons = [];
    private long _scheduleDetailSubjectId;
    private ScheduleEntry? _scheduleDetailEntry;
    private BangumiScrapeSubject? _scheduleDetailSubject;
    private int _scheduleDetailGeneration;
    private CancellationTokenSource? _scheduleDetailCts;
    private long _scheduleDetailFocusReturnSubjectId;
    private readonly Dictionary<long, Control> _scheduleDetailButtons = [];
    private readonly Dictionary<long, Button> _scheduleSubscribeButtons = [];
    private readonly HashSet<Control> _scheduleDetailDisabledControls = [];
    private IReadOnlyList<BangumiScrapeEpisode> _scheduleDetailEpisodes = [];
    private Task<IReadOnlyList<BangumiScrapeEpisode>>? _scheduleEpisodeRequest;
    private bool _scheduleDetailEpisodesLoaded;
    private bool _scheduleDetailEpisodesFailed;
    private string _scheduleDetailStatusNotice = string.Empty;
    private string? _scheduleDetailSaveNotice;
    private ScheduleLibraryMatch? _scheduleDetailLibraryMatch;
    private LibraryShowRecord? _scheduleDetailLocalShow;
    private LibrarySeasonRecord? _scheduleDetailLocalSeason;
    private int _scheduleDetailLocalGeneration;
    private CancellationTokenSource? _scheduleDetailLocalCts;
    private bool _scheduleDetailLocalSeasonSyncing;

    private bool IsSchedulePageActive() =>
        _currentPage == "schedule" &&
        SchedulePage.Visibility == Visibility.Visible &&
        !_hiddenToTray &&
        !App.Instance.IsExiting;

    private void BuildScheduleWeekdayButtons()
    {
        _scheduleWeekdayButtons.Clear();
        ScheduleWeekdayPanel.Children.Clear();
        ScheduleWeekdayPanel.ColumnDefinitions.Clear();
        for (var weekday = 1; weekday <= 7; weekday++)
        {
            ScheduleWeekdayPanel.ColumnDefinitions.Add(new ColumnDefinition());
            var button = new Button
            {
                Tag = weekday,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(2, 5, 2, 5),
                MinWidth = 0,
                MinHeight = 0,
                CornerRadius = new CornerRadius(8),
            };
            Grid.SetColumn(button, weekday - 1);
            button.Click += ScheduleWeekdayButton_Click;
            _scheduleWeekdayButtons.Add(button);
            ScheduleWeekdayPanel.Children.Add(button);
        }
        _schedulePageReady = true;
        UpdateScheduleWeekdayUi();
        RefreshScheduleSearchHistoryUi();
        UpdateScheduleViewUi();
    }

    private void ScheduleWeekdayButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int weekday } || !ScheduleTime.IsValidWeekday(weekday)) return;
        SelectScheduleWeekday(weekday);
    }

    private void SelectScheduleWeekday(int weekday)
    {
        _scheduleUserSelectedWeekday = true;
        if (_scheduleSelectedWeekday == weekday)
        {
            UpdateScheduleWeekdayUi();
            return;
        }
        _scheduleSelectedWeekday = weekday;
        UpdateScheduleWeekdayUi();
        RenderScheduleEntries();
    }

    /// <summary>未手动选周时跟随本地日期切换默认星期；无论是否变更都刷新“今天”徽标。</summary>
    private bool SyncScheduleDefaultWeekday()
    {
        var today = ScheduleTime.CurrentWeekday(DateTimeOffset.Now);
        var changed = false;
        if (!_scheduleUserSelectedWeekday && _scheduleSelectedWeekday != today)
        {
            _scheduleSelectedWeekday = today;
            changed = true;
        }
        UpdateScheduleWeekdayUi();
        return changed;
    }

    private void UpdateScheduleWeekdayUi()
    {
        var today = ScheduleTime.CurrentWeekday(DateTimeOffset.Now);
        var showToday = _scheduleSelectedQuarter is null;
        foreach (var button in _scheduleWeekdayButtons)
        {
            if (button.Tag is not int weekday) continue;
            var selected = weekday == _scheduleSelectedWeekday;
            var label = ScheduleTime.WeekdayLabel(weekday);
            var isToday = showToday && weekday == today;
            button.Content = isToday ? "今天" : label;
            AutomationProperties.SetName(button, isToday ? $"{label}，今天" : label);
            ToolTipService.SetToolTip(button, label);
            StyleScheduleTab(button, selected);
        }
    }

    private void ApplyScheduleTheme()
    {
        if (!_schedulePageReady) return;
        if (!IsSchedulePageActive())
        {
            // 仅托盘隐藏期间需要标记待恢复重绘；其他页面会在进入时间表时正常重绘。
            if (_hiddenToTray) _scheduleRenderOnResume = true;
            return;
        }
        UpdateScheduleWeekdayUi();
        UpdateScheduleViewUi();
        if (ScheduleDetailOverlay.Visibility == Visibility.Visible)
        {
            StyleScheduleDetailUi();
            RefreshScheduleDetailStatusUi();
            if (_scheduleDetailEpisodesLoaded)
            {
                ApplyScheduleDetailEpisodes(_scheduleDetailEpisodes, _scheduleDetailEpisodesFailed);
            }
            if (_scheduleDetailLocalShow is not null)
            {
                UpdateScheduleDetailLocalEpisodes(_scheduleDetailLocalSeason);
            }
        }
        if (AniRssWizardOverlay.Visibility == Visibility.Visible)
        {
            StyleAniRssWizardUi();
            RenderAniRssWizard();
        }
        if (_scheduleEntries.Count > 0 || _scheduleMarkedEntries.Count > 0 || _scheduleSearchResults.Count > 0 ||
            _scheduleView == AniRssScheduleView || _scheduleSelectedQuarter is not null)
        {
            RenderScheduleEntries();
        }
    }

    private string ScheduleStatusTextForCurrentView()
    {
        if (!string.IsNullOrEmpty(_scheduleSaveNotice)) return _scheduleSaveNotice!;
        var recognizeAnime = SettingsStore.Current.Library.RecognizeAnime;
        if (_scheduleView == "search")
        {
            if (!recognizeAnime) return "番剧识别总开关已关闭，搜索已停用";
            if (_scheduleSearchBusy) return "正在搜索番剧…";
            if (_scheduleSearchFailed) return _scheduleSearchNotice ?? "搜索番剧失败，请稍后重试";
            return string.Empty;
        }
        if (_scheduleView == "marked")
        {
            if (_scheduleWatchesBusy) return "正在加载已标记番剧…";
            return _scheduleMarkedNotice ?? string.Empty;
        }
        if (_scheduleView == AniRssScheduleView)
        {
            if (!recognizeAnime) return "番剧识别总开关已关闭，Ani-RSS 已停用";
            if (_aniRssSubscriptionsBusy) return "正在加载 Ani-RSS 订阅…";
            if (_aniRssOperationBusy) return _aniRssSubscriptionsNotice ?? "正在处理 Ani-RSS 订阅操作…";
            var inspection = AniRssConnectionService.Inspect(SettingsStore.Current.AniRss);
            if (!inspection.State.Configured)
            {
                return string.IsNullOrEmpty(inspection.ErrorMessage)
                    ? "Ani-RSS 尚未连接，请在设置中完成连接验证"
                    : $"Ani-RSS 尚未连接：{inspection.ErrorMessage}";
            }
            return _aniRssSubscriptionsNotice ?? string.Empty;
        }
        if (!recognizeAnime) return "番剧识别总开关已关闭，时间表网络刷新已停用";
        if (_scheduleSelectedQuarter is not null)
        {
            if (_scheduleSeasonLoading) return _scheduleSeasonSnapshot is null ? "正在加载历史季度…" : "正在更新历史季度…";
            if (_scheduleSeasonFailed)
            {
                return _scheduleSeasonNotice ?? _scheduleSeasonError ?? "加载历史季度失败，请稍后重试";
            }
            if (!string.IsNullOrEmpty(_scheduleSeasonNotice)) return _scheduleSeasonNotice!;
            if (CurrentSeasonSnapshotForDisplay()?.Truncated == true) return "数据达到上限，仅显示部分条目";
            return string.Empty;
        }
        if (_scheduleLoading) return _scheduleLoaded ? "正在更新时间表…" : "正在加载时间表…";
        if (!string.IsNullOrEmpty(_scheduleWeekNotice)) return _scheduleWeekNotice!;
        return _scheduleEntries.Count == 0 ? "时间表为空" : string.Empty;
    }

    private void RefreshScheduleStatusText()
    {
        if (_schedulePageReady) ShowScheduleNotice(ScheduleStatusTextForCurrentView());
    }

    private void ShowScheduleNotice(string message)
    {
        ScheduleStatusText.Text = message;
        ScheduleStatusText.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    // 磁盘快照可能比番剧库索引先到。中断后仍需补查索引，是否联网由加载流程单独判断。
    internal static bool CanReuseScheduleOnResume(bool loaded, bool loadCanceled, long refreshedAtMs, long nowMs) =>
        loaded && !loadCanceled && ScheduleCacheStore.IsFresh(refreshedAtMs, nowMs);

    internal static bool ShouldResumeCalendar(string view, bool hasQuarter, bool recognizeAnime, bool loading, bool canReuse) =>
        recognizeAnime && !loading && !canReuse && view != AniRssScheduleView && !(view == "week" && hasQuarter);

    private bool TryResumeCalendar()
    {
        var canReuse = CanReuseScheduleOnResume(_scheduleLoaded, _scheduleLoadWasCanceled,
            _scheduleRefreshedAtMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (!ShouldResumeCalendar(_scheduleView, _scheduleSelectedQuarter is not null,
                SettingsStore.Current.Library.RecognizeAnime, _scheduleLoading, canReuse)) return false;
        // 由加载入口消费中断标记。快照仍新鲜时只补查观看计划和本地库索引。
        _ = LoadScheduleAsync(forceRefresh: false);
        return true;
    }

    private void ResumeScheduleOnShow()
    {
        if (!IsSchedulePageActive()) return;
        var recognizeAnime = SettingsStore.Current.Library.RecognizeAnime;
        _scheduleRecognizeAnimeApplied = recognizeAnime;
        var interrupted = _scheduleLoadWasCanceled || _scheduleStatusUiDirty;
        _scheduleStatusUiDirty = false;
        var needsRender = SyncScheduleDefaultWeekday() || _scheduleRenderOnResume || interrupted;
        _scheduleRenderOnResume = false;
        if (_scheduleView == AniRssScheduleView)
        {
            UpdateScheduleViewUi();
            RenderScheduleEntries();
            if (recognizeAnime && !_aniRssSubscriptionsLoaded && !_aniRssSubscriptionsBusy)
            {
                _ = LoadAniRssSubscriptionsAsync(forceRefresh: false);
            }
            return;
        }
        if (!recognizeAnime)
        {
            var selectionCleared = ClearScheduleSeasonSelection();
            CancelScheduleLoad();
            CancelSchedulePosters();
            CancelScheduleSearch();
            UpdateScheduleViewUi();
            if (needsRender || selectionCleared) RenderScheduleEntries();
            else
            {
                RefreshScheduleStatusText();
                ResumeSchedulePosters(allowNetwork: false);
            }
            return;
        }
        UpdateScheduleViewUi();
        if (_scheduleView == "week" && _scheduleSelectedQuarter is not null)
        {
            EnsureScheduleSeasonLoaded();
            // 季度加载已同步渲染快照并启动海报查询，避免重复重建同一批卡片。
            if (_scheduleSeasonLoading) return;
        }
        if (TryResumeCalendar()) return;
        // 周表仍新鲜时不会重新取日历，单独补回托盘隐藏时被中断的本地标记查询。
        if (interrupted && _scheduleView == "search" && _scheduleSearchCanceled && _scheduleSearchResults.Count > 0)
            _ = RefreshScheduleWatchesAsync();
        if (needsRender)
        {
            RenderScheduleEntries();
        }
        else
        {
            RefreshScheduleStatusText();
            if (_schedulePosterCts is null) ResumeSchedulePosters(allowNetwork: true);
        }
    }

    private void InvalidateSchedulePosterCache()
    {
        // 保留当前列表及滚动位置，作废旧批次已排队的回调和被清理的本地路径。
        CancelSchedulePosters();
        _schedulePosterPaths.Clear();
        foreach (var image in _schedulePosterImages.Values)
        {
            image.Source = null;
            image.Tag = null;
        }
        if (IsSchedulePageActive()) ResumeSchedulePosters(SettingsStore.Current.Library.RecognizeAnime);
    }

    private void ResumeSchedulePosters(bool allowNetwork)
    {
        // 只补回被隐藏操作打断的查询，保留可见海报与滚动位置。离线标记也能复用缓存。
        var pending = _schedulePosterTargets
            .Where(target => !_schedulePosterPaths.ContainsKey(target.SubjectId)).ToList();
        if (pending.Count > 0) StartSchedulePosterLoading(pending, allowNetwork);
        foreach (var (id, image) in _schedulePosterImages)
            if (image.Source is null && _schedulePosterPaths.TryGetValue(id, out var path))
                TrySetSchedulePoster(image, path);
    }

    private void ScheduleWeekViewButton_Click(object sender, RoutedEventArgs e) => SwitchScheduleView("week");

    private void ScheduleMarkedViewButton_Click(object sender, RoutedEventArgs e) => SwitchScheduleView("marked");

    private void SwitchScheduleView(string view)
    {
        if (!_schedulePageReady || view is not ("week" or "marked" or "anirss")) return;
        if (_aniRssWizardOpen) CloseAniRssWizard(restoreFocus: false);
        var previous = _scheduleView;
        CancelScheduleSearch();
        if (view != "week") CancelScheduleSeasonLoad();
        _scheduleSaveNotice = null;
        _scheduleView = view;
        if (view == "week" && _scheduleSelectedQuarter is not null)
        {
            ClearScheduleSeasonSelection();
        }
        if (previous == AniRssScheduleView && view != AniRssScheduleView)
        {
            LeaveAniRssScheduleView();
        }
        if (view == AniRssScheduleView)
        {
            UpdateScheduleViewUi();
            RenderScheduleEntries();
            _ = LoadAniRssSubscriptionsAsync(forceRefresh: false);
            return;
        }
        if (view == "marked")
        {
            _scheduleMarkedNotice = null;
            _scheduleWatchesBusy = true;
            UpdateScheduleViewUi();
            RenderScheduleEntries();
            _ = RefreshScheduleWatchesAsync();
            return;
        }
        UpdateScheduleViewUi();
        if (!TryResumeCalendar()) RenderScheduleEntries();
    }

    private void LeaveAniRssScheduleView()
    {
        if (_aniRssWizardOpen) CloseAniRssWizard(restoreFocus: false);
        CancelAniRssSubscriptionLoad();
        CancelAniRssOperation();
        RefreshScheduleSearchHistoryUi();
    }

    private void UpdateScheduleViewUi()
    {
        if (!_schedulePageReady) return;
        var isWeek = _scheduleView == "week";
        var isMarked = _scheduleView == "marked";
        var isSearch = _scheduleView == "search";
        var isAniRss = _scheduleView == AniRssScheduleView;
        ScheduleCalendar.Visibility = isWeek ? Visibility.Visible : Visibility.Collapsed;
        SchedulePosterGrid.Visibility = isAniRss ? Visibility.Collapsed : Visibility.Visible;
        ScheduleSubscriptionScroller.Visibility = isAniRss ? Visibility.Visible : Visibility.Collapsed;
        var recognizeAnime = SettingsStore.Current.Library.RecognizeAnime;
        ScheduleQuarterBar.Visibility = isWeek && recognizeAnime ? Visibility.Visible : Visibility.Collapsed;
        UpdateScheduleQuarterBar();
        ScheduleStatusFilterCombo.Visibility = isSearch || isAniRss ? Visibility.Collapsed : Visibility.Visible;
        ScheduleRefreshButton.Visibility = isWeek || isAniRss ? Visibility.Visible : Visibility.Collapsed;
        var refreshLabel = isAniRss ? "刷新订阅" : $"刷新{ScheduleWeekHeaderTitle()}";
        AutomationProperties.SetName(ScheduleRefreshButton, refreshLabel);
        ToolTipService.SetToolTip(ScheduleRefreshButton, refreshLabel);
        StyleScheduleTab(ScheduleWeekViewButton, isWeek);
        StyleScheduleTab(ScheduleMarkedViewButton, isMarked);
        StyleScheduleTab(ScheduleAniRssViewButton, isAniRss);
        var aniRssConfigured = isAniRss && AniRssConnectionService.Inspect(SettingsStore.Current.AniRss).State.Configured;
        var weekBusy = _scheduleSelectedQuarter is not null ? _scheduleSeasonLoading : _scheduleLoading;
        ScheduleRefreshButton.IsEnabled =
            (isWeek && recognizeAnime && !weekBusy) ||
            (isAniRss && recognizeAnime && aniRssConfigured && !_aniRssSubscriptionsBusy && !_aniRssOperationBusy);
        // 搜索进行中仍允许修改条件、提交新关键词。旧请求由代次和取消令牌共同拦截。
        ScheduleSearchBox.IsEnabled = recognizeAnime;
        ScheduleSearchButton.IsEnabled = recognizeAnime;
        ScheduleSearchHistoryButton.IsEnabled = recognizeAnime;
        SuppressScheduleBackgroundControlsIfDetailOpen();
    }

    private void SuppressScheduleBackgroundControlsIfDetailOpen()
    {
        if (ScheduleDetailOverlay.Visibility == Visibility.Visible ||
            AniRssWizardOverlay.Visibility == Visibility.Visible)
        {
            SuppressScheduleBackgroundControls();
        }
    }

    private void ScheduleStatusFilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_schedulePageReady || _syncingUi) return;
        if (ScheduleStatusFilterCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        if (tag is not ("all" or "want" or "watching" or "dropped")) return;
        _scheduleFilter = tag;
        RenderScheduleEntries();
    }

    private void ScheduleRefreshButton_Click(object sender, RoutedEventArgs e)
    {
        if (_scheduleView == AniRssScheduleView)
        {
            _scheduleSaveNotice = null;
            RefreshAniRssSubscriptions();
            return;
        }
        if (_scheduleSelectedQuarter is not null)
        {
            if (_scheduleSeasonLoading) return;
            if (!SettingsStore.Current.Library.RecognizeAnime)
            {
                ShowScheduleNotice("番剧识别总开关已关闭，请在设置中开启后刷新时间表");
                return;
            }
            _scheduleSaveNotice = null;
            _ = LoadScheduleSeasonAsync(forceRefresh: true);
            return;
        }
        if (_scheduleLoading) return;
        if (!SettingsStore.Current.Library.RecognizeAnime)
        {
            ShowScheduleNotice("番剧识别总开关已关闭，请在设置中开启后刷新时间表");
            return;
        }
        _scheduleSaveNotice = null;
        _ = LoadScheduleAsync(forceRefresh: true);
    }

    private void ScheduleSearchButton_Click(object sender, RoutedEventArgs e) => TriggerScheduleSearch();

    private void ScheduleSearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        TriggerScheduleSearch();
    }

    private void ScheduleSearchHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string keyword }) return;
        ScheduleSearchHistoryFlyout.Hide();
        ScheduleSearchBox.Text = keyword;
        TriggerScheduleSearch(keyword);
    }

    private void TriggerScheduleSearch(string? keywordOverride = null)
    {
        if (!_schedulePageReady) return;
        _scheduleSaveNotice = null;
        if (!SettingsStore.Current.Library.RecognizeAnime)
        {
            RefreshScheduleStatusText();
            ShowScheduleNotice("番剧识别总开关已关闭，搜索已停用");
            return;
        }
        var keyword = ScheduleSearchQuery.Normalize(keywordOverride ?? ScheduleSearchBox.Text);
        if (keyword.Length == 0)
        {
            CancelScheduleSearch();
            if (_scheduleView == "search")
            {
                _scheduleSearchQuery = string.Empty;
                _scheduleSearchResults = [];
                _scheduleSearchFailed = false;
                _scheduleSearchCanceled = false;
                _scheduleSearchNotice = null;
                RenderScheduleEntries();
            }
            ShowScheduleNotice("请输入番剧名称或条目 ID");
            return;
        }
        if (!string.Equals(ScheduleSearchBox.Text, keyword, StringComparison.Ordinal))
        {
            ScheduleSearchBox.Text = keyword;
        }
        if (_scheduleSearchBusy && string.Equals(_scheduleSearchQuery, keyword, StringComparison.Ordinal)) return;
        _ = SearchScheduleAsync(keyword);
    }

    private static long? TryParseScheduleSubjectId(string keyword) =>
        ScheduleSearchQuery.TryParseSubjectId(keyword);

    private static async Task<BangumiScrapeSubject?> LoadExactSubjectAsync(
        BangumiScrapeClient api,
        long subjectId,
        CancellationToken ct)
    {
        try
        {
            return await api.GetSubjectAsync(subjectId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"按 subject ID 搜索番剧失败: {ex.GetType().Name}");
            return null;
        }
    }

    private static async Task ObserveSilentlyAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            // 取消或失败的结果由发起搜索的一方统一处理。
        }
    }

    private async Task SearchScheduleAsync(string keyword)
    {
        CancelScheduleSearch();
        CancelScheduleSeasonLoad();
        if (_scheduleView == AniRssScheduleView) LeaveAniRssScheduleView();
        var generation = ++_scheduleSearchGeneration;
        var cts = new CancellationTokenSource();
        _scheduleSearchCts = cts;
        _scheduleSearchBusy = true;
        _scheduleSearchFailed = false;
        _scheduleSearchCanceled = false;
        _scheduleSearchNotice = null;
        _scheduleSearchQuery = keyword;
        _scheduleView = "search";
        _scheduleSearchResults = [];
        UpdateScheduleViewUi();
        RenderScheduleEntries();
        var readId = 0;
        try
        {
            var version = GatewayConnectionPolicy.Snapshot.Version ^
                (BangumiEndpointPolicy.Version << 32);
            var writeVersionBeforeSearch = _scheduleStatusWriteVersion;
            readId = BeginScheduleWriteRead(writeVersionBeforeSearch);
            var libraryIndexGeneration = BeginScheduleLibraryIndexLoad();
            var token = cts.Token;
            var localDataTask = Task.Run(() =>
            {
                var watches = SourcesStore.ListScheduleWatches();
                token.ThrowIfCancellationRequested();
                var loaded = ScheduleLibraryService.TryLoadIndex(out var index);
                return (Watches: watches, Index: index, Loaded: loaded);
            }, token);
            _ = ObserveSilentlyAsync(localDataTask);
            var entries = _scheduleSearchCache.Find(keyword, version, Environment.TickCount64);
            if (entries is null)
            {
                using var api = new BangumiScrapeClient();
                using var exactWaitCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                var exactTask = TryParseScheduleSubjectId(keyword) is long subjectId
                    ? LoadExactSubjectAsync(api, subjectId, exactWaitCts.Token)
                    : null;
                if (exactTask is not null) _ = ObserveSilentlyAsync(exactTask);
                var searchTask = api.SearchAsync(keyword, ScheduleSearchMapper.MaxResults, token);
                _ = ObserveSilentlyAsync(searchTask);
                if (exactTask is not null)
                {
                    await Task.WhenAny(exactTask, searchTask);
                    // 精确 ID 先返回时即可打开详情，关键词结果完成后仍合并展示。
                    if (exactTask.IsCompletedSuccessfully && exactTask.Result is { } hit && !searchTask.IsCompleted &&
                        IsCurrent())
                    {
                        _scheduleSearchResults = _scheduleLibraryIndex.Apply(ApplyLocalStatusWrites(
                            ScheduleSearchMapper.BuildEntries([hit], _scheduleWatches)));
                        RenderScheduleEntries(reuseCards: true);
                    }
                }

                IReadOnlyList<BangumiScrapeSubject> results;
                Exception? searchError = null;
                try { results = await searchTask; }
                catch (Exception ex) when (exactTask is not null && !token.IsCancellationRequested)
                {
                    results = [];
                    searchError = ex;
                }
                BangumiScrapeSubject? exact = null;
                if (exactTask is not null)
                {
                    try
                    {
                        exact = await exactTask.WaitAsync(TimeSpan.FromMilliseconds(ExactSubjectSearchWaitMs), token);
                    }
                    catch (TimeoutException) { exactWaitCts.Cancel(); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                }
                if (exact is null && searchError is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(searchError).Throw();
                if (!IsCurrent()) return;
                entries = ScheduleSearchMapper.BuildEntries(exact is null ? results : [exact, .. results]);
                // 不缓存部分请求失败的结果，允许用户立即重试。
                if (searchError is null && (exactTask is null || exact is not null))
                    _scheduleSearchCache.Remember(keyword, version, Environment.TickCount64, entries);
            }

            if (!IsCurrent()) return;
            if (!localDataTask.IsCompleted && entries.Count > 0)
            {
                // 先用已有的本地状态显示在线或缓存结果。全库扫描完成后再原位补齐。
                _scheduleSearchResults = _scheduleLibraryIndex.Apply(
                    ScheduleSeason.ApplyWatchStatuses(entries, _scheduleWatches, _scheduleLocalStatusWrites));
                RenderScheduleEntries(reuseCards: true);
            }
            try
            {
                var local = await localDataTask;
                if (!IsCurrent()) return;
                ApplyScheduleLibraryIndexLoad(libraryIndexGeneration, local.Loaded, local.Index);
                _scheduleWatches = MergeWatchesWithLocalWrites(local.Watches, _scheduleEntries, writeVersionBeforeSearch);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                if (!IsCurrent()) return;
                AppLog.Warn($"搜索时读取本地标记和索引失败，保留已有标记: {ex.GetType().Name}");
            }
            _scheduleSearchResults = _scheduleLibraryIndex.Apply(
                ScheduleSeason.ApplyWatchStatuses(entries, _scheduleWatches, _scheduleLocalStatusWrites));
            // 先绘制至多二十个结果，不让所有历史季度的索引合并阻塞第一屏。
            RenderScheduleEntries(reuseCards: true);
            await ApplyScheduleLibraryIndexToSnapshotsAsync(token);
            if (!IsCurrent())
            {
                if (_hiddenToTray) _scheduleStatusUiDirty = true;
                return;
            }

            bool IsCurrent() => !token.IsCancellationRequested && generation == _scheduleSearchGeneration &&
                _scheduleView == "search" && IsSchedulePageActive();
            _scheduleSearchBusy = false;
            _scheduleSearchFailed = false;
            _scheduleSearchCanceled = false;
            _scheduleSearchNotice = null;
            RecordScheduleSearchHistory(keyword);
            RenderScheduleEntries(reuseCards: true);
        }
        catch (OperationCanceledException)
        {
            // 页面离开、隐藏、切换视图或发起新搜索时取消。
        }
        catch (ObjectDisposedException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (generation != _scheduleSearchGeneration || !IsSchedulePageActive())
            {
                return;
            }
            _scheduleSearchBusy = false;
            _scheduleSearchFailed = true;
            _scheduleSearchCanceled = false;
            _scheduleSaveNotice = null;
            AppLog.Warn($"搜索番剧失败: {ex.GetType().Name}");
            _scheduleSearchNotice = ex is BangumiApiException
                ? $"搜索番剧失败：{ex.Message}"
                : "搜索番剧失败，请稍后重试";
            UpdateScheduleViewUi();
            RenderScheduleEntries();
        }
        finally
        {
            if (readId != 0) EndScheduleWriteRead(readId);
            if (ReferenceEquals(_scheduleSearchCts, cts))
            {
                _scheduleSearchCts = null;
                _scheduleSearchBusy = false;
            }
            cts.Dispose();
        }
    }

    private void CancelScheduleSearch()
    {
        if (_scheduleSearchBusy && _scheduleView == "search")
        {
            _scheduleStatusUiDirty = true;
            _scheduleSearchCanceled = true;
            _scheduleSearchFailed = false;
            _scheduleSearchNotice = null;
        }
        _scheduleSearchGeneration++;
        _scheduleSearchBusy = false;
        var cts = _scheduleSearchCts;
        _scheduleSearchCts = null;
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
        RefreshScheduleStatusText();
    }

    private void RecordScheduleSearchHistory(string keyword)
    {
        var current = SettingsStore.Current.Library.ScheduleSearchHistory ?? [];
        var updated = ScheduleSearchHistoryPolicy.Update(current, keyword);
        if (current.Count == updated.Count && current.SequenceEqual(updated, StringComparer.Ordinal)) return;
        SettingsStore.Current.Library.ScheduleSearchHistory = updated.ToList();
        SettingsStore.RequestSave();
        RefreshScheduleSearchHistoryUi();
    }

    private void RefreshScheduleSearchHistoryUi()
    {
        if (!_schedulePageReady) return;
        ScheduleSearchHistoryPanel.Children.Clear();
        var history = SettingsStore.Current.Library.ScheduleSearchHistory;
        foreach (var keyword in history)
        {
            var button = new Button
            {
                Content = keyword,
                Tag = keyword,
                Padding = new Thickness(10, 4, 10, 4),
                MinWidth = 0,
                MinHeight = 0,
                CornerRadius = new CornerRadius(8),
                FontSize = 11.5,
            };
            button.Click += ScheduleSearchHistoryButton_Click;
            ScheduleSearchHistoryPanel.Children.Add(button);
        }
        ScheduleSearchHistoryButton.Visibility = history.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task RefreshScheduleWatchesAsync()
    {
        var generation = ++_scheduleWatchesGeneration;
        var writeVersionBeforeRefresh = _scheduleStatusWriteVersion;
        var readId = 0;
        _scheduleMarkedNotice = null;
        _scheduleSaveNotice = null;
        _scheduleWatchesBusy = true;
        try
        {
            readId = BeginScheduleWriteRead(writeVersionBeforeRefresh);
            var libraryIndexGeneration = BeginScheduleLibraryIndexLoad();
            var localData = await Task.Run(() =>
            {
                var localWatches = SourcesStore.ListScheduleWatches();
                var loaded = ScheduleLibraryService.TryLoadIndex(out var index);
                return (Watches: localWatches, LibraryIndex: index, LibraryIndexLoaded: loaded);
            });
            if (generation != _scheduleWatchesGeneration) return;
            var indexApplied = ApplyScheduleLibraryIndexLoad(
                libraryIndexGeneration,
                localData.LibraryIndexLoaded,
                localData.LibraryIndex);
            _scheduleWatches = ApplyLocalStatusWritesToWatches(localData.Watches);
            await ApplyScheduleLibraryIndexToSnapshotsAsync();
            if (generation != _scheduleWatchesGeneration) return;
            _scheduleMarkedNotice = null;
            _scheduleWatchesBusy = false;
            EndScheduleWriteRead(readId);
            readId = 0;
            if (IsSchedulePageActive())
            {
                // 搜索预览可能先于本地观看记录返回，即使索引不变也要应用最新标记。
                if (_scheduleView is "marked" or "search" || indexApplied)
                {
                    RenderScheduleEntries(reuseCards: true);
                }
                else
                {
                    RefreshScheduleStatusText();
                }
            }
            else
            {
                _scheduleStatusUiDirty = true;
            }
        }
        catch (Exception ex)
        {
            if (generation != _scheduleWatchesGeneration) return;
            _scheduleWatchesBusy = false;
            _scheduleSaveNotice = null;
            _scheduleMarkedNotice = "读取已标记番剧失败，请稍后重试";
            AppLog.Warn($"读取已标记番剧失败: {ex.GetType().Name}");
            if (IsSchedulePageActive() && _scheduleView == "marked")
            {
                RenderScheduleEntries();
            }
            else if (_hiddenToTray && _scheduleView == "marked")
            {
                _scheduleStatusUiDirty = true;
            }
        }
        finally
        {
            if (readId != 0) EndScheduleWriteRead(readId);
        }
    }

    private void RefreshScheduleRecognitionFromStore()
    {
        if (!_schedulePageReady || !IsSchedulePageActive()) return;
        var recognizeAnime = SettingsStore.Current.Library.RecognizeAnime;
        var changed = _scheduleRecognizeAnimeApplied != recognizeAnime;
        _scheduleRecognizeAnimeApplied = recognizeAnime;
        if (!recognizeAnime)
        {
            var selectionCleared = ClearScheduleSeasonSelection();
            CancelScheduleSeasonLoad();
            UpdateScheduleViewUi();
            if (!changed)
            {
                if (selectionCleared && IsSchedulePageActive()) RenderScheduleEntries();
                return;
            }
            CancelScheduleLoad();
            CancelSchedulePosters();
            CancelScheduleSearch();
            CancelAniRssSubscriptionLoad();
            CancelAniRssOperation();
            CloseAniRssWizard(restoreFocus: false);
            CloseScheduleDetail();
            _scheduleLoading = false;
            _scheduleLoadWasCanceled = false;
            UpdateScheduleViewUi();
            RenderScheduleEntries();
            return;
        }
        UpdateScheduleViewUi();
        if (!changed) return;
        _scheduleLoadWasCanceled = false;
        if (_scheduleView == "week" && _scheduleSelectedQuarter is not null)
        {
            EnsureScheduleSeasonLoaded();
        }
        if (_scheduleView == AniRssScheduleView)
        {
            RenderScheduleEntries();
            if (!_aniRssSubscriptionsLoaded && !_aniRssSubscriptionsBusy)
            {
                _ = LoadAniRssSubscriptionsAsync(forceRefresh: false);
            }
            return;
        }
        if (!_scheduleLoaded && !_scheduleLoading)
        {
            _ = LoadScheduleAsync(forceRefresh: false);
        }
        else if (_scheduleLoaded && !_scheduleLoading)
        {
            RenderScheduleEntries();
        }
    }

    private void CancelScheduleLoad()
    {
        if (_scheduleLoading || _schedulePendingCalendar is not null) _scheduleLoadWasCanceled = true;
        _scheduleLoadGeneration++;
        _scheduleLoading = false;
        var cts = _scheduleLoadCts;
        _scheduleLoadCts = null;
        if (cts is null) return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void ClearScheduleLoadState(CancellationTokenSource cts)
    {
        if (!ReferenceEquals(_scheduleLoadCts, cts)) return;
        _scheduleLoadCts = null;
        _scheduleLoading = false;
        _scheduleLoadWasCanceled = false;
        if (IsSchedulePageActive())
        {
            UpdateScheduleViewUi();
        }
    }

    private int BeginScheduleLibraryIndexLoad() => ++_scheduleLibraryIndexLoadGeneration;

    private bool ApplyScheduleLibraryIndexLoad(int generation, bool loaded, ScheduleLibraryIndex index)
    {
        if (!loaded || generation <= _scheduleLibraryIndexAppliedGeneration) return false;
        _scheduleLibraryIndexAppliedGeneration = generation;
        _scheduleLibraryIndex = index;
        return true;
    }

    private async Task ApplyScheduleLibraryIndexToSnapshotsAsync(CancellationToken ct = default)
    {
        var batch = await ComputeScheduleRefreshBatchAsync(ct);
        _scheduleEntries = batch.WeekEntries;
        if (batch.Current is { } season)
        {
            _scheduleSeasonSnapshot = season;
            StoreScheduleSeasonSnapshot(season);
        }
        foreach (var (quarter, snapshot) in batch.CacheEntries)
        {
            if (_scheduleSeasonSnapshot?.Quarter == quarter) continue;
            StoreScheduleSeasonSnapshot(snapshot);
        }
        _scheduleMarkedEntries = _scheduleLibraryIndex.Apply(
            ScheduleWatchMerge.BuildMarkedEntries(
                _scheduleWatches,
                _scheduleEntries,
                CachedScheduleSeasonEntries()));
        RefreshScheduleSearchSnapshot();
    }

    private void RefreshScheduleSearchSnapshot()
    {
        _scheduleSearchResults = _scheduleLibraryIndex.Apply(
            ScheduleSeason.ApplyWatchStatuses(_scheduleSearchResults, _scheduleWatches, _scheduleLocalStatusWrites));
        if (ScheduleDetailOverlay.Visibility == Visibility.Visible)
            RefreshScheduleDetailStatusUi();
    }

    private async Task LoadScheduleAsync(bool forceRefresh)
    {
        if (!IsSchedulePageActive()) return;
        SyncScheduleDefaultWeekday();
        if (AppPaths.Options.SmokePackage)
        {
            // 包验证仅渲染内存样本，既不请求在线日历，也不写入时间表快照。
            _scheduleLoadWasCanceled = false;
            RenderScheduleEntries();
            return;
        }
        var recognizeAnime = SettingsStore.Current.Library.RecognizeAnime;
        _scheduleRecognizeAnimeApplied = recognizeAnime;
        if (!recognizeAnime)
        {
            ClearScheduleSeasonSelection();
            CancelScheduleLoad();
            CancelSchedulePosters();
            _scheduleLoading = false;
            _scheduleLoadWasCanceled = false;
            _ = RefreshScheduleWatchesAsync();
            UpdateScheduleViewUi();
            RenderScheduleEntries();
            return;
        }
        var gateway = GatewayConnectionPolicy.Snapshot;
        await LoadScheduleDataAsync(forceRefresh, SourcesStore.ListScheduleWatches,
            (watches, token) => FetchWeekAsync(gateway, watches, token),
            token => FetchBroadcastTimesAsync(gateway, token));
    }

    private async Task LoadScheduleDataAsync(
        bool forceRefresh,
        Func<IReadOnlyList<ScheduleWatch>> readWatches,
        Func<IReadOnlyList<ScheduleWatch>, CancellationToken,
            Task<(string Json, IReadOnlyList<ScheduleEntry> Entries)>> fetchWeek,
        Func<CancellationToken, Task<Dictionary<long, DateTimeOffset>>>? fetchTimes = null)
    {
        if (_scheduleLoading && !forceRefresh) return;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        CancelScheduleLoad();
        var generation = ++_scheduleLoadGeneration;
        using var cts = new CancellationTokenSource();
        var token = cts.Token;
        _scheduleLoadCts = cts;
        _scheduleLoading = true;
        _scheduleLoadWasCanceled = false;
        var refresh = forceRefresh || !_scheduleLoaded || !ScheduleCacheStore.IsFresh(_scheduleRefreshedAtMs, now);
        if (refresh) _scheduleWeekNotice = null;
        RenderScheduleEntries(reuseCards: true);
        var writeVersion = _scheduleStatusWriteVersion;
        var readId = BeginScheduleWriteRead(writeVersion);
        var indexGeneration = BeginScheduleLibraryIndexLoad();
        bool Current() => !token.IsCancellationRequested && generation == _scheduleLoadGeneration && IsSchedulePageActive();
        try
        {
            // 日历文件与观看计划互不依赖。冷启动先显示带标记的快照，不等待全库索引或网络。
            var watchesTask = Task.Run(readWatches, token);
            var diskTask = !_scheduleLoaded
                ? Task.Run(() => ScheduleCacheStore.ReadCalendar(AppPaths.ScheduleCacheDir), token)
                : null;
            if (diskTask is not null) _ = ObserveSilentlyAsync(diskTask);
            var watches = await watchesTask;
            if (!Current()) return;
            // 本地标记独立于日历。即便没有快照或随后断网，也要立即补齐托盘恢复时保留的搜索预览。
            _scheduleWatches = MergeWatchesWithLocalWrites(watches, _scheduleEntries, writeVersion);
            if (_scheduleView == "search" && _scheduleSearchResults.Count > 0)
            {
                RefreshScheduleSearchSnapshot();
                RenderScheduleEntries(reuseCards: true);
            }
            var diskSnapshot = diskTask is null ? null : await diskTask;
            if (!Current()) return;
            if (diskSnapshot is { } cached)
            {
                _scheduleWatches = MergeWatchesWithLocalWrites(watches, cached.Entries, writeVersion);
                _scheduleEntries = ScheduleSeason.ApplyWatchStatuses(cached.Entries, _scheduleWatches);
                _scheduleLoaded = true;
                _scheduleRefreshedAtMs = cached.SavedAtMs;
                _schedulePendingCalendar = cached.PendingCalendar;
                refresh = forceRefresh || !ScheduleCacheStore.IsFresh(cached.SavedAtMs, now);
                RenderScheduleEntries(reuseCards: true);
            }

            var indexTask = Task.Run(() =>
            {
                var loaded = ScheduleLibraryService.TryLoadIndex(out var index);
                return (Loaded: loaded, Index: index);
            }, token);
            var onlineTask = refresh ? fetchWeek(watches, token) : null;
            // 附加时刻与日历并行，先把主日历送到界面。只在联网刷新或上次补全中断时发请求。
            using var timesCts = fetchTimes is not null && (refresh || _schedulePendingCalendar is not null)
                ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
            var timesTask = timesCts is null ? null : fetchTimes!(timesCts.Token);
            try
            {
                // 无快照时，远端日历先返回就先显示带观看标记的卡片并启动海报请求。
                // 索引完成后再原位补齐番剧库入口，期间不把预览当成已完成的加载。
                if (!_scheduleLoaded && onlineTask is not null && !indexTask.IsCompleted)
                {
                    await Task.WhenAny(indexTask, onlineTask);
                    if (onlineTask.IsCompletedSuccessfully && !indexTask.IsCompleted && Current())
                    {
                        var preview = await onlineTask;
                        _scheduleEntries = MergeScheduleLocalStatusWrites(preview.Entries, writeVersion);
                        _scheduleWatches = MergeWatchesWithLocalWrites(watches, preview.Entries, writeVersion);
                        RenderScheduleEntries(reuseCards: true);
                    }
                }
                var local = await indexTask;
                if (!Current()) return;
                ApplyScheduleLibraryIndexLoad(indexGeneration, local.Loaded, local.Index);
                if (_scheduleLoaded && (onlineTask is null || !onlineTask.IsCompletedSuccessfully))
                {
                    _scheduleWatches = MergeWatchesWithLocalWrites(watches, _scheduleEntries, writeVersion);
                    _scheduleEntries = ScheduleSeason.ApplyWatchStatuses(_scheduleEntries, _scheduleWatches);
                    await ApplyScheduleLibraryIndexToSnapshotsAsync(token);
                    if (!Current()) return;
                    if (onlineTask is null) _scheduleLoading = false;
                    RenderScheduleEntries(reuseCards: true);
                }
                string calendar;
                if (onlineTask is not null)
                {
                    var online = await onlineTask;
                    if (!Current()) return;
                    calendar = online.Json;
                    _scheduleEntries = MergeScheduleLocalStatusWrites(online.Entries, writeVersion);
                    _scheduleWatches = MergeWatchesWithLocalWrites(watches, online.Entries, writeVersion);
                    _scheduleRefreshedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    _schedulePendingCalendar = timesTask is null ? null : calendar;
                    _scheduleLoaded = true;
                    _scheduleWeekNotice = null;
                }
                else if (timesTask is not null && _schedulePendingCalendar is { } pending)
                    calendar = pending;
                else return;

                // 同一次日历的首次写入和切页后补回共用原文与刷新时间。先分配序号，旧请求晚到时不得覆盖新结果。
                var order = ++_scheduleCacheWriteSequence;
                var refreshedAt = _scheduleRefreshedAtMs;
                var incomplete = timesTask is not null;
                var snapshot = _scheduleEntries;
                try
                {
                    if (onlineTask is not null)
                    {
                        await ApplyScheduleLibraryIndexToSnapshotsAsync(token);
                        if (!Current()) return;
                        _scheduleLoading = false;
                        RenderScheduleEntries(reuseCards: true);
                    }
                    if (timesTask is not null && !await ApplyBroadcastTimesAsync(timesTask, token)) return;
                    if (!Current()) return;
                    snapshot = _scheduleEntries;
                    incomplete = false;
                    _schedulePendingCalendar = null;
                }
                finally
                {
                    try
                    {
                        await Task.Run(() => ScheduleCacheStore.WriteCalendar(AppPaths.ScheduleCacheDir, calendar,
                            snapshot, order, refreshedAt, incomplete));
                    }
                    catch (Exception cacheEx)
                    {
                        AppLog.Warn($"写入时间表缓存失败: {cacheEx.GetType().Name}");
                    }
                }
            }
            finally
            {
                if (onlineTask is not null) _ = ObserveSilentlyAsync(onlineTask);
                if (timesTask is not null)
                {
                    if (!timesTask.IsCompleted) timesCts!.Cancel();
                    _ = ObserveSilentlyAsync(timesTask);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!Current()) return;
            AppLog.Error("加载时间表失败", ex);
            _scheduleSaveNotice = null;
            _scheduleWeekNotice = _scheduleLoaded
                ? $"刷新失败，继续显示上次时间表（{DateTimeOffset.FromUnixTimeMilliseconds(_scheduleRefreshedAtMs).LocalDateTime:MM-dd HH:mm}）"
                : ex is BangumiApiException or FormatException
                    ? $"加载时间表失败：{ex.Message}"
                    : "加载时间表失败，请稍后重试";
            ClearScheduleLoadState(cts);
            RenderScheduleEntries(reuseCards: true);
        }
        finally
        {
            EndScheduleWriteRead(readId);
            ClearScheduleLoadState(cts);
        }
    }

    private static async Task<(string Json, IReadOnlyList<ScheduleEntry> Entries)> FetchWeekAsync(
        GatewayRuntimeSnapshot gateway, IReadOnlyList<ScheduleWatch> watches, CancellationToken token)
    {
        using var api = new BangumiScrapeClient(null, gateway: gateway);
        var json = await api.GetCalendarJsonAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var entries = ScheduleCalendarParser.Parse(json, watches);
        return (json, entries);
    }

    private static async Task<Dictionary<long, DateTimeOffset>> FetchBroadcastTimesAsync(
        GatewayRuntimeSnapshot gateway, CancellationToken token)
    {
        var quarter = ScheduleSeason.CurrentQuarter(DateTimeOffset.Now);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(7));
        using var client = new BangumiScrapeClient(null, gateway: gateway);
        var body = await client.GetBroadcastDataAsync(quarter.Year, quarter.Month, timeout.Token).ConfigureAwait(false);
        if (body is null || gateway.Version != GatewayConnectionPolicy.Snapshot.Version) return [];
        return ScheduleBroadcastTimes.Parse(body, timeout.Token);
    }

    private async Task<bool> ApplyBroadcastTimesAsync(Task<Dictionary<long, DateTimeOffset>> timesTask, CancellationToken token)
    {
        try
        {
            var times = await timesTask;
            // 等待附加数据时用户仍能切换标记或刷新库。只在原快照仍属本次加载时提交结果。
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var week = _scheduleEntries;
                var marked = _scheduleMarkedEntries;
                var updated = await Task.Run(() => (
                    Week: ScheduleBroadcastTimes.Apply(week, times, TimeZoneInfo.Local),
                    Marked: ScheduleBroadcastTimes.Apply(marked, times, TimeZoneInfo.Local, keepOrder: true)), token);
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(week, _scheduleEntries) || !ReferenceEquals(marked, _scheduleMarkedEntries)) continue;
                if (ReferenceEquals(week, updated.Week) && ReferenceEquals(marked, updated.Marked)) return true;
                _scheduleEntries = updated.Week;
                _scheduleMarkedEntries = updated.Marked;
                if (_scheduleView == "marked" || _scheduleView == "week" && _scheduleSelectedQuarter is null)
                    RenderScheduleEntries(reuseCards: true);
                return true;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            AppLog.Warn($"精确放送时刻暂不可用，保留日历星期（{ex.GetType().Name}）");
            // 保留待补标记，下次进入页面才重试。无网关或 404 返回的空数据已正常完成。
            return false;
        }
    }

    private int BeginScheduleWriteRead(long capturedVersion)
    {
        var id = ++_scheduleWriteReadSequence;
        _scheduleActiveWriteReads[id] = capturedVersion;
        return id;
    }

    private void EndScheduleWriteRead(int id)
    {
        _scheduleActiveWriteReads.Remove(id);
        if (_scheduleLocalStatusWrites.Count == 0) return;
        // 只有被所有在途读取的数据库快照覆盖的本地写入才可回收，避免并发读取互相丢失覆盖。
        var floorVersion = _scheduleActiveWriteReads.Count == 0
            ? _scheduleStatusWriteVersion
            : _scheduleActiveWriteReads.Values.Min();
        foreach (var subjectId in _scheduleLocalStatusWrites
                     .Where(pair => pair.Value.Version <= floorVersion)
                     .Select(pair => pair.Key)
                     .ToList())
        {
            _scheduleLocalStatusWrites.Remove(subjectId);
        }
    }

    private IReadOnlyList<ScheduleEntry> MergeScheduleLocalStatusWrites(
        IReadOnlyList<ScheduleEntry> parsed,
        long capturedWriteVersion)
    {
        if (_scheduleLocalStatusWrites.Count == 0) return parsed;
        return parsed
            .Select(entry => _scheduleLocalStatusWrites.TryGetValue(entry.SubjectId, out var local) &&
                local.Version > capturedWriteVersion
                ? entry with { Status = local.Status }
                : entry)
            .ToList();
    }

    private List<ScheduleWatch> MergeWatchesWithLocalWrites(
        IReadOnlyList<ScheduleWatch> watches,
        IReadOnlyList<ScheduleEntry> parsed,
        long capturedWriteVersion)
    {
        var bySubject = watches
            .GroupBy(watch => watch.SubjectId)
            .ToDictionary(group => group.Key, group => group.First());
        if (_scheduleLocalStatusWrites.Count == 0) return bySubject.Values.ToList();
        foreach (var (subjectId, local) in _scheduleLocalStatusWrites)
        {
            if (local.Version <= capturedWriteVersion) continue;
            if (local.Status == ScheduleStatus.None)
            {
                bySubject.Remove(subjectId);
                continue;
            }
            if (local.Saved is not null)
            {
                bySubject[subjectId] = local.Saved with { Status = local.Status };
                continue;
            }
            if (bySubject.TryGetValue(subjectId, out var existing))
            {
                bySubject[subjectId] = existing with { Status = local.Status };
                continue;
            }
            var entry = parsed.FirstOrDefault(item => item.SubjectId == subjectId) ??
                FindScheduleEntry(subjectId);
            var prior = _scheduleWatches.FirstOrDefault(watch => watch.SubjectId == subjectId);
            if (entry is null && prior is null) continue;
            if (entry is null)
            {
                bySubject[subjectId] = prior! with { Status = local.Status };
                continue;
            }
            var weekday = ScheduleTime.IsValidWeekday(entry.Weekday)
                ? entry.Weekday
                : prior?.AirWeekday ?? 0;
            if (!ScheduleTime.IsValidWeekday(weekday) && weekday != 0) weekday = 0;
            bySubject[subjectId] = new ScheduleWatch(
                subjectId,
                entry.Title,
                weekday,
                entry.AnimeId ?? prior?.AnimeId,
                entry.TmdbId ?? prior?.TmdbId,
                prior?.WatchedAtMs ?? 0,
                local.Status,
                prior?.SyncVersion ?? 0);
        }
        return bySubject.Values.ToList();
    }

    private List<ScheduleWatch> ApplyLocalStatusWritesToWatches(IReadOnlyList<ScheduleWatch> watches)
    {
        var bySubject = watches
            .GroupBy(watch => watch.SubjectId)
            .ToDictionary(group => group.Key, group => group.First());
        if (_scheduleLocalStatusWrites.Count == 0) return bySubject.Values.ToList();
        foreach (var (subjectId, local) in _scheduleLocalStatusWrites)
        {
            if (local.Status == ScheduleStatus.None)
            {
                bySubject.Remove(subjectId);
                continue;
            }
            if (local.Saved is not null)
            {
                bySubject[subjectId] = local.Saved with { Status = local.Status };
                continue;
            }
            if (bySubject.TryGetValue(subjectId, out var existing))
            {
                bySubject[subjectId] = existing with { Status = local.Status };
                continue;
            }
            var entry = FindScheduleEntry(subjectId);
            var prior = _scheduleWatches.FirstOrDefault(watch => watch.SubjectId == subjectId);
            if (entry is null && prior is null) continue;
            var title = entry?.Title ?? prior!.Title;
            var weekday = entry is not null && ScheduleTime.IsValidWeekday(entry.Weekday)
                ? entry.Weekday
                : prior?.AirWeekday ?? 0;
            if (!ScheduleTime.IsValidWeekday(weekday) && weekday != 0) weekday = 0;
            bySubject[subjectId] = new ScheduleWatch(
                subjectId,
                title,
                weekday,
                entry?.AnimeId ?? prior?.AnimeId,
                entry?.TmdbId ?? prior?.TmdbId,
                prior?.WatchedAtMs ?? 0,
                local.Status,
                prior?.SyncVersion ?? 0);
        }
        return bySubject.Values.ToList();
    }

    private IReadOnlyList<ScheduleEntry> ApplyLocalStatusWrites(IReadOnlyList<ScheduleEntry> entries)
    {
        if (_scheduleLocalStatusWrites.Count == 0) return entries;
        return entries
            .Select(entry => _scheduleLocalStatusWrites.TryGetValue(entry.SubjectId, out var local)
                ? entry with { Status = local.Status }
                : entry)
            .ToList();
    }

    private void RenderScheduleEntries(bool reuseCards = false)
    {
        if (!_schedulePageReady) return;
        var detailOpen = ScheduleDetailOverlay.Visibility == Visibility.Visible;
        var wizardOpen = AniRssWizardOverlay.Visibility == Visibility.Visible;
        if (detailOpen || wizardOpen)
        {
            RestoreScheduleBackgroundControls();
        }
        void ResetGrid()
        {
            CancelSchedulePosters();
            _schedulePosterPaths.Clear();
            _schedulePosterTargets = [];
            _scheduleCardEntries.Clear();
            _scheduleCardOrder = [];
            _scheduleTileBindings.Clear();
            _schedulePosterImages.Clear();
            _scheduleDetailButtons.Clear();
            _scheduleSubscribeButtons.Clear();
            SchedulePosterGrid.ItemsSource = null;
            ScheduleEntriesPanel.Children.Clear();
        }
        if (_scheduleView == AniRssScheduleView)
        {
            ResetGrid();
            UpdateScheduleViewUi();
            RenderAniRssSubscriptions();
            return;
        }
        IReadOnlyList<ScheduleEntry> source;
        ScheduleStatus? filterStatus = null;
        if (_scheduleView == "search")
        {
            source = _scheduleSearchResults;
        }
        else if (_scheduleView == "marked")
        {
            source = _scheduleMarkedEntries;
            if (TryParseScheduleFilter(_scheduleFilter, out var markedFilter)) filterStatus = markedFilter;
        }
        else if (_scheduleSelectedQuarter is not null)
        {
            source = CurrentSeasonEntriesForDisplay(out _)
                .Where(entry => entry.Weekday == _scheduleSelectedWeekday)
                .ToList();
            if (TryParseScheduleFilter(_scheduleFilter, out var seasonFilter)) filterStatus = seasonFilter;
        }
        else
        {
            source = _scheduleEntries.Where(entry => entry.Weekday == _scheduleSelectedWeekday).ToList();
            if (TryParseScheduleFilter(_scheduleFilter, out var weekFilter)) filterStatus = weekFilter;
        }
        var entries = filterStatus is ScheduleStatus status
            ? source.Where(entry => entry.Status == status).ToList()
            : source.ToList();
        // 已标记列表的离线记录没有 URL，仍能按条目 ID 复用此前保存的海报。
        var posters = entries.Where(entry => _scheduleView == "marked" || !string.IsNullOrWhiteSpace(entry.PosterUrl))
            .Select(entry => new SchedulePosterTarget(entry.SubjectId, entry.PosterUrl)).ToList();
        // 条目顺序和海报不变时，原位更新已经实例化的卡片，保留滚动位置和未完成的解码。
        var keepPosters = SchedulePosterGrid.ItemsSource is not null &&
            posters.SequenceEqual(_schedulePosterTargets) &&
            entries.Count == _scheduleCardOrder.Count &&
            entries.Select(item => item.SubjectId).SequenceEqual(_scheduleCardOrder.Select(item => item.SubjectId));
        var changes = !keepPosters && reuseCards && SchedulePosterGrid.ItemsSource is not null
            ? ScheduleCardDelta.Plan(_scheduleCardOrder, entries) : null;
        if (changes is not null)
        {
            CancelSchedulePosterLoading();
            foreach (var index in changes.Removals)
            {
                var id = _scheduleCardOrder[index].SubjectId;
                _scheduleCardEntries.Remove(id);
                _schedulePosterPaths.Remove(id);
                _scheduleCardOrder.RemoveAt(index);
            }
        }
        else if (!keepPosters) ResetGrid();
        foreach (var entry in entries)
        {
            var id = entry.SubjectId;
            var changed = !_scheduleCardEntries.TryGetValue(id, out var previous) || previous != entry;
            _scheduleCardEntries[id] = entry;
            if ((!reuseCards || changed) && _scheduleTileBindings.TryGetValue(id, out var tile))
                RefreshScheduleTile(tile, entry);
        }
        if (changes is not null)
        {
            _schedulePosterTargets = posters;
            foreach (var index in changes.Insertions) _scheduleCardOrder.Insert(index, entries[index]);
        }
        else if (!keepPosters)
        {
            _schedulePosterTargets = posters;
            _scheduleCardOrder = new(entries);
            SchedulePosterGrid.ItemsSource = _scheduleCardOrder;
        }
        ResizeScheduleTiles();
        UpdateScheduleViewUi();
        if (entries.Count == 0)
        {
            ScheduleEmptyText.Text = BuildScheduleEmptyText();
            ScheduleEmptyText.Visibility = Visibility.Visible;
        }
        else
        {
            ScheduleEmptyText.Visibility = Visibility.Collapsed;
        }
        UpdateScheduleSummary();
        RefreshScheduleStatusText();
        _scheduleStatusUiDirty = false;
        if (!keepPosters && changes is null) StartSchedulePosterLoading(posters, SettingsStore.Current.Library.RecognizeAnime);
        else if (_schedulePosterCts is null) ResumeSchedulePosters(SettingsStore.Current.Library.RecognizeAnime);
        if (detailOpen) RefreshScheduleDetailStatusUi();
        if (wizardOpen || detailOpen || AniRssWizardOverlay.Visibility == Visibility.Visible)
            SuppressScheduleBackgroundControls();
    }

    private string BuildScheduleEmptyText()
    {
        var recognizeAnime = SettingsStore.Current.Library.RecognizeAnime;
        if (_scheduleView == "search")
        {
            if (!recognizeAnime) return "番剧识别总开关已关闭，搜索已停用";
            if (_scheduleSearchBusy) return "正在搜索番剧…";
            if (_scheduleSearchFailed) return "搜索失败，可修改关键词后重试";
            if (_scheduleSearchCanceled) return "搜索已取消，可重新搜索";
            if (string.IsNullOrEmpty(_scheduleSearchQuery)) return "输入番剧名称或 subject ID 搜索番剧";
            return "没有找到匹配的番剧";
        }
        if (_scheduleView == "marked")
        {
            if (_scheduleWatchesBusy && _scheduleMarkedEntries.Count == 0) return "正在加载已标记番剧…";
            if (_scheduleMarkedEntries.Count == 0) return "还没有标记番剧";
            return TryParseScheduleFilter(_scheduleFilter, out _) ? "没有这个标记类型的番剧" : "还没有标记番剧";
        }
        if (_scheduleSelectedQuarter is not null) return BuildScheduleSeasonEmptyText();
        return _scheduleLoading
            ? "正在加载时间表…"
            : !recognizeAnime
                ? "番剧识别总开关已关闭，开启后可加载本周时间表"
                : _scheduleEntries.Count == 0
                    ? (_scheduleLoaded ? "本周暂无放送条目" : "暂无时间表数据，点击右上角刷新")
                    : TryParseScheduleFilter(_scheduleFilter, out _)
                        ? "这一天没有符合条件的观看计划"
                        : "这一天暂无放送条目";
    }

    private static bool TryParseScheduleFilter(string filter, out ScheduleStatus status)
    {
        status = filter switch
        {
            "want" => ScheduleStatus.Want,
            "watching" => ScheduleStatus.Watching,
            "dropped" => ScheduleStatus.Dropped,
            _ => ScheduleStatus.None,
        };
        return status != ScheduleStatus.None;
    }

    private void UpdateScheduleSummary()
    {
        var summary = _scheduleView switch
        {
            AniRssScheduleView => $"Ani-RSS 订阅 {_aniRssSubscriptions.Count} 条",
            "search" => $"搜索“{_scheduleSearchQuery}”共 {_scheduleSearchResults.Count} 部",
            "marked" => $"已标记 {_scheduleMarkedEntries.Count} 部 · 想看 {_scheduleMarkedEntries.Count(e => e.Status == ScheduleStatus.Want)}" +
                $" · 在看 {_scheduleMarkedEntries.Count(e => e.Status == ScheduleStatus.Watching)} · 丢弃 {_scheduleMarkedEntries.Count(e => e.Status == ScheduleStatus.Dropped)}",
            _ => ScheduleWeekSummary(),
        };
        AutomationProperties.SetHelpText(SchedulePosterGrid, summary);
        ToolTipService.SetToolTip(ScheduleSearchBox, _scheduleView == "search" ? summary : "搜索番剧名称或条目 ID");
        ToolTipService.SetToolTip(ScheduleWeekViewButton, _scheduleView == "week" ? summary : "本周时间表");
        ToolTipService.SetToolTip(ScheduleMarkedViewButton, _scheduleView == "marked" ? summary : "已标记番剧");
        ToolTipService.SetToolTip(ScheduleAniRssViewButton, _scheduleView == AniRssScheduleView ? summary : "Ani-RSS 订阅");
    }

    private string ScheduleWeekSummary()
    {
        var hidden = 0;
        var season = _scheduleSelectedQuarter is not null;
        var entries = season ? CurrentSeasonEntriesForDisplay(out hidden) : _scheduleEntries;
        var refreshed = season ? CurrentSeasonSnapshotForDisplay()?.RefreshedAtMs ?? 0 : _scheduleRefreshedAtMs;
        var updated = refreshed > 0 ? $" · 最近更新 {DateTimeOffset.FromUnixTimeMilliseconds(refreshed).LocalDateTime:HH:mm}" : "";
        var filtered = hidden > 0 ? $" · 已隐藏剧场版 {hidden} 部" : "";
        return $"{ScheduleWeekHeaderTitle()}共 {entries.Count} 部 · 已标记 {entries.Count(entry => entry.Watched)} 部{filtered}{updated}";
    }


    private ScheduleEntry? FindScheduleEntry(long subjectId)
    {
        var seasonEntries = _scheduleSelectedQuarter is not null
            ? CurrentSeasonSnapshotForDisplay()?.Entries
            : null;
        var primary = _scheduleView == "search"
            ? _scheduleSearchResults
            : _scheduleView == "marked"
                ? _scheduleMarkedEntries
                : seasonEntries ?? _scheduleEntries;
        var found = primary.FirstOrDefault(item => item.SubjectId == subjectId);
        if (found is not null) return found;
        return _scheduleEntries.FirstOrDefault(item => item.SubjectId == subjectId)
            ?? seasonEntries?.FirstOrDefault(item => item.SubjectId == subjectId)
            ?? _scheduleMarkedEntries.FirstOrDefault(item => item.SubjectId == subjectId)
            ?? _scheduleSearchResults.FirstOrDefault(item => item.SubjectId == subjectId);
    }

    private void ApplyScheduleStatusButtonStyle(Button button, bool active)
    {
        button.Background = new SolidColorBrush(active
            ? ThemePresets.WithAlpha(_accentColor.ToStringHex(), 0x55)
            : _themeSurface3Color);
        button.Foreground = new SolidColorBrush(active ? _textColor : _themeDimColor);
        button.BorderBrush = new SolidColorBrush(active ? _accentColor : _themeStrokeColor);
        button.BorderThickness = new Thickness(1);
        button.FontWeight = active
            ? Microsoft.UI.Text.FontWeights.SemiBold
            : Microsoft.UI.Text.FontWeights.Normal;
    }

    private void SetScheduleStatusButtonsEnabled(long subjectId, bool enabled)
    {
        if (_scheduleSubscribeButtons.TryGetValue(subjectId, out var badge)) badge.IsEnabled = enabled;
    }

    private static string BuildScheduleMetaLine(ScheduleEntry entry)
    {
        var parts = new List<string>();
        if (ScheduleTime.IsValidWeekday(entry.Weekday)) parts.Add(ScheduleTime.WeekdayLabel(entry.Weekday));
        if (entry.BroadcastLabel is { } time) parts.Add($"当地时间 {time} 放送");
        if (!string.IsNullOrWhiteSpace(entry.AirDate)) parts.Add($"首播 {entry.AirDate}");
        if (!string.IsNullOrWhiteSpace(entry.Platform)) parts.Add(entry.Platform);
        if (entry.Rating is double rating) parts.Add($"评分 {rating:0.0}");
        if (entry.Rank is int rank) parts.Add($"排名 #{rank}");
        if (entry.WatchingCount is int watching) parts.Add($"在看 {watching}");
        if (entry.LibraryMatch is { } libraryMatch)
        {
            parts.Add(ScheduleLibraryMatchText.CardLabel(libraryMatch));
        }
        if (entry.Status != ScheduleStatus.None) parts.Add(ScheduleStatuses.Label(entry.Status));
        if (parts.Count == 0) parts.Add("暂无放送信息");
        return string.Join(" · ", parts);
    }

    private static IReadOnlyList<ScheduleEntry> UpdateScheduleEntryStatus(
        IReadOnlyList<ScheduleEntry> entries,
        long subjectId,
        ScheduleStatus status) =>
        entries
            .Select(item => item.SubjectId == subjectId ? item with { Status = status } : item)
            .ToList();

    private static bool ContainsScheduleSubject(IReadOnlyList<ScheduleEntry> entries, long subjectId)
    {
        foreach (var entry in entries)
        {
            if (entry.SubjectId == subjectId) return true;
        }
        return false;
    }

    private void ApplyStatusToAllSeasonSnapshots(long subjectId, ScheduleStatus status)
    {
        if (_scheduleSeasonSnapshot is { } seasonSnapshot &&
            ContainsScheduleSubject(seasonSnapshot.Entries, subjectId))
        {
            var updatedSeason = seasonSnapshot with
            {
                Entries = UpdateScheduleEntryStatus(seasonSnapshot.Entries, subjectId, status),
            };
            _scheduleSeasonSnapshot = updatedSeason;
            StoreScheduleSeasonSnapshot(updatedSeason);
        }
        foreach (var quarter in _scheduleSeasonCache.Keys.ToList())
        {
            if (_scheduleSeasonSnapshot?.Quarter == quarter ||
                !_scheduleSeasonCache.TryGetValue(quarter, out var snapshot) ||
                !ContainsScheduleSubject(snapshot.Entries, subjectId))
            {
                continue;
            }
            StoreScheduleSeasonSnapshot(snapshot with
            {
                Entries = UpdateScheduleEntryStatus(snapshot.Entries, subjectId, status),
            });
        }
    }

    private void UpdateScheduleWatchSnapshot(
        ScheduleEntry entry,
        ScheduleStatus status,
        ScheduleWatch? saved,
        long now)
    {
        var existing = _scheduleWatches.FirstOrDefault(watch => watch.SubjectId == entry.SubjectId);
        var list = _scheduleWatches.Where(watch => watch.SubjectId != entry.SubjectId).ToList();
        if (status != ScheduleStatus.None)
        {
            if (saved is not null)
            {
                list.Add(saved);
            }
            else if (existing is not null)
            {
                list.Add(existing with { Status = status, WatchedAtMs = now });
            }
            else
            {
                var weekday = ScheduleTime.IsValidWeekday(entry.Weekday) ? entry.Weekday : 0;
                list.Add(new ScheduleWatch(
                    entry.SubjectId,
                    entry.Title,
                    weekday,
                    entry.AnimeId,
                    entry.TmdbId,
                    now,
                    status,
                    0));
            }
        }
        _scheduleWatches = list;
    }

    private async Task SetScheduleStatusAsync(ScheduleEntry entry, ScheduleStatus status)
    {
        if (status == entry.Status) return;
        if (!_scheduleStatusBusy.Add(entry.SubjectId)) return;
        try
        {
            SetScheduleStatusButtonsEnabled(entry.SubjectId, false);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            ScheduleWatch? saved = null;
            if (status == ScheduleStatus.None)
            {
                await Task.Run(() => SourcesStore.DeleteScheduleWatch(entry.SubjectId, now));
            }
            else
            {
                saved = await Task.Run(() => SourcesStore.UpsertScheduleWatch(
                    entry.SubjectId,
                    entry.Title,
                    entry.Weekday,
                    entry.AnimeId,
                    entry.TmdbId,
                    status,
                    now));
            }
            _scheduleStatusWriteVersion++;
            _scheduleLocalStatusWrites[entry.SubjectId] = new ScheduleLocalWatchWrite(
                _scheduleStatusWriteVersion,
                status,
                saved);
            _scheduleEntries = UpdateScheduleEntryStatus(_scheduleEntries, entry.SubjectId, status);
            _scheduleSearchResults = UpdateScheduleEntryStatus(_scheduleSearchResults, entry.SubjectId, status);
            if (_scheduleCardEntries.TryGetValue(entry.SubjectId, out var cardEntry))
                _scheduleCardEntries[entry.SubjectId] = cardEntry with { Status = status };
            ApplyStatusToAllSeasonSnapshots(entry.SubjectId, status);
            UpdateScheduleWatchSnapshot(entry, status, saved, now);
            _scheduleMarkedEntries = _scheduleLibraryIndex.Apply(
                ScheduleWatchMerge.BuildMarkedEntries(_scheduleWatches, _scheduleEntries, CachedScheduleSeasonEntries()));
            if (_scheduleDetailEntry is { } detailEntry && detailEntry.SubjectId == entry.SubjectId)
            {
                // 详情条目可能来自已标记视图的 watch-only 记录，取消标记后列表不再包含它，仍需保留最新状态。
                _scheduleDetailEntry = detailEntry with { Status = status };
            }
            _scheduleSaveNotice = null;
            UpdateScheduleDetailSaveNotice(entry.SubjectId, null);
            if (!IsSchedulePageActive())
            {
                _scheduleStatusUiDirty = true;
                return;
            }
            RefreshScheduleStatusText();
            if (_scheduleView == "marked" || TryParseScheduleFilter(_scheduleFilter, out _))
            {
                RenderScheduleEntries();
            }
            else
            {
                if (_scheduleTileBindings.TryGetValue(entry.SubjectId, out var binding))
                {
                    StyleScheduleBadge(binding, entry with { Status = status });
                    binding.DetailsTip.Content =
                        $"{entry.Title}\n{BuildScheduleMetaLine(entry with { Status = status })}";
                }
                UpdateScheduleSummary();
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"保存时间表观看计划失败: {ex.GetType().Name}");
            _scheduleSaveNotice = "保存时间表标记失败，请稍后重试";
            UpdateScheduleDetailSaveNotice(entry.SubjectId, "保存时间表标记失败，请稍后重试");
            if (IsSchedulePageActive())
            {
                RefreshScheduleStatusText();
            }
            else if (_hiddenToTray)
            {
                _scheduleStatusUiDirty = true;
            }
        }
        finally
        {
            _scheduleStatusBusy.Remove(entry.SubjectId);
            if (IsSchedulePageActive())
            {
                SetScheduleStatusButtonsEnabled(entry.SubjectId, true);
                if (ScheduleDetailOverlay.Visibility == Visibility.Visible)
                {
                    SuppressScheduleBackgroundControls();
                    if (_scheduleDetailSubjectId == entry.SubjectId)
                    {
                        RefreshScheduleDetailStatusUi();
                    }
                }
            }
        }
    }

    // ---------------- 时间表在线详情覆盖层 ----------------

    private void ScheduleDetailCloseButton_Click(object sender, RoutedEventArgs e) => CloseScheduleDetail();

    private void ScheduleDetailCommunityButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_schedulePageReady || _scheduleDetailSubjectId <= 0) return;
        if (!SettingsStore.Current.Library.RecognizeAnime)
        {
            SetScheduleDetailStatusNotice("已在设置中关闭番剧识别与在线刮削，无法加载 Bangumi 社区内容。");
            return;
        }
        var title = _scheduleDetailEntry?.Title?.Trim();
        if (string.IsNullOrEmpty(title)) title = ScheduleDetailTitle.Text?.Trim() ?? string.Empty;
        OpenScheduleCommunity(_scheduleDetailSubjectId, title, BangumiCommunityTab.Comments);
    }

    private void ScheduleDetailOpenLibraryButton_Click(object sender, RoutedEventArgs e)
    {
        var match = _scheduleDetailLibraryMatch;
        if (match is null) return;
        var preferred = _scheduleDetailLocalSeason?.SeasonNumber ?? match.SeasonNumber;
        CloseScheduleDetail(restoreFocus: false);
        Navigate("library");
        _ = OpenLibraryShowAsync(match.ShowId, preferred);
    }

    private void ScheduleDetailOverlay_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Escape) return;
        if (!CloseArtworkViewer()) CloseScheduleDetail();
        e.Handled = true;
    }

    private void RootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Escape) return;
        if (CloseArtworkViewer())
        {
            e.Handled = true;
            return;
        }
        if (LibraryCommunityOverlay.Visibility == Visibility.Visible)
        {
            CloseLibraryCommunity();
            e.Handled = true;
            return;
        }
        if (!_schedulePageReady || ScheduleDetailOverlay.Visibility != Visibility.Visible) return;
        CloseScheduleDetail();
        e.Handled = true;
    }

    private void OpenScheduleDetail(ScheduleEntry entry)
    {
        if (!_schedulePageReady || entry.SubjectId <= 0) return;
        CloseScheduleDetail(restoreFocus: false);
        _scheduleDetailFocusReturnSubjectId = entry.SubjectId;
        var current = FindScheduleEntry(entry.SubjectId) ?? entry;
        _scheduleDetailSubjectId = current.SubjectId;
        _scheduleDetailEntry = current;
        _scheduleDetailSubject = null;
        _scheduleDetailLibraryMatch = current.LibraryMatch;
        ResetScheduleDetailTmdbState(includeBangumiFinished: true);
        _scheduleDetailEpisodes = [];
        _scheduleEpisodeRequest = null;
        _scheduleDetailEpisodesLoaded = false;
        _scheduleDetailEpisodesFailed = false;
        ScheduleDetailTitle.Text = current.Title;
        var originalTitle = current.OriginalTitle?.Trim();
        ScheduleDetailOriginalTitle.Text = originalTitle ?? string.Empty;
        ScheduleDetailOriginalTitle.Visibility = string.IsNullOrWhiteSpace(originalTitle)
            ? Visibility.Collapsed
            : Visibility.Visible;
        ScheduleDetailMeta.Text = ScheduleDetailState.BuildMetaLine(current, null);
        ScheduleDetailTags.Text = string.Empty;
        ScheduleDetailTags.Visibility = Visibility.Collapsed;
        ScheduleDetailStudios.Text = string.Empty;
        ScheduleDetailStudios.Visibility = Visibility.Collapsed;
        ResetDetailSummary(ScheduleDetailSummary, ScheduleSummaryToggle, string.Empty);
        ScheduleDetailPoster.Source = null;
        SchedulePosterAction.Visibility = ScheduleBackdropAction.Visibility = Visibility.Collapsed;
        ScheduleDetailPoster.Tag = ScheduleDetailBackdrop.Tag = null;
        ScheduleDetailPosterPlaceholder.Visibility = Visibility.Visible;
        ScheduleDetailEpisodesPanel.ItemsSource = null;
        if (_schedulePosterImages.TryGetValue(current.SubjectId, out var tile) &&
            tile.DataContext is ScheduleEntry tileEntry && tileEntry.SubjectId == current.SubjectId &&
            tile.Source is WriteableBitmap { PixelWidth: > 0 } source)
        {
            ShowDetailPoster(source, _schedulePosterPaths.GetValueOrDefault(current.SubjectId));
        }
        var recognizeAnime = SettingsStore.Current.Library.RecognizeAnime;
        _scheduleDetailStatusNotice = recognizeAnime ? "正在加载在线详情…" : string.Empty;
        _scheduleDetailSaveNotice = null;
        RefreshScheduleDetailStatusText();
        RefreshScheduleDetailLibraryUi();
        ScheduleDetailEpisodesStatusText.Text = recognizeAnime
            ? "正在加载剧集…"
            : "在设置的“番剧与时间表”中开启番剧识别，即可查看在线详情和剧集。";
        BuildScheduleDetailStatusButtons();
        StyleScheduleDetailUi();
        RefreshScheduleDetailStatusUi();
        UpdateScheduleDetailActionButtons(recognizeAnime);
        ScheduleDetailOverlay.Visibility = Visibility.Visible;
        ScheduleDetailScroll.ChangeView(null, 0, null, true);
        ScheduleDetailCloseButton.Focus(FocusState.Programmatic);
        SuppressScheduleBackgroundControls();
        var subjectId = current.SubjectId;
        var generation = ++_scheduleDetailGeneration;
        var cts = new CancellationTokenSource();
        _scheduleDetailCts = cts;
        _ = LoadScheduleDetailAsync(subjectId, current.PosterUrl, generation, cts);
        StartScheduleDetailLocalLoad(subjectId, generation, current.LibraryMatch);
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            if (!ArtworkViewerOpen && IsScheduleDetailCurrent(subjectId, generation))
            {
                ScheduleDetailCloseButton.Focus(FocusState.Programmatic);
            }
        });
    }

    private void CloseScheduleDetail(bool restoreFocus = true)
    {
        if (_schedulePageReady && ScheduleDetailOverlay.Visibility == Visibility.Visible) CloseArtworkViewer();
        if (LibraryCommunityOverlay.Visibility == Visibility.Visible)
        {
            CloseLibraryCommunity(restoreFocus: false);
        }
        _scheduleDetailGeneration++;
        var focusReturnSubjectId = _scheduleDetailFocusReturnSubjectId;
        _scheduleDetailFocusReturnSubjectId = 0;
        var cts = _scheduleDetailCts;
        _scheduleDetailCts = null;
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
        _scheduleDetailSubjectId = 0;
        _scheduleDetailEntry = null;
        _scheduleDetailSubject = null;
        _scheduleDetailEpisodes = [];
        _scheduleEpisodeRequest = null;
        _scheduleDetailEpisodesLoaded = false;
        _scheduleDetailEpisodesFailed = false;
        _scheduleDetailStatusNotice = string.Empty;
        _scheduleDetailSaveNotice = null;
        _scheduleDetailLibraryMatch = null;
        ResetScheduleDetailTmdbState(includeBangumiFinished: true);
        ResetScheduleDetailLocalUi();
        if (!_schedulePageReady)
        {
            _scheduleDetailDisabledControls.Clear();
            return;
        }
        ScheduleDetailOverlay.Visibility = Visibility.Collapsed;
        RestoreScheduleBackgroundControls();
        UpdateScheduleViewUi();
        ScheduleDetailCommunityButton.Visibility = Visibility.Collapsed;
        ScheduleDetailAniRssButton.Visibility = Visibility.Collapsed;
        ScheduleDetailPoster.Source = null;
        SchedulePosterAction.Visibility = ScheduleBackdropAction.Visibility = Visibility.Collapsed;
        ScheduleDetailPoster.Tag = ScheduleDetailBackdrop.Tag = null;
        ScheduleDetailPosterPlaceholder.Visibility = Visibility.Visible;
        ScheduleDetailEpisodesPanel.ItemsSource = null;
        ScheduleDetailBackdrop.Source = null;
        ScheduleDetailStatusPanel.Children.Clear();
        _scheduleDetailStatusButtons.Clear();
        RefreshScheduleDetailStatusText();
        RefreshScheduleDetailLibraryUi();
        ScheduleDetailEpisodesStatusText.Text = string.Empty;
        if (restoreFocus && IsSchedulePageActive())
        {
            RestoreScheduleDetailFocus(focusReturnSubjectId);
        }
    }

    private void RestoreScheduleDetailFocus(long subjectId)
    {
        if (subjectId <= 0) return;
        if (_scheduleDetailButtons.TryGetValue(subjectId, out var button) &&
            button.XamlRoot is not null &&
            button.Focus(FocusState.Programmatic))
        {
            return;
        }
        var fallback = _scheduleView == "marked" && ScheduleMarkedViewButton.IsEnabled
            ? ScheduleMarkedViewButton
            : ScheduleWeekViewButton;
        fallback.Focus(FocusState.Programmatic);
    }

    private void SuppressScheduleBackgroundControls()
    {
        // 宽度变化会切换两套导航。即使其中一套当前折叠，也不能让它绕过详情和订阅向导。
        foreach (var button in _navButtons.Values) SuppressScheduleControl(button);
        foreach (var (_, button) in _topNavButtons) SuppressScheduleControl(button);
        SuppressScheduleBackgroundControlsIn(RootGrid);
    }

    private void SuppressScheduleControl(Control control)
    {
        if (!control.IsEnabled) return;
        _scheduleDetailDisabledControls.Add(control);
        control.IsEnabled = false;
    }

    private void SuppressScheduleBackgroundControlsIn(DependencyObject root)
    {
        var wizardOpen = AniRssWizardOverlay.Visibility == Visibility.Visible;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (wizardOpen && ReferenceEquals(child, AniRssWizardOverlay)) continue;
            if (!wizardOpen && ReferenceEquals(child, ScheduleDetailOverlay)) continue;
            // 本地状态、日历异步返回时可能已打开大图，不能误禁用详情之上的查看器。
            if (ReferenceEquals(child, LibraryCommunityOverlay) || ReferenceEquals(child, ImageViewer)) continue;
            // 禁用容器后整棵子树都会继承禁用状态，避免每次打开详情都遍历列表模板和隐藏页面。
            if (child is UIElement { Visibility: Visibility.Collapsed }) continue;
            if (child is Control control)
            {
                SuppressScheduleControl(control);
                continue;
            }
            SuppressScheduleBackgroundControlsIn(child);
        }
    }

    private void RestoreScheduleBackgroundControls()
    {
        foreach (var control in _scheduleDetailDisabledControls)
        {
            control.IsEnabled = true;
        }
        _scheduleDetailDisabledControls.Clear();
    }

    private void SetScheduleDetailStatusNotice(string text)
    {
        _scheduleDetailStatusNotice = text;
        RefreshScheduleDetailStatusText();
    }

    private void RefreshScheduleDetailStatusText()
    {
        if (!_schedulePageReady) return;
        var value = _scheduleDetailSaveNotice ?? _scheduleDetailStatusNotice;
        ScheduleDetailStatusText.Text = value;
        ScheduleDetailStatusText.Visibility = string.IsNullOrWhiteSpace(value) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateScheduleDetailSaveNotice(long subjectId, string? notice)
    {
        if (_scheduleDetailSubjectId != subjectId ||
            ScheduleDetailOverlay.Visibility != Visibility.Visible)
        {
            return;
        }
        _scheduleDetailSaveNotice = notice;
        RefreshScheduleDetailStatusText();
    }

    private bool IsScheduleDetailCurrent(long subjectId, int generation) =>
        _scheduleDetailSubjectId == subjectId &&
        generation == _scheduleDetailGeneration &&
        ScheduleDetailOverlay.Visibility == Visibility.Visible &&
        IsSchedulePageActive();

    private void RefreshScheduleDetailLibraryMatchFromSnapshots()
    {
        if (_scheduleDetailSubjectId <= 0 ||
            ScheduleDetailOverlay.Visibility != Visibility.Visible)
        {
            return;
        }
        var source = FindScheduleEntry(_scheduleDetailSubjectId) ?? _scheduleDetailEntry;
        if (source is null) return;
        if (_scheduleDetailEntry is { } detail &&
            detail.SubjectId == _scheduleDetailSubjectId &&
            !Equals(detail.LibraryMatch, source.LibraryMatch))
        {
            _scheduleDetailEntry = detail with { LibraryMatch = source.LibraryMatch };
        }
        if (Equals(_scheduleDetailLibraryMatch, source.LibraryMatch)) return;
        _scheduleDetailLibraryMatch = source.LibraryMatch;
        RefreshScheduleDetailLibraryUi();
        ResetScheduleDetailTmdbState(includeBangumiFinished: false);
        StartScheduleDetailLocalLoad(_scheduleDetailSubjectId, _scheduleDetailGeneration, source.LibraryMatch);
        MaybeStartScheduleDetailTmdb(_scheduleDetailSubjectId, _scheduleDetailGeneration);
    }

    private void RefreshScheduleDetailLibraryUi()
    {
        if (!_schedulePageReady) return;
        var match = _scheduleDetailLibraryMatch;
        if (match is null)
        {
            ScheduleDetailLibraryText.Text = string.Empty;
            ScheduleDetailLibraryText.Visibility = Visibility.Collapsed;
            ScheduleDetailOpenLibraryButton.Visibility = Visibility.Collapsed;
            ApplyLibraryCommunityBackgroundEnabled(ScheduleDetailOpenLibraryButton, false);
            ReapplyLibraryCommunityBackgroundSuppressionIfOpen();
            return;
        }
        ScheduleDetailLibraryText.Text = ScheduleLibraryMatchText.DetailLine(match);
        ScheduleDetailLibraryText.Visibility = Visibility.Visible;
        ScheduleDetailOpenLibraryButton.Visibility = Visibility.Visible;
        ApplyLibraryCommunityBackgroundEnabled(ScheduleDetailOpenLibraryButton, true);
        ReapplyLibraryCommunityBackgroundSuppressionIfOpen();
    }

    private void StyleScheduleDetailUi()
    {
        // outline 卡片背景透明，在详情遮罩上改为不透明主题表面，保证明暗主题下文字对比度。
        var outlineCard = string.Equals(SettingsStore.Current.Theme.Card, "outline", StringComparison.OrdinalIgnoreCase);
        var surface = outlineCard ? _themeSurface2Color : _themeCardColor;
        surface.A = 255;
        ScheduleDetailCard.Padding = new Thickness(0);
        ScheduleDetailCard.Background = new SolidColorBrush(surface);
        var tint = surface;
        tint.A = 194;
        var lower = surface;
        lower.A = 214;
        ScheduleDetailFade.Background = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0.5, 0),
            EndPoint = new Windows.Foundation.Point(0.5, 1),
            GradientStops =
            {
                new GradientStop { Color = tint, Offset = 0 },
                new GradientStop { Color = lower, Offset = 1 },
            },
        };
        ScheduleDetailCard.BorderBrush = new SolidColorBrush(_themeStrokeColor);
        ScheduleDetailTitle.Foreground = new SolidColorBrush(_textColor);
        ScheduleDetailOriginalTitle.Foreground = new SolidColorBrush(_themeDimColor);
        ScheduleDetailMeta.Foreground = new SolidColorBrush(_themeDimColor);
        ScheduleDetailLibraryText.Foreground = new SolidColorBrush(_accentColor);
        ScheduleDetailTags.Foreground = new SolidColorBrush(_themeDimColor);
        ScheduleDetailStudios.Foreground = new SolidColorBrush(_themeDimColor);
        ScheduleDetailSummary.Foreground = new SolidColorBrush(_textColor);
        ScheduleDetailStatusText.Foreground = new SolidColorBrush(_themeDimColor);
        ScheduleDetailEpisodesStatusText.Foreground = new SolidColorBrush(_themeDimColor);
        ScheduleDetailLocalTitle.Foreground = new SolidColorBrush(_textColor);
        ScheduleDetailLocalStatusText.Foreground = new SolidColorBrush(_themeDimColor);
        ScheduleDetailLocalSeasonLabel.Foreground = new SolidColorBrush(_themeDimColor);
        ScheduleDetailLocalSeasonCombo.Foreground = new SolidColorBrush(_textColor);
    }

    private void UpdateScheduleDetailActionButtons(bool recognizeAnime)
    {
        ScheduleDetailCommunityButton.Visibility = recognizeAnime ? Visibility.Visible : Visibility.Collapsed;
        ApplyLibraryCommunityBackgroundEnabled(ScheduleDetailCommunityButton, recognizeAnime);
        ScheduleDetailAniRssButton.Visibility = recognizeAnime ? Visibility.Visible : Visibility.Collapsed;
        ApplyLibraryCommunityBackgroundEnabled(ScheduleDetailAniRssButton, recognizeAnime && !_aniRssWizardBusy);
        ReapplyLibraryCommunityBackgroundSuppressionIfOpen();
    }

    private void BuildScheduleDetailStatusButtons()
    {
        ScheduleDetailStatusPanel.Children.Clear();
        _scheduleDetailStatusButtons.Clear();
        foreach (var status in new[] { ScheduleStatus.Want, ScheduleStatus.Watching, ScheduleStatus.Dropped, ScheduleStatus.None })
        {
            var target = status;
            var button = new Button
            {
                Content = target == ScheduleStatus.None ? "取消标记" : ScheduleStatuses.Label(target),
                FontSize = 13,
                Padding = new Thickness(14, 6, 14, 6),
                MinWidth = 0,
                MinHeight = 0,
                CornerRadius = new CornerRadius(7),
            };
            button.Click += async (_, _) => await HandleScheduleDetailStatusClickAsync(target);
            _scheduleDetailStatusButtons[status] = button;
            ScheduleDetailStatusPanel.Children.Add(button);
        }
    }

    private async Task HandleScheduleDetailStatusClickAsync(ScheduleStatus status)
    {
        var subjectId = _scheduleDetailSubjectId;
        if (subjectId <= 0 || _scheduleStatusBusy.Contains(subjectId)) return;
        var entry = FindScheduleEntry(subjectId) ?? _scheduleDetailEntry;
        if (entry is null)
        {
            RefreshScheduleDetailStatusUi();
            return;
        }
        if (status == entry.Status)
        {
            RefreshScheduleDetailStatusUi();
            return;
        }
        foreach (var button in _scheduleDetailStatusButtons.Values)
        {
            ApplyLibraryCommunityBackgroundEnabled(button, false);
        }
        await SetScheduleStatusAsync(entry, status);
        if (_scheduleDetailSubjectId == subjectId &&
            ScheduleDetailOverlay.Visibility == Visibility.Visible &&
            IsSchedulePageActive())
        {
            RefreshScheduleDetailStatusUi();
        }
    }

    private void RefreshScheduleDetailStatusUi()
    {
        if (_scheduleDetailSubjectId <= 0) return;
        var listed = FindScheduleEntry(_scheduleDetailSubjectId);
        var current = ScheduleDetailState.ResolveEntry(
            _scheduleDetailSubjectId,
            listed,
            _scheduleDetailEntry,
            _scheduleWatches);
        if (current is not null) _scheduleDetailEntry = current;
        RefreshScheduleDetailLibraryMatchFromSnapshots();
        var status = current?.Status ?? ScheduleStatus.None;
        var busy = _scheduleStatusBusy.Contains(_scheduleDetailSubjectId);
        foreach (var (buttonStatus, button) in _scheduleDetailStatusButtons)
        {
            ApplyLibraryCommunityBackgroundEnabled(button, !busy);
            ApplyScheduleStatusButtonStyle(button, buttonStatus != ScheduleStatus.None && buttonStatus == status);
            if (buttonStatus == ScheduleStatus.None)
            {
                button.Visibility = status == ScheduleStatus.None ? Visibility.Collapsed : Visibility.Visible;
            }
        }
        ScheduleDetailMeta.Text = ScheduleDetailState.BuildMetaLine(current, _scheduleDetailSubject, _scheduleDetailTmdb);
        UpdateScheduleDetailActionButtons(SettingsStore.Current.Library.RecognizeAnime);
        ReapplyLibraryCommunityBackgroundSuppressionIfOpen();
    }

    private async Task LoadScheduleDetailAsync(
        long subjectId,
        string? fallbackPosterUrl,
        int generation,
        CancellationTokenSource cts)
    {
        var token = cts.Token;
        var online = SettingsStore.Current.Library.RecognizeAnime;
        var poster = ScheduleDetailPoster.Source is null
            ? LoadScheduleDetailPosterAsync(subjectId, online ? fallbackPosterUrl : null, generation, token)
            : Task.CompletedTask;
        try
        {
            if (!online) return;
            using var api = new BangumiScrapeClient();
            // 共用客户端的请求限流，条目、剧集独立返回。任意一路失败均保留其他结果。
            await Task.WhenAll(LoadSubjectAsync(api), LoadEpisodesAsync(api));
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested || !IsScheduleDetailCurrent(subjectId, generation)) return;
            AppLog.Warn($"加载时间表在线详情失败: {ex.GetType().Name}");
            SetScheduleDetailStatusNotice(ex is BangumiApiException
                ? $"加载在线详情失败：{ex.Message}"
                : "加载在线详情失败，请稍后重试");
            if (!_scheduleDetailEpisodesLoaded) ScheduleDetailEpisodesStatusText.Text = "在线剧集暂不可用";
        }
        finally
        {
            await poster;
            if (IsScheduleDetailCurrent(subjectId, generation))
            {
                _scheduleDetailBangumiFinished = true;
                MaybeStartScheduleDetailTmdb(subjectId, generation);
            }
            if (ReferenceEquals(_scheduleDetailCts, cts)) _scheduleDetailCts = null;
            cts.Dispose();
        }

        async Task LoadSubjectAsync(BangumiScrapeClient api)
        {
            var subject = await api.GetSubjectAsync(subjectId, token);
            if (!IsScheduleDetailCurrent(subjectId, generation)) return;
            if (subject is null || subject.SubjectId != subjectId)
            {
                SetScheduleDetailStatusNotice("未找到该番剧的在线详情");
                return;
            }
            _scheduleDetailSubject = subject;
            ApplyScheduleDetailSubject(subject);
            await poster;
            if (IsScheduleDetailCurrent(subjectId, generation) && ScheduleDetailPoster.Source is null &&
                !string.IsNullOrWhiteSpace(subject.PosterUrl) && subject.PosterUrl != fallbackPosterUrl)
                await LoadScheduleDetailPosterAsync(subjectId, subject.PosterUrl, generation, token);
        }

        async Task LoadEpisodesAsync(BangumiScrapeClient api)
        {
            IReadOnlyList<BangumiScrapeEpisode> episodes;
            var failed = false;
            try
            {
                // 时间表详情拥有请求。单集评论可等待同一任务，切换标签只取消自己的等待。
                _scheduleEpisodeRequest = api.GetEpisodesAsync(subjectId, token);
                episodes = await _scheduleEpisodeRequest;
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested || !IsScheduleDetailCurrent(subjectId, generation)) return;
                AppLog.Warn($"加载时间表在线剧集失败: {ex.GetType().Name}");
                episodes = [];
                failed = true;
            }
            finally
            {
                if (generation == _scheduleDetailGeneration) _scheduleEpisodeRequest = null;
            }
            if (!IsScheduleDetailCurrent(subjectId, generation)) return;
            _scheduleDetailEpisodes = episodes;
            _scheduleDetailEpisodesLoaded = true;
            _scheduleDetailEpisodesFailed = failed;
            ApplyScheduleDetailEpisodes(episodes, failed);
        }
    }

    private void ApplyScheduleDetailSubject(BangumiScrapeSubject subject)
    {
        ScheduleDetailTitle.Text = subject.Title;
        var originalTitle = subject.OriginalTitle?.Trim();
        if (string.IsNullOrWhiteSpace(originalTitle))
        {
            originalTitle = _scheduleDetailEntry?.OriginalTitle?.Trim();
        }
        ScheduleDetailOriginalTitle.Text = originalTitle ?? string.Empty;
        ScheduleDetailOriginalTitle.Visibility = string.IsNullOrWhiteSpace(originalTitle)
            ? Visibility.Collapsed
            : Visibility.Visible;
        var current = FindScheduleEntry(subject.SubjectId) ?? _scheduleDetailEntry;
        ScheduleDetailMeta.Text = ScheduleDetailState.BuildMetaLine(current, subject);
        var tags = subject.Tags
            .Where(tag => !string.IsNullOrWhiteSpace(tag))
            .Take(12)
            .ToList();
        ScheduleDetailTags.Text = tags.Count > 0 ? $"标签：{string.Join(" / ", tags)}" : string.Empty;
        ScheduleDetailTags.Visibility = tags.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var studios = subject.Studios
            .Where(studio => !string.IsNullOrWhiteSpace(studio))
            .Take(8)
            .ToList();
        ScheduleDetailStudios.Text = studios.Count > 0 ? $"制作：{string.Join(" / ", studios)}" : string.Empty;
        ScheduleDetailStudios.Visibility = studios.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var summary = subject.Summary?.Trim();
        ResetDetailSummary(ScheduleDetailSummary, ScheduleSummaryToggle,
            string.IsNullOrEmpty(summary) ? "暂无简介" : summary);
        SetScheduleDetailStatusNotice(string.Empty);
        RefreshScheduleDetailStatusUi();
    }

    private void ApplyScheduleDetailEpisodes(IReadOnlyList<BangumiScrapeEpisode> episodes, bool failed)
    {
        ScheduleDetailEpisodesPanel.ItemsSource = null;
        RefreshScheduleDetailEpisodesStatusText();
        if (failed) return;
        if (episodes.Count > 0)
            ScheduleDetailEpisodesPanel.ItemsSource = BuildScheduleDetailEpisodeRows(episodes);
    }

    private void ResetScheduleDetailLocalUi()
    {
        _scheduleRemoteThumbnails?.Dispose();
        _scheduleRemoteThumbnails = null;
        _scheduleDetailLocalGeneration++;
        var cts = _scheduleDetailLocalCts;
        _scheduleDetailLocalCts = null;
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
        _scheduleDetailLocalShow = null;
        _scheduleArtworkRoot = null;
        _scheduleDetailLocalSeason = null;
        if (!_schedulePageReady) return;
        ScheduleDetailLocalPanel.Visibility = Visibility.Collapsed;
        ScheduleDetailLocalSeasonPanel.Visibility = Visibility.Collapsed;
        ScheduleDetailLocalSeasonCombo.Items.Clear();
        ScheduleDetailLocalEpisodesPanel.ItemsSource = null;
        ScheduleDetailBackdrop.Source = ScheduleDetailPoster.Source;
        ScheduleDetailBackdrop.Tag = ScheduleDetailPoster.Tag;
        ScheduleBackdropAction.Visibility = Visibility.Collapsed;
        ScheduleDetailLocalStatusText.Text = string.Empty;
    }

    private void StartScheduleDetailLocalLoad(long subjectId, int detailGeneration, ScheduleLibraryMatch? match)
    {
        ResetScheduleDetailLocalUi();
        _scheduleDetailLocalLoadPending = match is { Confirmed: true };
        if (!_schedulePageReady)
        {
            _scheduleDetailLocalLoadPending = false;
            return;
        }
        if (match is not { Confirmed: true }) return;
        ScheduleDetailLocalPanel.Visibility = Visibility.Visible;
        ScheduleDetailLocalStatusText.Text = "正在读取番剧库…";
        var localGeneration = _scheduleDetailLocalGeneration;
        var cts = new CancellationTokenSource();
        _scheduleDetailLocalCts = cts;
        _ = LoadScheduleDetailLocalShowAsync(subjectId, match, detailGeneration, localGeneration, cts);
    }

    private bool IsScheduleDetailLocalCurrent(long subjectId, int detailGeneration, int localGeneration) =>
        localGeneration == _scheduleDetailLocalGeneration &&
        IsScheduleDetailCurrent(subjectId, detailGeneration);

    private async Task LoadScheduleDetailLocalShowAsync(
        long subjectId,
        ScheduleLibraryMatch match,
        int detailGeneration,
        int localGeneration,
        CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            LibraryShowRecord? show;
            string? localRoot;
            try
            {
                (show, localRoot) = await Task.Run(() => ReadDetailShow(match.ShowId), token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (ObjectDisposedException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if (IsScheduleDetailLocalCurrent(subjectId, detailGeneration, localGeneration))
                {
                    AppLog.Warn($"读取时间表本地番剧详情失败: {ex.GetType().Name}");
                    ScheduleDetailLocalStatusText.Text = "读取本地番剧库失败，请关闭后重新打开详情重试";
                }
                return;
            }
            if (!IsScheduleDetailLocalCurrent(subjectId, detailGeneration, localGeneration)) return;
            if (show is null)
            {
                ScheduleDetailLocalStatusText.Text = "未找到本地番剧记录，可能已被移除";
                return;
            }
            _scheduleDetailLocalShow = show;
            _scheduleArtworkRoot = localRoot;
            var initial = LibraryPlaybackQueue.ResolveInitialSeason(show, match.SeasonNumber, subjectId);
            _scheduleDetailLocalSeasonSyncing = true;
            try
            {
                ScheduleDetailLocalSeasonCombo.Items.Clear();
                foreach (var season in show.Seasons)
                {
                    var label = string.IsNullOrWhiteSpace(season.Title)
                        ? $"第 {season.SeasonNumber} 季"
                        : $"第 {season.SeasonNumber} 季 · {season.Title}";
                    ScheduleDetailLocalSeasonCombo.Items.Add(new ComboBoxItem
                    {
                        Content = $"{label}（{season.Episodes.Count} 集）",
                        Tag = season.SeasonNumber,
                    });
                }
                if (initial is not null)
                {
                    for (var index = 0; index < ScheduleDetailLocalSeasonCombo.Items.Count; index++)
                    {
                        if (ScheduleDetailLocalSeasonCombo.Items[index] is ComboBoxItem { Tag: int number } &&
                            number == initial.SeasonNumber)
                        {
                            ScheduleDetailLocalSeasonCombo.SelectedIndex = index;
                            break;
                        }
                    }
                }
            }
            finally
            {
                _scheduleDetailLocalSeasonSyncing = false;
            }
            ScheduleDetailLocalSeasonPanel.Visibility = show.Seasons.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            ApplyLibraryCommunityBackgroundEnabled(ScheduleDetailLocalSeasonCombo, show.Seasons.Count > 0);
            UpdateScheduleDetailLocalEpisodes(initial);
            if (show.FanartPath is { Length: > 0 } fanart)
            {
                try
                {
                    var image = await LoadLibraryDetailBitmapAsync(fanart, show, null, localRoot, true, token);
                    if (image is not null && IsScheduleDetailLocalCurrent(subjectId, detailGeneration, localGeneration))
                    {
                        ScheduleDetailBackdrop.Source = image.Bitmap;
                        ScheduleDetailBackdrop.Tag = image.Path;
                        ScheduleBackdropAction.Visibility = Visibility.Visible;
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception ex) { AppLog.Warn($"读取番剧头图失败: {ex.GetType().Name}"); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (IsScheduleDetailLocalCurrent(subjectId, detailGeneration, localGeneration))
            {
                AppLog.Warn($"加载时间表本地剧集失败: {ex.GetType().Name}");
                ScheduleDetailLocalStatusText.Text = "加载本地剧集失败，请关闭后重新打开详情重试";
            }
        }
        finally
        {
            if (ReferenceEquals(_scheduleDetailLocalCts, cts)) _scheduleDetailLocalCts = null;
            cts.Dispose();
            if (IsScheduleDetailCurrent(subjectId, detailGeneration))
            {
                _scheduleDetailLocalLoadPending = false;
                MaybeStartScheduleDetailTmdb(subjectId, detailGeneration);
            }
        }
    }

    private void ScheduleDetailLocalSeasonCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_scheduleDetailLocalSeasonSyncing || _scheduleDetailLocalShow is null) return;
        if (ScheduleDetailLocalSeasonCombo.SelectedItem is ComboBoxItem { Tag: int seasonNumber })
        {
            UpdateScheduleDetailLocalEpisodes(_scheduleDetailLocalShow.Seasons.FirstOrDefault(
                season => season.SeasonNumber == seasonNumber));
        }
    }

    private void UpdateScheduleDetailLocalEpisodes(LibrarySeasonRecord? season)
    {
        if (!_schedulePageReady) return;
        _scheduleRemoteThumbnails?.Dispose();
        _scheduleRemoteThumbnails = null;
        _scheduleDetailLocalSeason = season;
        if (season is null)
        {
            ScheduleDetailLocalEpisodesPanel.ItemsSource = null;
            ScheduleDetailLocalStatusText.Text = "该番剧暂无本地剧集";
            ReapplyLibraryCommunityBackgroundSuppressionIfOpen();
            return;
        }
        var notice = ScheduleLibraryMatchText.LocalSeasonNotice(
            _scheduleDetailLibraryMatch,
            _scheduleDetailLocalShow,
            season);
        var summary = season.Episodes.Count == 0
            ? "该季暂无本地剧集"
            : SettingsStore.Current.Library.ShowEpisodeThumbnails
                ? $"{season.Episodes.Count} 集 · 点击标题或集照播放 · 右键集照查看大图或保存"
                : $"{season.Episodes.Count} 集 · 点击标题播放";
        ScheduleDetailLocalStatusText.Text = notice is null ? summary : $"{notice} · {summary}";
        if (_scheduleDetailLocalShow is { } show)
        {
            var items = CreateDetailEpisodes(show, _scheduleArtworkRoot, season, out _scheduleRemoteThumbnails);
            ApplyDetailProgress(show, items);
            BindEpisodeRail(ScheduleRail, ScheduleDetailLocalEpisodesPanel, items);
        }
        ReapplyLibraryCommunityBackgroundSuppressionIfOpen();
    }

    private void PlayScheduleDetailLocalEpisode(LibraryEpisodeRecord episode)
    {
        var show = _scheduleDetailLocalShow;
        if (show is null) return;
        _ = OpenLibraryEpisodeAsync(show, episode, fromSchedule: true);
    }

    private async Task LoadScheduleDetailPosterAsync(
        long subjectId,
        string? url,
        int generation,
        CancellationToken ct)
    {
        try
        {
            string? cached = null;
            try
            {
                cached = await Task.Run(
                    () => LibraryPosterCache.TryGetCachedPath(AppPaths.LibraryPosterCacheDir, subjectId),
                    ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"检查时间表详情海报缓存失败: {ex.GetType().Name}");
            }
            if (!IsScheduleDetailCurrent(subjectId, generation)) return;
            if (string.IsNullOrEmpty(cached))
            {
                if (string.IsNullOrWhiteSpace(url) || !SettingsStore.Current.Library.RecognizeAnime) return;
                using var cache = new LibraryPosterCache(AppPaths.LibraryPosterCacheDir);
                var result = await cache.DownloadAsync(subjectId, url, ct);
                if (!IsScheduleDetailCurrent(subjectId, generation)) return;
                cached = result.Path;
            }
            var image = await LibraryWallPosters.DecodeAsync(cached, backdrop: false, ct);
            if (image is not null && IsScheduleDetailCurrent(subjectId, generation))
                ShowDetailPoster(image, cached);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn($"加载时间表详情海报失败: {ex.GetType().Name}");
        }
    }

    private void CancelSchedulePosters(bool releaseImages = false)
    {
        foreach (var image in _scheduleDecodes.Keys.ToArray()) CancelTileDecode(image);
        _scheduleFrames.Clear();
        if (releaseImages || !IsSchedulePageActive())
        {
            foreach (var image in _schedulePosterImages.Values)
            {
                image.Source = null;
                image.Tag = null;
            }
        }
        CancelSchedulePosterLoading();
    }

    private void CancelSchedulePosterLoading()
    {
        _schedulePosterGeneration++;
        _schedulePosterLoader = null;
        var cts = _schedulePosterCts;
        _schedulePosterCts = null;
        if (cts is null) return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void StartSchedulePosterLoading(List<SchedulePosterTarget> targets, bool allowNetwork)
    {
        // 补查新增或缺失条目时，仅替换路径查询批次，保留已有解码与回看位图。
        CancelSchedulePosterLoading();
        if (targets.Count == 0 || !IsSchedulePageActive()) return;
        var generation = _schedulePosterGeneration;
        var cts = new CancellationTokenSource();
        _schedulePosterCts = cts;
        _ = LoadSchedulePostersAsync(targets, allowNetwork, generation, cts);
    }

    private async Task LoadSchedulePostersAsync(
        List<SchedulePosterTarget> targets,
        bool allowNetwork,
        int generation,
        CancellationTokenSource cts)
    {
        try
        {
            var loader = new SchedulePosterLoader();
            _schedulePosterLoader = loader;
            foreach (var id in _schedulePosterImages.Keys) loader.SetVisible(id, true);
            var directory = AppPaths.LibraryPosterCacheDir;
            using var cache = allowNetwork ? new LibraryPosterCache(directory) : null;
            var batch = new SchedulePosterBatch(
                action => _uiQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => action()),
                () => generation == _schedulePosterGeneration && IsSchedulePageActive(),
                ApplySchedulePoster);
            await loader.RunAsync(targets, Lookup, allowNetwork ? DownloadAsync : null, batch.Publish, cts.Token);

            string? Lookup(long id)
            {
                try { return LibraryPosterCache.TryGetCachedPath(directory, id); }
                catch (Exception ex)
                {
                    AppLog.Warn($"检查时间表海报缓存失败: {ex.GetType().Name}");
                    return null;
                }
            }

            async Task<string?> DownloadAsync(SchedulePosterTarget target, CancellationToken token)
            {
                try
                {
                    var result = await cache!.DownloadAsync(target.SubjectId, target.Url, token).ConfigureAwait(false);
                    return result.Downloaded ? result.Path : null;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    AppLog.Warn($"下载时间表海报失败: {ex.GetType().Name}");
                    return null;
                }
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppLog.Warn($"加载时间表海报失败: {ex.GetType().Name}");
        }
        finally
        {
            if (ReferenceEquals(_schedulePosterCts, cts))
            {
                _schedulePosterCts = null;
                _schedulePosterLoader = null;
            }
            cts.Dispose();
        }
    }

    private void ApplySchedulePoster(long subjectId, string path)
    {
        _schedulePosterPaths[subjectId] = path;
        if (_schedulePosterImages.TryGetValue(subjectId, out var targetImage))
            TrySetSchedulePoster(targetImage, path);
    }

}
