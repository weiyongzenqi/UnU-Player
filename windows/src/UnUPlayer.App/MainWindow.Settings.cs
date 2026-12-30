using System.Globalization;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using UnUPlayer.App.Data;
using UnUPlayer.App.Danmaku;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using UnUPlayer.App.MediaServer;
using UnUPlayer.App.Player;
using UnUPlayer.App.Schedule;
using UnUPlayer.App.Services;
using UnUPlayer.App.Smb;
using UnUPlayer.App.WebDav;
using Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private DispatcherQueueTimer? _subtitleStyleSaveTimer;
    private int _subtitleFontsLoadGeneration;
    private bool _subtitleFontOperationBusy;
    private int _cacheSummaryGeneration;
    private bool _cacheOperationBusy;
    private int _audioDevicesLoadGeneration;
    private bool _audioDeviceProbeBusy;
    private bool _audioDeviceResetPending;
    private IReadOnlyList<AudioDeviceOption> _audioDevices = Array.Empty<AudioDeviceOption>();
    private bool _audioDeviceProbeSucceeded;

    private enum SettingsCategory
    {
        General, Appearance, Playback, Subtitles, Danmaku, Library, AniRss, Gateway, Network, Storage, About,
    }

    private readonly List<(SettingsCategory Category, string Title, Border[] Cards)> _settingsCategories = [];
    private bool _selectingSettingsCategory;
    private bool _davSearchSettingsInitialized;
    private int _defaultPlayerStatusGeneration;
    private SettingsCategory _currentSettingsCategory = SettingsCategory.General;

    private void InitializeSettingsCategories()
    {
        void Add(SettingsCategory category, string title, string glyph, params Border[] cards)
        {
            _settingsCategories.Add((category, title, cards));
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.Children.Add(new FontIcon { Glyph = glyph, FontSize = 16, VerticalAlignment = VerticalAlignment.Center });
            var label = new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(label, 1);
            row.Children.Add(label);
            var item = new ListViewItem { Content = row, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(item, title);
            SettingsCategoryList.Items.Add(item);
            SettingsCategoryCombo.Items.Add(title);
        }

        Add(SettingsCategory.General, "常规", "\uE713", BehaviorCard, IntegrationCard);
        Add(SettingsCategory.Appearance, "外观", "\uE790", ThemeCard);
        Add(SettingsCategory.Playback, "播放", "\uE768", PlaybackCard);
        Add(SettingsCategory.Subtitles, "字幕与音轨", "\uE7F0", SubtitleCard);
        Add(SettingsCategory.Danmaku, "弹幕", "\uE8BD", DanmakuCard);
        Add(SettingsCategory.Library, "番剧与时间表", "\uE787", LibraryCard, ScheduleSettingsCard);
        Add(SettingsCategory.AniRss, "Ani-RSS 订阅", "\uE728", AniRssCard);
        Add(SettingsCategory.Gateway, "网关", "\uE774", GatewayCard);
        Add(SettingsCategory.Network, "网络与安全", "\uEA18", NetworkCard);
        Add(SettingsCategory.Storage, "缓存与维护", "\uEDA2", CacheCard, LoggingCard);
        Add(SettingsCategory.About, "关于", "\uE946", DiagnosticCard);
        SelectSettingsCategory(SettingsCategory.General);
    }

    // 仅索引静态分类名和别名，不能从设置控件收集用户地址、密钥或其他表单内容。
    private static string SettingsKeywords(SettingsCategory category) => category switch
    {
        SettingsCategory.General => "启动页 启动与窗口 启动时打开 关闭窗口后驻留后台 注册为视频播放器 取消注册 最小化到托盘 系统默认播放器 默认应用 注册",
        SettingsCategory.Appearance => "主题预设 明暗模式 深色 浅色 背景材质 云母 Mica 亚克力 Acrylic 密度 界面密度 卡片风格 主色 辅助色 玻璃强度 圆角 导航布局 侧边栏 顶部标签 标题字体 动效 播放器控制层 背景底色 自定义底色 恢复默认主题 导入主题 导出主题",
        SettingsCategory.Playback => "播放行为 播放结束行为 解码与音频 自动硬解 D3D11VA copy-back 续播 截图 自动下一集 播完暂停 解码模式 硬解 硬件解码 软解 软件解码 D3D11VA 零拷贝 音频后端 WASAPI 音频输出设备 内存缓存 缓存时长 本地视频精简预读",
        SettingsCategory.Subtitles => "无内嵌字幕时自动加载同目录字幕 外挂字幕 匹配同名字幕 同目录字幕语言偏好 默认字幕轨匹配正则 默认音轨匹配正则 自动选轨 字幕样式 字幕字体与导入 字体名称 选择系统字体 导入字体 清除已导入字体 字号缩放 描边粗细 选择字幕颜色 字幕粗体 ASS 样式覆盖",
        SettingsCategory.Danmaku => "弹幕与匹配 播放时显示弹幕 匹配失败时打开手动搜索 显示匹配方式提示 显示样式 自动匹配顺序与规则 图集 Atlas 不透明度 字号 滚动速度 显示区域 同屏上限 描边粗细 时间偏移 文件哈希匹配 TMDB ID 允许为 WebDAV 和 SMB 视频计算哈希 允许为 Jellyfin 和 Emby 直放视频计算哈希 tmdbId 匹配正则 弹弹play 连接与凭证 使用内置代理模式 直连凭证 AppId AppSecret 保存凭证 测试连接",
        SettingsCategory.Library => "添加刮削库 管理刮削库 导出媒体库 导入媒体库 媒体库迁移 数据迁移 迁移口令 屏蔽管理 屏蔽 恢复 海报墙 NFO 锚点 WebDAV SMB 远程扫描速度与范围 并发上限 最大递归深度 请求间隔 限速 超时 用 Bangumi 识别本地番剧 番剧识别与集照 在线番剧识别与时间表 在线刮削触发模式 详情页 扫描后全面补 扫描后基础补 批量刮削并发 唯一结果自动应用 Bangumi 数据源 官方 自定义 镜像 v0 Next API 图片 第三方 风险确认 测试 Bangumi 数据源 TMDB 番剧详情海报 季海报 剧集列表显示本地集照 打开详情自动生成缺失集照 集照抽帧位置 隐藏剧场版电影 历史季度",
        SettingsCategory.AniRss => "AniRSS Ani-RSS 订阅服务 服务地址 API Key 密钥 HTTP 明文连接 验证并保存 断开连接",
        SettingsCategory.Gateway => "网关连接 自定义网关地址 优选 IP 允许 IPv6 优选地址 独立 API Key 清除独立密钥 保存网关设置 Bangumi TMDB 弹弹play",
        SettingsCategory.Network => "网络安全 WebDAV 浏览 自动进入季目录 季文件夹 匹配模式 通配符 Season WebDAV 文件搜索 搜索按钮 搜索范围 搜索目标 文件夹 视频文件 搜索超时 请求间隔 最大结果数 恢复搜索默认值 HTTPS 证书验证 允许 TLS 降级 跳过证书验证",
        SettingsCategory.Storage => "缓存管理 番剧海报缓存上限 头图 缓存占用 刷新占用 清理所选 清理缓存 清理全部 日志与数据库维护 应用日志 日志级别 mpv 内核日志级别 详细 仅错误 警告 信息 调试 追踪 日志目录 打开日志目录 扫描完成后自动截断 WAL 优化数据库 WAL 截断 清空刮削索引 海报缓存 重新扫描 维护",
        SettingsCategory.About => "版本 许可 GitHub 源代码 运行信息 数据目录 渲染 诊断",
        _ => "",
    };

    private string[] FindSettings(string text)
    {
        var query = text.Trim();
        if (query.Length == 0) return [];
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        return _settingsCategories
            .Where(group => group.Title.Contains(query, comparison) ||
                SettingsKeywords(group.Category).Contains(query, comparison))
            .OrderByDescending(group => group.Title.Contains(query, comparison))
            .ThenByDescending(group => group.Category == SettingsCategory.Network ||
                query == "匹配" && group.Category == SettingsCategory.Danmaku)
            .Select(group => group.Title).ToArray();
    }

    private void SettingsSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        var matches = FindSettings(sender.Text);
        sender.ItemsSource = matches.Length == 0 && !string.IsNullOrWhiteSpace(sender.Text)
            ? new[] { "未找到匹配项" } : matches;
    }

    private void SettingsSearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var title = args.ChosenSuggestion as string ?? FindSettings(args.QueryText).FirstOrDefault();
        if (OpenSettingsResult(title)) sender.Text = string.Empty;
    }

    private bool OpenSettingsResult(string? title)
    {
        var index = _settingsCategories.FindIndex(group => group.Title == title);
        if (index < 0) return false;
        SelectSettingsCategory(_settingsCategories[index].Category);
        return true;
    }

    private void ExerciseSettingsSearch()
    {
        var previous = SettingsCategoryList.SelectedIndex;
        foreach (var group in _settingsCategories)
            Check(group.Title, group.Category);
        Check("  硬解 ", SettingsCategory.Playback);
        Check("Bangumi 数据源", SettingsCategory.Library);
        Check("webdav", SettingsCategory.Network);
        Check("搜索范围", SettingsCategory.Network);
        Check("最大结果数", SettingsCategory.Network);
        Check("图集", SettingsCategory.Danmaku);
        Check("匹配", SettingsCategory.Danmaku);
        Check("海报", SettingsCategory.Library);
        Check("海报缓存", SettingsCategory.Storage);
        Check("日志", SettingsCategory.Storage);
        Check("WAL", SettingsCategory.Storage);
        Check("刮削索引", SettingsCategory.Storage);
        Check("系统字体", SettingsCategory.Subtitles);
        Check("字幕颜色", SettingsCategory.Subtitles);
        Check("AppId", SettingsCategory.Danmaku);
        Check("appsecret", SettingsCategory.Danmaku);
        var keys = FindSettings("  API key ");
        if (!keys.Contains("Ani-RSS 订阅") || !keys.Contains("网关"))
            throw new InvalidOperationException("API Key 必须能定位到订阅和网关两类设置。");
        if (FindSettings(" ").Length != 0 || OpenSettingsResult(FindSettings("不存在的选项").FirstOrDefault()))
            throw new InvalidOperationException("空查询或未知设置不应改变分类。");
        SelectSettingsCategory(_settingsCategories[previous].Category);

        void Check(string query, SettingsCategory expected)
        {
            if (!OpenSettingsResult(FindSettings(query).FirstOrDefault()) ||
                SettingsCategoryList.SelectedIndex != SettingsCategoryCombo.SelectedIndex ||
                _settingsCategories[SettingsCategoryList.SelectedIndex].Category != expected)
                throw new InvalidOperationException($"设置搜索未定位到预期分类：{query}");
        }
    }

    private void SettingsCategory_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_selectingSettingsCategory || sender is not Selector selector) return;
        var index = selector.SelectedIndex;
        if (index >= 0 && index < _settingsCategories.Count)
            SelectSettingsCategory(_settingsCategories[index].Category);
    }

    private void SelectSettingsCategory(SettingsCategory category)
    {
        var index = _settingsCategories.FindIndex(group => group.Category == category);
        if (index < 0) return;
        _currentSettingsCategory = category;

        // 两种窗口宽度共用同一份表单，切换时保留正在编辑的值和验证提示。
        _selectingSettingsCategory = true;
        try
        {
            SettingsCategoryList.SelectedIndex = SettingsCategoryCombo.SelectedIndex = index;
            foreach (var group in _settingsCategories)
            {
                foreach (var card in group.Cards)
                    card.Visibility = group.Category == category ? Visibility.Visible : Visibility.Collapsed;
            }
            SettingsScrollViewer.ChangeView(null, 0, null, true);
        }
        finally
        {
            _selectingSettingsCategory = false;
        }
        if (category == SettingsCategory.General && _currentPage == "settings")
            RefreshDefaultPlayerStatus();
    }

    private void SettingsPage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width < 760;
        SettingsSearchBox.Width = compact ? Math.Clamp(e.NewSize.Width * 0.45, 105, 230) : SettingsCategoryList.Width;
        Grid.SetRow(SettingsScrollViewer, compact ? 1 : 0);
        Grid.SetRowSpan(SettingsScrollViewer, compact ? 1 : 2);
        Grid.SetColumn(SettingsScrollViewer, compact ? 0 : 1);
        Grid.SetColumnSpan(SettingsScrollViewer, compact ? 2 : 1);
        SettingsCategoryList.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        SettingsCategoryCombo.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SettingsActions_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var panel = (StackPanel)sender;
        panel.Orientation = e.NewSize.Width < 530 ? Orientation.Vertical : Orientation.Horizontal;
    }

    private void SettingsGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var grid = (Grid)sender;
        var columns = SettingsLayoutPolicy.Columns(grid.Tag as string, e.NewSize.Width);
        if (grid.ColumnDefinitions.Count == columns) return;

        // 按设置内容区的实际宽度排版，兼容主导航在顶部或左侧的情况。
        grid.ColumnDefinitions.Clear();
        grid.RowDefinitions.Clear();
        for (var i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (var i = 0; i < grid.Children.Count; i++)
        {
            if (i % columns == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            if (grid.Children[i] is not FrameworkElement child) continue;
            Grid.SetRow(child, i / columns);
            Grid.SetColumn(child, i % columns);
            if (i == grid.Children.Count - 1 && grid.Tag is "danmaku")
                Grid.SetColumnSpan(child, columns);
        }
    }

    private void StartupPageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi || StartupPageCombo.SelectedItem is not ComboBoxItem { Tag: string page }) return;
        SettingsStore.Current.General.StartupPage = page;
        SettingsStore.RequestSave();
    }

    private void RemoteScanBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_syncingUi || !_libraryThumbSettingsReady) return;
        var library = SettingsStore.Current.Library;
        if (double.IsFinite(args.NewValue))
        {
            var value = (int)Math.Round(Math.Clamp(args.NewValue, sender.Minimum, sender.Maximum), MidpointRounding.AwayFromZero);
            if (sender == ScanConcurrencyBox) library.ScanConcurrency = value;
            else if (sender == ScanIntervalBox) library.ScanRequestIntervalMs = value;
            else if (sender == ScanDepthBox) library.ScanDepth = value;
            else if (sender == ScanTimeoutBox) library.ScanTimeoutSeconds = value;
            else return;
            SettingsStore.RequestSave();
        }
        SyncRemoteScanBoxes(library);
    }

    private void ResetRemoteScan_Click(object sender, RoutedEventArgs e) => ResetRemoteScan();

    private void ResetRemoteScan()
    {
        var library = SettingsStore.Current.Library;
        var defaults = new LibrarySettings();
        library.ScanConcurrency = defaults.ScanConcurrency;
        library.ScanRequestIntervalMs = defaults.ScanRequestIntervalMs;
        library.ScanDepth = defaults.ScanDepth;
        library.ScanTimeoutSeconds = defaults.ScanTimeoutSeconds;
        SyncRemoteScanBoxes(library);
        SettingsStore.RequestSave();
    }

    private void SyncRemoteScanBoxes(LibrarySettings library)
    {
        SyncNumberBoxValue(ScanConcurrencyBox, library.ScanConcurrency);
        SyncNumberBoxValue(ScanIntervalBox, library.ScanRequestIntervalMs);
        SyncNumberBoxValue(ScanDepthBox, library.ScanDepth);
        SyncNumberBoxValue(ScanTimeoutBox, library.ScanTimeoutSeconds);
    }

    private void BadgeShowSeason1Toggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        SettingsStore.Current.Library.BadgeShowSeason1 = BadgeShowSeason1Toggle.IsOn;
        SettingsStore.RequestSave();
    }

    private void PreferSeasonPosterToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        SettingsStore.Current.Library.PreferSeasonPoster = PreferSeasonPosterToggle.IsOn;
        SettingsStore.RequestSave();
    }

    private void CloseToTrayToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        SettingsStore.Current.General.CloseToTray = CloseToTrayToggle.IsOn;
        SettingsStore.RequestSave();
        UpdateTrayStatus();
    }

    private void DavSeasonToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        DavSeasonPattern.IsEnabled = DavSeasonToggle.IsOn;
        SettingsStore.Current.Network.WebDavAutoEnterSeasonFolder = DavSeasonToggle.IsOn;
        SettingsStore.RequestSave();
    }

    private void DavSeasonPattern_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingUi) return;
        SettingsStore.Current.Network.WebDavSeasonFolderPattern = DavSeasonPattern.Text;
        SettingsStore.RequestSave();
    }

    private void DavSearchEnableToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        SettingsStore.Current.Network.WebDavEnableSearch = DavSearchEnableToggle.IsOn;
        SettingsStore.RequestSave();
        UpdateDavSearchSettingsControls();
        RefreshDavSearchAvailability();
    }

    private void DavSearchScopeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi || !_davSearchSettingsInitialized) return;
        if (DavSearchScopeCombo.SelectedItem is not ComboBoxItem { Tag: string scope } ||
            scope is not ("current_directory" or "current_with_depth" or "global")) return;
        SettingsStore.Current.Network.WebDavSearchScope = scope;
        SettingsStore.RequestSave();
        UpdateDavSearchSettingsControls();
    }

    private void DavSearchTimeoutCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi || !_davSearchSettingsInitialized) return;
        if (DavSearchTimeoutCombo.SelectedItem is not ComboBoxItem { Tag: string raw } ||
            !int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ||
            seconds is not (0 or 10 or 30 or 60)) return;
        SettingsStore.Current.Network.WebDavSearchTimeoutSeconds = seconds;
        SettingsStore.RequestSave();
    }

    private void DavSearchNumberBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_syncingUi || !_davSearchSettingsInitialized) return;
        var network = SettingsStore.Current.Network;
        if (double.IsFinite(args.NewValue))
        {
            var value = (int)Math.Round(
                Math.Clamp(args.NewValue, sender.Minimum, sender.Maximum), MidpointRounding.AwayFromZero);
            if (sender == DavSearchDepthBox) network.WebDavSearchDepthLimit = value;
            else if (sender == DavSearchIntervalBox) network.WebDavSearchRequestIntervalMs = value;
            else if (sender == DavSearchMaxResultsBox) network.WebDavSearchMaxResults = value;
            else return;
            SettingsStore.RequestSave();
        }
        SyncDavSearchBoxes(network);
    }

    private void DavSearchTargetCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingUi || !_davSearchSettingsInitialized) return;
        if (DavSearchFoldersCheck.IsChecked != true && DavSearchVideosCheck.IsChecked != true)
        {
            if (ReferenceEquals(sender, DavSearchFoldersCheck)) DavSearchFoldersCheck.IsChecked = true;
            else if (ReferenceEquals(sender, DavSearchVideosCheck)) DavSearchVideosCheck.IsChecked = true;
            else
            {
                DavSearchFoldersCheck.IsChecked = true;
                DavSearchVideosCheck.IsChecked = true;
            }
        }
        var network = SettingsStore.Current.Network;
        network.WebDavSearchIncludeFolders = DavSearchFoldersCheck.IsChecked == true;
        network.WebDavSearchIncludeVideos = DavSearchVideosCheck.IsChecked == true;
        SettingsStore.RequestSave();
    }

    private void ResetDavSearch_Click(object sender, RoutedEventArgs e) => ResetDavSearch();

    private void ResetDavSearch()
    {
        var network = SettingsStore.Current.Network;
        network.WebDavEnableSearch = true;
        network.WebDavSearchScope = NetworkSettings.DefaultWebDavSearchScope;
        network.WebDavSearchDepthLimit = NetworkSettings.DefaultWebDavSearchDepthLimit;
        network.WebDavSearchIncludeFolders = true;
        network.WebDavSearchIncludeVideos = true;
        network.WebDavSearchTimeoutSeconds = NetworkSettings.DefaultWebDavSearchTimeoutSeconds;
        network.WebDavSearchRequestIntervalMs = NetworkSettings.DefaultWebDavSearchRequestIntervalMs;
        network.WebDavSearchMaxResults = NetworkSettings.DefaultWebDavSearchMaxResults;
        SyncDavSearchSettingsFromStore();
        SettingsStore.RequestSave();
        RefreshDavSearchAvailability();
    }

    private void SyncDavSearchSettingsFromStore()
    {
        if (_disposed) return;
        var network = SettingsStore.Current.Network;
        var previousSyncing = _syncingUi;
        _syncingUi = true;
        try
        {
            DavSearchEnableToggle.IsOn = network.WebDavEnableSearch;
            SelectComboByTag(DavSearchScopeCombo, network.WebDavSearchScope);
            SelectComboByTag(
                DavSearchTimeoutCombo,
                network.WebDavSearchTimeoutSeconds.ToString(CultureInfo.InvariantCulture));
            SyncDavSearchBoxes(network);
            DavSearchFoldersCheck.IsChecked = network.WebDavSearchIncludeFolders;
            DavSearchVideosCheck.IsChecked = network.WebDavSearchIncludeVideos;
        }
        finally
        {
            _syncingUi = previousSyncing;
        }
        _davSearchSettingsInitialized = true;
        UpdateDavSearchSettingsControls();
    }

    private void SyncDavSearchBoxes(NetworkSettings network)
    {
        SyncNumberBoxValue(DavSearchDepthBox, network.WebDavSearchDepthLimit);
        SyncNumberBoxValue(DavSearchIntervalBox, network.WebDavSearchRequestIntervalMs);
        SyncNumberBoxValue(DavSearchMaxResultsBox, network.WebDavSearchMaxResults);
    }

    private void UpdateDavSearchSettingsControls()
    {
        var enabled = DavSearchEnableToggle.IsOn;
        DavSearchSettingsPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        var currentDirectory = (DavSearchScopeCombo.SelectedItem as ComboBoxItem)?.Tag as string == "current_directory";
        DavSearchDepthBox.IsEnabled = enabled && !currentDirectory;
    }

    private void AllowTlsInsecureToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        SettingsStore.Current.Network.AllowTlsInsecure = AllowTlsInsecureToggle.IsOn;
        SettingsStore.RequestSave();
        WebDavHttpTransport.ResetShared();
        MediaServerHttpTransport.ResetShared();
        AppLog.Info(AllowTlsInsecureToggle.IsOn
            ? "已允许 TLS 降级（仅影响后续网络请求）"
            : "已恢复 TLS 证书校验");
    }

    private void AutoLoadSiblingToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        SettingsStore.Current.Subtitle.AutoLoadSibling = AutoLoadSiblingToggle.IsOn;
        SettingsStore.RequestSave();
    }

    private void SubtitleLanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi) return;
        SettingsStore.Current.Subtitle.LanguagePreference = SelectedTag(SubtitleLanguageCombo, "sc");
        SettingsStore.RequestSave();
    }

    private void SubtitleFontBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_subtitleFontOperationBusy || _disposed) return;
        var normalized = SubtitleStyle.NormalizeFont(SubtitleFontBox.Text);
        if (!string.Equals(SubtitleFontBox.Text, normalized, StringComparison.Ordinal))
        {
            SubtitleFontBox.Text = normalized;
        }
        var subtitle = SettingsStore.Current.Subtitle;
        if (string.Equals(subtitle.Font, normalized, StringComparison.Ordinal)) return;
        subtitle.Font = normalized;
        subtitle.UseImportedFonts = false;
        SettingsStore.RequestSave();
        SubtitleFontStatusText.Text = normalized.Length == 0
            ? "已恢复默认字幕字体。"
            : $"已使用手动字体：{normalized}";
    }

    private void SubtitleSystemFontCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi || _subtitleFontOperationBusy || _disposed) return;
        if (SubtitleSystemFontCombo.SelectedItem is not ComboBoxItem { Tag: string name } ||
            string.IsNullOrWhiteSpace(name))
        {
            return;
        }
        var subtitle = SettingsStore.Current.Subtitle;
        if (string.Equals(subtitle.Font, name, StringComparison.Ordinal) && !subtitle.UseImportedFonts) return;
        subtitle.Font = name;
        subtitle.UseImportedFonts = false;
        SettingsStore.RequestSave();
        SubtitleFontStatusText.Text = $"已选择系统字体：{name}";
    }

    private void SubtitleImportedFontCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi || _subtitleFontOperationBusy || _disposed) return;
        if (SubtitleImportedFontCombo.SelectedItem is not ComboBoxItem { Tag: SubtitleFontFace face }) return;
        var subtitle = SettingsStore.Current.Subtitle;
        if (string.Equals(subtitle.Font, face.Family, StringComparison.Ordinal) && subtitle.UseImportedFonts) return;
        subtitle.Font = face.Family;
        subtitle.UseImportedFonts = true;
        SettingsStore.RequestSave();
        SubtitleFontStatusText.Text = $"已选择导入字体：{face.Family}";
    }

    private void SubtitleResetFontButton_Click(object sender, RoutedEventArgs e)
    {
        if (_subtitleFontOperationBusy || _disposed) return;
        var subtitle = SettingsStore.Current.Subtitle;
        if (subtitle.Font.Length == 0 && !subtitle.UseImportedFonts)
        {
            SubtitleFontStatusText.Text = "当前已使用默认字幕字体。";
            return;
        }
        subtitle.Font = string.Empty;
        subtitle.UseImportedFonts = false;
        SettingsStore.RequestSave();
        SubtitleFontStatusText.Text = "已恢复默认字幕字体（导入字体文件保留）。";
    }

    private async void SubtitleImportFontButton_Click(object sender, RoutedEventArgs e)
    {
        if (_subtitleFontOperationBusy || _disposed) return;
        string path;
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            picker.FileTypeFilter.Add(".ttf");
            picker.FileTypeFilter.Add(".otf");
            picker.FileTypeFilter.Add(".ttc");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
            var file = await picker.PickSingleFileAsync();
            if (_disposed) return;
            if (file is null) return;
            path = file.Path;
            if (string.IsNullOrWhiteSpace(path))
            {
                SubtitleFontStatusText.Text = "无法读取所选字体文件的本地路径。";
                return;
            }
        }
        catch (Exception ex)
        {
            if (!_disposed) SubtitleFontStatusText.Text = "选择字体文件失败，请稍后重试。";
            AppLog.Warn($"选择字幕字体文件失败: {ex.GetType().Name}");
            return;
        }

        SetSubtitleFontOperationBusy(true);
        SubtitleFontStatusText.Text = "正在导入字幕字体...";
        try
        {
            var imported = await Task.Run(() => new SubtitleFontStore().ImportFont(path));
            if (_disposed) return;
            var face = imported.Faces[0];
            var subtitle = SettingsStore.Current.Subtitle;
            subtitle.Font = face.Family;
            subtitle.UseImportedFonts = true;
            SettingsStore.RequestSave();
            var refreshed = await RefreshSubtitleFontsAsync();
            if (_disposed) return;
            SubtitleFontStatusText.Text = refreshed
                ? $"已导入字体：{face.Family}（{imported.Faces.Count} 个字体系列）。"
                : $"已导入字体：{face.Family}，但刷新字体列表失败，请重新进入设置页。";
            AppLog.Info($"导入字幕字体: {Path.GetFileName(imported.Path)} faces={imported.Faces.Count}");
        }
        catch (Exception ex)
        {
            if (!_disposed) SubtitleFontStatusText.Text = $"导入字体失败：{ex.Message}";
            AppLog.Warn($"导入字幕字体失败: {ex.Message}");
        }
        finally
        {
            if (!_disposed) SetSubtitleFontOperationBusy(false);
        }
    }

    private async void SubtitleClearFontsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_subtitleFontOperationBusy || _disposed) return;
        SetSubtitleFontOperationBusy(true);
        SubtitleFontStatusText.Text = "正在清除已导入字体...";
        try
        {
            var clearResult = await Task.Run(() => new SubtitleFontStore().ClearImportedFonts());
            if (_disposed) return;
            var resetSelection = ResetImportedFontSelectionIfNeeded();
            var refreshed = await RefreshSubtitleFontsAsync();
            if (_disposed) return;
            if (clearResult.HasFailures)
            {
                var names = string.Join("、", clearResult.FailedFileNames.Take(3));
                var more = clearResult.FailedFileNames.Count > 3 ? " 等" : string.Empty;
                var selectionText = resetSelection ? "已恢复默认字体" : "已保留当前字体";
                var refreshSuffix = refreshed ? string.Empty : "；刷新字体列表失败，请重新进入设置页";
                SubtitleFontStatusText.Text =
                    $"已清除 {clearResult.Removed} 个字体文件，{clearResult.FailedFileNames.Count} 个删除失败（{names}{more}）；{selectionText}，可稍后重试{refreshSuffix}。";
            }
            else
            {
                SubtitleFontStatusText.Text = refreshed
                    ? $"已清除 {clearResult.Removed} 个导入字体文件。"
                    : $"已清除 {clearResult.Removed} 个导入字体文件，但刷新字体列表失败，请重新进入设置页。";
            }
            AppLog.Info($"清除导入字幕字体: removed={clearResult.Removed} failed={clearResult.FailedFileNames.Count}");
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                ResetImportedFontSelectionIfNeeded();
                var refreshed = await RefreshSubtitleFontsAsync();
                if (!_disposed)
                {
                    SubtitleFontStatusText.Text = refreshed
                        ? $"清除导入字体失败：{ex.Message}；已刷新字体列表。"
                        : $"清除导入字体失败：{ex.Message}；刷新字体列表也失败。";
                }
            }
            AppLog.Warn($"清除导入字幕字体失败: {ex.Message}");
        }
        finally
        {
            if (!_disposed) SetSubtitleFontOperationBusy(false);
        }
    }

    private bool ResetImportedFontSelectionIfNeeded()
    {
        var subtitle = SettingsStore.Current.Subtitle;
        if (!subtitle.UseImportedFonts) return false;
        subtitle.Font = string.Empty;
        subtitle.UseImportedFonts = false;
        SettingsStore.RequestSave();
        return true;
    }

    private void SetSubtitleFontOperationBusy(bool busy)
    {
        _subtitleFontOperationBusy = busy;
        SubtitleFontBox.IsEnabled = !busy;
        SubtitleSystemFontCombo.IsEnabled = !busy;
        SubtitleImportedFontCombo.IsEnabled = !busy;
        SubtitleImportFontButton.IsEnabled = !busy;
        SubtitleResetFontButton.IsEnabled = !busy;
        SubtitleClearFontsButton.IsEnabled = !busy;
    }

    private async Task<bool> RefreshSubtitleFontsAsync()
    {
        var generation = ++_subtitleFontsLoadGeneration;
        try
        {
            var result = await Task.Run(() =>
            {
                var store = new SubtitleFontStore();
                var imported = store.ListImportedFonts();
                var system = SubtitleSystemFonts.EnumerateSystemFontFamilies();
                return (Imported: imported, System: system);
            });
            if (_disposed) return false;
            if (generation != _subtitleFontsLoadGeneration) return true;
            var previousSyncing = _syncingUi;
            _syncingUi = true;
            try
            {
                SubtitleSystemFontCombo.Items.Clear();
                foreach (var name in result.System)
                {
                    SubtitleSystemFontCombo.Items.Add(new ComboBoxItem { Content = name, Tag = name });
                }
                SubtitleImportedFontCombo.Items.Clear();
                foreach (var face in result.Imported)
                {
                    SubtitleImportedFontCombo.Items.Add(new ComboBoxItem { Content = face.Family, Tag = face });
                }
                SyncSubtitleFontSelections();
            }
            finally
            {
                _syncingUi = previousSyncing;
            }
            if (_subtitleFontOperationBusy) return true;
            SubtitleFontStatusText.Text = result.Imported.Count == 0
                ? "尚未导入自定义字体；可选择系统字体或导入 .ttf/.otf/.ttc。"
                : $"已导入 {result.Imported.Count} 个字体系列。";
            return true;
        }
        catch (Exception ex)
        {
            if (!_disposed && generation == _subtitleFontsLoadGeneration)
            {
                SubtitleFontStatusText.Text = $"读取字体列表失败：{ex.Message}";
            }
            AppLog.Warn($"读取字幕字体列表失败: {ex.Message}");
            return false;
        }
    }

    private void SubtitleScaleSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingUi || !SubtitleScaleSlider.IsLoaded) return;
        var normalized = SubtitleStyle.NormalizeScale(e.NewValue);
        SubtitleScaleValueText.Text = normalized.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "x";
        var subtitle = SettingsStore.Current.Subtitle;
        if (Math.Abs(subtitle.Scale - normalized) < 0.0001) return;
        subtitle.Scale = normalized;
        SettingsStore.NotifySubtitleStyleChanged();
        ScheduleSubtitleStyleSave();
    }

    private void SubtitleBorderSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingUi || !SubtitleBorderSlider.IsLoaded) return;
        var normalized = SubtitleStyle.NormalizeBorderSize(e.NewValue);
        SubtitleBorderValueText.Text = normalized.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
        var subtitle = SettingsStore.Current.Subtitle;
        if (Math.Abs(subtitle.BorderSize - normalized) < 0.0001) return;
        subtitle.BorderSize = normalized;
        SettingsStore.NotifySubtitleStyleChanged();
        ScheduleSubtitleStyleSave();
    }

    /// <summary>滑块拖动结束或停顿后合并落盘，拖动期间只更新内存并实时刷新播放器。</summary>
    private void ScheduleSubtitleStyleSave()
    {
        if (_subtitleStyleSaveTimer is null)
        {
            var timer = _uiQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(300);
            timer.IsRepeating = false;
            timer.Tick += SubtitleStyleSaveTimer_Tick;
            _subtitleStyleSaveTimer = timer;
        }
        _subtitleStyleSaveTimer.Stop();
        _subtitleStyleSaveTimer.Start();
    }

    private void SubtitleStyleSaveTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        SettingsStore.RequestSave();
    }

    private void StopSubtitleStyleSaveTimer() => _subtitleStyleSaveTimer?.Stop();

    private void SubtitleBoldToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        var subtitle = SettingsStore.Current.Subtitle;
        if (subtitle.Bold == SubtitleBoldToggle.IsOn) return;
        subtitle.Bold = SubtitleBoldToggle.IsOn;
        SettingsStore.RequestSave();
    }

    private void SubtitleColorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi) return;
        var value = SubtitleStyle.NormalizeColor(SelectedTag(SubtitleColorCombo, SubtitleStyle.DefaultColor));
        var subtitle = SettingsStore.Current.Subtitle;
        if (string.Equals(subtitle.Color, value, StringComparison.Ordinal)) return;
        subtitle.Color = value;
        SettingsStore.RequestSave();
    }

    private void SubtitleAssOverrideCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi) return;
        var value = SubtitleStyle.NormalizeStyleOverride(
            SelectedTag(SubtitleAssOverrideCombo, SubtitleStyle.DefaultStyleOverride));
        var subtitle = SettingsStore.Current.Subtitle;
        if (string.Equals(subtitle.StyleOverride, value, StringComparison.Ordinal)) return;
        subtitle.StyleOverride = value;
        SettingsStore.RequestSave();
    }

    private void DefaultSubtitlePatternBox_LostFocus(object sender, RoutedEventArgs e) =>
        CommitTrackPattern(isSubtitle: true);

    private void DefaultAudioPatternBox_LostFocus(object sender, RoutedEventArgs e) =>
        CommitTrackPattern(isSubtitle: false);

    private LibraryScanScrapeBatch? _activeLibraryOnlineBatch;

    private void RecognizeAnimeToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        SettingsStore.Current.Library.RecognizeAnime = RecognizeAnimeToggle.IsOn;
        ScrapeTriggerModeCombo.IsEnabled = RecognizeAnimeToggle.IsOn;
        ScrapeConcurrencyCombo.IsEnabled = RecognizeAnimeToggle.IsOn;
        ScrapeUniqueAutoApplyToggle.IsEnabled = RecognizeAnimeToggle.IsOn;
        if (!RecognizeAnimeToggle.IsOn) _activeLibraryOnlineBatch?.Revoke();
        SettingsStore.RequestSave();
        AppLog.Info(RecognizeAnimeToggle.IsOn ? "已开启番剧识别与在线刮削" : "已关闭番剧识别与在线刮削");
    }

    private void ScrapeTriggerModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi || ScrapeTriggerModeCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        var library = SettingsStore.Current.Library;
        var mode = LibraryScrapeTrigger.Normalize(tag, false);
        if (string.Equals(library.ScrapeTriggerMode, mode, StringComparison.Ordinal)) return;
        library.ScrapeTriggerMode = mode;
        library.ScrapeAnchorsAfterScan = LibraryScrapeTrigger.RunsAfterScan(mode);
        if (!LibraryScrapeTrigger.RunsAfterScan(mode)) _activeLibraryOnlineBatch?.Revoke();
        SettingsStore.RequestSave();
    }

    private void ScrapeConcurrencyCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi || ScrapeConcurrencyCombo.SelectedItem is not ComboBoxItem { Tag: string tag } ||
            !int.TryParse(tag, out var concurrency)) return;
        var library = SettingsStore.Current.Library;
        var value = Math.Clamp(concurrency, 1, 4);
        if (library.ScrapeConcurrency == value) return;
        library.ScrapeConcurrency = value;
        SettingsStore.RequestSave();
    }

    private void ScrapeUniqueAutoApplyToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        var library = SettingsStore.Current.Library;
        if (library.ScrapeUniqueAutoApply == ScrapeUniqueAutoApplyToggle.IsOn) return;
        library.ScrapeUniqueAutoApply = ScrapeUniqueAutoApplyToggle.IsOn;
        SettingsStore.RequestSave();
    }

    private void EpisodeThumbsShowToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingUi || !_libraryThumbSettingsReady) return;
        var library = SettingsStore.Current.Library;
        if (library.ShowEpisodeThumbnails == EpisodeThumbsShowToggle.IsOn) return;
        library.ShowEpisodeThumbnails = EpisodeThumbsShowToggle.IsOn;
        SettingsStore.RequestSave();
        foreach (var item in _libraryEpisodeItems) item.SetShowThumbnail(library.ShowEpisodeThumbnails);
    }

    private void EpisodeThumbsAutoToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingUi || !_libraryThumbSettingsReady) return;
        var library = SettingsStore.Current.Library;
        if (library.AutoGenerateEpisodeThumbnails == EpisodeThumbsAutoToggle.IsOn) return;
        library.AutoGenerateEpisodeThumbnails = EpisodeThumbsAutoToggle.IsOn;
        SettingsStore.RequestSave();
    }

    private void EpisodeThumbPositionModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi || !_libraryThumbSettingsReady) return;
        if (EpisodeThumbPositionModeCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        var mode = EpisodeThumbnailPolicy.NormalizeMode(tag);
        var library = SettingsStore.Current.Library;
        if (string.Equals(library.EpisodeThumbnailPositionMode, mode, StringComparison.Ordinal)) return;
        library.EpisodeThumbnailPositionMode = mode;
        SettingsStore.RequestSave();
        UpdateEpisodeThumbnailControls();
    }

    private void EpisodeThumbPercentBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_syncingUi || !_libraryThumbSettingsReady || double.IsNaN(args.NewValue)) return;
        var value = EpisodeThumbnailPolicy.NormalizePercent(
            (int)Math.Round(args.NewValue, MidpointRounding.AwayFromZero));
        var library = SettingsStore.Current.Library;
        if (library.EpisodeThumbnailPercent != value)
        {
            library.EpisodeThumbnailPercent = value;
            SettingsStore.RequestSave();
        }
        SyncNumberBoxValue(EpisodeThumbPercentBox, value);
    }

    private void EpisodeThumbSecondsBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_syncingUi || !_libraryThumbSettingsReady || double.IsNaN(args.NewValue)) return;
        var value = EpisodeThumbnailPolicy.NormalizeSeconds(
            (int)Math.Round(args.NewValue, MidpointRounding.AwayFromZero));
        var library = SettingsStore.Current.Library;
        if (library.EpisodeThumbnailSeconds != value)
        {
            library.EpisodeThumbnailSeconds = value;
            SettingsStore.RequestSave();
        }
        SyncNumberBoxValue(EpisodeThumbSecondsBox, value);
    }

    private void SyncNumberBoxValue(NumberBox box, double value)
    {
        if (Math.Abs(box.Value - value) < 0.0001) return;
        var previousSyncing = _syncingUi;
        _syncingUi = true;
        try
        {
            box.Value = value;
        }
        finally
        {
            _syncingUi = previousSyncing;
        }
    }

    private void UpdateEpisodeThumbnailControls()
    {
        var mode = EpisodeThumbnailPolicy.NormalizeMode(SettingsStore.Current.Library.EpisodeThumbnailPositionMode);
        EpisodeThumbPercentBox.IsEnabled = mode == EpisodeThumbnailPolicy.ModePercent;
        EpisodeThumbSecondsBox.IsEnabled = mode == EpisodeThumbnailPolicy.ModeSeconds;
    }

    private void RefreshLibraryThumbnailSettingsFromStore()
    {
        if (_disposed) return;
        var library = SettingsStore.Current.Library;
        var previousSyncing = _syncingUi;
        _syncingUi = true;
        try
        {
            EpisodeThumbsShowToggle.IsOn = library.ShowEpisodeThumbnails;
            EpisodeThumbsAutoToggle.IsOn = library.AutoGenerateEpisodeThumbnails;
            SelectComboByTag(
                EpisodeThumbPositionModeCombo,
                EpisodeThumbnailPolicy.NormalizeMode(library.EpisodeThumbnailPositionMode));
            EpisodeThumbPercentBox.Value = EpisodeThumbnailPolicy.NormalizePercent(library.EpisodeThumbnailPercent);
            EpisodeThumbSecondsBox.Value = EpisodeThumbnailPolicy.NormalizeSeconds(library.EpisodeThumbnailSeconds);
        }
        finally
        {
            _syncingUi = previousSyncing;
        }
        UpdateEpisodeThumbnailControls();
        foreach (var item in _libraryEpisodeItems) item.SetShowThumbnail(library.ShowEpisodeThumbnails);
    }

    private void SyncSettingsUi(bool includeCredentials = true)
    {
        if (_settingsCategories.Count == 0) InitializeSettingsCategories();
        var previousSyncing = _syncingUi;
        _syncingUi = true;
        try
        {
            var theme = SettingsStore.Current.Theme;
            SelectComboByTag(ModeCombo, theme.Mode);
            SelectComboByTag(MaterialCombo, theme.Material);
            SelectComboByTag(DensityCombo, theme.Density);
            SelectComboByTag(CardStyleCombo, theme.Card);
            SelectComboByTag(NavCombo, theme.Nav);
            SelectComboByTag(FontCombo, theme.Font);
            SelectComboByTag(MotionCombo, theme.Motion);
            SelectComboByTag(PlayerCombo, theme.Player);
            BackgroundColorPicker.Color = ThemePresets.ParseColor(theme.Background);
            GlassSlider.Value = theme.Glass;
            RadiusSlider.Value = theme.Radius;
            GlassValueText.Text = theme.Glass.ToString();
            RadiusValueText.Text = theme.Radius.ToString("0");
            SelectComboByTag(StartupPageCombo, SettingsStore.Current.General.StartupPage);
            PreferSeasonPosterToggle.IsOn = SettingsStore.Current.Library.PreferSeasonPoster;
            BadgeShowSeason1Toggle.IsOn = SettingsStore.Current.Library.BadgeShowSeason1;
            SyncRemoteScanBoxes(SettingsStore.Current.Library);
            PosterCacheLimitBox.Value = SettingsStore.Current.Library.PosterCacheMiB;
            CloseToTrayToggle.IsOn = SettingsStore.Current.General.CloseToTray;
            AllowTlsInsecureToggle.IsOn = SettingsStore.Current.Network.AllowTlsInsecure;
            DavSeasonToggle.IsOn = SettingsStore.Current.Network.WebDavAutoEnterSeasonFolder;
            DavSeasonPattern.IsEnabled = DavSeasonToggle.IsOn;
            var seasonPattern = SettingsStore.Current.Network.WebDavSeasonFolderPattern;
            if (DavSeasonPattern.Text != seasonPattern) DavSeasonPattern.Text = seasonPattern;
            SyncDavSearchSettingsFromStore();
            RecognizeAnimeToggle.IsOn = SettingsStore.Current.Library.RecognizeAnime;
            var librarySettings = SettingsStore.Current.Library;
            SelectComboByTag(ScrapeTriggerModeCombo,
                LibraryScrapeTrigger.Normalize(librarySettings.ScrapeTriggerMode, librarySettings.ScrapeAnchorsAfterScan));
            SelectComboByTag(ScrapeConcurrencyCombo, librarySettings.ScrapeConcurrency.ToString());
            ScrapeUniqueAutoApplyToggle.IsOn = librarySettings.ScrapeUniqueAutoApply;
            ScrapeTriggerModeCombo.IsEnabled = RecognizeAnimeToggle.IsOn;
            ScrapeConcurrencyCombo.IsEnabled = RecognizeAnimeToggle.IsOn;
            ScrapeUniqueAutoApplyToggle.IsEnabled = RecognizeAnimeToggle.IsOn;
            RefreshLibraryThumbnailSettingsFromStore();
            RefreshScheduleSettingsFromStore();
            RefreshAniRssSettingsFromStore();
            RefreshGatewaySettingsFromStore();
            RefreshBangumiSourceSettingsFromStore();
            RefreshPlaybackBehaviorFromStore();
            RefreshLoggingSettingsFromStore();
            var subtitle = SettingsStore.Current.Subtitle;
            SyncSubtitleStyleUi(syncFontText: true);
            if (!string.Equals(DefaultSubtitlePatternBox.Text, subtitle.DefaultSubtitleTrackPattern, StringComparison.Ordinal))
            {
                DefaultSubtitlePatternBox.Text = subtitle.DefaultSubtitleTrackPattern;
            }
            if (!string.Equals(DefaultAudioPatternBox.Text, subtitle.DefaultAudioTrackPattern, StringComparison.Ordinal))
            {
                DefaultAudioPatternBox.Text = subtitle.DefaultAudioTrackPattern;
            }

            SyncDanmakuSettingsUi(includeCredentials);

            var selectedPresetId = ThemePresets.All.Any(p => p.Id == theme.PresetId) ? theme.PresetId : "";
            foreach (var button in _presetButtons)
            {
                var isSelected = button.Tag as string == selectedPresetId;
                button.BorderThickness = new Thickness(isSelected ? 2 : 1);
            }
            ThemeHintText.Text = selectedPresetId is { Length: > 0 }
                ? $"当前使用{ThemePresets.Find(selectedPresetId).Name}，更改会立即生效并自动保存。"
                : "当前使用自定义主题，更改会立即生效并自动保存。";
        }
        finally
        {
            _syncingUi = previousSyncing;
        }
    }

    private void OnSettingsStoreChanged()
    {
        if (_disposed) return;
        if (_uiQueue.HasThreadAccess)
        {
            StopSubtitleStyleSaveTimer();
            RefreshSubtitleStyleFromStore();
            RefreshDanmakuSettingsFromStore();
            RefreshPlaybackBehaviorFromStore();
            RefreshScheduleRecognitionFromStore();
            RefreshLibraryThumbnailSettingsFromStore();
            RefreshScheduleSettingsFromStore();
            RefreshAniRssSettingsFromStore();
            RefreshGatewaySettingsFromStore();
            RefreshBangumiSourceSettingsFromStore();
            RefreshLoggingSettingsFromStore();
        }
        else
        {
            _uiQueue.TryEnqueue(() =>
            {
                StopSubtitleStyleSaveTimer();
                RefreshSubtitleStyleFromStore();
                RefreshDanmakuSettingsFromStore();
                RefreshPlaybackBehaviorFromStore();
                RefreshScheduleRecognitionFromStore();
                RefreshLibraryThumbnailSettingsFromStore();
                RefreshScheduleSettingsFromStore();
                RefreshAniRssSettingsFromStore();
                RefreshGatewaySettingsFromStore();
                RefreshBangumiSourceSettingsFromStore();
                RefreshLoggingSettingsFromStore();
            });
        }
    }

    private void SyncSubtitleStyleUi(bool syncFontText)
    {
        var subtitle = SettingsStore.Current.Subtitle;
        AutoLoadSiblingToggle.IsOn = subtitle.AutoLoadSibling;
        SelectComboByTag(SubtitleLanguageCombo, subtitle.LanguagePreference);
        if (syncFontText)
        {
            SubtitleFontBox.Text = subtitle.Font;
        }
        SubtitleScaleSlider.Value = subtitle.Scale;
        SubtitleScaleValueText.Text = subtitle.Scale.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "x";
        SubtitleBorderSlider.Value = subtitle.BorderSize;
        SubtitleBorderValueText.Text = subtitle.BorderSize.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
        SubtitleBoldToggle.IsOn = subtitle.Bold;
        SelectSubtitleColorCombo(subtitle.Color);
        SelectComboByTag(SubtitleAssOverrideCombo, subtitle.StyleOverride);
        SyncSubtitleFontSelections();
    }

    private void SyncSubtitleFontSelections()
    {
        var subtitle = SettingsStore.Current.Subtitle;
        var font = subtitle.Font ?? string.Empty;
        ComboBoxItem? importedMatch = null;
        if (subtitle.UseImportedFonts)
        {
            for (var i = 0; i < SubtitleImportedFontCombo.Items.Count; i++)
            {
                if (SubtitleImportedFontCombo.Items[i] is ComboBoxItem { Tag: SubtitleFontFace face } item &&
                    string.Equals(face.Family, font, StringComparison.OrdinalIgnoreCase))
                {
                    importedMatch = item;
                    break;
                }
            }
        }
        SubtitleImportedFontCombo.SelectedItem = importedMatch;
        SubtitleImportedFontCombo.PlaceholderText = SubtitleImportedFontCombo.Items.Count == 0
            ? "暂无已导入字体"
            : "选择已导入字体";

        ComboBoxItem? systemMatch = null;
        if (!subtitle.UseImportedFonts && font.Length > 0)
        {
            for (var i = 0; i < SubtitleSystemFontCombo.Items.Count; i++)
            {
                if (SubtitleSystemFontCombo.Items[i] is ComboBoxItem { Tag: string name } item &&
                    string.Equals(name, font, StringComparison.OrdinalIgnoreCase))
                {
                    systemMatch = item;
                    break;
                }
            }
        }
        SubtitleSystemFontCombo.SelectedItem = systemMatch;
    }

    private void SelectSubtitleColorCombo(string color)
    {
        var normalized = SubtitleStyle.NormalizeColor(color);
        ComboBoxItem? matched = null;
        for (var i = 0; i < SubtitleColorCombo.Items.Count; i++)
        {
            if (SubtitleColorCombo.Items[i] is ComboBoxItem { Tag: string tag } item &&
                string.Equals(tag, normalized, StringComparison.Ordinal))
            {
                matched = item;
                break;
            }
        }
        SubtitleColorCombo.SelectedItem = matched;
        SubtitleColorCombo.PlaceholderText = matched is null ? $"自定义 {normalized}" : "选择字幕颜色";
    }

    private void RefreshSubtitleStyleFromStore()
    {
        var previousSyncing = _syncingUi;
        _syncingUi = true;
        try
        {
            var fontFocused = SubtitleFontBox.FocusState != FocusState.Unfocused;
            SyncSubtitleStyleUi(syncFontText: !fontFocused);
            var subtitle = SettingsStore.Current.Subtitle;
            if (DefaultSubtitlePatternBox.FocusState == FocusState.Unfocused &&
                !string.Equals(DefaultSubtitlePatternBox.Text, subtitle.DefaultSubtitleTrackPattern, StringComparison.Ordinal))
            {
                DefaultSubtitlePatternBox.Text = subtitle.DefaultSubtitleTrackPattern;
            }
            if (DefaultAudioPatternBox.FocusState == FocusState.Unfocused &&
                !string.Equals(DefaultAudioPatternBox.Text, subtitle.DefaultAudioTrackPattern, StringComparison.Ordinal))
            {
                DefaultAudioPatternBox.Text = subtitle.DefaultAudioTrackPattern;
            }
        }
        finally
        {
            _syncingUi = previousSyncing;
        }
    }

    private void RefreshDanmakuSettingsFromStore() => SyncDanmakuSettingsUi(includeCredentials: false);

    private void RefreshPlaybackBehaviorFromStore()
    {
        var previousSyncing = _syncingUi;
        _syncingUi = true;
        try
        {
            var playback = SettingsStore.Current.Playback;
            SelectComboByTag(PlaybackEndBehaviorCombo, PlaybackEndBehaviors.Normalize(playback.EndBehavior));
            SelectComboByTag(PlaybackHwdecCombo, PlaybackOptions.NormalizeHwdec(playback.Hwdec));
            SelectComboByTag(PlaybackAudioOutputCombo, PlaybackOptions.AudioOutputTag(playback.AudioOutput));
            SelectComboByTag(PlaybackAudioDeviceCombo, PlaybackOptions.AudioDeviceTag(
                PlaybackOptions.NormalizeAudioDeviceForOutput(playback.AudioOutput, playback.AudioDevice)));
            LocalReadAheadToggle.IsOn = playback.ReduceLocalReadAhead;
            SelectComboByTag(
                PlaybackCacheSizeCombo,
                PlaybackOptions.NormalizeCacheSize(playback.CacheSizeMiB)
                    .ToString(System.Globalization.CultureInfo.InvariantCulture));
            SelectComboByTag(
                PlaybackCacheSecsCombo,
                PlaybackOptions.NormalizeCacheSecs(playback.CacheSecs)
                    .ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        finally
        {
            _syncingUi = previousSyncing;
        }
    }

    private void SyncDanmakuSettingsUi(bool includeCredentials)
    {
        var previousSyncing = _syncingUi;
        _syncingUi = true;
        try
        {
            var danmaku = SettingsStore.Current.Danmaku;
            danmaku.Normalize();
            DanmakuEnabledToggle.IsOn = danmaku.Enabled;
            DanmakuUseProxyToggle.IsOn = danmaku.UseProxy;
            UpdateDanmakuProxyUi(danmaku.UseProxy);
            if (includeCredentials)
            {
                DandanplayAppIdBox.Text = danmaku.AppId;
                DandanplayAppSecretBox.Password = string.Empty;
                DandanplaySecretStatusText.Text = string.IsNullOrEmpty(danmaku.AppSecretProtected)
                    ? "尚未保存 AppSecret"
                    : "AppSecret 已加密保存（当前用户 DPAPI；留空保持不变）";
                DandanplayStatusText.Text = string.Empty;
            }
            DanmakuAutoManualMatchToggle.IsOn = danmaku.AutoManualMatch;
            DanmakuShowMatchToastToggle.IsOn = danmaku.ShowMatchToast;
            DanmakuOpacitySlider.Value = danmaku.Opacity;
            DanmakuFontSizeSlider.Value = danmaku.FontSize;
            DanmakuSpeedSlider.Value = danmaku.SpeedMultiplier;
            DanmakuDisplayAreaSlider.Value = danmaku.DisplayArea;
            DanmakuMaxOnScreenSlider.Maximum = DanmakuSettings.DensitySliderLimit(danmaku.MaxOnScreen);
            DanmakuMaxOnScreenSlider.Value = Math.Clamp(
                danmaku.MaxOnScreen,
                0,
                DanmakuRenderEngine.MaxOnScreenHardLimit);
            DanmakuStrokeSlider.Value = danmaku.StrokeWidth;
            DanmakuTimeOffsetSlider.Value = danmaku.TimeOffsetSec;
            UpdateDanmakuValueTexts(danmaku);
            SyncDanmakuMatchOrderUi(danmaku.MatchPriority);
            DanmakuRemoteHashCheck.IsChecked = danmaku.AllowRemoteHash;
            DanmakuMediaServerHashCheck.IsChecked = danmaku.AllowMediaServerHash;
            if (!string.Equals(TmdbIdPatternBox.Text, danmaku.TmdbIdPattern, StringComparison.Ordinal) &&
                (includeCredentials || TmdbIdPatternBox.FocusState == FocusState.Unfocused))
            {
                TmdbIdPatternBox.Text = danmaku.TmdbIdPattern;
            }
            if (includeCredentials)
            {
                TmdbPatternStatusText.Text = string.Empty;
                DanmakuMatchStatusText.Text = string.Empty;
            }
        }
        finally
        {
            _syncingUi = previousSyncing;
        }
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        for (var i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem { Tag: string itemTag } && itemTag == tag)
            {
                combo.SelectedIndex = i;
                return;
            }
        }
    }

    private void RefreshDefaultPlayerStatus() => _ = RefreshDefaultPlayerStatusAsync();

    private async Task<bool?> RefreshDefaultPlayerStatusAsync()
    {
        var generation = ++_defaultPlayerStatusGeneration;
        try
        {
            var (status, registered) = await Task.Run(DefaultPlayerService.GetStatus);
            if (_disposed || generation != _defaultPlayerStatusGeneration) return null;
            DefaultPlayerStatusText.Text = status;
            UnregisterDefaultButton.IsEnabled = registered;
            return registered;
        }
        catch (Exception ex)
        {
            if (_disposed || generation != _defaultPlayerStatusGeneration) return null;
            DefaultPlayerStatusText.Text = $"检查默认播放器状态失败: {ex.Message}";
            return null;
        }
    }

    private async void RegisterDefaultButton_Click(object sender, RoutedEventArgs e)
    {
        RegisterDefaultButton.IsEnabled = false;
        try
        {
            var (ok, error) = await Task.Run(() =>
            {
                var success = DefaultPlayerService.Register(out var err);
                return (success, err);
            });
            if (_disposed) return;
            if (!ok)
            {
                DefaultPlayerStatusText.Text = $"注册失败: {error}";
                return;
            }
            DefaultPlayerService.OpenDefaultAppsSettings(out _);
            await RefreshDefaultPlayerStatusAsync();
            if (_disposed) return;
            DefaultPlayerStatusText.Text += "\n已打开 Windows 默认应用设置，请在系统页面中确认选择 UnU-Player。";
        }
        finally
        {
            if (!_disposed) RegisterDefaultButton.IsEnabled = true;
        }
    }

    private async void OpenDefaultSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var registered = await Task.Run(DefaultPlayerService.IsRegistered);
        if (_disposed) return;
        if (!registered)
        {
            DefaultPlayerStatusText.Text = "请先点击“注册为视频播放器”，再在 Windows 默认应用设置中确认。";
            return;
        }
        if (!DefaultPlayerService.OpenDefaultAppsSettings(out var error))
        {
            DefaultPlayerStatusText.Text = $"打开系统设置失败: {error}";
        }
    }

    private async void UnregisterDefaultButton_Click(object sender, RoutedEventArgs e)
    {
        UnregisterDefaultButton.IsEnabled = false;
        var unregistered = false;
        var refreshed = false;
        try
        {
            var (ok, error) = await Task.Run(() =>
            {
                var success = DefaultPlayerService.Unregister(out var err);
                return (success, err);
            });
            if (_disposed) return;
            unregistered = ok;
            var state = await RefreshDefaultPlayerStatusAsync();
            refreshed = state is not null;
            if (_disposed) return;
            if (!ok) DefaultPlayerStatusText.Text = $"取消注册失败: {error}";
        }
        finally
        {
            if (!_disposed && !refreshed) UnregisterDefaultButton.IsEnabled = !unregistered;
        }
    }
}
