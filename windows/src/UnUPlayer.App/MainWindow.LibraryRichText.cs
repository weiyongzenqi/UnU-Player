using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using UnUPlayer.App.Library;
using UnUPlayer.App.Network;
using UnUPlayer.App.Services;
using Windows.Storage.Streams;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private readonly record struct LibraryInlineStyle(
        bool Bold = false,
        bool Italic = false,
        bool Underline = false,
        bool Strike = false,
        double? FontSize = null,
        Windows.UI.Color? Foreground = null);

    private BangumiContentImageCache? _libraryContentImageCache;

    private BangumiContentImageCache EnsureLibraryContentImageCache() =>
        _libraryContentImageCache ??= new BangumiContentImageCache();

    private FrameworkElement CreateLibraryRichTextContent(
        BangumiRichText? rich,
        string fallback,
        double fontSize,
        string emptyText = "",
        BangumiRichTextPageBudget? pageBudget = null)
    {
        if (rich is null || rich.Nodes.Count == 0)
        {
            return CreateLibraryPlainContentText(fallback, fontSize, emptyText);
        }
        var displayNodes = BangumiRichTextLayout.TruncateNodes(rich.Nodes, BangumiCommentText.MaxOutputChars);
        if (displayNodes.Count == 0)
        {
            return CreateLibraryPlainContentText(fallback, fontSize, emptyText);
        }
        var segments = BangumiRichTextLayout.SplitSegments(displayNodes);
        if (segments.Count == 0)
        {
            return CreateLibraryPlainContentText(fallback, fontSize, emptyText);
        }
        pageBudget ??= new BangumiRichTextPageBudget();
        if (!pageBudget.TryReserveRichNodes(BangumiRichTextLayout.CountRenderedNodes(displayNodes)))
        {
            return CreateLibraryPlainContentText(fallback, fontSize, emptyText);
        }
        var budget = new BangumiRichTextContentBudget(pageBudget);
        if (segments.Count == 1 && segments[0] is BangumiRichTextSegment.TextPart single)
        {
            return CreateLibraryRichTextBlock(single.Nodes, fontSize, budget);
        }
        var panel = new StackPanel { Spacing = 6 };
        foreach (var segment in segments)
        {
            if (segment is BangumiRichTextSegment.TextPart textPart)
            {
                panel.Children.Add(CreateLibraryRichTextBlock(textPart.Nodes, fontSize, budget));
            }
            else if (segment is BangumiRichTextSegment.ImagePart imagePart)
            {
                if (!budget.TryConsumeContentImage())
                {
                    panel.Children.Add(CreateLibraryPlaceholderText(
                        DescribeInlineImagePlaceholder(imagePart.Url), fontSize));
                    continue;
                }
                panel.Children.Add(CreateLibraryContentImageBlock(imagePart.Url, fontSize));
            }
        }
        return panel;
    }

    private FrameworkElement CreateLibraryPlaceholderText(string text, double fontSize) =>
        new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            Foreground = new SolidColorBrush(_themeDimColor),
            TextWrapping = TextWrapping.Wrap,
        };

    private FrameworkElement CreateLibraryPlainContentText(string fallback, double fontSize, string emptyText) =>
        new TextBlock
        {
            Text = string.IsNullOrEmpty(fallback) ? emptyText : fallback,
            FontSize = fontSize,
            Foreground = new SolidColorBrush(_textColor),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        };

    private RichTextBlock CreateLibraryRichTextBlock(
        IReadOnlyList<BangumiRichTextNode> nodes,
        double fontSize,
        BangumiRichTextContentBudget budget)
    {
        var block = new RichTextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            FontSize = fontSize,
            Foreground = new SolidColorBrush(_textColor),
        };
        var paragraph = new Paragraph();
        var token = _libraryImageCts?.Token ?? CancellationToken.None;
        var generation = _libraryImageGeneration;
        AppendLibraryInlines(paragraph.Inlines, nodes, new LibraryInlineStyle(), fontSize, token, generation, budget);
        block.Blocks.Add(paragraph);
        return block;
    }

    private void AppendLibraryInlines(
        InlineCollection inlines,
        IReadOnlyList<BangumiRichTextNode> nodes,
        LibraryInlineStyle style,
        double baseFontSize,
        CancellationToken token,
        int generation,
        BangumiRichTextContentBudget budget)
    {
        foreach (var node in nodes)
        {
            switch (node)
            {
                case BangumiRichTextNode.Text text:
                    AppendLibraryTextRuns(inlines, text.Value, style, baseFontSize, budget);
                    break;
                case BangumiRichTextNode.Emoji emoji:
                    AppendLibraryEmoji(inlines, emoji.Code, style, baseFontSize, token, generation, budget);
                    break;
                case BangumiRichTextNode.Styled styled:
                    AppendLibraryStyled(inlines, styled, style, baseFontSize, token, generation, budget);
                    break;
                case BangumiRichTextNode.Link link:
                    AppendLibraryInlines(
                        inlines,
                        link.Children,
                        style with { Underline = true, Foreground = _accentColor },
                        baseFontSize,
                        token,
                        generation,
                        budget);
                    break;
                case BangumiRichTextNode.ImagePlaceholder image:
                    AppendLibraryTextRuns(
                        inlines,
                        DescribeInlineImagePlaceholder(image.Url),
                        style,
                        baseFontSize,
                        budget);
                    break;
            }
        }
    }

    private void AppendLibraryStyled(
        InlineCollection inlines,
        BangumiRichTextNode.Styled styled,
        LibraryInlineStyle style,
        double baseFontSize,
        CancellationToken token,
        int generation,
        BangumiRichTextContentBudget budget)
    {
        var next = styled.Style switch
        {
            BangumiTextStyle.Bold => style with { Bold = true },
            BangumiTextStyle.Italic => style with { Italic = true },
            BangumiTextStyle.Underline => style with { Underline = true },
            BangumiTextStyle.Strike => style with { Strike = true },
            BangumiTextStyle.Quote => style with { Foreground = _themeDimColor },
            BangumiTextStyle.Color => BangumiRichTextLayout.ParseColor(styled.Value) is { } color
                ? style with { Foreground = Windows.UI.Color.FromArgb(color.A, color.R, color.G, color.B) }
                : style,
            BangumiTextStyle.Size => BangumiRichTextLayout.ParseSize(styled.Value) is { } size
                ? style with { FontSize = size }
                : style,
            _ => style,
        };
        if (styled.Style == BangumiTextStyle.Spoiler)
        {
            AppendLibraryTextRuns(
                inlines,
                "[剧透内容]",
                style with { Foreground = _themeDimColor },
                baseFontSize,
                budget);
            return;
        }
        if (styled.Style == BangumiTextStyle.Quote)
        {
            AppendLibraryTextRuns(inlines, "> ", next, baseFontSize, budget);
        }
        AppendLibraryInlines(inlines, styled.Children, next, baseFontSize, token, generation, budget);
    }

    private void AppendLibraryEmoji(
        InlineCollection inlines,
        string code,
        LibraryInlineStyle style,
        double baseFontSize,
        CancellationToken token,
        int generation,
        BangumiRichTextContentBudget budget)
    {
        var fontSize = style.FontSize ?? baseFontSize;
        var fallbackText = $"({code})";
        if (token.CanBeCanceled &&
            BangumiContentImagePolicy.EmojiImageUrl(code) is { } url &&
            budget.TryConsumeEmojiWidget())
        {
            var fallback = new TextBlock
            {
                Text = fallbackText,
                FontSize = fontSize,
                Foreground = new SolidColorBrush(style.Foreground ?? _textColor),
            };
            var container = new InlineUIContainer { Child = fallback };
            inlines.Add(container);
            _ = LoadLibraryEmojiAsync(container, url, fontSize, token, generation);
            return;
        }
        AppendLibraryTextRuns(inlines, fallbackText, style, baseFontSize, budget);
    }

    private async Task LoadLibraryEmojiAsync(
        InlineUIContainer container,
        string url,
        double fontSize,
        CancellationToken token,
        int generation)
    {
        try
        {
            var bytes = await EnsureLibraryContentImageCache().LoadAsync(url, token);
            if (bytes is null || token.IsCancellationRequested || generation != _libraryImageGeneration) return;
            var bitmap = await DecodeLibraryRichImageAsync(bytes, 48, 48);
            if (bitmap is null || token.IsCancellationRequested || generation != _libraryImageGeneration) return;
            var side = Math.Clamp(Math.Round(fontSize) + 6, 16, 28);
            container.Child = new Image
            {
                Source = bitmap,
                Width = side,
                Height = side,
                Stretch = Stretch.Uniform,
            };
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested || generation != _libraryImageGeneration) return;
            AppLog.Warn($"加载 Bangumi 表情失败: {ex.GetType().Name}");
            EnsureLibraryContentImageCache().Invalidate(url);
        }
    }

    private void AppendLibraryTextRuns(
        InlineCollection inlines,
        string text,
        LibraryInlineStyle style,
        double baseFontSize,
        BangumiRichTextContentBudget budget)
    {
        if (text.Length == 0) return;
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var parts = normalized.Split('\n');
        void AddRun(string value)
        {
            if (value.Length == 0) return;
            var run = new Run { Text = value };
            StyleLibraryRun(run, style);
            inlines.Add(run);
        }
        for (var index = 0; index < parts.Length; index++)
        {
            if (index > 0)
            {
                if (!budget.TryConsumeLineBreak())
                {
                    AddRun(" " + string.Join(' ', parts, index, parts.Length - index));
                    return;
                }
                inlines.Add(new LineBreak());
            }
            AddRun(parts[index]);
        }
    }

    private static void StyleLibraryRun(Run run, LibraryInlineStyle style)
    {
        if (style.Bold) run.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
        if (style.Italic) run.FontStyle = Windows.UI.Text.FontStyle.Italic;
        var decorations = Windows.UI.Text.TextDecorations.None;
        if (style.Underline) decorations |= Windows.UI.Text.TextDecorations.Underline;
        if (style.Strike) decorations |= Windows.UI.Text.TextDecorations.Strikethrough;
        if (decorations != Windows.UI.Text.TextDecorations.None) run.TextDecorations = decorations;
        if (style.FontSize is { } size) run.FontSize = size;
        if (style.Foreground is { } foreground) run.Foreground = new SolidColorBrush(foreground);
    }

    private static string DescribeInlineImagePlaceholder(string? url)
    {
        if (url is null) return "[无效图片]";
        var snapshot = GatewayConnectionPolicy.Snapshot;
        var endpoints = BangumiEndpointPolicy.Current;
        var currentUrl = BangumiEndpointPolicy.MapImageUrl(url, endpoints, snapshot) ?? url;
        return BangumiContentImagePolicy.Classify(currentUrl, snapshot, endpoints) switch
        {
            BangumiImageUrlPolicy.Reject => "[图片已拦截]",
            BangumiImageUrlPolicy.AutoLoad => "[图片]",
            _ => "[远程图片，未自动加载]",
        };
    }

    private FrameworkElement CreateLibraryContentImageBlock(string url, double fontSize)
    {
        var snapshot = GatewayConnectionPolicy.Snapshot;
        var endpoints = BangumiEndpointPolicy.Current;
        var currentUrl = BangumiEndpointPolicy.MapImageUrl(url, endpoints, snapshot) ?? url;
        var policy = BangumiContentImagePolicy.Classify(currentUrl, snapshot, endpoints);
        if (policy == BangumiImageUrlPolicy.Reject)
        {
            return CreateLibraryPlaceholderText("[图片已拦截]", fontSize);
        }
        var token = _libraryImageCts?.Token ?? CancellationToken.None;
        var generation = _libraryImageGeneration;
        if (!token.CanBeCanceled || token.IsCancellationRequested)
        {
            return CreateLibraryPlaceholderText(DescribeInlineImagePlaceholder(currentUrl), fontSize);
        }
        var border = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8),
            Background = new SolidColorBrush(_themeSurface2Color),
            BorderBrush = new SolidColorBrush(_themeStrokeColor),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var statusSize = Math.Max(11, fontSize - 1);
        var loading = false;
        void ShowStatus(string text)
        {
            border.Child = new TextBlock
            {
                Text = text,
                FontSize = statusSize,
                Foreground = new SolidColorBrush(_themeDimColor),
                TextWrapping = TextWrapping.Wrap,
            };
        }
        void ShowLoading() => ShowStatus("正在加载图片…");
        void ShowRetry(string text)
        {
            var button = new Button
            {
                Content = new TextBlock
                {
                    Text = text,
                    FontSize = statusSize,
                    Foreground = new SolidColorBrush(_accentColor),
                    TextWrapping = TextWrapping.Wrap,
                },
                Padding = new Thickness(4, 2, 4, 2),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            button.Click += (_, _) =>
            {
                if (loading) return;
                if (!token.CanBeCanceled || token.IsCancellationRequested ||
                    generation != _libraryImageGeneration)
                {
                    ShowStatus("图片暂不可用");
                    return;
                }
                _ = LoadAsync();
            };
            border.Child = button;
        }
        async Task LoadAsync()
        {
            if (loading) return;
            if (!token.CanBeCanceled || token.IsCancellationRequested ||
                generation != _libraryImageGeneration)
            {
                ShowStatus("图片暂不可用");
                return;
            }
            loading = true;
            ShowLoading();
            try
            {
                var bytes = await EnsureLibraryContentImageCache().LoadAsync(currentUrl, token);
                if (token.IsCancellationRequested || generation != _libraryImageGeneration) return;
                if (bytes is null)
                {
                    ShowRetry("图片加载失败，点击重试");
                    return;
                }
                var bitmap = await DecodeLibraryRichImageAsync(bytes, 960);
                if (token.IsCancellationRequested || generation != _libraryImageGeneration) return;
                if (bitmap is null)
                {
                    EnsureLibraryContentImageCache().Invalidate(currentUrl);
                    ShowRetry("图片加载失败，点击重试");
                    return;
                }
                border.Child = new Image
                {
                    Source = bitmap,
                    Stretch = Stretch.Uniform,
                    MaxWidth = 720,
                    MaxHeight = 420,
                    HorizontalAlignment = HorizontalAlignment.Left,
                };
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested || generation != _libraryImageGeneration) return;
                AppLog.Warn($"加载 Bangumi 图片失败: {ex.GetType().Name}");
                EnsureLibraryContentImageCache().Invalidate(currentUrl);
                ShowRetry("图片加载失败，点击重试");
            }
            finally
            {
                loading = false;
            }
        }
        if (policy == BangumiImageUrlPolicy.AutoLoad)
        {
            _ = LoadAsync();
        }
        else
        {
            ShowRetry($"点击加载外部图片 · {BangumiContentImagePolicy.HostLabel(currentUrl)}");
        }
        return border;
    }

    private static async Task<BitmapImage?> DecodeLibraryRichImageAsync(
        byte[] bytes,
        int decodeWidth,
        int decodeHeight = 0)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        var bitmap = new BitmapImage { DecodePixelWidth = decodeWidth };
        if (decodeHeight > 0) bitmap.DecodePixelHeight = decodeHeight;
        await bitmap.SetSourceAsync(stream);
        return bitmap;
    }
}
