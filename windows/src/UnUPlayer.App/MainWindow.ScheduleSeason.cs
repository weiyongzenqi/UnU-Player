using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Schedule;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

/// <summary>
/// 时间表历史季度浏览：季度下拉菜单、全历史选季对话框、季度数据加载/缓存与设置联动。
/// 数据源为 Bangumi 官方目录（与 Android 网关 /sn 上游同构），结果按季度在会话内缓存 1 小时。
/// </summary>
public sealed partial class MainWindow
{
    private const int ScheduleSeasonCacheLimit = 12;
    private readonly Dictionary<ScheduleQuarter, ScheduleSeasonSnapshot> _scheduleSeasonCache = [];
    private bool? _scheduleHideTheatricalApplied;
    private ScheduleQuarter? _scheduleSelectedQuarter;
    private int _scheduleWeekdayBeforeSeason;
    private bool _scheduleUserSelectedWeekdayBeforeSeason;
    private ScheduleSeasonSnapshot? _scheduleSeasonSnapshot;
    private bool _scheduleSeasonSnapshotFromCache;
    private bool _scheduleSeasonLoading;
    private bool _scheduleSeasonFailed;
    private bool _scheduleSeasonCanceled;
    private string? _scheduleSeasonError;
    private string? _scheduleSeasonNotice;
    private int _scheduleSeasonGeneration;
    private CancellationTokenSource? _scheduleSeasonCts;

    private sealed record ScheduleQuarterChoice(int Month, string Label)
    {
        public override string ToString() => Label;
    }

    private void UpdateScheduleQuarterBar()
    {
        ScheduleQuarterLabel.Text = _scheduleSelectedQuarter is { } value
            ? ScheduleSeason.ChipLabel(value.Year, value.Month)
            : "本周";
        AutomationProperties.SetName(ScheduleQuarterBar, $"选择季度，当前为{ScheduleWeekHeaderTitle()}");
    }

    private void ScheduleQuarterBar_Click(object sender, RoutedEventArgs e)
    {
        // 展开时按当前日期计算，跨季度运行也能直接看到最新的快捷选项。
        var menu = new MenuFlyout();
        void AddQuarter(ScheduleQuarter? quarter)
        {
            var item = new MenuFlyoutItem
            {
                Text = quarter is { } value ? ScheduleSeason.TitleLabel(value.Year, value.Month) : "本周",
            };
            if (quarter == _scheduleSelectedQuarter)
            {
                item.Icon = new FontIcon { Glyph = "\uE73E" };
                AutomationProperties.SetItemStatus(item, "已选中");
            }
            item.Click += (_, _) => SelectScheduleQuarter(quarter);
            menu.Items.Add(item);
        }

        AddQuarter(null);
        var recent = ScheduleSeason.BuildRecentQuarters(DateTimeOffset.Now, ScheduleSeason.DefaultRecentQuarterCount);
        foreach (var quarter in recent) AddQuarter(quarter);
        if (_scheduleSelectedQuarter is { } selected && !recent.Contains(selected)) AddQuarter(selected);
        menu.Items.Add(new MenuFlyoutSeparator());
        var earlier = new MenuFlyoutItem { Text = "更多季度…" };
        earlier.Click += ScheduleEarlierQuarterButton_Click;
        menu.Items.Add(earlier);
        menu.ShowAt(ScheduleQuarterBar);
    }

    private void SelectScheduleQuarter(ScheduleQuarter? quarter)
    {
        if (!_schedulePageReady || _scheduleSelectedQuarter == quarter) return;
        var previous = _scheduleSelectedQuarter;
        CancelScheduleSeasonLoad();
        _scheduleSelectedQuarter = quarter;
        _scheduleSeasonFailed = false;
        _scheduleSeasonCanceled = false;
        _scheduleSeasonError = null;
        _scheduleSeasonNotice = null;
        if (quarter is not null)
        {
            if (previous is null)
            {
                _scheduleWeekdayBeforeSeason = _scheduleSelectedWeekday;
                _scheduleUserSelectedWeekdayBeforeSeason = _scheduleUserSelectedWeekday;
            }
            // 历史季度没有“今天”，默认从周一开始展示。
            _scheduleSelectedWeekday = 1;
            _scheduleUserSelectedWeekday = true;
            _scheduleSeasonSnapshot = _scheduleSeasonCache.TryGetValue(quarter.Value, out var cached)
                ? cached
                : null;
            _scheduleSeasonSnapshotFromCache = _scheduleSeasonSnapshot is not null;
            UpdateScheduleWeekdayUi();
        }
        else
        {
            _scheduleSelectedWeekday = _scheduleWeekdayBeforeSeason;
            _scheduleUserSelectedWeekday = _scheduleUserSelectedWeekdayBeforeSeason;
            _scheduleSeasonSnapshot = null;
            _scheduleSeasonSnapshotFromCache = false;
            UpdateScheduleWeekdayUi();
        }
        UpdateScheduleViewUi();
        if (quarter is null || !SettingsStore.Current.Library.RecognizeAnime)
        {
            if (!TryResumeCalendar()) RenderScheduleEntries();
            return;
        }
        // 命中快照时先显示，再校正观看标记与库匹配。
        _ = LoadScheduleSeasonAsync(forceRefresh: false);
    }

    /// <summary>关闭番剧识别或点击“本周”时清理历史季度选择并恢复选季前的星期偏好。</summary>
    private bool ClearScheduleSeasonSelection()
    {
        if (_scheduleSelectedQuarter is null) return false;
        CancelScheduleSeasonLoad();
        _scheduleSelectedQuarter = null;
        _scheduleSeasonSnapshot = null;
        _scheduleSeasonSnapshotFromCache = false;
        _scheduleSeasonFailed = false;
        _scheduleSeasonCanceled = false;
        _scheduleSeasonError = null;
        _scheduleSeasonNotice = null;
        _scheduleSelectedWeekday = _scheduleWeekdayBeforeSeason;
        _scheduleUserSelectedWeekday = _scheduleUserSelectedWeekdayBeforeSeason;
        UpdateScheduleWeekdayUi();
        return true;
    }

    private async void ScheduleEarlierQuarterButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_schedulePageReady || _disposed) return;
        var localNow = DateTimeOffset.Now;
        var current = ScheduleSeason.CurrentQuarter(localNow);
        var years = ScheduleSeason.BuildSelectableYears(localNow);
        var preferredYear = _scheduleSelectedQuarter?.Year ?? current.Year;
        var initialYearIndex = 0;
        for (var index = 0; index < years.Count; index++)
        {
            if (years[index] != preferredYear) continue;
            initialYearIndex = index;
            break;
        }
        var yearCombo = new ComboBox
        {
            ItemsSource = years,
            SelectedIndex = initialYearIndex,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Header = "年份",
        };
        var quarterCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Header = "季度",
        };
        void PopulateQuarters()
        {
            var year = yearCombo.SelectedItem is int selectedYear ? selectedYear : current.Year;
            var choices = new List<ScheduleQuarterChoice>();
            foreach (var month in new[] { 1, 4, 7, 10 })
            {
                if (year == current.Year && month > current.Month) continue;
                choices.Add(new ScheduleQuarterChoice(month, $"{ScheduleSeason.QuarterName(month)}季（{month} 月）"));
            }
            // 默认年份定位到当前选中季所在年；切换年份时季度选择回落到当前季度，避免保留不匹配的月份。
            var preferredMonth = _scheduleSelectedQuarter is { } selected && selected.Year == year
                ? selected.Month
                : current.Month;
            var selectedIndex = choices.FindIndex(choice => choice.Month == preferredMonth);
            quarterCombo.ItemsSource = choices;
            quarterCombo.SelectedIndex = selectedIndex >= 0 ? selectedIndex : 0;
        }
        yearCombo.SelectionChanged += (_, _) => PopulateQuarters();
        PopulateQuarters();
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(yearCombo);
        content.Children.Add(quarterCombo);
        var dialog = new ContentDialog
        {
            Title = "选择季度",
            Content = content,
            PrimaryButtonText = "查看",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot,
        };
        ContentDialogResult result;
        try
        {
            result = await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"打开季度选择框失败: {ex.GetType().Name}");
            return;
        }
        if (result != ContentDialogResult.Primary || _disposed) return;
        if (yearCombo.SelectedItem is int chosenYear &&
            quarterCombo.SelectedItem is ScheduleQuarterChoice choice &&
            ScheduleSeason.IsValidQuarter(chosenYear, choice.Month))
        {
            SelectScheduleQuarter(new ScheduleQuarter(chosenYear, choice.Month));
        }
    }

    private void CancelScheduleSeasonLoad()
    {
        if (_scheduleSeasonLoading)
        {
            _scheduleSeasonCanceled = true;
            _scheduleSeasonFailed = false;
        }
        _scheduleSeasonGeneration++;
        _scheduleSeasonLoading = false;
        var cts = _scheduleSeasonCts;
        _scheduleSeasonCts = null;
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
            AppLog.Warn($"取消历史季度加载失败: {ex.GetType().Name}");
        }
    }

    private void EnsureScheduleSeasonLoaded()
    {
        if (!_schedulePageReady || !IsSchedulePageActive()) return;
        if (_scheduleSelectedQuarter is not { } quarter) return;
        if (!SettingsStore.Current.Library.RecognizeAnime) return;
        if (_scheduleSeasonLoading) return;
        if (_scheduleSeasonSnapshot?.Quarter == quarter &&
            _scheduleSeasonSnapshot.RefreshedAtMs > 0)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (ScheduleCacheStore.IsFresh(_scheduleSeasonSnapshot.RefreshedAtMs, now)) return;
        }
        _ = LoadScheduleSeasonAsync(forceRefresh: false);
    }

    private async Task LoadScheduleSeasonAsync(bool forceRefresh)
    {
        if (!_schedulePageReady || !IsSchedulePageActive()) return;
        if (_scheduleSelectedQuarter is not { } quarter) return;
        if (!SettingsStore.Current.Library.RecognizeAnime) return;
        if (_scheduleSeasonLoading && !forceRefresh) return;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (!forceRefresh &&
            _scheduleSeasonCache.TryGetValue(quarter, out var cached) &&
            ScheduleCacheStore.IsFresh(cached.RefreshedAtMs, now))
        {
            CancelScheduleSeasonLoad();
            var cacheGeneration = ++_scheduleSeasonGeneration;
            var cacheCts = new CancellationTokenSource();
            _scheduleSeasonCts = cacheCts;
            _scheduleSeasonLoading = true;
            _scheduleSeasonFailed = false;
            _scheduleSeasonCanceled = false;
            _scheduleSeasonError = null;
            _scheduleSeasonNotice = null;
            _scheduleSeasonSnapshot = cached;
            RenderScheduleEntries(reuseCards: true);
            try
            {
                var refreshed = await RefreshSeasonSnapshotEntriesAsync(cached, cacheGeneration, quarter, cacheCts.Token);
                if (cacheCts.IsCancellationRequested ||
                    cacheGeneration != _scheduleSeasonGeneration ||
                    _scheduleSelectedQuarter != quarter ||
                    !IsSchedulePageActive())
                {
                    return;
                }
                StoreScheduleSeasonSnapshot(refreshed);
                _scheduleSeasonSnapshot = refreshed;
                _scheduleSeasonSnapshotFromCache = false;
                RefreshScheduleDetailLibraryMatchFromSnapshots();
            }
            catch (OperationCanceledException)
            {
                if (cacheGeneration == _scheduleSeasonGeneration && _scheduleSelectedQuarter == quarter)
                {
                    _scheduleSeasonCanceled = true;
                }
            }
            catch (ObjectDisposedException) when (cacheCts.IsCancellationRequested)
            {
            }
            finally
            {
                var isCurrent = ReferenceEquals(_scheduleSeasonCts, cacheCts);
                if (isCurrent)
                {
                    _scheduleSeasonCts = null;
                    _scheduleSeasonLoading = false;
                }
                cacheCts.Dispose();
                if (isCurrent && IsSchedulePageActive())
                {
                    RenderScheduleEntries(reuseCards: true);
                }
                else if (_hiddenToTray && _scheduleSelectedQuarter == quarter)
                {
                    _scheduleStatusUiDirty = true;
                }
            }
            return;
        }
        if (_scheduleSeasonSnapshot?.Quarter != quarter)
        {
            // 过期缓存也先展示，加载失败时可在当前快照上保留旧结果而不是退回空白。
            if (_scheduleSeasonCache.TryGetValue(quarter, out var cachedForDisplay))
            {
                _scheduleSeasonSnapshot = cachedForDisplay;
                _scheduleSeasonSnapshotFromCache = true;
            }
            else
            {
                _scheduleSeasonSnapshot = null;
                _scheduleSeasonSnapshotFromCache = false;
            }
        }
        CancelScheduleSeasonLoad();
        var generation = ++_scheduleSeasonGeneration;
        var cts = new CancellationTokenSource();
        _scheduleSeasonCts = cts;
        _scheduleSeasonLoading = true;
        _scheduleSeasonFailed = false;
        _scheduleSeasonCanceled = false;
        _scheduleSeasonError = null;
        _scheduleSeasonNotice = null;
        RenderScheduleEntries(reuseCards: true);
        var readId = 0;
        try
        {
            var writeVersionBeforeLoad = _scheduleStatusWriteVersion;
            readId = BeginScheduleWriteRead(writeVersionBeforeLoad);
            var libraryIndexGeneration = BeginScheduleLibraryIndexLoad();
            var localTask = Task.Run(() =>
            {
                var watches = SourcesStore.ListScheduleWatches();
                cts.Token.ThrowIfCancellationRequested();
                var loaded = ScheduleLibraryService.TryLoadIndex(out var index);
                return (Watches: watches, LibraryIndex: index, LibraryIndexLoaded: loaded);
            }, cts.Token);
            BangumiSeasonFetchResult fetched;
            _ = ObserveSilentlyAsync(localTask);
            using (var api = new BangumiScrapeClient())
            {
                fetched = await api.GetSeasonSubjectsAsync(quarter.Year, quarter.Month, cts.Token);
            }
            var loadResult = await localTask;
            if (cts.IsCancellationRequested ||
                generation != _scheduleSeasonGeneration ||
                _scheduleSelectedQuarter != quarter ||
                !IsSchedulePageActive())
            {
                return;
            }
            var libraryIndexChanged = ApplyScheduleLibraryIndexLoad(
                libraryIndexGeneration,
                loadResult.LibraryIndexLoaded,
                loadResult.LibraryIndex);
            var effectiveIndex = _scheduleLibraryIndex;
            var entries = MergeScheduleLocalStatusWrites(
                await Task.Run(() => effectiveIndex.Apply(
                    ScheduleSeason.BuildEntries(fetched.Subjects, loadResult.Watches)), cts.Token),
                writeVersionBeforeLoad);
            if (cts.IsCancellationRequested ||
                generation != _scheduleSeasonGeneration ||
                _scheduleSelectedQuarter != quarter ||
                !IsSchedulePageActive())
            {
                return;
            }
            _scheduleWatches = MergeWatchesWithLocalWrites(
                loadResult.Watches,
                entries,
                writeVersionBeforeLoad);
            var snapshot = new ScheduleSeasonSnapshot(
                quarter.Year,
                quarter.Month,
                entries,
                fetched.Truncated,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            StoreScheduleSeasonSnapshot(snapshot);
            _scheduleSeasonSnapshot = snapshot;
            _scheduleSeasonSnapshotFromCache = false;
            if (libraryIndexChanged)
            {
                await ApplyScheduleLibraryIndexToSnapshotsAsync(cts.Token);
                if (cts.IsCancellationRequested ||
                    generation != _scheduleSeasonGeneration ||
                    _scheduleSelectedQuarter != quarter ||
                    !IsSchedulePageActive())
                {
                    return;
                }
            }
            else
            {
                _scheduleMarkedEntries = _scheduleLibraryIndex.Apply(
                    ScheduleWatchMerge.BuildMarkedEntries(
                        _scheduleWatches,
                        _scheduleEntries,
                        CachedScheduleSeasonEntries()));
                RefreshScheduleSearchSnapshot();
            }
            _scheduleSeasonFailed = false;
            _scheduleSeasonError = null;
            _scheduleSeasonNotice = null;
        }
        catch (OperationCanceledException)
        {
            if (generation == _scheduleSeasonGeneration && _scheduleSelectedQuarter == quarter)
            {
                _scheduleSeasonCanceled = true;
            }
        }
        catch (ObjectDisposedException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (generation == _scheduleSeasonGeneration &&
                _scheduleSelectedQuarter == quarter &&
                IsSchedulePageActive())
            {
                AppLog.Warn($"加载历史季度失败: {ex.GetType().Name}");
                _scheduleSeasonFailed = true;
                _scheduleSeasonError = ex is BangumiApiException known
                    ? $"加载历史季度失败：{known.Message}"
                    : "加载历史季度失败，请稍后重试";
                if (_scheduleSeasonSnapshot?.Quarter == quarter)
                {
                    _scheduleSeasonNotice = _scheduleSeasonError +
                        (_scheduleSeasonSnapshotFromCache
                            ? "；继续显示上次缓存结果"
                            : "；继续显示上次结果");
                }
                else
                {
                    _scheduleSeasonSnapshot = null;
                    _scheduleSeasonSnapshotFromCache = false;
                }
            }
        }
        finally
        {
            if (readId != 0) EndScheduleWriteRead(readId);
            var isCurrent = ReferenceEquals(_scheduleSeasonCts, cts);
            if (isCurrent)
            {
                _scheduleSeasonCts = null;
                _scheduleSeasonLoading = false;
            }
            cts.Dispose();
            if (isCurrent && IsSchedulePageActive())
            {
                RenderScheduleEntries(reuseCards: true);
            }
            else if (_hiddenToTray && _scheduleSelectedQuarter == quarter)
            {
                _scheduleStatusUiDirty = true;
            }
        }
    }

    private Dictionary<long, ScheduleLocalWatchWrite>? SnapshotSchedulePendingWrites() =>
        _scheduleLocalStatusWrites.Count == 0
            ? null
            : new Dictionary<long, ScheduleLocalWatchWrite>(_scheduleLocalStatusWrites);

    private static ScheduleSeasonSnapshot RefreshSeasonSnapshotEntriesCore(
        ScheduleSeasonSnapshot snapshot,
        ScheduleLibraryIndex libraryIndex,
        IReadOnlyList<ScheduleWatch> watches,
        IReadOnlyDictionary<long, ScheduleLocalWatchWrite>? pendingWrites)
    {
        var entries = libraryIndex.Apply(
            ScheduleSeason.ApplyWatchStatuses(snapshot.Entries, watches, pendingWrites));
        return snapshot with { Entries = entries };
    }

    private async Task<ScheduleSeasonSnapshot> RefreshSeasonSnapshotEntriesAsync(
        ScheduleSeasonSnapshot snapshot,
        int generation,
        ScheduleQuarter quarter,
        CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (generation != _scheduleSeasonGeneration || _scheduleSelectedQuarter != quarter)
            {
                throw new OperationCanceledException(ct);
            }
            var libraryIndex = _scheduleLibraryIndex;
            var watches = _scheduleWatches;
            var statusVersion = _scheduleStatusWriteVersion;
            var pendingWrites = SnapshotSchedulePendingWrites();
            var refreshed = await Task.Run(
                () => RefreshSeasonSnapshotEntriesCore(snapshot, libraryIndex, watches, pendingWrites),
                ct);
            if (generation != _scheduleSeasonGeneration || _scheduleSelectedQuarter != quarter)
            {
                throw new OperationCanceledException(ct);
            }
            if (_scheduleSeasonCache.TryGetValue(quarter, out var latestCached) &&
                !ReferenceEquals(latestCached, snapshot))
            {
                snapshot = latestCached;
                continue;
            }
            if (ReferenceEquals(libraryIndex, _scheduleLibraryIndex) &&
                ReferenceEquals(watches, _scheduleWatches) &&
                statusVersion == _scheduleStatusWriteVersion)
            {
                return refreshed;
            }
        }
    }

    private sealed record ScheduleSeasonRefreshBatch(
        IReadOnlyList<ScheduleEntry> WeekEntries,
        ScheduleSeasonSnapshot? Current,
        Dictionary<ScheduleQuarter, ScheduleSeasonSnapshot> CacheEntries);

    private bool CacheSnapshotListMatches(
        List<KeyValuePair<ScheduleQuarter, ScheduleSeasonSnapshot>> captured)
    {
        if (_scheduleSeasonCache.Count != captured.Count) return false;
        foreach (var (quarter, snapshot) in captured)
        {
            if (!_scheduleSeasonCache.TryGetValue(quarter, out var current) ||
                !ReferenceEquals(current, snapshot))
            {
                return false;
            }
        }
        return true;
    }

    private async Task<ScheduleSeasonRefreshBatch> ComputeScheduleRefreshBatchAsync(CancellationToken ct = default)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var libraryIndex = _scheduleLibraryIndex;
            var watches = _scheduleWatches;
            var statusVersion = _scheduleStatusWriteVersion;
            var weekEntries = _scheduleEntries;
            var current = _scheduleSeasonSnapshot;
            var cacheEntries = _scheduleSeasonCache.ToList();
            var pendingWrites = SnapshotSchedulePendingWrites();
            var batch = await Task.Run(() =>
            {
                var updatedWeek = libraryIndex.Apply(weekEntries);
                var updatedCurrent = current is null
                    ? null
                    : RefreshSeasonSnapshotEntriesCore(current, libraryIndex, watches, pendingWrites);
                var updatedCache = new Dictionary<ScheduleQuarter, ScheduleSeasonSnapshot>(cacheEntries.Count);
                foreach (var (quarter, snapshot) in cacheEntries)
                {
                    if (current is not null && quarter == current.Quarter) continue;
                    updatedCache[quarter] = RefreshSeasonSnapshotEntriesCore(
                        snapshot,
                        libraryIndex,
                        watches,
                        pendingWrites);
                }
                return new ScheduleSeasonRefreshBatch(updatedWeek, updatedCurrent, updatedCache);
            }, ct);
            if (ReferenceEquals(libraryIndex, _scheduleLibraryIndex) &&
                ReferenceEquals(watches, _scheduleWatches) &&
                statusVersion == _scheduleStatusWriteVersion &&
                ReferenceEquals(weekEntries, _scheduleEntries) &&
                ReferenceEquals(current, _scheduleSeasonSnapshot) &&
                CacheSnapshotListMatches(cacheEntries))
            {
                return batch;
            }
        }
    }

    private ScheduleSeasonSnapshot? CurrentSeasonSnapshotForDisplay()
    {
        if (_scheduleSelectedQuarter is not { } quarter || _scheduleSeasonSnapshot is null) return null;
        return _scheduleSeasonSnapshot.Quarter == quarter ? _scheduleSeasonSnapshot : null;
    }

    private IReadOnlyList<ScheduleEntry> CurrentSeasonEntriesForDisplay(out int hiddenTheatricalCount)
    {
        hiddenTheatricalCount = 0;
        var snapshot = CurrentSeasonSnapshotForDisplay();
        if (snapshot is null) return [];
        var hide = SettingsStore.Current.Schedule.HideTheatrical;
        if (!hide) return snapshot.Entries;
        var visible = ScheduleSeason.FilterTheatrical(snapshot.Entries, hideTheatrical: true);
        hiddenTheatricalCount = snapshot.Entries.Count - visible.Count;
        return visible;
    }

    private string ScheduleWeekHeaderTitle() =>
        _scheduleSelectedQuarter is { } quarter
            ? ScheduleSeason.TitleLabel(quarter.Year, quarter.Month)
            : "本周放送表";

    private string BuildScheduleSeasonEmptyText()
    {
        if (_scheduleSelectedQuarter is not { } quarter) return string.Empty;
        var snapshot = CurrentSeasonSnapshotForDisplay();
        if (!SettingsStore.Current.Library.RecognizeAnime)
        {
            return "番剧识别总开关已关闭，开启后可浏览历史季度";
        }
        if (_scheduleSeasonLoading && snapshot is null)
        {
            return $"正在加载 {ScheduleSeason.TitleLabel(quarter.Year, quarter.Month)}…";
        }
        if (_scheduleSeasonFailed && snapshot is null)
        {
            return "加载历史季度失败，可点击右上角刷新重试";
        }
        if (snapshot is null)
        {
            return _scheduleSeasonCanceled ? "加载已取消，可重新选择季度" : "选择季度后加载";
        }
        var visible = CurrentSeasonEntriesForDisplay(out var hidden);
        if (snapshot.Entries.Count == 0) return "这个季度暂无收录番剧";
        if (visible.Count == 0) return hidden > 0 ? "已隐藏全部剧场版" : "这个季度暂无收录番剧";
        if (TryParseScheduleFilter(_scheduleFilter, out _))
        {
            return "这一天没有符合条件的观看计划";
        }
        return "这一天暂无放送条目";
    }

    private void StoreScheduleSeasonSnapshot(ScheduleSeasonSnapshot snapshot)
    {
        _scheduleSeasonCache[snapshot.Quarter] = snapshot;
        while (_scheduleSeasonCache.Count > ScheduleSeasonCacheLimit)
        {
            var candidate = ScheduleSeason.SelectEvictionCandidate(
                _scheduleSeasonCache
                    .Select(pair => (pair.Key, pair.Value.RefreshedAtMs))
                    .ToList(),
                _scheduleSelectedQuarter,
                _scheduleSeasonSnapshot?.Quarter);
            if (candidate is null) break;
            _scheduleSeasonCache.Remove(candidate.Value);
        }
    }

    private IReadOnlyList<ScheduleEntry> CachedScheduleSeasonEntries()
    {
        var entries = new List<ScheduleEntry>();
        var seenSubjects = new HashSet<long>();
        void AddSnapshot(ScheduleSeasonSnapshot? snapshot)
        {
            if (snapshot is null) return;
            foreach (var entry in snapshot.Entries)
            {
                if (entry is null || entry.SubjectId <= 0 || !seenSubjects.Add(entry.SubjectId)) continue;
                entries.Add(entry);
            }
        }
        AddSnapshot(_scheduleSeasonSnapshot);
        foreach (var snapshot in _scheduleSeasonCache.Values.OrderByDescending(item => item.RefreshedAtMs))
        {
            AddSnapshot(snapshot);
        }
        return entries;
    }

    private void ApplyScheduleHideTheatricalFromStore(bool forceRender = false)
    {
        if (!_schedulePageReady) return;
        var hideTheatrical = SettingsStore.Current.Schedule.HideTheatrical;
        var changed = _scheduleHideTheatricalApplied is { } previous && previous != hideTheatrical;
        _scheduleHideTheatricalApplied = hideTheatrical;
        if ((forceRender || changed) &&
            IsSchedulePageActive() &&
            _scheduleView == "week" &&
            _scheduleSelectedQuarter is not null)
        {
            RenderScheduleEntries();
        }
    }

    private void ScheduleHideTheatricalToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingUi || !_schedulePageReady) return;
        var value = ScheduleHideTheatricalToggle.IsOn;
        if (SettingsStore.Current.Schedule.HideTheatrical == value) return;
        SettingsStore.Current.Schedule.HideTheatrical = value;
        SettingsStore.RequestSave();
        ApplyScheduleHideTheatricalFromStore(forceRender: true);
    }

    private void RefreshScheduleSettingsFromStore()
    {
        if (ScheduleHideTheatricalToggle.IsOn != SettingsStore.Current.Schedule.HideTheatrical)
        {
            ScheduleHideTheatricalToggle.IsOn = SettingsStore.Current.Schedule.HideTheatrical;
        }
        ApplyScheduleHideTheatricalFromStore();
    }
}
