using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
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
    private readonly List<Button> _presetButtons = [];
    private readonly List<Button> _accentSwatches = [];
    private readonly List<Button> _accent2Swatches = [];
    private readonly List<Button> _backgroundSwatches = [];
    // ---------------- 主题 ----------------

    private void BuildPresetCards()
    {
        _presetButtons.Clear();
        PresetGrid.Children.Clear();
        for (var i = 0; i < ThemePresets.All.Count; i++)
        {
            var preset = ThemePresets.All[i];
            var accent = ThemePresets.ParseColor(preset.Accent);
            var accent2 = ThemePresets.ParseColor(preset.Accent2);
            var card = new Button
            {
                Tag = preset.Id,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Top,
                Padding = new Thickness(12),
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
            };
            var stack = new StackPanel { Spacing = 5 };
            var swatchBar = new Border
            {
                Height = 5,
                CornerRadius = new CornerRadius(3),
                Background = new LinearGradientBrush
                {
                    StartPoint = new Windows.Foundation.Point(0, 0),
                    EndPoint = new Windows.Foundation.Point(1, 0),
                    GradientStops =
                    {
                        new GradientStop { Color = accent, Offset = 0 },
                        new GradientStop { Color = accent2, Offset = 1 },
                    },
                },
            };
            stack.Children.Add(swatchBar);
            stack.Children.Add(new TextBlock
            {
                Text = preset.Id == ThemePresets.DefaultId ? $"{preset.Name} · 默认" : preset.Name,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            stack.Children.Add(new TextBlock
            {
                Text = preset.Description,
                FontSize = 10.5,
                Opacity = 0.65,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
            });
            card.Content = stack;
            card.Click += PresetCard_Click;
            Grid.SetRow(card, i / 3);
            Grid.SetColumn(card, i % 3);
            PresetGrid.Children.Add(card);
            _presetButtons.Add(card);
        }
    }

    private void BuildSwatches(StackPanel panel, IReadOnlyList<string> colors, List<Button> target, string kind)
    {
        panel.Children.Clear();
        target.Clear();
        foreach (var hex in colors)
        {
            var button = new Button
            {
                Width = 24,
                Height = 24,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(ThemePresets.ParseColor(hex)),
                BorderBrush = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(2),
                Tag = hex,
            };
            ToolTipService.SetToolTip(button, hex);
            RoutedEventHandler handler = kind switch
            {
                "accent2" => Accent2Swatch_Click,
                "bg" => BackgroundSwatch_Click,
                _ => AccentSwatch_Click,
            };
            button.Click += handler;
            panel.Children.Add(button);
            target.Add(button);
        }
    }

    private void BuildTopNav()
    {
        TopNavPanel.Children.Clear();
        _topNavButtons.Clear();
        var items = new (string Key, string Label, string Icon)[]
        {
            ("sources", "影视源", "\uE8B7"), ("library", "番剧", "\uE8B2"),
            ("schedule", "时间表", "\uE787"), ("recent", "最近播放", "\uE81C"),
            ("settings", "设置", "\uE713"),
        };
        foreach (var (key, label, icon) in items)
        {
            _navButtons[key].Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 12,
                Children =
                {
                    new FontIcon { Glyph = icon, FontSize = 17, VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = label, FontSize = 14, VerticalAlignment = VerticalAlignment.Center },
                },
            };
            var button = new Button
            {
                Tag = key,
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 7,
                    Children =
                    {
                        new FontIcon { Glyph = icon, FontSize = 15, VerticalAlignment = VerticalAlignment.Center },
                        new TextBlock { Text = label, FontSize = 13, VerticalAlignment = VerticalAlignment.Center },
                    },
                },
                Padding = new Thickness(11, 6, 11, 6),
                CornerRadius = new CornerRadius(7),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
            ToolTipService.SetToolTip(button, label);
            button.Click += Nav_Click;
            TopNavPanel.Children.Add(button);
            _topNavButtons.Add((key, button));
        }
    }

    private void PresetCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        var preset = ThemePresets.Find(id);
        SettingsStore.Current.Theme = preset.ToSettings();
        ThemeIoStatusText.Text = string.Empty;
        OnThemeCustomized();
        AppLog.Info($"切换主题预设: {preset.Name}");
    }

    private void AccentSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string hex }) return;
        SettingsStore.Current.Theme.Accent = hex;
        SettingsStore.Current.Theme.PresetId = "custom";
        OnThemeCustomized();
    }

    private void Accent2Swatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string hex }) return;
        SettingsStore.Current.Theme.Accent2 = hex;
        SettingsStore.Current.Theme.PresetId = "custom";
        OnThemeCustomized();
    }

    private void BackgroundSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string hex }) return;
        SettingsStore.Current.Theme.Background = hex;
        SettingsStore.Current.Theme.PresetId = "custom";
        OnThemeCustomized();
    }

    private void BackgroundColorPicker_ColorChanged(ColorPicker sender, ColorChangedEventArgs args)
    {
        if (_syncingUi) return;
        var hex = args.NewColor.ToStringHex();
        if (string.Equals(hex, SettingsStore.Current.Theme.Background, StringComparison.OrdinalIgnoreCase)) return;
        SettingsStore.Current.Theme.Background = hex;
        SettingsStore.Current.Theme.PresetId = "custom";
        OnThemeCustomized();
    }

    private void OnThemeCustomized()
    {
        SettingsStore.RequestSave();
        SyncSettingsUi(includeCredentials: false);
        ApplyTheme();
        if (_currentPage == "sources") RenderSourceList();
        if (_currentPage == "recent") RefreshRecentList();
        App.Instance.NotifyThemeChanged();
    }

    /// <summary>播放器关闭/记录更新后，如果最近播放页正在显示则刷新列表。</summary>
    public void RefreshRecentIfVisible()
    {
        if (_disposed || ShellDeferred) return;
        if (_currentPage == "recent") DispatcherQueue.TryEnqueue(RefreshRecentList);
        if (_currentPage == "sources") DispatcherQueue.TryEnqueue(RefreshBrowserProgress);
        if (_currentPage == "library") DispatcherQueue.TryEnqueue(RefreshLibraryProgress);
        if (_currentPage == "schedule") DispatcherQueue.TryEnqueue(() =>
        {
            if (IsSchedulePageActive() && _scheduleDetailLocalShow is { } show &&
                ScheduleDetailLocalEpisodesPanel.ItemsSource is List<LibraryEpisodeItem> items)
                ApplyDetailProgress(show, items);
        });
    }

    private void ModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi) return;
        var value = SelectedTag(ModeCombo, "dark");
        var theme = SettingsStore.Current.Theme;
        theme.Mode = value;
        if (value is "dark" or "light")
        {
            var wantLight = value == "light";
            var bg = ThemePresets.ParseColor(theme.Background);
            var bgIsLight = Luminance(bg) > 0.55;
            if (wantLight != bgIsLight)
            {
                theme.Background = wantLight ? "#F3F7FD" : "#0B0D12";
            }
            theme.PresetId = "custom";
        }
        OnThemeCustomized();
    }

    private void MaterialCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi) return;
        SettingsStore.Current.Theme.Material = SelectedTag(MaterialCombo, "mica");
        SettingsStore.Current.Theme.PresetId = "custom";
        OnThemeCustomized();
    }

    private void DensityCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi) return;
        SettingsStore.Current.Theme.Density = SelectedTag(DensityCombo, "standard");
        SettingsStore.Current.Theme.PresetId = "custom";
        OnThemeCustomized();
    }

    private void CardStyleCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi) return;
        SettingsStore.Current.Theme.Card = SelectedTag(CardStyleCombo, "soft");
        SettingsStore.Current.Theme.PresetId = "custom";
        OnThemeCustomized();
    }

    private void ThemeOptionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi || sender is not ComboBox combo || combo.Tag is not string key) return;
        var theme = SettingsStore.Current.Theme;
        var value = SelectedTag(combo, string.Empty);
        switch (key)
        {
            case "nav": theme.Nav = value; break;
            case "font": theme.Font = value; break;
            case "motion": theme.Motion = value; break;
            case "player": theme.Player = value; break;
            default: return;
        }
        theme.PresetId = "custom";
        OnThemeCustomized();
    }

    private void GlassSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingUi) return;
        SettingsStore.Current.Theme.Glass = (int)Math.Round(e.NewValue);
        GlassValueText.Text = SettingsStore.Current.Theme.Glass.ToString();
        SettingsStore.Current.Theme.PresetId = "custom";
        OnThemeCustomized();
    }

    private void RadiusSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingUi) return;
        SettingsStore.Current.Theme.Radius = Math.Round(e.NewValue);
        RadiusValueText.Text = SettingsStore.Current.Theme.Radius.ToString("0");
        SettingsStore.Current.Theme.PresetId = "custom";
        OnThemeCustomized();
    }

    private void ApplyTheme()
    {
        SettingsStore.Current.Theme.Normalize();
        var theme = SettingsStore.Current.Theme;
        var requested = theme.Mode switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        RootGrid.RequestedTheme = requested;

        var systemLight = Application.Current.RequestedTheme == ApplicationTheme.Light;
        var isLight = theme.Mode switch
        {
            "light" => true,
            "dark" => false,
            _ => systemLight,
        };

        var bgHex = theme.Background;
        if (theme.Mode == "system")
        {
            bgHex = isLight ? "#F3F7FD" : "#0B0D12";
        }
        else if (isLight != (Luminance(ThemePresets.ParseColor(bgHex)) > 0.55))
        {
            bgHex = isLight ? "#F3F7FD" : "#0B0D12";
        }

        var bg = ThemePresets.ParseColor(bgHex);
        var accent = ThemePresets.ParseColor(theme.Accent);
        var accent2 = ThemePresets.ParseColor(theme.Accent2);
        _accentColor = accent;
        _accent2Color = accent2;

        var text = isLight ? ThemePresets.ParseColor("#141820") : ThemePresets.ParseColor("#F4F7FF");
        var dim = isLight ? ThemePresets.ParseColor("#5B6577") : ThemePresets.ParseColor("#A7B0C2");
        _textColor = text;
        _themeDimColor = dim;

        var white = Colors.White;
        var black = Colors.Black;
        var surface1 = isLight ? ThemePresets.Blend(bg, white, 0.55) : ThemePresets.Blend(bg, white, 0.05);
        var surface2 = isLight ? ThemePresets.Blend(bg, white, 0.80) : ThemePresets.Blend(bg, white, 0.09);
        var surface3 = isLight ? ThemePresets.Blend(bg, white, 0.92) : ThemePresets.Blend(bg, white, 0.13);
        var stroke = isLight ? ThemePresets.Blend(bg, black, 0.12) : ThemePresets.Blend(bg, white, 0.15);

        var translucent = theme.Material is "mica" or "acrylic" or "gradient";
        var overlayAlpha = translucent
            ? (byte)Math.Clamp(255 * (0.92 - theme.Glass * 0.0045), 96, 245)
            : (byte)255;
        var surfaceAlpha = translucent ? (byte)Math.Clamp(overlayAlpha - 10, 80, 240) : (byte)255;
        var cardAlpha = theme.Card == "glass"
            ? (byte)Math.Clamp(overlayAlpha - 70, 70, 200)
            : theme.Card == "outline"
                ? (byte)Math.Clamp(overlayAlpha - 35, 90, 230)
                : surfaceAlpha;
        _themeCardColor = theme.Card == "outline"
            ? Colors.Transparent
            : ThemePresets.WithAlpha(cardHex(surface2), cardAlpha);
        _themeSurface2Color = surface2;
        _themeSurface3Color = surface3;
        _themeStrokeColor = stroke;

        // 窗口背景：Mica/Acrylic 走系统 backdrop，盖一层带透明度的品牌底色；渐变模式自绘渐变。
        var osBuild = Environment.OSVersion.Version.Build;
        try
        {
            if (osBuild >= 22000 && theme.Material == "mica")
            {
                SystemBackdrop = new MicaBackdrop();
            }
            else if (osBuild >= 22000 && theme.Material == "acrylic")
            {
                SystemBackdrop = new DesktopAcrylicBackdrop();
            }
            else
            {
                SystemBackdrop = null;
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"设置系统 backdrop 失败，回退纯色: {ex.Message}");
            SystemBackdrop = null;
        }

        if (theme.Material == "gradient")
        {
            var grad = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0),
                EndPoint = new Windows.Foundation.Point(1, 1),
                GradientStops =
                {
                    new GradientStop { Color = bg, Offset = 0 },
                    new GradientStop { Color = ThemePresets.Blend(bg, accent, 0.22), Offset = 1 },
                },
            };
            RootGrid.Background = grad;
        }
        else
        {
            RootGrid.Background = new SolidColorBrush(ThemePresets.WithAlpha(bgHex, overlayAlpha));
        }

        SidebarBorder.Background = new SolidColorBrush(ThemePresets.WithAlpha(
            isLight ? "#FFFFFF" : ThemePresets.Blend(bg, white, 0.05).ToStringHex(), (byte)Math.Clamp(overlayAlpha - 15, 80, 235)));
        SidebarBorder.BorderBrush = new SolidColorBrush(stroke);

        BrandMark.Background = new SolidColorBrush(Colors.Transparent);

        var radius = new CornerRadius(theme.Radius);
        var innerRadius = new CornerRadius(Math.Clamp(theme.Radius * 0.72, 4, 16));
        foreach (var presetButton in _presetButtons) presetButton.CornerRadius = innerRadius;
        var cardPadding = theme.Density switch { "compact" => 16, "relaxed" => 28, _ => 22 };
        var cardBackground = theme.Card == "outline"
            ? Colors.Transparent
            : ThemePresets.WithAlpha(cardHex(surface2), cardAlpha);
        foreach (var card in new[]
        {
            PlaceholderCard, ThemeCard, BehaviorCard, ScheduleSettingsCard, NetworkCard,
            IntegrationCard, SubtitleCard, PlaybackCard, DanmakuCard, LibraryCard, AniRssCard, GatewayCard, CacheCard,
            DiagnosticCard, SourcesCard, SourceBrowserCard, DisclaimerCard,
            LibraryCommunityCard,
        })
        {
            card.Padding = new Thickness(cardPadding);
            StyleCard(card, radius, cardBackground, stroke, theme.Card);
        }
        // 浮层保留实色背景，列表页的内边距由各自模板控制。
        StyleCard(WebDavFormCard, radius, surface2, stroke, theme.Card);
        StyleCard(WebDavCleartextCard, radius, surface2, stroke, theme.Card);
        StyleCard(MediaServerFormCard, radius, surface2, stroke, theme.Card);
        StyleCard(ScheduleDetailCard, radius, surface2, stroke, theme.Card);
        StyleCard(BrowserListCard, radius, cardBackground, stroke, theme.Card);
        StyleCard(RecentCard, radius, cardBackground, stroke, theme.Card);
        StyleCard(RecentHistoryCard, radius, cardBackground, stroke, theme.Card);
        StyleCard(ScheduleHeaderCard, radius, cardBackground, stroke, theme.Card);
        StyleCard(ScheduleListCard, radius, cardBackground, stroke, theme.Card);
        StyleCard(SmbFormCard, radius, surface2, stroke, theme.Card);
        TrayCard.Background = new SolidColorBrush(Colors.Transparent);
        TrayCard.BorderThickness = new Thickness(0);
        TrayCard.CornerRadius = innerRadius;
        TrayDivider.Background = new SolidColorBrush(stroke);
        foreach (var button in new[] { AddLocalFolderButton, AddWebDavButton, AddSmbButton, AddMediaServerButton })
        {
            button.CornerRadius = radius;
            button.Background = new SolidColorBrush(cardBackground);
            button.BorderBrush = new SolidColorBrush(stroke);
        }
        LocalFolderActionIcon.Foreground = MediaServerActionIcon.Foreground = new SolidColorBrush(accent);
        WebDavActionIcon.Foreground = SmbActionIcon.Foreground = new SolidColorBrush(accent2);
        StyleCard(MediaServerDetailCard, radius, surface2, stroke, theme.Card);
        LibraryWall.ApplyTheme(radius, cardBackground, stroke, accent, text, theme.Density);
        LibraryDetailView.CornerRadius = radius;
        LibraryDetailView.Background = new SolidColorBrush(ThemePresets.WithAlpha(cardHex(surface2), 0xF5));
        LibraryDetailView.BorderBrush = new SolidColorBrush(stroke);
        LibraryDetailHeaderCard.CornerRadius = innerRadius;
        LibraryDetailHeaderCard.Background = new SolidColorBrush(ThemePresets.WithAlpha(cardHex(surface2), 0x72));
        LibraryDetailEpisodesCard.CornerRadius = innerRadius;
        LibraryDetailEpisodesCard.Background = new SolidColorBrush(ThemePresets.WithAlpha(cardHex(surface2), 0x54));
        LibraryDetailEpisodesCard.BorderBrush = new SolidColorBrush(stroke);
        LibraryDetailInfoCard.Background = null;
        LibraryDetailInfoCard.BorderThickness = new Thickness(0);
        LibraryDetailPosterFrame.CornerRadius = innerRadius;
        LibraryDetailPosterFrame.Background = new SolidColorBrush(surface3);
        LibraryDetailBannerFade.Background = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0, 0),
            EndPoint = new Windows.Foundation.Point(1, 0),
            GradientStops =
            {
                new GradientStop { Color = ThemePresets.WithAlpha(cardHex(surface2), 0xE7), Offset = 0 },
                new GradientStop { Color = ThemePresets.WithAlpha(cardHex(surface2), 0xAC), Offset = 0.55 },
                new GradientStop { Color = ThemePresets.WithAlpha(cardHex(surface2), 0x28), Offset = 1 },
            },
        };
        LibraryDetailBottomFade.Background = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0, 0),
            EndPoint = new Windows.Foundation.Point(0, 1),
            GradientStops =
            {
                new GradientStop { Color = ThemePresets.WithAlpha(cardHex(surface2), 0x12), Offset = 0.20 },
                new GradientStop { Color = ThemePresets.WithAlpha(cardHex(surface2), 0x6A), Offset = 0.82 },
                new GradientStop { Color = ThemePresets.WithAlpha(cardHex(surface2), 0x70), Offset = 1 },
            },
        };
        SidebarBorder.CornerRadius = new CornerRadius(0);

        ApplyNavigationLayout();

        // 标题字体：仅作用于标题/大号文字，正文保持系统 UI 字体。
        var displayFont = theme.Font switch
        {
            "rounded" => new FontFamily("Microsoft YaHei UI"),
            "editorial" => new FontFamily("SimSun"),
            _ => new FontFamily("Segoe UI Variable Display"),
        };
        PlaceholderTitle.FontFamily = displayFont;
        BrandTitle.FontFamily = displayFont;
        ApplyDisplayFont(RootGrid, displayFont);

        UpdateTrayStatus();
        DataRootText.Foreground = new SolidColorBrush(dim);
        DisclaimerPage.Background = new SolidColorBrush(bg);
        DisclaimerAgreeHint.Foreground = new SolidColorBrush(accent);

        UpdatePresetButtonColors(isLight, surface2, surface3, stroke, accent, text);
        UpdateSwatchSelection(text);
        UpdateNavSelection();
        RefreshScheduleBadgeBrushes();
        ApplyScheduleTheme();
        StyleLibraryCommunityUi();
        if (LibraryCommunityOverlay.Visibility == Visibility.Visible) RenderLibraryCommunity();

        // 标题栏颜色跟随主题（标准标题栏也能和深色/浅色背景协调）
        try
        {
            var title = _appWindow.TitleBar;
            title.ButtonBackgroundColor = Colors.Transparent;
            title.ButtonInactiveBackgroundColor = Colors.Transparent;
            title.ButtonForegroundColor = text;
            title.ButtonInactiveForegroundColor = dim;
            title.ButtonHoverBackgroundColor = surface3;
            title.ButtonHoverForegroundColor = text;
            title.ButtonPressedBackgroundColor = stroke;
            title.ButtonPressedForegroundColor = text;
            if (!ExtendsContentIntoTitleBar)
            {
                // 标准标题栏下按钮底不能透明，否则深色标题栏右侧会露出系统浅色块。
                title.BackgroundColor = title.InactiveBackgroundColor = bg;
                title.ForegroundColor = text;
                title.InactiveForegroundColor = dim;
                title.ButtonBackgroundColor = title.ButtonInactiveBackgroundColor = bg;
                title.ButtonForegroundColor = text;
                title.ButtonInactiveForegroundColor = dim;
                title.ButtonHoverBackgroundColor = surface3;
                title.ButtonPressedBackgroundColor = stroke;
                title.ButtonHoverForegroundColor = text;
                title.ButtonPressedForegroundColor = text;
            }
        }
        catch
        {
            // 某些旧系统不支持自定义标题栏颜色，忽略。
        }

        static string cardHex(Windows.UI.Color c) =>
            $"#{c.R:X2}{c.G:X2}{c.B:X2}";
    }

    private void StyleCard(Border card, CornerRadius radius, Windows.UI.Color background, Windows.UI.Color stroke, string cardStyle)
    {
        card.CornerRadius = radius;
        card.Background = new SolidColorBrush(background);
        card.BorderBrush = new SolidColorBrush(stroke);
        card.BorderThickness = new Thickness(1);
    }

    private void UpdatePresetButtonColors(
        bool isLight, Windows.UI.Color surface2, Windows.UI.Color surface3, Windows.UI.Color stroke,
        Windows.UI.Color accent, Windows.UI.Color text)
    {
        var theme = SettingsStore.Current.Theme;
        var selectedId = ThemePresets.All.Any(p => p.Id == theme.PresetId) ? theme.PresetId : "";
        foreach (var button in _presetButtons)
        {
            var id = button.Tag as string ?? "";
            var selected = id == selectedId;
            button.Background = new SolidColorBrush(selected ? ThemePresets.Blend(surface3, accent, 0.10) : surface2);
            button.BorderBrush = new SolidColorBrush(selected ? accent : stroke);
            button.BorderThickness = new Thickness(selected ? 2 : 1);
            button.Foreground = new SolidColorBrush(text);
        }
    }

    private static int TransitionDuration() => !new Windows.UI.ViewManagement.UISettings().AnimationsEnabled ? 0
        : SettingsStore.Current.Theme.Motion switch
        {
            "subtle" => 110,
            "expressive" => 280,
            _ => 180,
        };

    private void ApplyPageTransition(FrameworkElement? target, double start = 0)
    {
        if (target is null) return;
        try
        {
            var durationMs = TransitionDuration();
            if (durationMs == 0)
            {
                target.Opacity = 1;
                return;
            }
            target.Opacity = start;
            var animation = new DoubleAnimation
            {
                From = start,
                To = 1,
                Duration = TimeSpan.FromMilliseconds(durationMs),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, "Opacity");
            var storyboard = new Storyboard();
            storyboard.Children.Add(animation);
            storyboard.Completed += (_, _) => target.Opacity = 1;
            storyboard.Begin();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"页面过渡动画失败: {ex.Message}");
            target.Opacity = 1;
        }
    }

    private static void ApplyDisplayFont(DependencyObject root, FontFamily family)
    {
        try
        {
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                // FontIcon 内部文本同样属于 TextBlock，替换字体会把图标字形变成乱码。
                if (child is IconElement) continue;
                if (child is TextBlock { FontSize: >= 15 } textBlock)
                {
                    textBlock.FontFamily = family;
                }
                ApplyDisplayFont(child, family);
            }
        }
        catch
        {
            // 视觉树尚未构建时忽略，关键标题已直接设置。
        }
    }

    private void ResetThemeButton_Click(object sender, RoutedEventArgs e)
    {
        SettingsStore.Current.Theme = ThemePresets.Find(ThemePresets.DefaultId).ToSettings();
        ThemeIoStatusText.Text = "已恢复默认主题：星夜 Mica";
        OnThemeCustomized();
    }

    private async void ImportThemeButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".json");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;
            var json = await FileIO.ReadTextAsync(file);
            if (!ThemeScheme.TryImportJson(json, SettingsStore.Current.Theme, out var imported, out var error))
            {
                ThemeIoStatusText.Text = $"导入失败: {error}";
                return;
            }
            SettingsStore.Current.Theme = imported!;
            OnThemeCustomized();
            ThemeIoStatusText.Text = $"已导入主题: {file.Name}";
            AppLog.Info($"导入主题方案: {file.Name}");
        }
        catch (Exception ex)
        {
            ThemeIoStatusText.Text = $"导入失败: {ex.Message}";
            AppLog.Error("导入主题方案失败", ex);
        }
    }

    private async void ExportThemeButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileSavePicker
            {
                SuggestedFileName = "unu-player-theme",
            };
            picker.FileTypeChoices.Add("JSON 主题方案", new List<string> { ".json" });
            WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
            var file = await picker.PickSaveFileAsync();
            if (file is null) return;
            var json = ThemeScheme.ExportJson(SettingsStore.Current.Theme);
            await FileIO.WriteTextAsync(file, json);
            ThemeIoStatusText.Text = $"主题已导出: {file.Path}";
            AppLog.Info($"导出主题方案: {file.Path}");
        }
        catch (Exception ex)
        {
            ThemeIoStatusText.Text = $"导出失败: {ex.Message}";
            AppLog.Error("导出主题方案失败", ex);
        }
    }

    private void UpdateSwatchSelection(Windows.UI.Color text)
    {
        var theme = SettingsStore.Current.Theme;
        UpdateSwatchGroup(_accentSwatches, theme.Accent, text);
        UpdateSwatchGroup(_accent2Swatches, theme.Accent2, text);
        UpdateSwatchGroup(_backgroundSwatches, theme.Background, text);
    }

    private static void UpdateSwatchGroup(List<Button> swatches, string selectedHex, Windows.UI.Color text)
    {
        foreach (var dot in swatches)
        {
            var selected = string.Equals(dot.Tag as string, selectedHex, StringComparison.OrdinalIgnoreCase);
            dot.BorderBrush = new SolidColorBrush(selected ? text : Colors.Transparent);
        }
    }

    private double _shellScale = 1;

    private void ApplyNavigationLayout()
    {
        if (_disposed) return;
        var theme = SettingsStore.Current.Theme;
        var narrow = RootGrid.ActualWidth is > 0 and < 840;
        var top = narrow || theme.Nav == "top";
        SidebarBorder.Visibility = top || _disclaimerActive ? Visibility.Collapsed : Visibility.Visible;
        SidebarColumn.Width = new GridLength(top || _disclaimerActive ? 0 : theme.Density switch
        {
            "compact" => 180, "relaxed" => 216, _ => 194,
        });
        MainArea.Padding = narrow ? new Thickness(14, 0, 14, 12) : theme.Density switch
        {
            "compact" => new Thickness(16, 0, 16, 14),
            "relaxed" => new Thickness(28, 0, 28, 22),
            _ => new Thickness(20, 0, 20, 18),
        };
        LayoutShellBar(top && !_disclaimerActive);
    }

    private void LayoutShellBar(bool top)
    {
        var padding = MainArea.Padding;
        var left = SidebarColumn.Width.Value + padding.Left;
        var width = Math.Max(0, RootGrid.ActualWidth - left - padding.Right);
        var extended = ExtendsContentIntoTitleBar;
        var title = _appWindow.TitleBar;
        _shellScale = RootGrid.XamlRoot?.RasterizationScale ?? 1;

        // 系统保留区按物理像素报告，减去已由侧栏和内容边距留出的空间。
        var leftInset = extended ? Math.Max(0, Math.Ceiling(title.LeftInset / _shellScale) - left) : 0;
        var rightInset = extended ? Math.Max(0, Math.Ceiling(title.RightInset / _shellScale) - padding.Right) : 0;
        // 窗口首次布局时系统可能还没有报告按钮尺寸，先为三个标准按钮留位。
        if (extended && title.LeftInset == 0 && title.RightInset == 0) rightInset = 138 - padding.Right;
        var captionHeight = extended ? Math.Max(32, Math.Ceiling(title.Height / _shellScale)) : 0;
        var navWidth = width - leftInset - rightInset - (extended ? 96 : 0);
        // 一行放不下五个图标和拖动区时，让导航独占第二行。
        var stacked = top && extended && navWidth < 208;
        if (stacked) navWidth = width;

        TopNavBar.Visibility = top ? Visibility.Visible : Visibility.Collapsed;
        ShellBar.RowDefinitions[1].Height = new GridLength(stacked ? 44 : 0);
        Grid.SetRow(TopNavBar, stacked ? 1 : 0);
        Grid.SetColumnSpan(TopNavBar, stacked ? 2 : 1);
        TopNavBar.Margin = new Thickness(stacked ? 0 : leftInset, 0, 0, 0);
        TopNavBar.MaxWidth = Math.Max(0, navWidth);
        foreach (var (_, button) in _topNavButtons)
        {
            if (button.Content is StackPanel group)
                group.Children[1].Visibility = navWidth < 486 ? Visibility.Collapsed : Visibility.Visible;
        }
        Grid.SetColumn(ShellDrag, stacked ? 0 : 1);
        Grid.SetColumnSpan(ShellDrag, stacked ? 2 : 1);
        ShellDrag.Margin = new Thickness(stacked || !top ? leftInset : 0, 0, rightInset, 0);
        ShellBar.Height = stacked ? captionHeight + 44 : top ? Math.Max(44, captionHeight) : Math.Max(8, captionHeight);
    }

    private void SourceActions_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var columns = e.NewSize.Width switch { < 320 => 1, < 680 => 2, _ => 4 };
        var grid = (Grid)sender;
        var rows = 4 / columns;
        while (grid.RowDefinitions.Count < rows)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        while (grid.RowDefinitions.Count > rows)
            grid.RowDefinitions.RemoveAt(grid.RowDefinitions.Count - 1);
        for (var i = 0; i < grid.Children.Count; i++)
        {
            var tile = (Button)grid.Children[i];
            Grid.SetRow(tile, i / columns);
            Grid.SetColumn(tile, i % columns * (4 / columns));
            Grid.SetColumnSpan(tile, 4 / columns);
        }
        grid.RowSpacing = columns == 4 ? 0 : 10;
    }

    private void UpdateNavSelection()
    {
        foreach (var (key, button) in _navButtons)
        {
            StyleNavButton(button, key == _currentPage);
        }
        foreach (var (key, button) in _topNavButtons)
        {
            StyleNavButton(button, key == _currentPage);
        }
    }

    private void StyleNavButton(Button button, bool selected)
    {
        button.Background = selected
            ? new SolidColorBrush(ThemePresets.WithAlpha(SettingsStore.Current.Theme.Accent, 0x33))
            : new SolidColorBrush(Colors.Transparent);
        button.Foreground = new SolidColorBrush(selected ? _accentColor : _textColor);
    }

    private static double Luminance(Windows.UI.Color c)
    {
        static double Channel(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }
}
