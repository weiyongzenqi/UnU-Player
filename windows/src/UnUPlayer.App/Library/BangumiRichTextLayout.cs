namespace UnUPlayer.App.Library;

public abstract record BangumiRichTextSegment
{
    public sealed record TextPart(IReadOnlyList<BangumiRichTextNode> Nodes) : BangumiRichTextSegment;

    public sealed record ImagePart(string Url) : BangumiRichTextSegment;
}

public readonly record struct BangumiRichTextColor(byte A, byte R, byte G, byte B);

public static class BangumiRichTextLayout
{
    public static IReadOnlyList<BangumiRichTextNode> TruncateNodes(IReadOnlyList<BangumiRichTextNode> nodes, int maxChars)
    {
        if (maxChars < 0) throw new ArgumentOutOfRangeException(nameof(maxChars));
        if (CountChars(nodes) <= maxChars) return nodes;
        var remaining = maxChars;
        var truncated = false;
        var result = TruncateList(nodes, ref remaining, ref truncated);
        if (truncated) AppendEllipsis(result);
        return result;
    }

    public static int CountChars(IReadOnlyList<BangumiRichTextNode> nodes)
    {
        var total = 0;
        foreach (var node in nodes) total += CountNode(node);
        return total;
    }

    public static int CountRenderedNodes(IReadOnlyList<BangumiRichTextNode> nodes)
    {
        var total = 0;
        foreach (var node in nodes)
        {
            total += node switch
            {
                BangumiRichTextNode.Styled { Style: BangumiTextStyle.Spoiler } => 1,
                BangumiRichTextNode.Styled styled => 1 + CountRenderedNodes(styled.Children),
                BangumiRichTextNode.Link link => 1 + CountRenderedNodes(link.Children),
                _ => 1,
            };
        }
        return total;
    }

    private static int CountNode(BangumiRichTextNode node) => node switch
    {
        BangumiRichTextNode.Text text => text.Value.Length,
        BangumiRichTextNode.Emoji => 1,
        BangumiRichTextNode.ImagePlaceholder => 1,
        BangumiRichTextNode.Styled { Style: BangumiTextStyle.Spoiler } => 1,
        BangumiRichTextNode.Styled styled => CountChars(styled.Children),
        BangumiRichTextNode.Link link => CountChars(link.Children),
        _ => 0,
    };

    private static List<BangumiRichTextNode> TruncateList(
        IReadOnlyList<BangumiRichTextNode> nodes,
        ref int remaining,
        ref bool truncated)
    {
        var result = new List<BangumiRichTextNode>();
        for (var i = 0; i < nodes.Count; i++)
        {
            if (remaining <= 0)
            {
                truncated = true;
                break;
            }
            switch (nodes[i])
            {
                case BangumiRichTextNode.Text text:
                    if (text.Value.Length == 0) break;
                    var take = Math.Min(text.Value.Length, remaining);
                    if (take < text.Value.Length && take > 0 && char.IsHighSurrogate(text.Value[take - 1])) take--;
                    if (take == 0)
                    {
                        remaining = 0;
                        truncated = true;
                        break;
                    }
                    result.Add(new BangumiRichTextNode.Text(text.Value[..take]));
                    remaining -= take;
                    if (take < text.Value.Length)
                    {
                        truncated = true;
                        i = nodes.Count;
                    }
                    break;
                case BangumiRichTextNode.Emoji emoji:
                    result.Add(emoji);
                    remaining--;
                    break;
                case BangumiRichTextNode.ImagePlaceholder image:
                    result.Add(image);
                    remaining--;
                    break;
                case BangumiRichTextNode.Styled { Style: BangumiTextStyle.Spoiler }:
                    result.Add(new BangumiRichTextNode.Styled(BangumiTextStyle.Spoiler, []));
                    remaining--;
                    break;
                case BangumiRichTextNode.Styled styled:
                    var children = TruncateList(styled.Children, ref remaining, ref truncated);
                    if (children.Count > 0) result.Add(styled with { Children = children });
                    break;
                case BangumiRichTextNode.Link link:
                    var linkChildren = TruncateList(link.Children, ref remaining, ref truncated);
                    if (linkChildren.Count > 0) result.Add(link with { Children = linkChildren });
                    break;
                default:
                    result.Add(nodes[i]);
                    break;
            }
        }
        return result;
    }

    private static void AppendEllipsis(List<BangumiRichTextNode> nodes)
    {
        if (nodes.Count == 0)
        {
            nodes.Add(new BangumiRichTextNode.Text("…"));
            return;
        }
        switch (nodes[^1])
        {
            case BangumiRichTextNode.Text text:
                nodes[^1] = new BangumiRichTextNode.Text(text.Value + "…");
                return;
            case BangumiRichTextNode.Styled { Style: BangumiTextStyle.Spoiler }:
                nodes.Add(new BangumiRichTextNode.Text("…"));
                return;
            case BangumiRichTextNode.Styled styled:
                var styledChildren = styled.Children.ToList();
                if (AppendEllipsisToLast(styledChildren))
                {
                    nodes[^1] = styled with { Children = styledChildren };
                    return;
                }
                nodes.Add(new BangumiRichTextNode.Text("…"));
                return;
            case BangumiRichTextNode.Link link:
                var linkChildren = link.Children.ToList();
                if (AppendEllipsisToLast(linkChildren))
                {
                    nodes[^1] = link with { Children = linkChildren };
                    return;
                }
                nodes.Add(new BangumiRichTextNode.Text("…"));
                return;
            default:
                nodes.Add(new BangumiRichTextNode.Text("…"));
                return;
        }
    }

    private static bool AppendEllipsisToLast(List<BangumiRichTextNode> nodes)
    {
        if (nodes.Count == 0) return false;
        switch (nodes[^1])
        {
            case BangumiRichTextNode.Text text:
                nodes[^1] = new BangumiRichTextNode.Text(text.Value + "…");
                return true;
            case BangumiRichTextNode.Styled { Style: BangumiTextStyle.Spoiler }:
                return false;
            case BangumiRichTextNode.Styled styled:
                var styledChildren = styled.Children.ToList();
                if (!AppendEllipsisToLast(styledChildren)) return false;
                nodes[^1] = styled with { Children = styledChildren };
                return true;
            case BangumiRichTextNode.Link link:
                var linkChildren = link.Children.ToList();
                if (!AppendEllipsisToLast(linkChildren)) return false;
                nodes[^1] = link with { Children = linkChildren };
                return true;
            default:
                return false;
        }
    }

    public static IReadOnlyList<BangumiRichTextSegment> SplitSegments(IReadOnlyList<BangumiRichTextNode> nodes)
    {
        var segments = new List<BangumiRichTextSegment>();
        var buffer = new List<BangumiRichTextNode>();

        void FlushText()
        {
            if (buffer.Count == 0) return;
            segments.Add(new BangumiRichTextSegment.TextPart(buffer.ToList()));
            buffer.Clear();
        }

        foreach (var node in nodes)
        {
            if (node is BangumiRichTextNode.ImagePlaceholder { Url: not null } image)
            {
                FlushText();
                segments.Add(new BangumiRichTextSegment.ImagePart(image.Url!));
            }
            else
            {
                buffer.Add(node);
            }
        }
        FlushText();
        return segments;
    }

    public static BangumiRichTextColor? ParseColor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var lower = value.Trim().ToLowerInvariant();
        var named = lower switch
        {
            "black" => new BangumiRichTextColor(255, 0, 0, 0),
            "white" => new BangumiRichTextColor(255, 255, 255, 255),
            "red" => new BangumiRichTextColor(255, 255, 0, 0),
            "green" => new BangumiRichTextColor(255, 0, 128, 0),
            "blue" => new BangumiRichTextColor(255, 0, 0, 255),
            "gray" => new BangumiRichTextColor(255, 128, 128, 128),
            "yellow" => new BangumiRichTextColor(255, 255, 255, 0),
            _ => (BangumiRichTextColor?)null,
        };
        if (named is not null) return named;
        if (lower.Length is not (7 or 9) || lower[0] != '#') return null;
        byte ParseByte(int offset)
        {
            if (!byte.TryParse(lower.AsSpan(offset, 2), System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            {
                return 0;
            }
            return parsed;
        }
        foreach (var ch in lower[1..])
        {
            if (!(ch is >= '0' and <= '9') && !(ch is >= 'a' and <= 'f')) return null;
        }
        return lower.Length == 7
            ? new BangumiRichTextColor(255, ParseByte(1), ParseByte(3), ParseByte(5))
            : new BangumiRichTextColor(ParseByte(1), ParseByte(3), ParseByte(5), ParseByte(7));
    }

    public static int? ParseSize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!int.TryParse(value.Trim(), System.Globalization.NumberStyles.AllowLeadingSign,
                System.Globalization.CultureInfo.InvariantCulture, out var size))
        {
            return null;
        }
        return size is >= 8 and <= 48 ? size : null;
    }
}
