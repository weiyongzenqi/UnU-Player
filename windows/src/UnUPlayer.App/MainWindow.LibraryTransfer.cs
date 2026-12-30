using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using Windows.Storage.Pickers;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private bool _libraryTransferBusy;

    private void ExportLibraryButton_Click(object sender, RoutedEventArgs e) => _ = ExportLibraryAsync();

    private void ImportLibraryButton_Click(object sender, RoutedEventArgs e) => _ = ImportLibraryAsync();

    private void SetLibraryTransferStatus(string text)
    {
        if (_disposed) return;
        if (_uiQueue.HasThreadAccess) LibraryTransferStatusText.Text = text;
        else _uiQueue.TryEnqueue(() => { if (!_disposed) LibraryTransferStatusText.Text = text; });
    }

    private async Task ExportLibraryAsync()
    {
        if (_libraryTransferBusy || _disposed) return;
        try
        {
            var libraries = await Task.Run(LibraryExporter.ListExportableLibraries);
            if (_disposed) return;
            if (libraries.Count == 0)
            {
                SetLibraryTransferStatus("没有可导出的 WebDAV / SMB 媒体库，请先添加刮削库。");
                return;
            }
            var libraryCombo = new ComboBox { Header = "媒体库", HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var item in libraries)
            {
                var label = item.Kind == MediaSourceKind.WebDav ? "WebDAV" : "SMB";
                libraryCombo.Items.Add($"{item.Name}（{label}）");
            }
            libraryCombo.SelectedIndex = 0;
            var includePassword = new CheckBox { Content = "带入连接密码（使用迁移口令加密，目标设备导入时需要再次输入）" };
            var passwordBox = new PasswordBox
            {
                Header = $"迁移口令（至少 {LibraryExportCrypto.MinPasswordLength} 个字符）",
                Visibility = Visibility.Collapsed,
            };
            var confirmBox = new PasswordBox { Header = "再次输入迁移口令", Visibility = Visibility.Collapsed };
            var includeImages = new CheckBox { Content = "包含图片（季照 / 头图 / 集照）", IsChecked = false };
            var includePlayback = new CheckBox { Content = "播放进度（各集看到哪、续播点）", IsChecked = true };
            var includeOverrides = new CheckBox { Content = "本部设置（每部弹幕 / 字幕 / 音轨覆盖）", IsChecked = true };
            var includeBlocked = new CheckBox
            {
                Content = "屏蔽列表（已屏蔽/删除的番剧路径，防止扫描重新入库）",
                IsChecked = true,
            };
            var panel = new StackPanel { Spacing = 8, MinWidth = 420 };
            panel.Children.Add(libraryCombo);
            panel.Children.Add(includePassword);
            panel.Children.Add(passwordBox);
            panel.Children.Add(confirmBox);
            panel.Children.Add(includeImages);
            panel.Children.Add(includePlayback);
            panel.Children.Add(includeOverrides);
            panel.Children.Add(includeBlocked);
            var dialog = new ContentDialog
            {
                Title = "导出媒体库",
                Content = new ScrollViewer { Content = panel, MaxHeight = 520 },
                PrimaryButtonText = "选择保存位置",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
            };
            void Validate()
            {
                dialog.IsPrimaryButtonEnabled = includePassword.IsChecked != true ||
                    (passwordBox.Password.Length >= LibraryExportCrypto.MinPasswordLength &&
                     passwordBox.Password == confirmBox.Password);
            }
            includePassword.Checked += (_, _) =>
            {
                passwordBox.Visibility = Visibility.Visible;
                confirmBox.Visibility = Visibility.Visible;
                Validate();
            };
            includePassword.Unchecked += (_, _) =>
            {
                passwordBox.Visibility = Visibility.Collapsed;
                confirmBox.Visibility = Visibility.Collapsed;
                Validate();
            };
            passwordBox.PasswordChanged += (_, _) => Validate();
            confirmBox.PasswordChanged += (_, _) => Validate();
            Validate();
            dialog.XamlRoot = RootGrid.XamlRoot;
            dialog.RequestedTheme = RootGrid.RequestedTheme;
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            var selectedIndex = Math.Clamp(libraryCombo.SelectedIndex, 0, libraries.Count - 1);
            var target = libraries[selectedIndex];
            var options = new LibraryExportOptions(
                IncludePassword: includePassword.IsChecked == true,
                ExportPassword: includePassword.IsChecked == true ? passwordBox.Password : null,
                IncludeImages: includeImages.IsChecked == true,
                IncludePlayback: includePlayback.IsChecked == true,
                IncludeOverrides: includeOverrides.IsChecked == true,
                IncludeBlocked: includeBlocked.IsChecked == true);
            var picker = new FileSavePicker
            {
                SuggestedFileName =
                    $"UnU-Library-{SanitizeTransferFileName(target.Name)}-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}",
            };
            picker.FileTypeChoices.Add("媒体库导出包", new List<string> { ".zip" });
            WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
            var file = await picker.PickSaveFileAsync();
            if (file is null || string.IsNullOrWhiteSpace(file.Path)) return;
            _libraryTransferBusy = true;
            SetLibraryTransferStatus("正在导出媒体库…");
            try
            {
                var destination = file.Path;
                var result = await Task.Run(() => LibraryExporter.ExportToFile(
                    target, options, destination, AppPaths.LibraryPosterCacheDir, AppPaths.DataRoot));
                SetLibraryTransferStatus(
                    $"媒体库已导出：{result.Shows} 部番剧，{result.Episodes} 集，{result.Images} 张图片。");
                AppLog.Info(
                    $"导出媒体库: {target.Name} shows={result.Shows} episodes={result.Episodes} images={result.Images}");
            }
            catch (Exception ex)
            {
                SetLibraryTransferStatus($"媒体库导出失败：{ex.Message}");
                AppLog.Warn($"导出媒体库失败: {ex.GetType().Name}");
            }
            finally
            {
                _libraryTransferBusy = false;
            }
        }
        catch (Exception ex)
        {
            SetLibraryTransferStatus($"媒体库导出失败：{ex.Message}");
            AppLog.Warn($"导出媒体库失败: {ex.GetType().Name}");
        }
    }

    private async Task ImportLibraryAsync()
    {
        if (_libraryTransferBusy || _disposed) return;
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".zip");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
            var file = await picker.PickSingleFileAsync();
            if (file is null || string.IsNullOrWhiteSpace(file.Path)) return;
            _libraryTransferBusy = true;
            SetLibraryTransferStatus("正在读取导入文件…");
            LibraryImportPreview preview;
            HashSet<string> existingNames;
            try
            {
                var zipPath = file.Path;
                preview = await Task.Run(() => LibraryImporter.ReadPreview(zipPath));
                existingNames = await Task.Run(() => LibraryScanTarget.Load()
                    .Select(target => target.Name.Trim())
                    .ToHashSet(StringComparer.OrdinalIgnoreCase));
            }
            catch (Exception ex)
            {
                SetLibraryTransferStatus($"媒体库导入失败：{ex.Message}");
                AppLog.Warn($"读取媒体库导入包失败: {ex.GetType().Name}");
                return;
            }
            finally
            {
                _libraryTransferBusy = false;
            }

            var data = preview.Data;
            var candidate = preview.Candidate;
            var reuse = candidate.Reuse;
            var create = candidate.Create;
            var edit = create?.Edit;
            var nameBox = new TextBox
            {
                Header = "媒体库名称",
                Text = data.Library?.Name ?? string.Empty,
                MaxLength = 200,
            };
            var conflictText = new TextBlock
            {
                Text = "已存在同名媒体库，请换一个名称后再导入",
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.OrangeRed),
                Visibility = Visibility.Collapsed,
                FontSize = 12,
            };
            var rootSuffix = string.IsNullOrWhiteSpace(data.Library?.RootPath)
                ? string.Empty : $"，根目录 {data.Library!.RootPath}";
            var summaryText = new TextBlock
            {
                Text = $"包含 {data.Shows?.Count ?? 0} 部番剧{rootSuffix}",
                FontSize = 12.5,
                Opacity = 0.75,
                TextWrapping = TextWrapping.Wrap,
            };
            var panel = new StackPanel { Spacing = 8, MinWidth = 440 };
            panel.Children.Add(summaryText);
            CheckBox? reuseCheck = null;
            if (reuse is not null && create is not null)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = "检测到同一端点已有连接，但账号配置不同。请选择本次导入如何使用连接。",
                    FontSize = 12.5,
                    Opacity = 0.75,
                    TextWrapping = TextWrapping.Wrap,
                });
                reuseCheck = new CheckBox
                {
                    Content = $"复用现有连接：{reuse.Name}（{reuse.Type}）",
                    IsChecked = true,
                };
                panel.Children.Add(reuseCheck);
            }
            else if (reuse is not null)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = $"将复用现有连接：{reuse.Name}（{reuse.Type}）",
                    FontSize = 12.5,
                    Opacity = 0.75,
                    TextWrapping = TextWrapping.Wrap,
                });
            }
            if (create is not null)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = $"将新建连接（{create.Type}）",
                    FontSize = 12.5,
                    Opacity = 0.75,
                    TextWrapping = TextWrapping.Wrap,
                });
            }
            var connectionFields = new StackPanel { Spacing = 8 };
            panel.Children.Add(connectionFields);
            panel.Children.Add(nameBox);
            panel.Children.Add(conflictText);
            var includeImages = new CheckBox
            {
                Content = "包含图片（还原本地缓存图：季照 / 头图 / 集照）",
                IsChecked = false,
            };
            var includePlayback = new CheckBox { Content = "播放进度（各集看到哪、续播点）", IsChecked = true };
            var includeOverrides = new CheckBox
            {
                Content = "本部设置（每部弹幕 / 字幕 / 音轨覆盖）",
                IsChecked = true,
            };
            var includeBlocked = new CheckBox
            {
                Content = "屏蔽列表（已屏蔽/删除的番剧路径）",
                IsChecked = true,
            };
            var scanAfterImport = new CheckBox
            {
                Content = "导入后扫描验证（导入完成立即扫描一次）",
                IsChecked = false,
            };
            panel.Children.Add(includeImages);
            panel.Children.Add(includePlayback);
            panel.Children.Add(includeOverrides);
            panel.Children.Add(includeBlocked);
            panel.Children.Add(scanAfterImport);

            TextBox? connNameBox = null;
            TextBox? baseUrlBox = null;
            TextBox? hostBox = null;
            TextBox? portBox = null;
            TextBox? shareBox = null;
            TextBox? userBox = null;
            PasswordBox? connPasswordBox = null;
            PasswordBox? migrationPasswordBox = null;
            CheckBox? cleartextConfirm = null;
            var dialog = new ContentDialog
            {
                Title = "导入媒体库",
                Content = new ScrollViewer { Content = panel, MaxHeight = 560 },
                PrimaryButtonText = "开始导入",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
            };

            bool IsCreating() => create is not null && reuseCheck?.IsChecked != true;

            void RefreshValidation()
            {
                var name = nameBox.Text.Trim();
                var conflict = name.Length > 0 && existingNames.Contains(name);
                conflictText.Visibility = conflict ? Visibility.Visible : Visibility.Collapsed;
                var creating = IsCreating();
                var protectedPassword = creating && create?.PasswordProtected == true;
                var typedPassword = creating ? connPasswordBox?.Password ?? string.Empty : string.Empty;
                var migrationOk = !protectedPassword || typedPassword.Length > 0 ||
                    (migrationPasswordBox?.Password.Length ?? 0) >= LibraryExportCrypto.MinPasswordLength;
                var cleartextOk = true;
                if (creating && edit?.Type == "WEBDAV" && cleartextConfirm is { Visibility: Visibility.Visible })
                    cleartextOk = cleartextConfirm.IsChecked == true;
                dialog.IsPrimaryButtonEnabled = name.Length > 0 && name.Length <= 200 && !conflict &&
                    migrationOk && cleartextOk;
            }

            void UpdateCleartextVisibility()
            {
                if (cleartextConfirm is null || baseUrlBox is null) return;
                cleartextConfirm.Visibility =
                    baseUrlBox.Text.Trim().StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                        ? Visibility.Visible : Visibility.Collapsed;
                RefreshValidation();
            }

            void BuildConnectionFields()
            {
                connectionFields.Children.Clear();
                if (edit is null) return;
                connNameBox = new TextBox { Header = "连接名称", Text = edit.Name, MaxLength = 200 };
                connectionFields.Children.Add(connNameBox);
                if (edit.Type == "WEBDAV")
                {
                    baseUrlBox = new TextBox { Header = "地址", Text = edit.BaseUrl ?? string.Empty };
                    connectionFields.Children.Add(baseUrlBox);
                    cleartextConfirm = new CheckBox
                    {
                        Content = "我确认使用 HTTP 明文传输连接",
                        Visibility = Visibility.Collapsed,
                    };
                    connectionFields.Children.Add(cleartextConfirm);
                    baseUrlBox.TextChanged += (_, _) => UpdateCleartextVisibility();
                    cleartextConfirm.Checked += (_, _) => RefreshValidation();
                    cleartextConfirm.Unchecked += (_, _) => RefreshValidation();
                }
                else
                {
                    hostBox = new TextBox { Header = "主机", Text = edit.Host ?? string.Empty };
                    portBox = new TextBox { Header = "端口", Text = edit.Port.ToString(), MaxLength = 5 };
                    shareBox = new TextBox { Header = "共享名", Text = edit.Share ?? string.Empty };
                    connectionFields.Children.Add(hostBox);
                    connectionFields.Children.Add(portBox);
                    connectionFields.Children.Add(shareBox);
                }
                userBox = new TextBox { Header = "用户名", Text = edit.Username };
                connPasswordBox = new PasswordBox
                {
                    Header = "密码（留空则不填）",
                    Password = edit.Password,
                    MaxLength = 4096,
                };
                connectionFields.Children.Add(userBox);
                connectionFields.Children.Add(connPasswordBox);
                migrationPasswordBox = new PasswordBox
                {
                    Header = "迁移口令（手动填写连接密码时可留空）",
                    Visibility = Visibility.Collapsed,
                };
                connectionFields.Children.Add(migrationPasswordBox);
                connPasswordBox.PasswordChanged += (_, _) => RefreshValidation();
                migrationPasswordBox.PasswordChanged += (_, _) => RefreshValidation();
            }

            void UpdateMode()
            {
                var creating = IsCreating();
                connectionFields.Visibility = creating ? Visibility.Visible : Visibility.Collapsed;
                if (migrationPasswordBox is not null)
                {
                    migrationPasswordBox.Visibility = creating && create?.PasswordProtected == true
                        ? Visibility.Visible : Visibility.Collapsed;
                }
                if (creating) UpdateCleartextVisibility();
                RefreshValidation();
            }

            BuildConnectionFields();
            if (reuseCheck is not null)
            {
                reuseCheck.Checked += (_, _) => UpdateMode();
                reuseCheck.Unchecked += (_, _) => UpdateMode();
            }
            nameBox.TextChanged += (_, _) => RefreshValidation();
            UpdateMode();
            dialog.XamlRoot = RootGrid.XamlRoot;
            dialog.RequestedTheme = RootGrid.RequestedTheme;
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            if (edit is null && create is not null) return;

            var targetName = nameBox.Text.Trim();
            LibraryImportConnectionDecision decision;
            if (reuse is not null && (create is null || reuseCheck?.IsChecked == true))
            {
                decision = new ReuseLibraryConnection(reuse.ConnectionId);
            }
            else
            {
                if (edit is null) return;
                var edited = new LibraryImportConnectionEdit(
                    edit.Type,
                    connNameBox?.Text.Trim() ?? edit.Name,
                    edit.Type == "WEBDAV" ? baseUrlBox?.Text.Trim() : null,
                    edit.Type == "SMB" ? hostBox?.Text.Trim() : null,
                    edit.Type == "SMB" && int.TryParse(portBox?.Text.Trim(), out var parsedPort)
                        ? parsedPort : edit.Port,
                    edit.Type == "SMB" ? shareBox?.Text.Trim() : null,
                    edit.Domain,
                    edit.RequireEncryption,
                    userBox?.Text.Trim() ?? edit.Username,
                    connPasswordBox?.Password ?? string.Empty,
                    edit.Type == "WEBDAV" && cleartextConfirm?.IsChecked == true);
                decision = new CreateLibraryConnection(edited);
            }
            var migrationPassword = migrationPasswordBox?.Password;
            var options = new LibraryImportOptions(
                IncludeImages: includeImages.IsChecked == true,
                IncludePlayback: includePlayback.IsChecked == true,
                IncludeOverrides: includeOverrides.IsChecked == true,
                IncludeBlocked: includeBlocked.IsChecked == true,
                ScanAfterImport: scanAfterImport.IsChecked == true);
            _libraryTransferBusy = true;
            SetLibraryTransferStatus("正在导入媒体库…");
            try
            {
                var request = new LibraryImportRequest(
                    targetName, decision,
                    string.IsNullOrEmpty(migrationPassword) ? null : migrationPassword, options);
                var outcome = await Task.Run(() => LibraryImporter.Import(
                    preview, request, posterCacheDir: AppPaths.LibraryPosterCacheDir));
                var summary = $"媒体库已导入「{targetName}」：{outcome.Shows} 部番剧，{outcome.Episodes} 集";
                if (outcome.PlaybackFailed) summary += "；播放进度导入失败";
                else if (outcome.PlaybackImported > 0) summary += $"；播放进度 {outcome.PlaybackImported} 条";
                if (outcome.ImagesFailed) summary += "；图片还原失败";
                else if (outcome.ImagesRestored > 0) summary += $"；图片 {outcome.ImagesRestored} 张";
                SetLibraryTransferStatus(summary + "。");
                AppLog.Info(
                    $"导入媒体库: {targetName} shows={outcome.Shows} episodes={outcome.Episodes} " +
                    $"images={outcome.ImagesRestored} playback={outcome.PlaybackImported}");
                _ = RefreshBlockedShowsAsync();
                if (options.ScanAfterImport && !_libraryScanning && _libraryLocalRemoving == 0 && !_disposed)
                {
                    Navigate("library");
                    LibraryWall.FocusLibrary(outcome.Target);
                    await ScanLibraryAsync(outcome.Target);
                }
                else
                {
                    await RefreshLibraryAsync();
                }
            }
            catch (Exception ex)
            {
                SetLibraryTransferStatus($"媒体库导入失败：{ex.Message}");
                AppLog.Warn($"导入媒体库失败: {ex.GetType().Name}");
            }
            finally
            {
                _libraryTransferBusy = false;
            }
        }
        catch (Exception ex)
        {
            SetLibraryTransferStatus($"媒体库导入失败：{ex.Message}");
            AppLog.Warn($"导入媒体库失败: {ex.GetType().Name}");
        }
    }

    private static string SanitizeTransferFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name
            .Select(ch => invalid.Contains(ch) || ch == '/' || ch == '\\' ? '_' : ch)
            .ToArray()).Trim();
        if (cleaned.Length == 0) cleaned = "library";
        return cleaned.Length > 40 ? cleaned[..40] : cleaned;
    }
}
