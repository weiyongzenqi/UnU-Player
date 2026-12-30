using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using UnUPlayer.App.Data;
using UnUPlayer.App.Services;
using Windows.UI;

namespace UnUPlayer.App.Library;

/// <summary>海报墙独立负责查询和虚拟化。扫描和导航交由宿主执行。</summary>
public sealed partial class LibraryWallView : UserControl
{
    private readonly LibraryWallState _state = new();
    private ObservableCollection<LibraryPosterCard>? _displayed;
    private CollectionViewSource? _grouped;
    private ObservableCollection<LibraryMonthGroup>? _months;
    private IReadOnlyList<LibraryPosterCard>? _boundItems;
    private int _boundVersion;
    private readonly SemaphoreSlim _slots = new(3);
    private readonly SemaphoreSlim _onlineSlots = new(2);
    private readonly LibraryWallPosterRepairs _repairs = new();
    private readonly Dictionary<Image, CancellationTokenSource?> _realized = [];
    private readonly HashSet<Image> _retainedSources = [];
    private LibraryShowSummary? _returnAnchor;
    private int _returnIndex;
    private LibraryPosterCache? _cache;
    private int _targetWidth = 172;
    private bool _active;
    private bool _shutdown;
    private bool _scanning;
    private bool _scanPreviewsAvailable;
    private bool _canScan = true;
    private string _scanStatus = "";

    public LibraryWallView()
    {
        InitializeComponent();
        UpdateStatus();
    }

    internal event Action? ManageRequested;
    internal event Action<LibraryScanTarget?, bool>? ScanRequested;
    internal event Action? StopRequested;
    internal event Action<string>? ShowRequested;
    internal event Action? AddRequested;
    internal event Action? RetryRequested;
    private IReadOnlyList<LibraryScanTarget>? _filterTargets;
    private bool _updatingFilter;
    internal bool RefreshPending => _state.RefreshPending;
    internal string? SelectedRootId => _state.ScopedTarget?.RootId;
    internal bool CanScan
    {
        set
        {
            if (_canScan == value) return;
            _canScan = value;
            UpdateStatus();
        }
    }

    internal void ApplyTheme(CornerRadius radius, Color background, Color stroke, Color accent, Color text, string density)
    {
        Toolbar.CornerRadius = radius;
        Toolbar.Background = new SolidColorBrush(background);
        Toolbar.BorderBrush = new SolidColorBrush(stroke);
        EmptyIcon.Foreground = AccentMark.Background = new SolidColorBrush(accent);
        CountLabel.Foreground = new SolidColorBrush(text);
        _targetWidth = density switch { "compact" => 146, "relaxed" => 198, _ => 172 };
        ResizeTiles();
    }

    internal void SetScanState(bool scanning, string status, bool previewsAvailable = true)
    {
        _scanning = scanning;
        _scanPreviewsAvailable = scanning && previewsAvailable;
        _scanStatus = status;
        if (!_scanPreviewsAvailable && _state.CurrentScanOnly) _ = ApplyCurrentScanAsync(false);
        UpdateStatus();
    }

    private void CurrentScan_Click(object sender, RoutedEventArgs e)
    {
        if (!_active || !_scanPreviewsAvailable) return;
        _returnAnchor = null;
        _ = ApplyCurrentScanAsync(CurrentScanButton.IsChecked == true);
    }

    private async Task ApplyCurrentScanAsync(bool enabled)
    {
        if (await _state.SetCurrentScanOnlyAsync(enabled)) ApplyItems();
        else if (_active) UpdateStatus();
    }

    internal void ClearNotice() => _state.Notice = null;

    internal async Task SetScanPreviewsAsync(IReadOnlyList<LibraryShowSummary> previews)
    {
        if (_shutdown || !_active) return;
        // 只检查已实现容器，整库的键与节目归属比较留在后台。
        var missing = previews.Count == 0 ? null : _realized.Keys
            .Where(image => image.Source is null)
            .Select(image => image.DataContext as LibraryPosterCard)
            .Where(card => card?.ArtworkOwner is { SourceKind: "webdav", IsScanPreview: false, PosterPath.Length: > 0 })
            .Select(card => card!.ArtworkOwner.Id).ToHashSet(StringComparer.Ordinal);
        if (await _state.SetScanPreviewsAsync(previews, missing)) ApplyItems();
    }

    internal async Task<bool> RefreshAsync(string? completionMessage)
    {
        if (_shutdown) return false;
        var version = _state.BeginLoad();
        UpdateStatus();
        try
        {
            var (shows, targets) = await Task.Run(() => (SourcesStore.ListLibraryShows(), LibraryScanTarget.Load()));
            if (!await _state.CompleteAsync(version, shows, completionMessage, targets,
                SettingsStore.Current.Library.DefaultLibraryId)) return false;
            ApplyItems();
            return true;
        }
        catch (Exception ex)
        {
            if (!_state.Fail(version)) return false;
            AppLog.Error("读取本地番剧库失败", ex);
            UpdateStatus();
            return false;
        }
    }

    private void ApplyItems()
    {
        if (!ReferenceEquals(_filterTargets, _state.Targets))
        {
            _updatingFilter = true;
            try
            {
                _filterTargets = _state.Targets;
                LibraryFilter.Items.Clear();
                LibraryFilter.Items.Add("全部刮削库");
                var index = 0;
                foreach (var target in _filterTargets)
                {
                    LibraryFilter.Items.Add(target.Name);
                    if (_state.Selected == target) index = LibraryFilter.Items.Count - 1;
                }
                LibraryFilter.SelectedIndex = index;
                ScopeBar.Visibility = _filterTargets.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
                LibraryFilter.Visibility = _filterTargets.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
                LayoutFilters(Toolbar.ActualWidth);
            }
            finally { _updatingFilter = false; }
        }
        ApplyCards();
        UpdateStatus();
        RestoreReturnAnchor();
    }

    private void ApplyCards()
    {
        var items = _state.Items;
        // 中间一版若被切页或新查询跳过，增量索引便不再适用于当前容器。
        var consecutive = _boundVersion + 1 == _state.ItemsVersion;
        _boundVersion = _state.ItemsVersion;
        if (ReferenceEquals(_boundItems, items) && _state.GroupByMonth == (_grouped is not null)) return;
        _firstPosters.Clear();
        for (var i = 0; i < Math.Min(8, items.Count); i++)
            if (items[i].ArtworkOwner.PosterPath is { Length: > 0 } key) _firstPosters.Add(key);
        if (_state.GroupByMonth)
        {
            ApplyMonthGroups(consecutive);
            _boundItems = items;
            return;
        }
        _grouped = null;
        _months = null;
        if (consecutive && _displayed is not null && _state.Edits is { } edits)
        {
            foreach (var edit in edits)
            {
                if (edit.Card is null) _displayed.RemoveAt(edit.Index);
                else if (edit.Replace) _displayed[edit.Index] = edit.Card;
                else _displayed.Insert(edit.Index, edit.Card);
            }
        }
        else
        {
            var first = _active && _scanning && Shows.ItemsPanelRoot is ItemsWrapGrid panel ? panel.FirstVisibleIndex : -1;
            var anchor = _boundItems is not null && first > 0 && first < _boundItems.Count ? _boundItems[first] : null;
            Shows.ItemsSource = _displayed = new ObservableCollection<LibraryPosterCard>(items);
            if (anchor is not null && _displayed.Contains(anchor))
                Shows.ScrollIntoView(anchor, ScrollIntoViewAlignment.Leading);
        }
        _boundItems = items;
    }

    private bool HasFilters => _state.Shelf != LibraryShelf.All || Search.Text.Trim().Length > 0 ||
        (_state.Selected is not null && _state.Targets.Count > 1);
    private bool ScopeReady => _canScan && _state.ScopeReady && ReferenceEquals(_filterTargets, _state.Targets);

    private void UpdateStatus()
    {
        var count = _state.Items.Count;
        var filtered = HasFilters;
        var label = _state.Shelf switch
        {
            LibraryShelf.Favorites => "我的收藏",
            LibraryShelf.Hidden => "已隐藏",
            _ => filtered ? "匹配" : "共",
        };
        CountLabel.Text = _state.CurrentScanOnly ? $"本轮 {count} 部" : $"{label} {count} 部";
        ShelfIcon.Glyph = _state.Shelf switch
        {
            LibraryShelf.Favorites => "\uE735", LibraryShelf.Hidden => "\uED1A", _ => "\uE71C",
        };
        ToolTipService.SetToolTip(ShelfButton, $"筛选番剧 · 收藏 {_state.FavoriteCount} · 已隐藏 {_state.HiddenCount}");
        AddButton.IsEnabled = ManageButton.IsEnabled = !_scanning && _canScan;
        var scopeReady = ScopeReady;
        var target = _state.ScopedTarget;
        var all = target is null && _state.Targets.Count > 1;
        IncrementalButton.Visibility = _scanning || _state.Targets.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        IncrementalButton.IsEnabled = scopeReady && _canScan && !_scanning;
        ScanButton.IsEnabled = _scanning || scopeReady && _canScan;
        LibraryFilter.IsEnabled = !_scanning && scopeReady;
        var currentDefault = SettingsStore.Current.Library.DefaultLibraryId;
        var isDefault = target?.RootId == currentDefault;
        DefaultIcon.Glyph = isDefault ? "\uE735" : "\uE734";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(DefaultButton,
            target is null ? "默认全部" : isDefault ? "取消默认" : "设为默认");
        DefaultButton.IsEnabled = !_scanning && scopeReady && (target is not null || currentDefault.Length > 0);
        ToolTipService.SetToolTip(LibraryFilter, target?.DisplayName ?? "全部刮削库");
        ToolTipService.SetToolTip(DefaultButton, target is null || isDefault
            ? "启动后显示全部刮削库" : $"启动时打开「{target.Name}」");
        ScanLabel.Text = _scanning ? "停止扫描" : "全量扫描";
        ToolTipService.SetToolTip(ScanButton, _scanning ? "停止扫描" : all ? "刷新全部库的番剧与剧集" : "刷新当前库的番剧与剧集");
        ToolTipService.SetToolTip(IncrementalButton, all ? "在全部库中查找新番剧和新增剧集" : "在当前库中查找新番剧和新增剧集");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ScanButton, ScanLabel.Text);
        ScanIcon.Glyph = _scanning ? "\uE71A" : "\uE72C";
        var busy = _state.Loading || _scanning;
        var message = _scanning ? _scanStatus : _state.Loading ? "正在读取番剧库…" :
            _state.Failed ? "未能读取番剧库，请重试。" : _state.Notice;
        Status.Text = message ?? "";
        ToolTipService.SetToolTip(Status, message);
        CurrentScanButton.Visibility = _scanPreviewsAvailable ? Visibility.Visible : Visibility.Collapsed;
        CurrentScanButton.Content = _state.Targets.Count > 1 ? "仅看当前库本轮" : "仅看本轮";
        CurrentScanButton.IsChecked = _state.CurrentScanOnly;
        RetryButton.Visibility = !busy && _state.Failed && count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Feedback.Visibility = busy || !string.IsNullOrEmpty(message) ? Visibility.Visible : Visibility.Collapsed;
        Progress.IsIndeterminate = _active && busy;
        Progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        var waitingForPreview = _scanPreviewsAvailable && _state.CurrentScanOnly && count == 0;
        Empty.Visibility = (!busy || waitingForPreview) && count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyAction.Visibility = waitingForPreview ? Visibility.Collapsed : Visibility.Visible;
        if (waitingForPreview)
        {
            EmptyTitle.Text = filtered ? "本轮暂时没有匹配的番剧" : "正在等待本轮预览";
            EmptyText.Text = "当前库新识别的番剧会陆续显示。增量扫描只补充已有剧集时，可能没有预览。关闭本轮筛选可查看原有番剧。";
            return;
        }
        var configured = _state.Targets.Count > 0;
        if (!_state.Failed && Search.Text.Trim().Length == 0 && (_state.Shelf != LibraryShelf.All || _state.HiddenCount > 0))
        {
            var hidden = _state.Shelf == LibraryShelf.Hidden;
            var allHidden = _state.Shelf == LibraryShelf.All;
            EmptyTitle.Text = allHidden ? "当前范围的番剧都已隐藏" : hidden ? "没有隐藏的番剧" : "暂无收藏";
            EmptyText.Text = allHidden ? "打开已隐藏列表，可以逐部恢复。" : hidden ?
                "隐藏只影响海报墙，可以随时恢复。" : "右键海报或点详情页的星标，即可收藏。";
            EmptyAction.Content = allHidden ? "查看已隐藏" : "返回全部番剧";
            return;
        }
        EmptyTitle.Text = _state.Failed ? "读取失败" : filtered ? "没有匹配的番剧" :
            configured ? "还没有识别到番剧" : "建立你的海报墙";
        EmptyText.Text = _state.Failed ? "请检查数据目录是否可用。" : filtered ? "换个名称，或清除筛选条件。" :
            configured ? "检查扫描目录和刮削方式。没有 NFO 文件时，可以改用锚点或自动识别。" :
            "用 NFO 或封面锚点整理本地、WebDAV 和 SMB 番剧。";
        EmptyAction.Content = _state.Failed ? "重新读取" : filtered ? "清除筛选" : configured ? "管理刮削库" : "添加刮削库";
    }

    private void Manage_Click(object sender, RoutedEventArgs e)
    {
        if (!_scanning && _canScan) ManageRequested?.Invoke();
    }

    private void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (_scanning) StopRequested?.Invoke();
        else if (ScopeReady) ScanRequested?.Invoke(_state.ScopedTarget, false);
    }

    private void Incremental_Click(object sender, RoutedEventArgs e)
    {
        if (!_scanning && ScopeReady) ScanRequested?.Invoke(_state.ScopedTarget, true);
    }

    internal void FocusLibrary(LibraryScanTarget target)
    {
        _state.FocusOnNextLoad(target.RootId);
        Search.Text = "";
        UpdateStatus();
    }

    private void Default_Click(object sender, RoutedEventArgs e)
    {
        if (_scanning || !ScopeReady) return;
        var settings = SettingsStore.Current.Library;
        var target = _state.ScopedTarget;
        settings.DefaultLibraryId = target is null || target.RootId == settings.DefaultLibraryId ? "" : target.RootId;
        SettingsStore.RequestSave();
        _state.Notice = settings.DefaultLibraryId.Length > 0 ? $"已将「{target!.Name}」设为默认库。" : "启动后显示全部刮削库。";
        UpdateStatus();
    }

    private void EmptyAction_Click(object sender, RoutedEventArgs e)
    {
        if (_state.Failed) RetryRequested?.Invoke();
        else if (Search.Text.Trim().Length == 0 && _state.Shelf != LibraryShelf.All)
            _ = ChangeShelfAsync(LibraryShelf.All);
        else if (Search.Text.Trim().Length == 0 && _state.HiddenCount > 0)
            _ = ChangeShelfAsync(LibraryShelf.Hidden);
        else if (HasFilters) ClearFilters();
        else if (_state.Targets.Count > 0) Manage_Click(sender, e);
        else Add_Click(sender, e);
    }

    internal void ClearFilters()
    {
        Search.Text = "";
        if (LibraryFilter.Items.Count > 0) LibraryFilter.SelectedIndex = 0;
        _ = ChangeShelfAsync(LibraryShelf.All);
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        if (!_scanning && _canScan) AddRequested?.Invoke();
    }

    private async void LibraryFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var index = LibraryFilter.SelectedIndex;
        if (_updatingFilter || !_active || index < 0 || index > _state.Targets.Count ||
            !ReferenceEquals(_filterTargets, _state.Targets)) return;
        _returnAnchor = null;
        if (await _state.SelectAsync(index == 0 ? null : _state.Targets[index - 1])) ApplyItems();
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilters();
    private void Sort_SelectionChanged(object sender, SelectionChangedEventArgs e) => ApplyFilters();

    private async void ApplyFilters()
    {
        if (!_active || Sort.SelectedIndex < 0) return;
        _returnAnchor = null;
        if (await _state.FilterAsync(Search.Text, (LibraryWallSort)Sort.SelectedIndex)) ApplyItems();
    }

    private void Shows_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is LibraryPosterCard card) OpenCard(card);
    }

    private void Shows_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is GridView list &&
            ListKeyboardActivation.TryGetActivatedItem(list, e, out var item) &&
            item is LibraryPosterCard card)
        {
            OpenCard(card);
        }
    }

    private void OpenCard(LibraryPosterCard card)
    {
        if (_active && _state.OpenId(card) is { } id) ShowRequested?.Invoke(id);
    }

    private void Toolbar_SizeChanged(object sender, SizeChangedEventArgs e) => LayoutFilters(e.NewSize.Width);

    private void LayoutFilters(double width)
    {
        var multiple = _state.Targets.Count > 1;
        var available = width - (multiple ? 172 : 0);
        var compact = available < 790;
        var wrap = available < 480;
        AddLabel.Visibility = ScanLabel.Visibility = IncrementalLabel.Visibility =
            compact ? Visibility.Collapsed : Visibility.Visible;
        CountPanel.Visibility = available >= 620 || wrap ? Visibility.Visible : Visibility.Collapsed;
        Sort.Width = available < 480 ? 104 : 116;
        LibraryFilter.Width = Math.Clamp(width * 0.17, 100, 210);
        Grid.SetColumn(Filters, wrap ? 0 : 1);
        Grid.SetColumnSpan(Filters, wrap ? 3 : 1);
        Grid.SetRow(Filters, wrap ? 1 : 0);
        Filters.Margin = wrap ? new Thickness(0, 5, 0, 0) : new Thickness(0);
    }

    private void Shows_Loaded(object sender, RoutedEventArgs e) => ResizeTiles();
    private void Shows_SizeChanged(object sender, SizeChangedEventArgs e) => ResizeTiles();

    private void ResizeTiles()
    {
        if (Shows.ItemsPanelRoot is not ItemsWrapGrid panel || Shows.ActualWidth < 48) return;
        var (width, height) = LibraryWallState.TileSize(Shows.ActualWidth, _targetWidth);
        if (panel.ItemWidth != width) panel.ItemWidth = width;
        if (panel.ItemHeight != height) panel.ItemHeight = height;
    }

    internal void ShowList()
    {
        if (_shutdown || _active) return;
        _active = true;
        Visibility = Visibility.Visible;
        UpdateStatus();
        foreach (var image in _realized.Keys.ToArray()) StartPoster(image);
        RestoreReturnAnchor();
    }

    internal void HideList()
    {
        // 详情页暂时遮挡海报墙。停止请求并释放容器，只保留有界的最近位图和首个可见节目。
        // 详情内切季仍会调用此方法，不能再次覆盖返回位置。
        if (!_active)
        {
            Visibility = Visibility.Collapsed;
            return;
        }
        _returnIndex = (Shows.ItemsPanelRoot as ItemsWrapGrid)?.FirstVisibleIndex ?? -1;
        _returnAnchor = _boundItems is { } cards && _returnIndex >= 0 && _returnIndex < cards.Count
            ? cards[_returnIndex].Summary : null;
        PauseList(keepScanFilter: true);
        Visibility = Visibility.Collapsed;
    }

    private void RestoreReturnAnchor()
    {
        if (!_active || _returnAnchor is not { } anchor) return;
        // 先让分组、尺寸和视口完成布局。原位置仍可见时不强制行对齐，保留半行偏移。
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!_active || !ReferenceEquals(_returnAnchor, anchor) || _boundItems is not { } cards) return;
            var index = LibraryWallState.FindReturnAnchor(cards, anchor, _returnIndex);
            if (index < 0)
            {
                // 预览离开详情后要等宿主重新发布，正式记录也可能已并入同季分段。
                if (!_state.RefreshPending && (!_scanning || !anchor.IsScanPreview)) _returnAnchor = null;
                return;
            }
            _returnAnchor = null;
            if (Shows.ItemsPanelRoot is ItemsWrapGrid panel &&
                panel.FirstVisibleIndex <= index && index <= panel.LastVisibleIndex) return;
            Shows.ScrollIntoView(cards[index], ScrollIntoViewAlignment.Leading);
        });
    }

    internal void Suspend()
    {
        _returnAnchor = null;
        _posterFrames.Clear();
        PauseList();
    }

    private void PauseList(bool keepScanFilter = false)
    {
        _active = false;
        _state.Invalidate(keepScanFilter);
        Progress.IsIndeterminate = false;
        foreach (var image in _realized.Keys.ToArray()) StopPoster(image);
        foreach (var image in _retainedSources.ToArray())
            if (image.Source is not null) image.Source = null;
        _retainedSources.Clear();
        if (!_shutdown) ApplyCards();
    }

    internal void Shutdown()
    {
        if (_shutdown) return;
        _shutdown = true;
        Suspend();
        _realized.Clear();
        _retainedSources.Clear();
        _cache?.Dispose();
        _cache = null;
    }

    // 与时间表共用按像素和数量双限的回看策略。离开页面即释放，不在卡片上长期存图。
    private readonly HashSet<string> _firstPosters = new(StringComparer.OrdinalIgnoreCase);
    private sealed record PosterFrame(LibraryShowSummary Owner, WriteableBitmap Bitmap);
    private readonly Schedule.SchedulePosterFrames<PosterFrame> _posterFrames =
        new(Schedule.SchedulePosterFrames<PosterFrame>.LibraryLimit);

    // 分组筛选或滚动可在同一轮布局中回收并重新分配容器，子元素未必会再次收到 Loaded。
    // 直接跟随 GridView 的分配周期，模板尚未创建时让下一阶段接手，不截断 x:Bind。
    private void Shows_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (_shutdown) return;
        var image = (args.ItemContainer.ContentTemplateRoot as FrameworkElement)?.FindName("PosterImage") as Image;
        if (args.InRecycleQueue)
        {
            // 回收时保留旧位图引用，下一次预览或正式绑定会一次性替换；退场容器不可见，
            // 避免先置空再赋新值让同一容器经历两次图像布局失效。
            if (image is not null) ReleasePoster(image, clearSource: false);
            return;
        }
        if (image is null || !ReferenceEquals(image.DataContext, args.Item))
        {
            // 回收重用时 DataContext 可以比项目分配晚一帧。先同步填充这一项已验证的像素，
            // 不把前一项的图片或请求带到下一帧。正式绑定后仍需后台复核文件版本。
            if (args.Phase == 0)
            {
                if (image is not null && args.Item is LibraryPosterCard next)
                {
                    StopPoster(image, clearSource: false);
                    PreviewBeforeLayout(image, next);
                }
                args.RegisterUpdateCallback(Shows_ContainerContentChanging);
            }
            return;
        }
        if (args.Phase == 0)
        {
            BindPoster(image);
            // 模板中文字与徽标使用 x:Phase="1"，推进到下一阶段再绑定，避免滚动回收时整卡同步测排。
            args.RegisterUpdateCallback(Shows_ContainerContentChanging);
            return;
        }
        // phase 0 模板或 DataContext 尚未就绪、phase 1 才匹配时补启动正式加载与版本复核。
        if (_active && image.DataContext is LibraryPosterCard && !ReferenceEquals(image.Tag, args.Item))
            BindPoster(image);
    }

    private void BindPoster(Image image)
    {
        if (_shutdown) return;
        _retainedSources.Remove(image);
        _realized.TryAdd(image, null);
        StartPoster(image);
    }

    private WriteableBitmap? RecentPoster(LibraryShowSummary owner)
    {
        var recent = owner.PosterPath is { Length: > 0 } key ? _posterFrames.Peek(key) : null;
        return recent is not null && LibraryWallState.SameArtwork(recent.Owner, owner) ? recent.Bitmap : null;
    }

    private void PreviewBeforeLayout(Image image, LibraryPosterCard card)
    {
        if (_shutdown) return;
        _retainedSources.Remove(image);
        if (!_active)
        {
            if (image.Source is not null) image.Source = null;
            SetPosterEmpty(image, false);
            return;
        }
        _realized.TryAdd(image, null);
        SetPosterEmpty(image, false);
        var recent = RecentPoster(card.ArtworkOwner);
        if (!ReferenceEquals(image.Source, recent)) image.Source = recent;
    }

    private void Poster_Loading(FrameworkElement sender, object args)
    {
        if (sender is Image { DataContext: LibraryPosterCard card } image && !_realized.ContainsKey(image))
            PreviewBeforeLayout(image, card);
    }

    private void Poster_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image image) BindPoster(image);
    }

    private void Poster_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is not Image image) return;
        if (args.NewValue is not LibraryPosterCard) ReleasePoster(image);
        else if (image.IsLoaded || _realized.ContainsKey(image)) BindPoster(image);
    }

    private void Poster_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image { IsLoaded: false } image) ReleasePoster(image);
    }

    private void ReleasePoster(Image image, bool clearSource = true)
    {
        StopPoster(image, clearSource);
        _realized.Remove(image);
        if (!clearSource && image.Source is not null) _retainedSources.Add(image);
        else _retainedSources.Remove(image);
    }

    private void StopPoster(Image image, bool clearSource = true)
    {
        image.Tag = null;
        if (clearSource) image.Source = null;
        if (!_realized.TryGetValue(image, out var request)) return;
        _realized[image] = null;
        request?.Cancel();
    }

    private static void SetPosterEmpty(Image image, bool empty)
    {
        // 等确认缺图后才显示文案，防止快速滚动时每张尚在解码的图片都闪过“暂无海报”。
        // 折叠而非仅改透明度，避免已加载海报的卡片仍承担占位文字与图标的测量布局。
        if (image.Parent is FrameworkElement parent && parent.FindName("PosterEmpty") is StackPanel hint)
        {
            var visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            if (hint.Visibility != visibility) hint.Visibility = visibility;
        }
    }

    private void StartPoster(Image image)
    {
        if (!_active || image.DataContext is not LibraryPosterCard card)
        {
            StopPoster(image);
            return;
        }
        var pending = _realized[image];
        if (ReferenceEquals(image.Tag, card) && (pending is not null || image.Source is not null)) return;
        pending?.Cancel();
        // 同一张图重绑时保留原像素。滚回已解码的卡片可以立即回显，但仍要重新检查路径和文件版本。
        var owner = card.ArtworkOwner;
        SetPosterEmpty(image, string.IsNullOrWhiteSpace(owner.PosterPath));
        if (image.Source is null || image.Tag is not LibraryPosterCard previous ||
            !LibraryWallState.SameArtwork(previous.ArtworkOwner, owner))
        {
            var cached = RecentPoster(owner);
            if (!ReferenceEquals(cached, image.Source)) image.Source = cached;
        }
        image.Tag = card;
        if (string.IsNullOrWhiteSpace(owner.PosterPath))
        {
            _realized[image] = null;
            return;
        }
        var request = new CancellationTokenSource();
        _realized[image] = request;
        // 滚动回收和重绑发生在同一个布局周期，先让输入和布局结束，再为仍然可见的容器查找图片。
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () => _ = LoadPosterAsync(image, card, request)))
        {
            StopPoster(image);
            request.Dispose();
        }
    }

    private async Task LoadPosterAsync(Image image, LibraryPosterCard card, CancellationTokenSource request)
    {
        var token = request.Token;
        void RejectPreview()
        {
            // 只移除这次回显过的位图，不能误删另一容器刚更新的版本。
            if (card.ArtworkOwner.PosterPath is { } key && _posterFrames.Peek(key) is { } recent &&
                ReferenceEquals(image.Source, recent.Bitmap)) _posterFrames.Forget(key, recent);
            image.Source = null;
            SetPosterEmpty(image, true);
        }

        try
        {
            if (token.IsCancellationRequested || !_active || !ReferenceEquals(image.DataContext, card)) return;
            // 远端修复与本地解码分开排队，缺图或离线时不能占着解码槽阻塞后面的磁盘命中。
            var cache = card.ArtworkOwner is { IsScanPreview: false, IsAnchorScan: true, PosterUrl: not null } &&
                SettingsStore.Current.Library.RecognizeAnime
                ? _cache ??= new LibraryPosterCache(AppPaths.LibraryPosterCacheDir) : null;
            var (path, version) = await Task.Run(async () =>
            {
                var found = await LibraryWallPosters.FindAsync(card.ArtworkOwner,
                    AppPaths.LibraryPosterCacheDir, cache, token, _repairs, _onlineSlots).ConfigureAwait(false);
                return (found, found is null ? 0 : File.GetLastWriteTimeUtc(found).Ticks);
            }, token);
            if (token.IsCancellationRequested || !ReferenceEquals(image.DataContext, card)) return;
            if (path is null)
            {
                RejectPreview();
                return;
            }
            await _slots.WaitAsync(token);
            try
            {
                var decoded = false;
                try
                {
                    var key = card.ArtworkOwner.PosterPath ?? path;
                    var frame = _posterFrames.Find(key, version, path);
                    var bitmap = frame?.Bitmap;
                    if (bitmap is null)
                    {
                        var width = LibraryWallPosters.TileDecodeWidth(
                            (Shows.ItemsPanelRoot as ItemsWrapGrid)?.ItemWidth ?? _targetWidth,
                            image.XamlRoot?.RasterizationScale ?? 1);
                        bitmap = await LibraryWallPosters.DecodeTileAsync(path, width, token);
                    }
                    // 预览转正后总图、头图等候选可能有变化。已重新核验且仍命中同一文件时，
                    // 连同位图更新所属记录，否则之后每次回看都会被旧预览的身份挡住。
                    if (bitmap is not null && !token.IsCancellationRequested &&
                        (frame is null || !LibraryWallState.SameArtwork(frame.Owner, card.ArtworkOwner) ||
                            frame.Owner.IsScanPreview && !card.ArtworkOwner.IsScanPreview))
                        _posterFrames.Remember(key, new(card.ArtworkOwner, bitmap),
                            bitmap.PixelWidth, bitmap.PixelHeight, version, path, _firstPosters);
                    decoded = bitmap is not null;
                    if (!token.IsCancellationRequested && ReferenceEquals(image.DataContext, card))
                    {
                        if (bitmap is null) RejectPreview();
                        else if (!ReferenceEquals(image.Source, bitmap)) image.Source = bitmap;
                    }
                }
                finally
                {
                    if (!token.IsCancellationRequested && cache is not null &&
                        string.Equals(Path.GetDirectoryName(path), AppPaths.LibraryPosterCacheDir, StringComparison.OrdinalIgnoreCase))
                        _repairs.Decoded(path, decoded);
                }
            }
            finally { _slots.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && ReferenceEquals(image.DataContext, card)) RejectPreview();
            AppLog.Warn($"番剧海报加载失败: {ex.GetType().Name}");
        }
        finally
        {
            if (_realized.TryGetValue(image, out var current) && current == request) _realized[image] = null;
            request.Dispose();
        }
    }
}
