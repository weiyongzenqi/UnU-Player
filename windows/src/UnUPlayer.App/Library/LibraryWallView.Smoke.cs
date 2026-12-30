using UnUPlayer.App.Services;

namespace UnUPlayer.App.Library;

public sealed partial class LibraryWallView
{
    internal bool HasScanPreview => _state.Items.Any(card => card.Summary.IsScanPreview);

    /// <summary>在空库里让真实容器经历首次绑定、同一批次重发和撤销。</summary>
    internal async Task ExerciseScanPreviewsAsync(LibraryShowSummary preview)
    {
        if (!_active || _state.Count != 0 || !preview.IsScanPreview)
            throw new InvalidOperationException("扫描预览诊断需要已打开的空库和临时条目");
        SetScanState(true, "正在读取目录…", true);
        await ApplyCurrentScanAsync(true);
        if (CurrentScanButton.Visibility != Microsoft.UI.Xaml.Visibility.Visible || CurrentScanButton.IsChecked != true ||
            Empty.Visibility != Microsoft.UI.Xaml.Visibility.Visible || EmptyAction.Visibility != Microsoft.UI.Xaml.Visibility.Collapsed)
            throw new InvalidOperationException("等待首部番剧时，本轮筛选或空预览提示不可见");
        preview = preview with { ReleaseMonth = 202007 };
        await SetScanPreviewsAsync([preview]);
        var card = _state.Items.Single();
        await WaitForAsync(() => Shows.Items.Count == 1 && _realized.Keys.Any(image => ReferenceEquals(image.DataContext, card)));
        var displayed = _grouped;
        await SetScanPreviewsAsync([preview with { Genres = preview.Genres.ToArray() }]);
        if (!HasScanPreview || card.EpisodeLabel != "待入库" || !ReferenceEquals(_state.Items.Single(), card) ||
            displayed is null || !ReferenceEquals(displayed, _grouped) || Shows.Items.Count != 1)
            throw new InvalidOperationException("重发扫描进度后卡片未复用");
        await ExerciseScanPrependAsync(preview);
        SetScanState(false, "", false);
        await WaitForAsync(() => !_state.RefreshPending && !_state.CurrentScanOnly &&
            CurrentScanButton.Visibility == Microsoft.UI.Xaml.Visibility.Collapsed);
        // 已有卡片时，失败提示不能只依赖被隐藏的空库按钮。
        _state.Fail(_state.BeginLoad());
        UpdateStatus();
        if (RetryButton.Visibility != Microsoft.UI.Xaml.Visibility.Visible || !await RefreshAsync(null) ||
            RetryButton.Visibility != Microsoft.UI.Xaml.Visibility.Collapsed || !HasScanPreview)
            throw new InvalidOperationException("保留已显示卡片时，读库失败的重试入口或进度恢复失效");
        await SetScanPreviewsAsync([]);
        await WaitForAsync(() => Shows.Items.Count == 0 && !_realized.Keys.Any(image => ReferenceEquals(image.DataContext, card)));
        if (HasScanPreview || _state.Count != 0) throw new InvalidOperationException("撤销扫描后仍有临时条目");
        AppLog.Info("番剧扫描预览验证完成，重复进度复用卡片，撤销后已清空");
    }

    private async Task ExerciseScanPrependAsync(LibraryShowSummary first)
    {
        var scroll = WallScroller() ?? throw new InvalidOperationException("找不到海报墙滚动容器");
        LibraryShowSummary Sample(int month, int number) => first with
        {
            Id = $"scan:{month}-{number}", ShowPath = $"/{month}-{number}/",
            Title = $"样本 {number:D2}", ReleaseMonth = month,
        };
        async Task AssertTopAsync(LibraryShowSummary[] batch, string stage)
        {
            await SetScanPreviewsAsync(batch);
            await WaitForAsync(() => Shows.ContainerFromIndex(0) is Microsoft.UI.Xaml.Controls.GridViewItem
                { Content: LibraryPosterCard item, ActualHeight: > 0 } && item.Summary.Id == batch[0].Id);
            await Task.Delay(80);
            if (scroll.VerticalOffset > 0.5 ||
                Shows.ItemsPanelRoot is not Microsoft.UI.Xaml.Controls.ItemsWrapGrid { FirstVisibleIndex: 0 })
                throw new InvalidOperationException($"{stage}后海报墙首项被锚到视口外，偏移 {scroll.VerticalOffset:F1}");
        }
        var october = Sample(202010, 30);
        await AssertTopAsync([october, first], "插入新月份");
        var row = Enumerable.Range(0, 30).Select(i => Sample(202010, i)).ToArray();
        await AssertTopAsync([.. row, october, first], "同月前插");
        var older = Enumerable.Range(1, 12).Select(i => Sample(201900 + i, i)).ToArray();
        await SetScanPreviewsAsync([.. row, october, first, .. older]);
        await WaitForAsync(() => scroll.ScrollableHeight > 100);
        scroll.ChangeView(null, Math.Min(scroll.ScrollableHeight, 500), null, true);
        await WaitForAsync(() => scroll.VerticalOffset > 80);
        await SetScanPreviewsAsync([Sample(202011, 1), .. row, october, first, .. older]);
        await Task.Delay(100);
        if (scroll.VerticalOffset <= 0.5) throw new InvalidOperationException("用户下滚后插入月份不应强制回顶");
        scroll.ChangeView(null, 0, null, true);
        await SetScanPreviewsAsync([first]);
        await WaitForAsync(() => Shows.Items.Count == 1 && scroll.VerticalOffset <= 0.5);
        AppLog.Info("海报墙扫描置顶验证完成，新月与同月前插可见，离开顶部后未拉回");
    }

    /// <summary>离线样本使用独立数据目录中的合成海报，经过与真实本地库相同的文件解析和解码。</summary>
    internal async Task ExerciseAsync(string[] posters)
    {
        var folder = Path.GetDirectoryName(posters[0]);
        var snapshot = Enumerable.Range(0, 2000).Select(i => new LibraryShowSummary(
            i.ToString(), "sample", "local", $"本地番剧 {i:D4}", null, 2026, null, posters[i % posters.Length],
            ["动画"], 1, 12, 0, null, 0, false)
            { ShowPath = folder, LocalRoot = folder, IsFavorite = i % 7 == 2,
                SingleSeason = i % 4, ReleaseMonth = i < 4 ? 202607 : i < 18 ? 202604 : 202501 - i / 200 * 100 }).ToArray();
        if (!await _state.CompleteAsync(_state.BeginLoad(), snapshot, null))
            throw new InvalidOperationException("诊断数据集未能加载");
        ApplyItems();
        await WaitForAsync(() => _months is { Count: > 1 } && Shows.Items.Count == snapshot.Length &&
            Toolbar.ActualHeight > 0 && _realized.Count > 0);
        if (_months![0].Label != "2026-7月" || _months[0].Count != 4 || _months[0][2].SeasonBadge != "第2季" ||
            _months[1].Label != "2026-4月")
            throw new InvalidOperationException("月份分组顺序或数量不正确");
        // 其他页面切回时上次布局可能仍带有进度栏。等待本批数据绑定后再测实际行高。
        await WaitForAsync(() => Feedback.Visibility == Microsoft.UI.Xaml.Visibility.Collapsed &&
            (Toolbar.ActualWidth < 480 || Toolbar.ActualHeight <= 58));
        AppLog.Info($"海报墙首组 {_months[0].Label}，工具栏 {Toolbar.ActualWidth:F0} × {Toolbar.ActualHeight:F0}");
        bool HasRecentFrame(Microsoft.UI.Xaml.Controls.Image image) =>
            image.DataContext is LibraryPosterCard card && card.ArtworkOwner.PosterPath is { } key &&
            _posterFrames.Peek(key) is { } frame && ReferenceEquals(frame.Bitmap, image.Source) &&
            LibraryWallState.SameArtwork(frame.Owner, card.ArtworkOwner);
        await WaitForAsync(() => _realized.Keys.Any(HasRecentFrame));
        var tile = _realized.Keys.First(HasRecentFrame);
        var original = tile.Source;
        var request = _realized[tile];
        StartPoster(tile);
        if (!ReferenceEquals(tile.Source, original) || !ReferenceEquals(_realized[tile], request))
            throw new InvalidOperationException("相同容器重复绑定时重置了海报或加载任务");
        StopPoster(tile);
        PreviewBeforeLayout(tile, (LibraryPosterCard)tile.DataContext);
        if (!ReferenceEquals(tile.Source, original) || _realized[tile] is not null)
            throw new InvalidOperationException("回看已缓存海报时未能在首次布局前回显，或提前启动了读取");
        StartPoster(tile);
        if (!ReferenceEquals(tile.Source, original))
            throw new InvalidOperationException("回看刚刚解码的海报时未同步复用图片");
        await ScrollSmoke.MeasureAsync(Shows, "海报墙");
        await ChangeShelfAsync(LibraryShelf.Favorites);
        if (_state.Items.Count != snapshot.Count(row => row.IsFavorite) || _state.Items.Any(card => !card.Summary.IsFavorite))
            throw new InvalidOperationException("收藏筛选与样本不一致");
        await ChangeShelfAsync(LibraryShelf.All);
        await WaitForAsync(() => Shows.Items.Count == snapshot.Length && _realized.Keys.Any(image => image.Source is not null));
        if (AppPaths.Options.SmokeLibrary && AppPaths.Options.SmokeMs > 6000)
            await Task.Delay(Math.Min(AppPaths.Options.SmokeMs, 45000));
        var peak = 0;
        foreach (var index in new[] { 0, 499, 999, 1499, 1999, 0 })
        {
            var item = _state.Items[index];
            // 等待上一次分组布局真正绑定和解码完毕，再进行下一次跨组跳转。
            if (Shows.Items.IndexOf(item) != index)
                throw new InvalidOperationException($"海报墙分组与筛选索引不一致，预期 {index}，实际 {Shows.Items.IndexOf(item)}");
            Shows.ScrollIntoView(item, Microsoft.UI.Xaml.Controls.ScrollIntoViewAlignment.Leading);
            await WaitForAsync(() => _realized.Keys.Any(image =>
                ReferenceEquals(image.DataContext, item) && image.Source is not null),
                () => DescribeMissingPoster(index, item));
            peak = Math.Max(peak, _realized.Count);
            if (index == 999)
            {
                // 模拟从中段进入详情，再切一季。重复隐藏不能覆盖原锚点。
                await WaitForAsync(() => Shows.ItemsPanelRoot is Microsoft.UI.Xaml.Controls.ItemsWrapGrid panel &&
                    panel.FirstVisibleIndex <= index && index <= panel.LastVisibleIndex);
                HideList();
                HideList();
                if (_returnAnchor is null || _posterFrames.Count == 0 ||
                    _realized.Any(pair => pair.Key.Source is not null || pair.Value is not null))
                    throw new InvalidOperationException("详情暂离时锚点、回看缓存或容器释放异常");
                var first = _returnIndex;
                ShowList();
                await WaitForAsync(() => _returnAnchor is null &&
                    Shows.ItemsPanelRoot is Microsoft.UI.Xaml.Controls.ItemsWrapGrid panel &&
                    panel.FirstVisibleIndex <= first && first <= panel.LastVisibleIndex &&
                    _realized.Keys.Any(image => ReferenceEquals(image.DataContext, _state.Items[first]) && image.Source is not null),
                    () => DescribeMissingPoster(first, _state.Items[first]));
            }
        }
        if (peak >= snapshot.Length) throw new InvalidOperationException("列表未虚拟化");
        Search.Text = "番剧 1199";
        await WaitForAsync(() => _state.Items.Count == 1 && ReferenceEquals(_state.Items[0].Summary, snapshot[1199]));
        Search.Text = "";
        await WaitForAsync(() => _state.Items.Count == snapshot.Length && _realized.Count > 0);
        Sort.SelectedIndex = (int)LibraryWallSort.Title;
        await WaitForAsync(() => _grouped is null && Shows.Items.Count == snapshot.Length);
        Sort.SelectedIndex = (int)LibraryWallSort.ReleaseMonth;
        await WaitForAsync(() => _grouped is not null && Shows.Items.Count == snapshot.Length);
        Suspend();
        if (_posterFrames.Count != 0 || _returnAnchor is not null ||
            _realized.Any(pair => pair.Key.Source is not null || pair.Value is not null))
            throw new InvalidOperationException("离页后仍持有封面或请求");
        AppLog.Info($"番剧库虚拟化验证完成 条目={snapshot.Length} 采样最大容器数={peak} 离页持有图片与请求=0");
    }

    private string DescribeMissingPoster(int index, LibraryPosterCard expected)
    {
        var range = Shows.ItemsPanelRoot is Microsoft.UI.Xaml.Controls.ItemsWrapGrid grid
            ? $"{grid.FirstVisibleIndex}–{grid.LastVisibleIndex}" : "未知";
        var message = $"海报墙第 {index} 项未绑定有效图片，已实现 {_realized.Count}，可见范围 {range}";
        if (Shows.ContainerFromIndex(index) is not Microsoft.UI.Xaml.Controls.GridViewItem container)
            return message + "，容器尚未实现";
        if ((container.ContentTemplateRoot as Microsoft.UI.Xaml.FrameworkElement)?.FindName("PosterImage")
            is not Microsoft.UI.Xaml.Controls.Image image) return message + "，模板尚未建立";
        return $"{message}，已加载={image.IsLoaded}，内容匹配={ReferenceEquals(container.Content, expected)}，" +
            $"上下文匹配={ReferenceEquals(image.DataContext, expected)}，已登记={_realized.ContainsKey(image)}，" +
            $"请求中={_realized.GetValueOrDefault(image) is not null}，已显示={image.Source is not null}";
    }

    private static async Task WaitForAsync(Func<bool> ready, Func<string>? describe = null)
    {
        var deadline = Environment.TickCount64 + 3500;
        while (!ready())
        {
            if (Environment.TickCount64 >= deadline) throw new TimeoutException(describe?.Invoke() ?? "等待海报墙布局或筛选超时");
            await Task.Delay(50);
        }
    }
}
