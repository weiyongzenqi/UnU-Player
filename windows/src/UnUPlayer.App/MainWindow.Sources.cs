using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using UnUPlayer.App.Data;
using UnUPlayer.App.Media;
using UnUPlayer.App.MediaServer;
using UnUPlayer.App.Services;
using UnUPlayer.App.Smb;
using UnUPlayer.App.WebDav;
using Windows.Storage.Pickers;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private IReadOnlyList<MediaSourceRecord> _sourceRecords = [];
    private MediaSource? _activeSource;
    private readonly Dictionary<string, int> _sourceRemoveVersions = [];
    private MediaSourceRecord? _activeSourceRecord;
    private string? _browserRootPath;
    private string? _browserCurrentPath;
    private readonly SourceBrowserSession _sourceBrowser = new();
    private readonly WebDavBrowserHistory _davHistory = new();

    // ---------------- 影视源 ----------------

    private bool CanBrowseSources => !_disposed && !_hiddenToTray && _currentPage == "sources";

    private bool PrepareSourceListAction()
    {
        if (!CanBrowseSources || SourcesListView.Visibility != Visibility.Visible ||
            WebDavFormOverlay.Visibility == Visibility.Visible || SmbFormOverlay.Visibility == Visibility.Visible ||
            MediaServerFormOverlay.Visibility == Visibility.Visible) return false;
        _sourceBrowser.CancelListAction();
        AddLocalFolderButton.IsEnabled = true;
        CloseSourceForms();
        SourcesStatusText.Text = string.Empty;
        return true;
    }

    private void SuspendSourceBrowser()
    {
        CloseDavSearch();
        SuspendCatalogCovers();
        if (!_sourceBrowser.Suspend()) return;
        CloseActiveSource();
        SourcesStatusText.Text = string.Empty;
    }

    private void ResumeSourceBrowser()
    {
        if (_sourceBrowser.Resume() && CanBrowseSources) _ = RefreshSourcesAsync();
        ResumeCatalogCovers();
        if (!CanBrowseSources || _browserDirectory is null) return;
        RefreshDavSearchAvailability();
        RefreshBrowserProgress();
        if (_browserDirectory.Filter != BrowserFilter.Text.Trim() ||
            _browserDirectory.Sort != SettingsStore.Current.General.BrowserSort)
            _ = ProjectBrowserAsync();
    }

    private void SetBrowserEntries(SourceBrowserSession.Request request, IReadOnlyList<MediaEntry>? entries)
    {
        if (_sourceBrowser.TryPublishEntries(request, entries) && !ReferenceEquals(CatalogEntriesList.ItemsSource, entries))
            CatalogEntriesList.ItemsSource = entries;
    }

    private void CloseActiveSource(bool preserveSourceList = false)
    {
        CloseDavSearch();
        DavSearchOpen.Visibility = Visibility.Collapsed;
        DavBrowserBack.Visibility = Visibility.Collapsed;
        _davHistory.Clear();
        CloseMediaServerDetail();
        if (preserveSourceList) _sourceBrowser.ResetBrowser();
        else _sourceBrowser.Reset();
        AddLocalFolderButton.IsEnabled = true;
        _activeSource?.Dispose();
        _activeSource = null;
        _activeCatalog?.Dispose();
        _activeCatalog = null;
        _activeMediaServerSummary = null;
        _mediaServerPath.Clear();
        ResetMediaServerPaging();
        _activeSourceRecord = null;
        _browserRootPath = null;
        _browserCurrentPath = null;
        ResetBrowserTools();
        BrowserEntriesList.ItemsSource = null;
        BrowserSourceNameText.Text = string.Empty;
        BrowserPathText.Text = string.Empty;
        BrowserStatusText.Text = string.Empty;
        BrowserEmptyText.Visibility = Visibility.Collapsed;
        BrowserUpButton.IsEnabled = false;
        SourceBrowserView.Visibility = Visibility.Collapsed;
        SourcesListView.Visibility = Visibility.Visible;
    }

    private async Task RefreshSourcesAsync(bool reportFailure = true)
    {
        if (_disposed || _currentPage != "sources") return;
        using var request = _sourceBrowser.BeginSourceList();
        if (request is null) return;
        try
        {
            var records = await Task.Run(() => SourcesStore.ListSources(), request.Token);
            if (!request.IsCurrent || !CanBrowseSources) return;
            _sourceRecords = records;
            RenderSourceList();
        }
        catch (Exception ex)
        {
            if (!request.IsCurrent || !CanBrowseSources) return;
            AppLog.Error("加载媒体来源失败", ex);
            if (reportFailure && request.ReportFailure && !_sourceBrowser.IsLoading)
                SourcesStatusText.Text = "加载来源列表失败：" + ex.Message;
        }
    }

    private void CompleteSourceListAction(SourceBrowserSession.Request action, string message)
    {
        // 先发布已提交的操作结果。后续刷新即使被另一笔较慢的写库替换，也不会丢失反馈。
        var current = CanBrowseSources && action.TryPublishListAction(() => SourcesStatusText.Text = message);
        _ = RefreshSourcesAsync(reportFailure: current);
    }

    private void RenderSourceList()
    {
        LocalSourcesPanel.Children.Clear();
        SourcesEmptyText.Visibility = _sourceRecords.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var record in _sourceRecords)
        {
            var row = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 8, 12, 8),
                Background = new SolidColorBrush(ThemePresets.WithAlpha(SettingsStore.Current.Theme.Background, 0x33)),
                BorderThickness = new Thickness(0),
            };
            var grid = new Grid { ColumnSpacing = 8 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var textStack = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            textStack.Children.Add(new TextBlock
            {
                Text = record.DisplayName,
                FontSize = 14,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            var kind = KindLabel(record.Kind);
            var detailText = record.DisplayName == kind ? record.Address : $"{kind}   ·   {record.Address}";
            textStack.Children.Add(new TextBlock
            {
                Text = detailText,
                FontSize = 11.5,
                Opacity = 0.6,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            var identity = new Grid { ColumnSpacing = 14 };
            identity.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            identity.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            identity.Children.Add(new FontIcon
            {
                Glyph = record.Kind switch
                {
                    MediaSourceKind.Local => "\uE8B7",
                    MediaSourceKind.Smb => "\uE968",
                    MediaSourceKind.WebDav => "\uE753",
                    _ => "\uE714",
                },
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 20,
            });
            Grid.SetColumn(textStack, 1);
            identity.Children.Add(textStack);
            var sourceButton = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = identity,
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Colors.Transparent),
                Padding = new Thickness(8, 6, 8, 6),
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(sourceButton, $"打开{kind} {record.DisplayName}");
            sourceButton.Click += (_, _) => _ = OpenSourceAsync(record);
            grid.Children.Add(sourceButton);

            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (record.Kind == MediaSourceKind.WebDav)
            {
                var editButton = new Button
                {
                    Content = "编辑",
                    Padding = new Thickness(10, 5, 10, 5),
                    VerticalAlignment = VerticalAlignment.Center,
                    BorderThickness = new Thickness(0),
                    Background = new SolidColorBrush(Colors.Transparent),
                };
                editButton.Click += (_, _) => _ = OpenWebDavFormAsync(record);
                actions.Children.Add(editButton);
            }
            else if (record.Kind == MediaSourceKind.Smb)
            {
                var editButton = new Button
                {
                    Content = "编辑",
                    Padding = new Thickness(10, 5, 10, 5),
                    VerticalAlignment = VerticalAlignment.Center,
                    BorderThickness = new Thickness(0),
                    Background = new SolidColorBrush(Colors.Transparent),
                };
                editButton.Click += (_, _) => _ = OpenSmbFormAsync(record);
                actions.Children.Add(editButton);
            }
            var openButton = new Button
            {
                Content = "打开",
                Padding = new Thickness(12, 5, 12, 5),
                VerticalAlignment = VerticalAlignment.Center,
            };
            openButton.Click += (_, _) => _ = OpenSourceAsync(record);
            actions.Children.Add(openButton);

            var removeButton = new Button
            {
                Content = "移除",
                Padding = new Thickness(10, 5, 10, 5),
                VerticalAlignment = VerticalAlignment.Center,
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Colors.Transparent),
            };
            removeButton.Click += (_, _) => _ = RemoveSourceAsync(record);
            actions.Children.Add(removeButton);
            Grid.SetColumn(actions, 1);
            grid.Children.Add(actions);

            row.Child = grid;
            LocalSourcesPanel.Children.Add(row);
        }
    }

    private static string KindLabel(MediaSourceKind kind) => kind switch
    {
        MediaSourceKind.Local => "本地目录",
        MediaSourceKind.WebDav => "WebDAV",
        MediaSourceKind.Smb => "SMB（实验）",
        MediaSourceKind.Ftp => "FTP",
        MediaSourceKind.Emby => "Emby",
        MediaSourceKind.Jellyfin => "Jellyfin",
        MediaSourceKind.External => "外部来源",
        _ => "来源",
    };

    private async void AddLocalFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (!PrepareSourceListAction()) return;
        using var action = _sourceBrowser.BeginListAction();
        if (action is null) return;
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
            var folder = await picker.PickSingleFolderAsync();
            if (!action.IsCurrent || !CanBrowseSources || folder is null || string.IsNullOrWhiteSpace(folder.Path)) return;

            AddLocalFolderButton.IsEnabled = false;
            SourcesStatusText.Text = "正在添加本地目录…";
            try
            {
                var (record, added) = await Task.Run(() => SourcesStore.AddLocalFolder(folder.Path));
                AppLog.Info(added ? $"已添加本地影视源: {record.DisplayName}" : $"本地影视源已存在: {record.DisplayName}");
                CompleteSourceListAction(action, added ? $"已添加目录：{record.Address}" : "该目录已在来源列表中");
            }
            catch (Exception ex)
            {
                AppLog.Error("添加本地影视源失败", ex);
                if (action.IsCurrent && CanBrowseSources) SourcesStatusText.Text = "添加失败：" + ex.Message;
            }
            finally
            {
                if (action.IsCurrent && CanBrowseSources) AddLocalFolderButton.IsEnabled = true;
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("打开目录选择器失败", ex);
            if (action.IsCurrent && CanBrowseSources) SourcesStatusText.Text = "无法打开目录选择器：" + ex.Message;
        }
    }

    private int GetSourceRemoveVersion(string id) =>
        _sourceRemoveVersions.TryGetValue(id, out var version) ? version : 0;

    private void MarkSourceRemoved(string id) => _sourceRemoveVersions[id] = GetSourceRemoveVersion(id) + 1;

    private async Task RemoveSourceAsync(MediaSourceRecord record)
    {
        if (!PrepareSourceListAction()) return;
        using var action = _sourceBrowser.BeginListAction();
        if (action is null) return;
        if (record.Kind is MediaSourceKind.WebDav or MediaSourceKind.Smb or MediaSourceKind.Local)
        {
            var confirm = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = "移除影视源",
                Content = new TextBlock
                {
                    Text = $"移除「{record.DisplayName}」及其番剧目录、索引与专属设置？原始文件和播放历史会保留。",
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = "移除",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary || !action.IsCurrent || !CanBrowseSources) return;
        }
        SourcesStatusText.Text = $"正在移除来源：{record.DisplayName}…";
        MarkSourceRemoved(record.Id);
        var isLibrarySource = record.Kind is MediaSourceKind.Local or MediaSourceKind.WebDav or MediaSourceKind.Smb;
        if (isLibrarySource)
        {
            _libraryLocalRemoving++;
            LibraryWall.CanScan = false;
        }
        try
        {
            if (isLibrarySource && _libraryScanning && (_scanSourceId is null || _scanSourceId == record.Id))
            {
                // 仅中止涉及该来源的后台扫描，等待写库收尾，避免清库后又被写入。
                StopScanForChangedSource(record.Id);
                var scanCompletion = _libraryScanCompletion;
                if (scanCompletion is not null)
                {
                    try
                    {
                        await Task.WhenAny(scanCompletion.Task, Task.Delay(10_000));
                    }
                    catch
                    {
                        // 扫描完成信号异常不影响移除流程。
                    }
                }
            }
            var isMediaServer = record.Kind is MediaSourceKind.Jellyfin or MediaSourceKind.Emby;
            var existed = isMediaServer && _sourceRecords.Any(item => string.Equals(item.Id, record.Id, StringComparison.Ordinal));
            bool removed;
            if (isMediaServer)
            {
                var remaining = await GetMediaServerService().RemoveAsync(record.Id);
                removed = existed && remaining.All(item => !string.Equals(item.Id, record.Id, StringComparison.Ordinal));
            }
            else
            {
                removed = await Task.Run(() => SourcesStore.RemoveSource(record.Id));
            }
            if (removed)
            {
                // 断开 SMB 临时连接与清理图片缓存不依赖当前页面，切换页面时也必须执行。
                if (record.Kind == MediaSourceKind.Smb)
                {
                    _ = SmbConnectionManager.DisconnectShareAsync(record.Address);
                }
                else if (record.Kind is MediaSourceKind.Jellyfin or MediaSourceKind.Emby)
                {
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            var removedImages = MediaServerImageCache.ClearCache(AppPaths.CacheDir);
                            if (removedImages > 0) AppLog.Info($"已清理媒体服务器图片缓存: {removedImages}");
                        }
                        catch (Exception ex)
                        {
                            AppLog.Warn($"清理媒体服务器图片缓存失败: {ex.Message}");
                        }
                    });
                }
                // 内存列表立即移除该行，避免刷新窗口内旧行仍可点击或返回页面时短暂显示旧数据。
                _sourceRecords = _sourceRecords
                    .Where(item => !string.Equals(item.Id, record.Id, StringComparison.Ordinal))
                    .ToList();
                if (record.Kind == MediaSourceKind.Local)
                {
                    try
                    {
                        await Task.Run(() => SourcesStore.ClearLibrary(record.Id));
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warn($"清理本地番剧库失败: {ex.Message}");
                    }
                }
                if (isLibrarySource)
                {
                    if (_disposed) return;
                    InvalidateLibraryWallLoad();
                    _libraryDetailGeneration++;
                    var refresh = SourceBrowserSession.AfterLocalRemoval(_hiddenToTray, record.Id, _activeLibraryShow?.LibraryId);
                    if (_currentPage == "library" && refresh != SourceBrowserSession.LibraryRefresh.ShowList)
                    {
                        _libraryRefreshPendingOnShow = true;
                        if (refresh == SourceBrowserSession.LibraryRefresh.DeferList)
                        {
                            _activeLibraryShow = null;
                            _libraryDetailShowId = null;
                            _pendingDetail = null;
                            _libraryRequestedSeason = null;
                            _libraryDetailRoot = null;
                        }
                    }
                    else if (_currentPage == "library")
                    {
                        ShowLibraryList();
                        _ = RefreshLibraryAsync();
                    }
                }
                if (CanBrowseSources)
                {
                    RenderSourceList();
                }
            }
            if (_disposed || _currentPage != "sources") return;
            if (_activeSourceRecord?.Id == record.Id)
            {
                CloseActiveSource();
            }
            CompleteSourceListAction(action, removed
                ? record.Kind is MediaSourceKind.WebDav or MediaSourceKind.Smb or MediaSourceKind.Jellyfin or MediaSourceKind.Emby
                    ? $"已移除来源：{record.DisplayName}（不会删除服务器内容）"
                    : $"已移除来源：{record.DisplayName}（不会删除磁盘文件）"
                : "来源已不存在");
        }
        catch (Exception ex)
        {
            AppLog.Error("移除媒体来源失败", ex);
            if (action.IsCurrent && CanBrowseSources) SourcesStatusText.Text = "移除失败：" + ex.Message;
        }
        finally
        {
            if (isLibrarySource && !_disposed)
            {
                _libraryLocalRemoving = Math.Max(0, _libraryLocalRemoving - 1);
                if (_libraryLocalRemoving == 0 && !_libraryScanning)
                {
                    LibraryWall.CanScan = LibraryCommunityOverlay.Visibility != Visibility.Visible;
                }
                UpdateLibraryWallState();
            }
        }
    }

    private async Task OpenSourceAsync(MediaSourceRecord record)
    {
        if (!PrepareSourceListAction()) return;
        if (record.Kind is MediaSourceKind.Jellyfin or MediaSourceKind.Emby)
        {
            await OpenMediaServerSourceAsync(record);
            return;
        }
        if (record.Kind is not (MediaSourceKind.Local or MediaSourceKind.WebDav or MediaSourceKind.Smb))
        {
            SourcesStatusText.Text = $"{KindLabel(record.Kind)} 来源的浏览与播放将在后续阶段接入";
            return;
        }

        CloseActiveSource(preserveSourceList: true);
        var removeVersion = GetSourceRemoveVersion(record.Id);
        using var request = _sourceBrowser.BeginConnection();
        if (request is null) return;
        SourcesStatusText.Text = $"正在连接：{record.DisplayName}…";
        MediaSource? source = null;
        try
        {
            MediaSourceRecord current;
            IReadOnlyList<MediaEntry>? rootEntries = null;
            if (record.Kind == MediaSourceKind.WebDav)
            {
                var credentials = await Task.Run(
                    () => SourcesStore.GetWebDavSourceCredentials(record.Id),
                    request.Token);
                if (!request.IsCurrent || !CanBrowseSources) return;
                if (credentials is null)
                {
                    SourcesStatusText.Text = "来源已被移除，请重新选择";
                    _ = RefreshSourcesAsync();
                    return;
                }
                if (credentials.CredentialUnavailable)
                {
                    SourcesStatusText.Text = "凭据失效，请编辑并重新输入密码";
                    return;
                }
                if (!IsSourceStillCurrent(record, credentials.Record))
                {
                    SourcesStatusText.Text = "来源配置已变更，请重新打开";
                    _ = RefreshSourcesAsync();
                    return;
                }
                current = credentials.Record;
                var webDav = new WebDavSource(
                    current.Id,
                    current.DisplayName,
                    current.Address,
                    current.Username,
                    credentials.Password,
                    WebDavHttpTransport.Shared);
                source = webDav;
                // PROPFIND 的根目录结果本身就是连接检查。通过后仍需核对来源身份才能交给界面。
                rootEntries = await webDav.ListFolderAsync("/", request.Token);
                if (!request.IsCurrent || !CanBrowseSources) return;
            }
            else if (record.Kind == MediaSourceKind.Smb)
            {
                var credentials = await Task.Run(
                    () => SourcesStore.GetSmbSourceCredentials(record.Id),
                    request.Token);
                if (!request.IsCurrent || !CanBrowseSources) return;
                if (credentials is null)
                {
                    SourcesStatusText.Text = "来源已被移除，请重新选择";
                    _ = RefreshSourcesAsync();
                    return;
                }
                if (credentials.CredentialUnavailable)
                {
                    SourcesStatusText.Text = "凭据失效，请编辑并重新输入密码";
                    return;
                }
                if (!IsSourceStillCurrent(record, credentials.Record))
                {
                    SourcesStatusText.Text = "来源配置已变更，请重新打开";
                    _ = RefreshSourcesAsync();
                    return;
                }
                current = credentials.Record;
                var smb = new SmbMediaSource(
                    current.Id,
                    current.DisplayName,
                    current.Address,
                    current.Username,
                    credentials.Password);
                source = smb;
                var test = await smb.TestConnectionWithErrorAsync(request.Token);
                if (!test.Success)
                {
                    if (request.IsCurrent && CanBrowseSources)
                    {
                        SourcesStatusText.Text = test.ErrorMessage ?? $"无法访问共享：{record.Address}";
                    }
                    return;
                }
            }
            else
            {
                var local = new LocalMediaSource(record.Address, record.DisplayName);
                source = local;
                if (!await local.TestConnectionAsync(request.Token))
                {
                    if (request.IsCurrent && CanBrowseSources)
                    {
                        SourcesStatusText.Text = $"无法访问目录：{record.Address}";
                    }
                    return;
                }
                var read = await Task.Run(() => SourcesStore.GetSource(record.Id), request.Token);
                if (!request.IsCurrent || !CanBrowseSources) return;
                if (read is null)
                {
                    SourcesStatusText.Text = "来源已被移除，请重新选择";
                    _ = RefreshSourcesAsync();
                    return;
                }
                if (!IsSourceStillCurrent(record, read))
                {
                    SourcesStatusText.Text = "来源配置已变更，请重新打开";
                    _ = RefreshSourcesAsync();
                    return;
                }
                current = read;
            }

            var verified = await Task.Run(() => SourcesStore.GetSource(record.Id), request.Token);
            if (!request.IsCurrent || !CanBrowseSources) return;
            if (verified is null || !IsSourceStillCurrent(record, verified) || !SameSourceTarget(current, verified))
            {
                SourcesStatusText.Text = verified is null || !IsSourceStillCurrent(record, verified)
                    ? "来源已被移除，请重新选择"
                    : "来源配置已变更，请重新打开";
                _ = RefreshSourcesAsync();
                return;
            }
            if (source is null) return;
            if (removeVersion != GetSourceRemoveVersion(record.Id))
            {
                SourcesStatusText.Text = "来源已被移除，请重新选择";
                _ = RefreshSourcesAsync();
                return;
            }
            _activeSource = source;
            _activeSourceRecord = verified;
            _browserRootPath = source is LocalMediaSource localSource ? localSource.RootPath : "/";
            source = null;
            SourcesListView.Visibility = Visibility.Collapsed;
            SourceBrowserView.Visibility = Visibility.Visible;
            BrowserSourceNameText.Text = verified.DisplayName;
            BrowserPathText.Text = _browserRootPath;
            BrowserTools.Visibility = Visibility.Visible;
            BrowserCrumbsToggle.IsChecked = SettingsStore.Current.General.ShowBreadcrumbs;
            SelectComboByTag(BrowserSortCombo, SettingsStore.Current.General.BrowserSort);
            SourcesStatusText.Text = string.Empty;
            var recordId = verified.Id;
            _ = Task.Run(() =>
            {
                try
                {
                    SourcesStore.TouchSource(recordId);
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"更新来源访问时间失败: {ex.Message}");
                }
            });
            await LoadBrowserAsync(_browserRootPath, rootEntries, navigation: DavNavigation.Open);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
            // 已被新的打开操作、关闭来源或退出取消。
        }
        catch (Exception ex)
        {
            if (request.IsCurrent && CanBrowseSources)
            {
                if (record.Kind == MediaSourceKind.WebDav)
                    AppLog.Warn($"打开 WebDAV 失败（{ex.GetType().Name}）");
                else AppLog.Error("打开媒体来源失败", ex);
                CloseActiveSource(preserveSourceList: true);
                SourcesStatusText.Text = record.Kind == MediaSourceKind.WebDav
                    ? BrowserDirectory.WebDavFailure(ex) : "打开失败：" + ex.Message;
            }
        }
        finally
        {
            source?.Dispose();
        }
    }

    private bool IsSourceStillCurrent(MediaSourceRecord expected, MediaSourceRecord current) =>
        _sourceRecords.Any(item => string.Equals(item.Id, expected.Id, StringComparison.Ordinal)) &&
        SameSourceTarget(expected, current);

    private static bool SameSourceTarget(MediaSourceRecord expected, MediaSourceRecord current) =>
        string.Equals(expected.Id, current.Id, StringComparison.Ordinal) &&
        expected.Kind == current.Kind &&
        string.Equals(expected.DisplayName, current.DisplayName, StringComparison.Ordinal) &&
        string.Equals(expected.Address, current.Address, StringComparison.Ordinal) &&
        string.Equals(expected.Username, current.Username, StringComparison.Ordinal) &&
        string.Equals(expected.SecretProtected, current.SecretProtected, StringComparison.Ordinal);

    private async Task LoadBrowserAsync(string path, IReadOnlyList<MediaEntry>? prefetched = null,
        string? locateFile = null, DavNavigation navigation = DavNavigation.Exact)
    {
        var source = _activeSource;
        if (source is null || _activeSourceRecord is null) return;
        using var request = _sourceBrowser.BeginLoad();
        if (request is null) return;
        CloseDavSearch();
        DavSearchOpen.IsEnabled = false;
        CancelPendingRecentWebDavOpen();
        _failedBrowserPath = null;
        BrowserRetryButton.Visibility = Visibility.Collapsed;
        AddLibraryFolderButton.Visibility = Visibility.Collapsed;
        BrowserFilter.IsEnabled = BrowserSortCombo.IsEnabled = false;
        BrowserStatusText.Text = "正在读取目录…";
        try
        {
            var entries = prefetched ?? await source.ListFolderAsync(path, request.Token);
            if (!request.IsCurrent || !CanBrowseSources || !ReferenceEquals(source, _activeSource)) return;
            string? seasonWarning = null;
            if (source is WebDavSource dav && WebDavSeasonNavigation.AutoPattern(
                SettingsStore.Current.Network, navigation, locateFile) is { } pattern)
            {
                var listing = await Task.Run(() => WebDavSeasonNavigation.ResolveAsync(
                    path, entries, pattern, dav.ListFolderAsync, request.Token), request.Token);
                if (!request.IsCurrent || !CanBrowseSources || !ReferenceEquals(source, _activeSource)) return;
                (path, entries, seasonWarning) = listing;
            }
            var sort = SettingsStore.Current.General.BrowserSort;
            var directory = new BrowserDirectory(entries);
            if (sort != "default")
            {
                var unsorted = directory;
                directory = await Task.Run(() => unsorted.Project(sort, "", request.Token), request.Token);
                if (!request.IsCurrent || !CanBrowseSources || !ReferenceEquals(source, _activeSource)) return;
            }
            var normalized = source switch
            {
                LocalMediaSource => LocalPathUtil.Normalize(path),
                SmbMediaSource => SmbPathPolicy.NormalizeMountPathOrThrow(path),
                _ => path,
            };
            _browserDirectory = null;
            BrowserFilter.Text = string.Empty;
            var previous = _browserCurrentPath;
            _browserCurrentPath = normalized;
            // 只对显示文本解码，导航、回退与入队继续使用原始挂载路径。
            BrowserPathText.Text = source.Kind == MediaSourceKind.WebDav ? Uri.UnescapeDataString(normalized) : normalized;
            RefreshBrowserCrumbs();
            RefreshBrowserProgress();
            PublishBrowserDirectory(request, directory);
            if (source is WebDavSource)
            {
                _davHistory.Commit(previous, normalized, navigation);
                DavBrowserBack.Visibility = _davHistory.Previous is { } back && back != ParentBrowserPath(source, normalized)
                    ? Visibility.Visible : Visibility.Collapsed;
                if (seasonWarning is not null) BrowserStatusText.Text = seasonWarning;
            }
            RefreshDavSearchAvailability();
            if (locateFile is not null)
            {
                var found = directory.Visible.FirstOrDefault(item => !item.IsDirectory && item.Path == locateFile);
                if (found is not null) BrowserEntriesList.ScrollIntoView(found, ScrollIntoViewAlignment.Leading);
                BrowserStatusText.Text = found is null ? "未找到视频，可能已移动" : $"已定位 {found.Name} · 点击视频播放";
            }
            AddLibraryFolderButton.Visibility = source.Kind is MediaSourceKind.Local or MediaSourceKind.WebDav or MediaSourceKind.Smb
                ? Visibility.Visible : Visibility.Collapsed;
            BrowserFilter.IsEnabled = BrowserSortCombo.IsEnabled = true;
            BrowserUpButton.IsEnabled = ParentBrowserPath(source, normalized) is not null;
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
            // 已被新的目录加载或来源关闭取消。
        }
        catch (Exception ex)
        {
            if (!request.IsCurrent || !CanBrowseSources) return;
            // 跳目录会取消尚在防抖的筛选。失败后在恢复交互前补齐投影，列表和播放队列始终同源。
            if (_browserDirectory is { } previous)
            {
                var filter = BrowserFilter.Text.Trim();
                var sort = SettingsStore.Current.General.BrowserSort;
                if (previous.Filter != filter || previous.Sort != sort)
                {
                    try
                    {
                        var projected = await Task.Run(() => previous.Project(sort, filter, request.Token), request.Token);
                        if (!request.IsCurrent || !CanBrowseSources) return;
                        PublishBrowserDirectory(request, projected);
                    }
                    catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { return; }
                    catch (Exception projectionError)
                    {
                        if (!request.IsCurrent || !CanBrowseSources) return;
                        AppLog.Warn($"恢复目录筛选失败（{projectionError.GetType().Name}）");
                        BrowserFilter.Text = previous.Filter;
                        SelectComboByTag(BrowserSortCombo, previous.Sort);
                    }
                }
            }
            _failedBrowserPath = path;
            RefreshDavSearchAvailability();
            BrowserRetryButton.Visibility = Visibility.Visible;
            BrowserFilter.IsEnabled = BrowserSortCombo.IsEnabled = _browserDirectory is not null;
            if (_browserDirectory is not null && source.Kind is MediaSourceKind.Local or MediaSourceKind.WebDav or MediaSourceKind.Smb)
                AddLibraryFolderButton.Visibility = Visibility.Visible;
            if (source.Kind == MediaSourceKind.WebDav)
            {
                AppLog.Warn($"读取 WebDAV 目录失败（{ex.GetType().Name}）");
                BrowserStatusText.Text = BrowserDirectory.WebDavFailure(ex);
            }
            else
            {
                AppLog.Error("读取媒体目录失败", ex);
                BrowserStatusText.Text = "读取目录失败：" + ex.Message;
            }
        }
    }

    private static string? ParentBrowserPath(MediaSource source, string current)
    {
        if (source is LocalMediaSource local)
        {
            var root = local.RootPath;
            if (string.Equals(current, root, StringComparison.OrdinalIgnoreCase)) return null;
            var parent = Directory.GetParent(current)?.FullName;
            if (parent is null || !LocalPathUtil.IsWithinRoot(root, parent)) return null;
            return LocalPathUtil.Normalize(parent);
        }
        if (source.Kind == MediaSourceKind.WebDav)
        {
            return WebDavUrlPolicy.GetParentWebDavPath(current);
        }
        if (source.Kind == MediaSourceKind.Smb)
        {
            return SmbPathPolicy.GetParentMountPath(current);
        }
        return null;
    }

    private void BackToSourcesList_Click(object sender, RoutedEventArgs e)
    {
        if (!CanBrowseSources) return;
        CloseActiveSource();
        SourcesStatusText.Text = string.Empty;
        _ = RefreshSourcesAsync();
    }

    private void DavBrowserBack_Click(object sender, RoutedEventArgs e)
    {
        if (CanBrowseSources && _activeSource is WebDavSource && _davHistory.Previous is { } back)
            _ = LoadBrowserAsync(back);
    }

    private void BrowserUpButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CanBrowseSources || MediaServerDetailOverlay.Visibility == Visibility.Visible) return;
        if (_activeCatalog is not null)
        {
            if (_mediaServerPath.Count == 0 || _sourceBrowser.IsLoading) return;
            _mediaServerPath.RemoveAt(_mediaServerPath.Count - 1);
            if (_mediaServerPath.Count == 0)
            {
                _ = LoadMediaServerLibrariesAsync();
            }
            else
            {
                _ = LoadMediaServerItemsAsync(_mediaServerPath[^1].ParentId!);
            }
            return;
        }
        var source = _activeSource;
        if (source is null || string.IsNullOrEmpty(_browserCurrentPath)) return;
        var parent = ParentBrowserPath(source, _browserCurrentPath);
        if (parent is null) return;
        _ = LoadBrowserAsync(parent);
    }

    private async void BrowserEntriesList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is MediaEntry entry) await ActivateBrowserEntryAsync(entry);
    }

    private async void BrowserEntriesList_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is ListViewBase list &&
            ListKeyboardActivation.TryGetActivatedItem(list, e, out var item) &&
            item is MediaEntry entry)
        {
            await ActivateBrowserEntryAsync(entry);
        }
    }

    private async Task ActivateBrowserEntryAsync(MediaEntry entry)
    {
        if (!CanBrowseSources || DavSearchPanel.Visibility == Visibility.Visible ||
            !_sourceBrowser.ContainsEntry(entry)) return;
        if (_activeCatalog is not null)
        {
            await HandleMediaServerEntryClickAsync(entry);
            return;
        }
        if (_sourceBrowser.IsLoading || _sourceBrowser.IsProjecting || _browserDirectory is null) return;
        if (entry.IsDirectory)
        {
            _ = LoadBrowserAsync(entry.Path, navigation: DavNavigation.Open);
            return;
        }
        var source = _activeSource;
        if (source is null) return;
        if (_sourceBrowser.IsLoading)
        {
            BrowserStatusText.Text = "目录仍在加载，请稍候";
            return;
        }
        var entriesSnapshot = _sourceBrowser.Entries;
        using var request = _sourceBrowser.BeginProbe();
        if (request is null) return;
        bool IsCurrent() => request.IsCurrent && CanBrowseSources &&
            ReferenceEquals(source, _activeSource) && ReferenceEquals(entriesSnapshot, _sourceBrowser.Entries);
        try
        {
            var playable = source is WebDavSource webDav
                ? await webDav.ResolvePreparedPlayMediaAsync(entry, request.Token)
                : await source.ResolvePlayMediaAsync(entry, request.Token);
            if (!IsCurrent()) return;
            if (entriesSnapshot.Count > 0)
            {
                try
                {
                    var queue = PlaybackQueueBuilder.BuildBrowserQueue(
                        source,
                        entriesSnapshot,
                        entry,
                        playable,
                        PlaybackQueueBuilder.CreateBrowserPreparer(source),
                        request.Token);
                    if (!IsCurrent()) return;
                    playable = playable with { Queue = queue };
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"构建浏览目录播放队列失败: {ex.GetType().Name}");
                }
            }
            if (!IsCurrent()) return;
            AppLog.Info($"从影视源打开视频: {entry.Name}");
            CancelPendingRecentWebDavOpen();
            App.Instance.OpenPlayable(playable);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
            // 切换来源、关闭来源、目录切换或点击新视频时取消旧探测。
        }
        catch (Exception ex)
        {
            if (IsCurrent())
            {
                AppLog.Error("打开影视源视频失败", ex);
                BrowserStatusText.Text = "无法打开视频：" + ex.Message;
            }
        }
    }
}
