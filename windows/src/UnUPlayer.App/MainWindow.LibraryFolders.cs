using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private bool _managingLibraryFolders;
    private ContentDialog? _libraryFolderDialog;
    private enum FolderAction { Close, Add, Edit, Scan, Incremental, Remove }

    private void AddLibrarySettings_Click(object sender, RoutedEventArgs e)
    {
        Navigate("library");
        AddLibraryRequested();
    }

    private void ManageLibrarySettings_Click(object sender, RoutedEventArgs e)
    {
        Navigate("library");
        ManageLibraryFolders();
    }

    private void AddLibraryRequested() => _ = RunLibraryFoldersAsync(manage: false);
    private void ManageLibraryFolders() => _ = RunLibraryFoldersAsync(manage: true);

    private void AddLibraryFolder_Click(object sender, RoutedEventArgs e) => OpenBrowserLibraryAction();

    private void OpenBrowserLibraryAction()
    {
        if (_libraryScanning)
        {
            Navigate("library");
            return;
        }
        if (_managingLibraryFolders || _libraryLocalRemoving > 0)
        {
            BrowserStatusText.Text = "正在更新番剧库，请稍后重试。";
            return;
        }
        if (!CanBrowseSources || _sourceBrowser.IsLoading || _browserDirectory is null ||
            _browserCurrentPath is not { } path ||
            _activeSourceRecord is not { Kind: MediaSourceKind.Local or MediaSourceKind.Smb or MediaSourceKind.WebDav } source)
            return;
        _ = RunLibraryFoldersAsync(false, source, path);
    }

    private bool CanManageLibraryFolders => !_disposed && !_hiddenToTray && _currentPage == "library" &&
        !_libraryScanning && _libraryLocalRemoving == 0 && LibraryDetailView.Visibility != Visibility.Visible;

    private async Task RunLibraryFoldersAsync(bool manage, MediaSourceRecord? source = null, string? path = null)
    {
        bool Current() => source is null ? CanManageLibraryFolders :
            !_libraryScanning && _libraryLocalRemoving == 0 && CanBrowseSources &&
            ReferenceEquals(source, _activeSourceRecord) && path == _browserCurrentPath &&
            !_sourceBrowser.IsLoading && _browserDirectory is not null;

        if (_managingLibraryFolders || !Current()) return;
        _managingLibraryFolders = true;
        try
        {
            LibraryScanTarget? selected = null;
            if (manage)
            {
                var targets = await Task.Run(LibraryScanTarget.Load);
                if (!Current()) return;
                if (targets.Count > 0)
                {
                    var (action, target) = await ChooseLibraryAsync(targets);
                    if (!Current() || action == FolderAction.Close) return;
                    if (action == FolderAction.Remove) { await ConfirmRemoveLibraryAsync(target); return; }
                    if (action is FolderAction.Scan or FolderAction.Incremental)
                    {
                        LibraryWall.FocusLibrary(target);
                        await ScanLibraryAsync(target, incremental: action == FolderAction.Incremental);
                        return;
                    }
                    if (action == FolderAction.Edit) selected = target;
                }
            }

            IReadOnlyList<MediaSourceRecord> sources = source is not null ? [source] : selected is not null ? [] :
                await Task.Run(() => SourcesStore.ListSources().Where(s =>
                    s.Kind is MediaSourceKind.Local or MediaSourceKind.Smb or MediaSourceKind.WebDav).ToArray());
            if (!Current()) return;
            var editor = new LibraryWallEditor(_hwnd, sources, selected, source, path);
            var dialog = new ContentDialog
            {
                Title = selected is null ? "添加刮削库" : "编辑刮削库",
                Content = editor.Content,
                PrimaryButtonText = selected is null ? "添加" : "保存",
                CloseButtonText = "取消",
            };
            dialog.PrimaryButtonClick += editor.Save;
            if (await ShowLibraryFolderDialogAsync(dialog) != ContentDialogResult.Primary ||
                editor.Saved is not { } saved) return;
            if (selected is not null) ReplaceLibraryDefault(selected, saved);
            if (!Current()) return;
            if (source is not null) Navigate("library");
            LibraryWall.FocusLibrary(saved);
            if (editor.ScanAfterSave && !_libraryScanning && _libraryLocalRemoving == 0)
                await ScanLibraryAsync(saved);
            else
                await RefreshLibraryAsync("刮削库已保存。下次扫描时按新规则更新索引。");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"管理刮削库失败（{ex.GetType().Name}）");
            if (Current() && source is not null) BrowserStatusText.Text = "未能加入番剧库，请检查目录与连接。";
            else if (CanManageLibraryFolders) await RefreshLibraryAsync("未能管理刮削库，请重试。");
        }
        finally { _managingLibraryFolders = false; }
    }

    private async Task<ContentDialogResult> ShowLibraryFolderDialogAsync(ContentDialog dialog)
    {
        dialog.XamlRoot = RootGrid.XamlRoot;
        dialog.RequestedTheme = RootGrid.RequestedTheme;
        _libraryFolderDialog = dialog;
        try { return await dialog.ShowAsync(); }
        finally { _libraryFolderDialog = null; }
    }

    private async Task<(FolderAction Action, LibraryScanTarget Target)> ChooseLibraryAsync(
        IReadOnlyList<LibraryScanTarget> targets)
    {
        var list = new ListView { MaxHeight = Math.Clamp(RootGrid.ActualHeight - 390, 86, 250), SelectionMode = ListViewSelectionMode.Single };
        var selectedIndex = 0;
        foreach (var target in targets)
        {
            if (target.RootId == LibraryWall.SelectedRootId) selectedIndex = list.Items.Count;
            var row = new StackPanel { Spacing = 4, Margin = new Thickness(0, 6, 0, 6) };
            row.Children.Add(new TextBlock
            {
                Text = target.Name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis,
            });
            row.Children.Add(new TextBlock
            {
                Text = $"{LibraryWallEditor.ModeLabel(target.Mode)}   ·   {LibraryWallEditor.SourceLabel(target.Kind)}",
                FontSize = 12, Opacity = 0.72,
            });
            list.Items.Add(row);
        }

        var detail = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13, MaxLines = 4, TextTrimming = TextTrimming.CharacterEllipsis };
        var edit = new Button { Content = "编辑规则" };
        var scan = new Button { Content = "全量扫描" };
        var incremental = new Button { Content = "增量扫描" };
        ToolTipService.SetToolTip(scan, "更新所有番剧和剧集，成功后移除已消失的索引");
        ToolTipService.SetToolTip(incremental, "仅发现新的番剧目录，保留已有索引");
        var remove = new Button { Content = "移除" };
        var dialog = new ContentDialog
        {
            Title = "管理刮削库",
            PrimaryButtonText = "添加库",
            CloseButtonText = "关闭",
            Content = new StackPanel
            {
                Spacing = 14,
                Children =
                {
                    list, detail,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { edit, incremental, scan, remove } },
                    new TextBlock
                    {
                        Text = "增量扫描追加新番剧、新季和新集。替换文件、修改元数据或清理已移除记录，请用全量扫描。",
                        FontSize = 12, Opacity = 0.72, TextWrapping = TextWrapping.Wrap,
                    },
                },
            },
        };
        var action = FolderAction.Close;
        var current = targets[selectedIndex];
        list.SelectionChanged += (_, _) =>
        {
            edit.IsEnabled = incremental.IsEnabled = scan.IsEnabled = remove.IsEnabled = list.SelectedIndex >= 0;
            if (list.SelectedIndex < 0) return;
            current = targets[list.SelectedIndex];
            detail.Text = current.DisplayName + (current.Mode != LibraryScanMode.Nfo && current.AnchorFilenames.Count > 0
                ? "\n封面  " + string.Join("、", current.AnchorFilenames) : "");
            ToolTipService.SetToolTip(detail, detail.Text);
        };
        list.SelectedIndex = selectedIndex;
        edit.Click += (_, _) => { action = FolderAction.Edit; dialog.Hide(); };
        incremental.Click += (_, _) => { action = FolderAction.Incremental; dialog.Hide(); };
        scan.Click += (_, _) => { action = FolderAction.Scan; dialog.Hide(); };
        remove.Click += (_, _) => { action = FolderAction.Remove; dialog.Hide(); };
        if (await ShowLibraryFolderDialogAsync(dialog) == ContentDialogResult.Primary) action = FolderAction.Add;
        return (action, current);
    }

    private static void ReplaceLibraryDefault(LibraryScanTarget previous, LibraryScanTarget? replacement)
    {
        var settings = SettingsStore.Current.Library;
        if (settings.DefaultLibraryId != previous.RootId) return;
        settings.DefaultLibraryId = replacement?.RootId ?? "";
        SettingsStore.RequestSave();
    }

    private async Task ConfirmRemoveLibraryAsync(LibraryScanTarget target)
    {
        var confirm = new ContentDialog
        {
            Title = "移除刮削库？",
            Content = new TextBlock
            {
                Text = $"{target.DisplayName}\n\n仅移除此库的番剧索引。保留影视源、播放记录和原始文件。",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "移除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await ShowLibraryFolderDialogAsync(confirm) != ContentDialogResult.Primary || !CanManageLibraryFolders) return;
        LibraryWall.CanScan = false;
        _libraryLocalRemoving++;
        try
        {
            var changed = await Task.Run(target.Remove);
            if (changed) ReplaceLibraryDefault(target, null);
            await RefreshLibraryAsync(changed ? "已移除刮削库，原始文件已保留。" : "库配置已变更，请重新选择。");
        }
        finally
        {
            _libraryLocalRemoving--;
            if (!_disposed) LibraryWall.CanScan = _libraryLocalRemoving == 0 && !_libraryScanning;
        }
    }
}
