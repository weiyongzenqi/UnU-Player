using System.Text;

namespace UnUPlayer.App.Library;

/// <summary>Bangumi BBCode 安全有界解析：只生成文本/样式/链接/图片占位/表情节点，危险协议与畸形标签回落文本。</summary>
public static class BangumiBbCodeParser
{
    public const string DefaultImageBaseUrl = "https://lain.bgm.tv";
    public const int MaxInputLength = 20000;
    public const int MaxUrlLength = 2048;
    public const int MaxPhotoPathLength = 512;
    private const int MaxTagLength = 96;
    private const int MaxEmojiLength = 32;
    private const int MaxDepth = 8;
    private const int MaxNodes = 1024;
    private const int MinTextSize = 8;
    private const int MaxTextSize = 48;
    private const string SpoilerMarker = "[剧透内容]";

    private static readonly HashSet<string> SafeColorNames = new(StringComparer.Ordinal)
    {
        "black", "white", "red", "green", "blue", "gray", "yellow",
    };

    public static BangumiRichText Parse(
        string? source,
        string imageBaseUrl = DefaultImageBaseUrl,
        Func<string, string?>? mapImageUrl = null)
    {
        if (string.IsNullOrEmpty(source)) return new BangumiRichText([]);
        var truncated = source.Length > MaxInputLength ? CutInput(source) : source;
        var budget = new NodeBudget();
        var root = new Frame(string.Empty, string.Empty, null, budget);
        var stack = new List<Frame> { root };
        var index = 0;
        var stopped = false;
        var imgClosingUnavailable = false;
        var photoClosingUnavailable = false;
        while (index < truncated.Length && root.TotalNodes < MaxNodes)
        {
            var emoji = ParseEmojiAt(truncated, index);
            if (emoji is { } parsedEmoji)
            {
                stack[^1].Append(new BangumiRichTextNode.Emoji(parsedEmoji.Code));
                index = parsedEmoji.NextIndex;
                continue;
            }
            if (truncated[index] != '[')
            {
                var end = index + 1;
                while (end < truncated.Length && truncated[end] != '[' && truncated[end] != '(')
                {
                    end++;
                }
                stack[^1].AppendText(truncated.Substring(index, end - index));
                index = end;
                continue;
            }
            var closeCount = Math.Min(MaxTagLength, truncated.Length - (index + 1));
            var close = closeCount > 0 ? truncated.IndexOf(']', index + 1, closeCount) : -1;
            if (close < 0)
            {
                if (IsSpoilerPrefix(truncated, index))
                {
                    stack[^1].AppendSpoilerMarker();
                    stopped = true;
                    break;
                }
                stack[^1].AppendText("[");
                index++;
                continue;
            }
            var literal = truncated.Substring(index, close - index + 1);
            if (ParseTag(literal) is not { } token)
            {
                if (IsSpoilerPrefix(truncated, index))
                {
                    stack[^1].AppendSpoilerMarker();
                    stopped = true;
                    break;
                }
                stack[^1].AppendText(literal);
                index = close + 1;
                continue;
            }
            if (token.Closing)
            {
                var current = stack[^1];
                if (stack.Count == 1 || current.Tag != token.Name)
                {
                    current.AppendText(literal);
                }
                else
                {
                    stack.RemoveAt(stack.Count - 1);
                    if (current.Tag == "url" && current.ResolveLinkDestination() is null)
                    {
                        stack[^1].AppendText(current.Opening);
                        stack[^1].MoveNodes(current.SnapshotNodes());
                        stack[^1].AppendText("[/url]");
                    }
                    else
                    {
                        stack[^1].AppendClosed(current.ToNode());
                    }
                }
                index = close + 1;
                continue;
            }
            if (token.Name == "img")
            {
                var closingTag = "[/img]";
                var end = imgClosingUnavailable
                    ? -1
                    : truncated.IndexOf(closingTag, close + 1, StringComparison.OrdinalIgnoreCase);
                if (end < 0)
                {
                    imgClosingUnavailable = true;
                    stack[^1].AppendText(literal);
                    index = close + 1;
                }
                else
                {
                    var rawUrl = truncated.Substring(close + 1, end - close - 1).Trim();
                    var remoteUrl = SafeRemoteUrl(rawUrl);
                    if (remoteUrl is not null && mapImageUrl is not null)
                    {
                        remoteUrl = mapImageUrl(remoteUrl);
                    }
                    stack[^1].Append(new BangumiRichTextNode.ImagePlaceholder(remoteUrl));
                    index = end + closingTag.Length;
                }
                continue;
            }
            if (token.Name == "photo")
            {
                var closingTag = "[/photo]";
                var end = photoClosingUnavailable
                    ? -1
                    : truncated.IndexOf(closingTag, close + 1, StringComparison.OrdinalIgnoreCase);
                if (end < 0)
                {
                    photoClosingUnavailable = true;
                    stack[^1].AppendText(literal);
                    index = close + 1;
                }
                else
                {
                    var rawPath = truncated.Substring(close + 1, end - close - 1).Trim();
                    var url = SafePhotoPath(rawPath) is { } path
                        ? $"{imageBaseUrl.TrimEnd('/')}/pic/photo/l/{path}"
                        : null;
                    if (url is not null && mapImageUrl is not null)
                    {
                        url = mapImageUrl(url);
                    }
                    stack[^1].Append(new BangumiRichTextNode.ImagePlaceholder(url));
                    index = end + closingTag.Length;
                }
                continue;
            }
            if (IsSpoilerTag(token.Name))
            {
                if (stack.Count >= MaxDepth)
                {
                    stack[^1].AppendSpoilerMarker();
                    index = SkipSpoilerContent(truncated, close + 1, token.Name);
                    continue;
                }
                stack.Add(new Frame(token.Name, literal, token.Value, budget));
                index = close + 1;
                continue;
            }
            if (stack.Count >= MaxDepth || !IsSupportedOpening(token))
            {
                if (IsSpoilerPrefix(truncated, index))
                {
                    stack[^1].AppendSpoilerMarker();
                    stopped = true;
                    break;
                }
                stack[^1].AppendText(literal);
                index = close + 1;
                continue;
            }
            stack.Add(new Frame(token.Name, literal, token.Value, budget));
            index = close + 1;
        }
        if (!stopped && index < truncated.Length)
        {
            var remainder = truncated[index..];
            if (remainder.Length > 64) remainder = remainder[..64];
            root.AppendText(remainder + "...");
        }
        while (stack.Count > 1)
        {
            var unfinished = stack[^1];
            stack.RemoveAt(stack.Count - 1);
            if (IsSpoilerTag(unfinished.Tag))
            {
                stack[^1].AppendSpoilerMarker();
                continue;
            }
            var children = unfinished.SnapshotNodes();
            stack[^1].AppendText(unfinished.Opening);
            stack[^1].MoveNodes(children);
        }
        if (source.Length > MaxInputLength) root.AppendText("...");
        return new BangumiRichText(root.SnapshotNodes());
    }

    public static string? SafePhotoPath(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxPhotoPathLength) return null;
        if (trimmed.StartsWith('/') || trimmed.StartsWith('\\')) return null;
        if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.Contains("://", StringComparison.Ordinal)) return null;
        if (trimmed.Contains('?') || trimmed.Contains('#')) return null;
        foreach (var segment in trimmed.Split('/'))
        {
            if (segment.Length == 0 || segment == "." || segment == "..") return null;
        }
        foreach (var ch in trimmed)
        {
            if (!char.IsLetterOrDigit(ch) && ch is not ('.' or '/' or '_' or '-')) return null;
        }
        return trimmed;
    }

    public static string? SafeRemoteUrl(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxUrlLength) return null;
        if (trimmed.Any(char.IsControl) || trimmed.Any(char.IsWhiteSpace)) return null;
        var colon = trimmed.IndexOf(':');
        if (colon <= 0) return null;
        var scheme = trimmed[..colon].ToLowerInvariant();
        if (scheme != "http" && scheme != "https") return null;
        if (!trimmed[(colon + 1)..].StartsWith("//", StringComparison.Ordinal)) return null;
        if (HasAtSignInAuthority(trimmed)) return null;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return null;
        if (!string.IsNullOrEmpty(uri.UserInfo) || string.IsNullOrEmpty(uri.Host)) return null;
        return trimmed;
    }

    private static bool IsSupportedOpening(TagToken token) => token.Name switch
    {
        "b" or "i" or "u" or "s" or "quote" => token.Value is null,
        "url" => token.Value is null || SafeRemoteUrl(token.Value) is not null,
        "color" => token.Value is not null && IsSafeColor(token.Value),
        "size" => token.Value is not null &&
            int.TryParse(token.Value, System.Globalization.NumberStyles.AllowLeadingSign,
                System.Globalization.CultureInfo.InvariantCulture, out var size) &&
            size >= MinTextSize && size <= MaxTextSize,
        _ => false,
    };

    private static bool IsSpoilerTag(string name) => name is "mask" or "spoiler";

    private static bool IsSpoilerPrefix(string text, int index)
    {
        foreach (var name in new[] { "spoiler", "mask" })
        {
            var prefix = "[" + name;
            if (index + prefix.Length > text.Length) continue;
            if (string.Compare(text, index, prefix, 0, prefix.Length, StringComparison.OrdinalIgnoreCase) != 0) continue;
            if (index + prefix.Length == text.Length) return true;
            if (!char.IsLetter(text[index + prefix.Length])) return true;
        }
        return false;
    }

    private static int SkipSpoilerContent(string text, int start, string name)
    {
        var depth = 1;
        var index = start;
        while (index < text.Length)
        {
            var next = text.IndexOf('[', index);
            if (next < 0) return text.Length;
            var closeCount = Math.Min(MaxTagLength, text.Length - (next + 1));
            var close = closeCount > 0 ? text.IndexOf(']', next + 1, closeCount) : -1;
            if (close < 0)
            {
                index = next + 1;
                continue;
            }
            var literal = text.Substring(next, close - next + 1);
            if (ParseTag(literal) is { } token && token.Name == name)
            {
                if (token.Closing)
                {
                    depth--;
                    if (depth == 0) return close + 1;
                }
                else
                {
                    depth++;
                }
            }
            index = close + 1;
        }
        return text.Length;
    }

    private static bool HasAtSignInAuthority(string url)
    {
        var scheme = url.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0) return false;
        var start = scheme + 3;
        var end = url.Length;
        var slash = url.IndexOf('/', start);
        if (slash >= 0) end = Math.Min(end, slash);
        var query = url.IndexOf('?', start);
        if (query >= 0) end = Math.Min(end, query);
        var fragment = url.IndexOf('#', start);
        if (fragment >= 0) end = Math.Min(end, fragment);
        return end > start && url.AsSpan(start, end - start).Contains('@');
    }

    private static TagToken? ParseTag(string literal)
    {
        if (literal.Length < 3 || literal[0] != '[' || literal[^1] != ']') return null;
        var body = literal[1..^1].Trim();
        if (body.Length == 0 || body.Contains('[')) return null;
        var closing = body[0] == '/';
        var content = closing ? body[1..].Trim() : body;
        if (content.Length == 0) return null;
        var equals = content.IndexOf('=');
        var name = (equals >= 0 ? content[..equals] : content).Trim().ToLowerInvariant();
        if (name.Length == 0 || !name.All(char.IsLetter)) return null;
        string? value = null;
        if (equals >= 0)
        {
            if (closing) return null;
            var raw = content[(equals + 1)..].Trim();
            if (raw.Length > 0) value = raw;
        }
        if (closing && value is not null) return null;
        return new TagToken(name, value, closing);
    }

    private static (string Code, int NextIndex)? ParseEmojiAt(string source, int index)
    {
        if (source[index] != '(') return null;
        foreach (var textCode in BangumiEmojiCatalog.ClassicTextStickerCodes)
        {
            var literal = "(" + textCode + ")";
            if (index + literal.Length <= source.Length &&
                string.CompareOrdinal(source, index, literal, 0, literal.Length) == 0)
            {
                return (textCode, index + literal.Length);
            }
        }
        var start = index + 1;
        var closeCount = Math.Min(MaxEmojiLength, source.Length - start);
        var close = closeCount > 0 ? source.IndexOf(')', start, closeCount) : -1;
        if (close < 0) return null;
        var code = source.Substring(start, close - index - 1);
        var validPrefix = code.StartsWith("bgm", StringComparison.Ordinal) ||
            code.StartsWith("musume_", StringComparison.Ordinal) ||
            code.StartsWith("blake_", StringComparison.Ordinal);
        if (!validPrefix || code.Any(ch => !char.IsLetterOrDigit(ch) && ch != '_')) return null;
        return (code, close + 1);
    }

    private static string CutInput(string source)
    {
        var cut = MaxInputLength;
        if (cut > 1 && char.IsHighSurrogate(source[cut - 1])) cut--;
        return source[..cut];
    }

    private static string SanitizeText(string text)
    {
        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                builder.Append('\n');
                continue;
            }
            if (ch == '\n')
            {
                builder.Append('\n');
                continue;
            }
            if (ch == '\t')
            {
                builder.Append(' ');
                continue;
            }
            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    builder.Append(ch);
                    builder.Append(text[i + 1]);
                    i++;
                }
                continue;
            }
            if (char.IsLowSurrogate(ch) || char.IsControl(ch)) continue;
            builder.Append(ch);
        }
        return builder.ToString();
    }

    private static bool IsSafeColor(string value)
    {
        var lower = value.ToLowerInvariant();
        if (SafeColorNames.Contains(lower)) return true;
        if (lower.Length is not (7 or 9) || lower[0] != '#') return false;
        foreach (var ch in lower[1..])
        {
            if (!(ch is >= '0' and <= '9') && !(ch is >= 'a' and <= 'f')) return false;
        }
        return true;
    }

    private readonly record struct TagToken(string Name, string? Value, bool Closing);

    private sealed class NodeBudget
    {
        public int Count;
    }

    private sealed class Frame
    {
        private readonly NodeBudget _budget;
        private StringBuilder? _pendingText;

        public Frame(string tag, string opening, string? value, NodeBudget budget)
        {
            Tag = tag;
            Opening = opening;
            Value = value;
            _budget = budget;
        }

        public string Tag { get; }
        public string Opening { get; }
        public string? Value { get; }
        public List<BangumiRichTextNode> Nodes { get; } = [];
        public int TotalNodes => _budget.Count;

        public void Append(BangumiRichTextNode node)
        {
            if (_budget.Count >= MaxNodes) return;
            if (node is BangumiRichTextNode.Text text)
            {
                AppendText(text.Value);
                return;
            }
            FlushText();
            Nodes.Add(node);
            _budget.Count++;
        }

        public void AppendText(string text)
        {
            if (text.Length == 0 || _budget.Count >= MaxNodes) return;
            var sanitized = SanitizeText(text);
            if (sanitized.Length == 0) return;
            if (_pendingText is null)
            {
                _budget.Count++;
                _pendingText = new StringBuilder(sanitized.Length + 16);
            }
            _pendingText.Append(sanitized);
        }

        public void AppendClosed(BangumiRichTextNode node)
        {
            if (node is BangumiRichTextNode.Styled styled)
            {
                if (styled.Style == BangumiTextStyle.Spoiler && _budget.Count >= MaxNodes)
                {
                    AppendSpoilerMarker();
                    return;
                }
                AppendClosedWrapper(styled, styled.Children);
                return;
            }
            if (node is BangumiRichTextNode.Link link)
            {
                AppendClosedWrapper(link, link.Children);
                return;
            }
            Append(node);
        }

        public void AppendSpoilerMarker()
        {
            if (_budget.Count + 2 <= MaxNodes)
            {
                FlushText();
                Nodes.Add(new BangumiRichTextNode.Styled(
                    BangumiTextStyle.Spoiler,
                    [new BangumiRichTextNode.Text(SpoilerMarker)]));
                _budget.Count += 2;
                return;
            }
            if (_budget.Count + 1 <= MaxNodes)
            {
                FlushText();
                Nodes.Add(new BangumiRichTextNode.Styled(BangumiTextStyle.Spoiler, []));
                _budget.Count++;
            }
        }

        public void MoveNodes(IReadOnlyList<BangumiRichTextNode> nodes)
        {
            foreach (var node in nodes)
            {
                if (node is BangumiRichTextNode.Text text)
                {
                    AppendMovedText(text.Value);
                }
                else
                {
                    FlushText();
                    Nodes.Add(node);
                }
            }
        }

        public List<BangumiRichTextNode> SnapshotNodes()
        {
            FlushText();
            return Nodes.ToList();
        }

        public string? ResolveLinkDestination()
        {
            if (Tag != "url") return null;
            var nodes = SnapshotNodes();
            return Value is not null
                ? SafeRemoteUrl(Value)
                : SafeRemoteUrl(BangumiRichTextNode.PlainText(nodes));
        }

        public BangumiRichTextNode ToNode()
        {
            var nodes = SnapshotNodes();
            return Tag switch
            {
                "b" => Styled(BangumiTextStyle.Bold, nodes),
                "i" => Styled(BangumiTextStyle.Italic, nodes),
                "u" => Styled(BangumiTextStyle.Underline, nodes),
                "s" => Styled(BangumiTextStyle.Strike, nodes),
                "quote" => Styled(BangumiTextStyle.Quote, nodes),
                "mask" or "spoiler" => Styled(BangumiTextStyle.Spoiler, nodes),
                "color" => Styled(BangumiTextStyle.Color, nodes, Value),
                "size" => Styled(BangumiTextStyle.Size, nodes, Value),
                "url" => ToLinkNode(nodes),
                _ => new BangumiRichTextNode.Text(Opening + BangumiRichTextNode.PlainText(nodes)),
            };
        }

        private static BangumiRichTextNode.Styled Styled(
            BangumiTextStyle style,
            IReadOnlyList<BangumiRichTextNode> nodes,
            string? value = null) => new(style, nodes, value);

        private BangumiRichTextNode ToLinkNode(IReadOnlyList<BangumiRichTextNode> nodes)
        {
            var destination = Value is not null
                ? SafeRemoteUrl(Value)
                : SafeRemoteUrl(BangumiRichTextNode.PlainText(nodes));
            return destination is not null
                ? new BangumiRichTextNode.Link(destination, nodes)
                : new BangumiRichTextNode.Text(Opening + BangumiRichTextNode.PlainText(nodes) + "[/url]");
        }

        private void AppendClosedWrapper(
            BangumiRichTextNode wrapper,
            IReadOnlyList<BangumiRichTextNode> children)
        {
            if (_budget.Count >= MaxNodes)
            {
                MoveNodes(children);
                return;
            }
            FlushText();
            Nodes.Add(wrapper);
            _budget.Count++;
        }

        private void AppendMovedText(string text)
        {
            if (text.Length == 0) return;
            if (_pendingText is not null)
            {
                _pendingText.Append(text);
                _budget.Count--;
                return;
            }
            if (Nodes.Count > 0 && Nodes[^1] is BangumiRichTextNode.Text last)
            {
                Nodes[^1] = last with { Value = last.Value + text };
                _budget.Count--;
                return;
            }
            _pendingText = new StringBuilder(text.Length + 16);
            _pendingText.Append(text);
        }

        private void FlushText()
        {
            if (_pendingText is null) return;
            var value = _pendingText.ToString();
            _pendingText = null;
            if (value.Length > 0) Nodes.Add(new BangumiRichTextNode.Text(value));
        }
    }
}
