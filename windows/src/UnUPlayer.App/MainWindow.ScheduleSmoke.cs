using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using UnUPlayer.App.Schedule;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    // 只在包验证的新数据根写入不同的样本海报，不写用户观看计划。
    private async Task ExerciseScheduleAsync()
    {
        if (!AppPaths.Options.SmokePackage) throw new InvalidOperationException("时间表样本仅供包验证使用。");
        var posterPaths = await Task.Run(() => CreateSmokePosters("时间表"));
        var today = ScheduleTime.CurrentWeekday(DateTimeOffset.Now);
        var next = today % 7 + 1;
        string[] titles =
        [
            "夜航日记", "海风与信笺", "星群观测站", "冬日列车", "雨后的旧书店", "第七片云",
            "藏在黄昏里的小小天文馆与追星人", "雾中的灯塔", "向北出发", "午后三点", "风筝与山谷", "静海来信",
            "回家的最后一站", "夏末合奏", "失物招领处", "湖畔来客", "逐月计划", "旅途的终点",
        ];
        // 条目数量明显超过一屏，验证远距离滚动时控件会回收、回看不重复解码。
        titles = [.. titles, .. Enumerable.Range(1, 360).Select(i => $"时间表样本 {i}")];
        _scheduleEntries = titles.Select((title, i) => new ScheduleEntry(
            i + 1, title, null, i == titles.Length - 1 ? next : today, null, null, null, null, titles.Length - i, null, null,
            (i % 5) switch
            {
                0 => ScheduleStatus.Watching,
                2 => ScheduleStatus.Want,
                _ => ScheduleStatus.None,
            })).ToList();
        _scheduleSelectedWeekday = today;
        _scheduleUserSelectedWeekday = true;
        _scheduleLoaded = true;
        _scheduleRefreshedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Navigate("schedule");
        SelectScheduleWeekday(next);
        if (SchedulePosterGrid.Items.Count != 1) throw new InvalidOperationException("时间表星期筛选失败。");
        SelectScheduleWeekday(today);
        var deadline = Environment.TickCount64 + 3500;
        while (!_scheduleDetailButtons.TryGetValue(1, out var first) || first.ActualWidth <= 0 || first.ActualHeight <= 0)
        {
            if (Environment.TickCount64 >= deadline) throw new TimeoutException("时间表海报未完成布局。");
            await Task.Delay(50);
        }
        var card = _scheduleDetailButtons[1];
        for (var index = 0; index < titles.Length; index++)
        {
            var path = posterPaths[index % posterPaths.Length];
            _schedulePosterPaths[index + 1] = path;
            if (_schedulePosterImages.TryGetValue(index + 1, out var image)) TrySetSchedulePoster(image, path);
        }
        if (SchedulePosterGrid.Items.Count != titles.Length - 1 || SchedulePosterGrid.ItemsPanelRoot is not ItemsWrapGrid panel ||
            Math.Abs((card.ActualWidth - 10) * 1.5 - (card.ActualHeight - 10)) > 3 ||
            SchedulePage.Visibility != Visibility.Visible || _scheduleWeekdayButtons.Count != 7)
            throw new InvalidOperationException("时间表海报数量、宽高比或日期栏异常。");
        var posterTop = card.TransformToVisual(RootGrid).TransformPoint(default).Y;
        var peak = 0;
        foreach (var index in new[] { 0, titles.Length - 2, 1, 0 })
        {
            SchedulePosterGrid.ScrollIntoView(SchedulePosterGrid.Items[index], ScrollIntoViewAlignment.Leading);
            var expected = posterPaths[index % posterPaths.Length];
            deadline = Environment.TickCount64 + 3500;
            while (!_schedulePosterImages.TryGetValue(index + 1, out var image) ||
                   image.Source is not WriteableBitmap { PixelWidth: > 0, PixelHeight: > 0 } ||
                   image.Tag as string != expected || image.DataContext is not ScheduleEntry entry || entry.SubjectId != index + 1)
            {
                if (Environment.TickCount64 >= deadline)
                    throw new TimeoutException($"时间表第 {index + 1} 张海报未正确绑定或解码，路径数 {_schedulePosterPaths.Count}，已绑定 {_schedulePosterImages.Count}，位图宽度 {(image?.Source as WriteableBitmap)?.PixelWidth}。");
                await Task.Delay(50);
            }
            peak = Math.Max(peak, _schedulePosterImages.Count);
        }
        if (peak >= titles.Length - 1 || _scheduleFrames.Count is 0 or > SchedulePosterFrames<WriteableBitmap>.Limit)
            throw new InvalidOperationException($"时间表未虚拟化或回看缓存异常，峰值 {peak}，位图数 {_scheduleFrames.Count}。");
        var source = SchedulePosterGrid.ItemsSource;
        var firstBitmap = _schedulePosterImages[1].Source;
        _scheduleEntries = _scheduleEntries.Select(entry => entry.SubjectId == 1
            ? entry with { Title = "夜航日记（补全）" } : entry).ToArray();
        RenderScheduleEntries(reuseCards: true);
        if (!ReferenceEquals(source, SchedulePosterGrid.ItemsSource) ||
            !ReferenceEquals(firstBitmap, _schedulePosterImages[1].Source) ||
            _scheduleTileBindings[1].Title.Text != "夜航日记（补全）")
            throw new InvalidOperationException("时间表补全元数据时重建了列表、图片或未更新卡片。");
        var original = _scheduleEntries;
        var local = new DateTimeOffset(DateTime.Today.AddHours(12).AddMinutes(35));
        if (await ApplyBroadcastTimesAsync(Task.FromException<Dictionary<long, DateTimeOffset>>(
                new TimeoutException("离线模拟")), default) || !ReferenceEquals(original, _scheduleEntries))
            throw new InvalidOperationException("放送时刻超时后没有保留原日历和待补状态。");
        if (!await ApplyBroadcastTimesAsync(Task.FromResult(new Dictionary<long, DateTimeOffset>
        {
            [1] = local.ToUniversalTime(),
            [titles.Length] = local.ToUniversalTime(),
        }), default)) throw new InvalidOperationException("放送时刻重试失败。");
        await Task.Delay(60);
        if (SchedulePosterGrid.Items.Count != titles.Length || _scheduleTileBindings[1].Time.Text != "12:35" ||
            _scheduleTileBindings[1].Time.Visibility != Visibility.Visible ||
            !ReferenceEquals(source, SchedulePosterGrid.ItemsSource) ||
            !ReferenceEquals(firstBitmap, _schedulePosterImages[1].Source))
            throw new InvalidOperationException("跨日补全放送时刻后未保留原卡片和海报。");
        _scheduleEntries = original;
        RenderScheduleEntries(reuseCards: true);
        if (SchedulePosterGrid.Items.Count != titles.Length - 1 || _scheduleTileBindings[1].Time.Visibility != Visibility.Collapsed ||
            !ReferenceEquals(source, SchedulePosterGrid.ItemsSource))
            throw new InvalidOperationException("跨日移除条目后未清除原放送时刻或重建了列表。");
        AppLog.Info("精确放送时刻跨日补入和移除验证完成，原列表与首张海报已复用");
        await ScrollSmoke.MeasureAsync(SchedulePosterGrid, "时间表");
        AppLog.Info($"时间表往返滚动，条目 {titles.Length - 1}，采样最大容器数 {peak}，缓存位图 {_scheduleFrames.Count} 张");
        AppLog.Info($"时间表切换日期与海报布局验证完成，容器单元 {card.ActualWidth:F0}×{card.ActualHeight:F0}（含间距），" +
            $"网格单元宽 {panel.ItemWidth:F0}，工具栏高 {ScheduleHeaderCard.ActualHeight:F0}，首张距窗口顶部 {posterTop:F0}");
    }

    private async Task ExerciseOfflinePosterResumeAsync()
    {
        if (!AppPaths.Options.SmokePackage) throw new InvalidOperationException("仅允许在包验证中使用缓存样本。");
        var cache = await Task.Run(() =>
        {
            var dir = Directory.CreateDirectory(AppPaths.LibraryPosterCacheDir);
            var path = Path.Combine(dir.FullName, "bangumi-1.png");
            // 已标记但没有图片 URL 的条目。使用独立数据根内的单像素 PNG。
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            file.Write(Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
            return path;
        });
        var library = SettingsStore.Current.Library;
        var recognize = library.RecognizeAnime;
        var subscriptionsLoaded = _aniRssSubscriptionsLoaded;
        try
        {
            // 周表已显示磁盘快照，索引还在读取。订阅使用空的内存列表，不访问服务。
            library.RecognizeAnime = true;
            _aniRssSubscriptionsLoaded = true;
            _scheduleLoading = true;
            SwitchScheduleView(AniRssScheduleView);
            HideToTray();
            ShowFromBackground();
            if (!_scheduleLoadWasCanceled || _scheduleLoading || _scheduleView != AniRssScheduleView)
                throw new InvalidOperationException("恢复订阅页时丢失了周表中断标记或提前重启周表。");
            SwitchScheduleView("week");
            if (_scheduleLoadWasCanceled || SchedulePosterGrid.Items.Count == 0)
                throw new InvalidOperationException("从订阅返回本周时未恢复被中断的周表。");
            AppLog.Info("订阅页托盘恢复后返回周表验证完成");

            library.RecognizeAnime = false;
            _scheduleView = "marked";
            _scheduleMarkedEntries = [_scheduleEntries[0]];
            RenderScheduleEntries();
            // 同一轮 UI 调度中隐藏，打断异步缓存读取后再恢复。
            HideToTray();
            if (_scheduleFrames.Count != 0 || _schedulePosterImages.Values.Any(image => image.Source is not null))
                throw new InvalidOperationException("托盘隐藏后仍持有时间表海报。");
            ShowFromBackground();
            await WaitForPosterAsync("托盘恢复后未补回离线标记的缓存海报。");
            AppLog.Info("关闭识别后托盘恢复补查本地海报完成");

            // 模拟清理后同一条目有了新的本地路径，不删除磁盘上的样本。
            _schedulePosterPaths[1] = cache + ".old";
            var items = SchedulePosterGrid.ItemsSource;
            InvalidateSchedulePosterCache();
            if (_schedulePosterImages[1].Source is not null || _schedulePosterPaths.ContainsKey(1))
                throw new InvalidOperationException("清理海报后仍在复用旧图或旧路径。");
            await WaitForPosterAsync("清理海报后未重新查询当前列表的本地海报。");
            if (!ReferenceEquals(items, SchedulePosterGrid.ItemsSource))
                throw new InvalidOperationException("清理海报时不应替换时间表列表。");
            AppLog.Info("时间表清理海报后原列表重新加载验证完成");
            await ExerciseScheduleDetailsAsync();
            await ExerciseInterruptedSearchAsync();

            async Task WaitForPosterAsync(string error)
            {
                var deadline = Environment.TickCount64 + 3500;
                while (!_schedulePosterImages.TryGetValue(1, out var image) || image.Tag as string != cache ||
                       image.Source is not WriteableBitmap { PixelWidth: 1, PixelHeight: 1 })
                {
                    if (Environment.TickCount64 >= deadline) throw new TimeoutException(error);
                    await Task.Delay(50);
                }
            }
        }
        finally
        {
            library.RecognizeAnime = recognize;
            _aniRssSubscriptionsLoaded = subscriptionsLoaded;
        }
    }

    private async Task ExerciseInterruptedSearchAsync()
    {
        if (!AppPaths.Options.SmokePackage) throw new InvalidOperationException("仅允许在包验证中模拟断网。");
        var preview = _scheduleEntries[0] with { Status = ScheduleStatus.None, PosterUrl = null };
        var saved = new ScheduleWatch(preview.SubjectId, preview.Title, preview.Weekday, null, null, 1, ScheduleStatus.Want, 1);
        var prior = (_scheduleView, _scheduleLoaded, _scheduleEntries, _scheduleWatches, _scheduleSearchResults,
            _scheduleSearchBusy, _scheduleSearchCanceled, _scheduleWeekNotice, SettingsStore.Current.Library.RecognizeAnime);
        try
        {
            // 真实隐藏/唤起入口，离线模式用内存观看记录与失败的日历请求替代外部输入。
            _scheduleLoaded = false;
            _scheduleEntries = [];
            _scheduleWatches = [];
            _scheduleView = "search";
            _scheduleSearchResults = [preview];
            _scheduleSearchBusy = true;
            SettingsStore.Current.Library.RecognizeAnime = true;
            RenderScheduleEntries();
            HideToTray();
            ShowFromBackground();
            if (!_scheduleSearchCanceled || _scheduleLoaded)
                throw new InvalidOperationException("未能模拟无快照的中断搜索。");
            SettingsStore.Current.Library.RecognizeAnime = false;
            OpenScheduleDetail(preview);
            var refreshedBeforeNetwork = false;
            await LoadScheduleDataAsync(false, () => [saved], (_, _) =>
            {
                refreshedBeforeNetwork = _scheduleSearchResults[0].Status == saved.Status &&
                    _scheduleDetailEntry?.Status == saved.Status;
                return Task.FromException<(string, IReadOnlyList<ScheduleEntry>)>(new IOException("包验证模拟日历断网"));
            });
            if (!refreshedBeforeNetwork || _scheduleLoaded || string.IsNullOrEmpty(_scheduleWeekNotice) ||
                _scheduleSearchResults[0].Status != saved.Status || _scheduleDetailEntry?.Status != saved.Status ||
                _scheduleDetailStatusButtons[ScheduleStatus.None].Visibility != Visibility.Visible)
                throw new InvalidOperationException("无快照且日历断网时，搜索与详情未独立应用本地标记。");
            AppLog.Info("无快照的中断搜索恢复验证完成，模拟断网前后本地标记一致");
        }
        finally
        {
            CloseScheduleDetail(restoreFocus: false);
            (_scheduleView, _scheduleLoaded, _scheduleEntries, _scheduleWatches, _scheduleSearchResults,
                _scheduleSearchBusy, _scheduleSearchCanceled, _scheduleWeekNotice, SettingsStore.Current.Library.RecognizeAnime) = prior;
        }
    }

    private static string[] CreateSmokePosters(string page)
    {
        var dir = AppPaths.EnsureTempDir();
        // 32 个不同路径超过解码缓存的张数上限，验证回收与重绑。每行恰好四字节对齐。
        const int width = 192, height = 288;
        var paths = Enumerable.Range(0, 32).Select(i => Path.Combine(dir, $"{page}海报 {i}.bmp")).ToArray();
        var pixels = new byte[width * height * 3];
        for (var i = 0; i < paths.Length; i++)
        {
            using var file = new BinaryWriter(new FileStream(paths[i], FileMode.CreateNew, FileAccess.Write));
            file.Write((ushort)0x4D42);
            foreach (var value in new[] { 54 + pixels.Length, 0, 54, 40, width, height, 0x180001, 0, pixels.Length, 0, 0, 0, 0 })
                file.Write(value);
            for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var offset = (y * width + x) * 3;
                pixels[offset] = (byte)(80 + y / 3 + i * 13 % 70);
                pixels[offset + 1] = (byte)(45 + x / 3 + i * 31 % 88);
                pixels[offset + 2] = (byte)(42 + i * 73 % 145);
            }
            file.Write(pixels);
        }
        return paths;
    }
}
