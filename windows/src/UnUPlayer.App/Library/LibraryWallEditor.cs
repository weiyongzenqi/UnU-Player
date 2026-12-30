using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using UnUPlayer.App.Data;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using Windows.Storage.Pickers;

namespace UnUPlayer.App.Library;

/// <summary>新增、编辑与影视源中「加入番剧库」共用表单。选择器只提供目录，保存时才创建本地来源。</summary>
internal sealed class LibraryWallEditor
{
    private readonly LibraryScanTarget? _original;
    private readonly IReadOnlyList<MediaSourceRecord> _sources;
    private readonly MediaSourceRecord? _browserSource;
    private readonly nint _hwnd;
    private readonly TextBox _name = new() { Header = "库名称", PlaceholderText = "例如  新番收藏", MaxLength = 200 };
    private readonly ComboBox _source = new() { Header = "影视源", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _path = new() { Header = "扫描目录", MaxLength = 4096, PlaceholderText = "/番剧" };
    private readonly Button _pick = new() { Content = "浏览…", VerticalAlignment = VerticalAlignment.Bottom };
    private readonly ComboBox _mode = new() { Header = "刮削方式", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock _hint = Note("");
    private readonly TextBox _anchors = new()
    {
        Header = "封面文件名（按优先顺序，用逗号分隔）",
        PlaceholderText = "例如  folder.jpg, cover.png",
        MaxLength = 4096,
    };
    private readonly CheckBox _scan = new() { Content = "保存后立即扫描这个库", IsChecked = true };
    private readonly TextBlock _error = Note("");
    private readonly StackPanel _fields = new() { Spacing = 7, Width = 462 };
    private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private string _suggested = "";
    private readonly string? _browserPath;
    private bool _busy;

    internal FrameworkElement Content => _scroll;
    internal bool ScanAfterSave => _scan.IsChecked == true;
    internal LibraryScanTarget? Saved { get; private set; }

    internal static string ModeLabel(LibraryScanMode mode) => mode switch
    {
        LibraryScanMode.Nfo => "NFO 刮削",
        LibraryScanMode.Anchor => "锚点刮削",
        _ => "自动识别 · 混合目录",
    };

    private static TextBlock Note(string text) => new()
    {
        Text = text, FontSize = 13, Opacity = 0.77, TextWrapping = TextWrapping.Wrap,
    };

    internal LibraryWallEditor(nint hwnd, IReadOnlyList<MediaSourceRecord> sources, LibraryScanTarget? original,
        MediaSourceRecord? browserSource, string? browserPath)
    {
        _hwnd = hwnd;
        _original = original;
        _sources = sources;
        _browserSource = browserSource;
        _browserPath = browserPath;
        _scroll.Content = _fields;
        if (original is not null || browserSource is not null) _fields.Children.Add(_name);
        if (original is not null)
        {
            _name.Text = original.Name;
            _fields.Children.Add(Note(original.DisplayName));
        }
        else
        {
            if (browserSource is null)
            {
                _source.Items.Add("本地文件夹");
                foreach (var item in sources)
                    _source.Items.Add($"{SourceLabel(item.Kind)}  ·  {item.DisplayName}");
                var identity = new Grid { ColumnSpacing = 12 };
                identity.ColumnDefinitions.Add(new ColumnDefinition());
                identity.ColumnDefinitions.Add(new ColumnDefinition());
                Grid.SetColumn(_source, 1);
                identity.Children.Add(_name);
                identity.Children.Add(_source);
                _fields.Children.Add(identity);
                _source.SelectionChanged += (_, _) => SetSource(SelectedSource, null);
                _source.SelectedIndex = 0;
            }
            else
            {
                _fields.Children.Add(Note($"{SourceLabel(browserSource.Kind)}  ·  {browserSource.DisplayName}"));
                SetSource(browserSource, browserPath);
            }
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(_pick, 1);
            _pick.Click += PickFolder;
            row.Children.Add(_path);
            row.Children.Add(_pick);
            _fields.Children.Add(row);
            if (browserSource is null && !sources.Any(s => s.Kind is MediaSourceKind.WebDav or MediaSourceKind.Smb))
                _fields.Children.Add(Note("WebDAV 和 SMB 连接可在「影视源」中添加。"));
        }
        _anchors.Text = original is null ? LibraryScanTarget.DefaultAnchors : string.Join(", ", original.AnchorFilenames);
        foreach (var mode in Modes) _mode.Items.Add(ModeLabel(mode));
        _mode.SelectionChanged += (_, _) => UpdateMode();
        _mode.SelectedIndex = Array.IndexOf(Modes, original?.Mode ?? LibraryScanMode.Nfo);
        _fields.Children.Add(_mode);
        _fields.Children.Add(_hint);
        _fields.Children.Add(_anchors);
        _fields.Children.Add(_scan);
        _error.Visibility = Visibility.Collapsed;
        _error.Opacity = 1;
        _fields.Children.Add(_error);
        UpdateMode();
    }

    private static readonly LibraryScanMode[] Modes = [LibraryScanMode.Nfo, LibraryScanMode.Anchor, LibraryScanMode.Automatic];
    private MediaSourceRecord? SelectedSource => _browserSource is not null ? _browserSource :
        _source.SelectedIndex > 0 ? _sources[_source.SelectedIndex - 1] : null;

    internal static string SourceLabel(MediaSourceKind kind) => kind switch
    {
        MediaSourceKind.WebDav => "WebDAV",
        MediaSourceKind.Smb => "SMB",
        _ => "本地",
    };

    private void SetSource(MediaSourceRecord? source, string? browserPath)
    {
        var local = source is null || source.Kind == MediaSourceKind.Local;
        _pick.Visibility = source is null ? Visibility.Visible : Visibility.Collapsed;
        _path.IsReadOnly = local || browserPath is not null;
        _path.PlaceholderText = local ? "选择本地文件夹" : "/番剧";
        _path.Header = local || browserPath is not null ? "扫描目录" : "相对于影视源的目录";
        _path.Text = browserPath is not null
            ? source?.Kind == MediaSourceKind.WebDav ? Uri.UnescapeDataString(browserPath) : browserPath
            : local ? source?.Address ?? "" : "/";
        ToolTipService.SetToolTip(_path, _path.IsReadOnly && _path.Text.Length > 0 ? _path.Text : null);
        SuggestName(browserPath is null ? source?.DisplayName ?? "" :
            Path.GetFileName(Path.TrimEndingDirectorySeparator(_path.Text)) is { Length: > 0 } leaf ? leaf : source!.DisplayName);
    }

    private void SuggestName(string value)
    {
        if (string.IsNullOrWhiteSpace(_name.Text) || _name.Text == _suggested)
            _name.Text = _suggested = value.Length > 200 ? value[..200] : value;
    }

    private async void PickFolder(object sender, RoutedEventArgs args)
    {
        if (_busy) return;
        _pick.IsEnabled = false;
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null || !_fields.IsLoaded || SelectedSource is not null) return;
            _path.Text = folder.Path;
            ToolTipService.SetToolTip(_path, folder.Path);
            SuggestName(folder.Name);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"选择文件夹失败（{ex.GetType().Name}）");
            Error("无法打开目录选择器，请检查访问权限。");
        }
        finally { _pick.IsEnabled = true; }
    }

    private void UpdateMode()
    {
        if (_mode.SelectedIndex < 0) return;
        var mode = Modes[_mode.SelectedIndex];
        _anchors.Visibility = mode == LibraryScanMode.Nfo ? Visibility.Collapsed : Visibility.Visible;
        _hint.Text = mode switch
        {
            LibraryScanMode.Nfo => "读取 tvshow.nfo、season.nfo 和单集 NFO，保留媒体库已有的元数据。",
            LibraryScanMode.Anchor => "以封面文件定位番剧，不读取 NFO。没有封面时，按视频和季目录结构识别。",
            _ => "逐个目录优先读取 NFO，其余目录按封面和视频结构识别。",
        };
    }

    private void Error(string message)
    {
        _error.Text = message;
        _error.Visibility = Visibility.Visible;
        _scroll.UpdateLayout();
        _error.StartBringIntoView();
    }

    internal async void Save(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        if (_busy || !_fields.IsLoaded) return;
        var deferral = args.GetDeferral();
        _scroll.IsEnabled = false;
        _busy = true;
        try
        {
            var name = _name.Text.Trim();
            var source = SelectedSource;
            // 显示时才解码。来自文件浏览器的挂载路径须原样送回，避免百分号二次解码。
            var path = _browserPath ?? _path.Text.Trim();
            var mode = Modes[_mode.SelectedIndex];
            var anchors = mode == LibraryScanMode.Nfo
                ? _original?.AnchorFilenames ?? LibraryScanTarget.DefaultAnchors.Split(',')
                : _anchors.Text.Split([',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (name.Length == 0) { Error("请填写库名称。"); return; }
            if (_original is null && path.Length == 0) { Error("请先选择扫描目录。"); return; }
            Saved = await Task.Run(() => _original is not null ? _original.Edit(name, mode, anchors) :
                source is null || source.Kind == MediaSourceKind.Local && _browserPath is not null
                    ? LibraryScanTarget.AddLocal(path, name, mode, anchors)
                    : LibraryScanTarget.Add(source, path, name, mode, anchors));
            args.Cancel = false;
        }
        catch (InvalidOperationException)
        {
            Error("该目录与已有库重叠，或影视源已变更。请检查库列表和扫描目录。");
        }
        catch (ArgumentException)
        {
            Error("检查目录和封面文件名。最多 32 项，仅支持 JPG、JPEG、PNG 或 WebP 文件名。");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"保存刮削库失败（{ex.GetType().Name}）");
            Error("未能保存，请检查目录权限和影视源连接。");
        }
        finally
        {
            _busy = false;
            _scroll.IsEnabled = true;
            deferral.Complete();
        }
    }
}
