using System.Text;

namespace UnUPlayer.App.Library;

public enum BangumiTextStyle
{
    Bold,
    Italic,
    Underline,
    Strike,
    Quote,
    Spoiler,
    Color,
    Size,
}

public sealed record BangumiRichText(IReadOnlyList<BangumiRichTextNode> Nodes)
{
    public bool HasSpoiler => Nodes.Any(static node => node.ContainsSpoiler());

    public string PlainText() => BangumiRichTextNode.PlainText(Nodes);
}

public abstract record BangumiRichTextNode
{
    public sealed record Text(string Value) : BangumiRichTextNode;

    public sealed record Styled(
        BangumiTextStyle Style,
        IReadOnlyList<BangumiRichTextNode> Children,
        string? Value = null) : BangumiRichTextNode;

    public sealed record Link(string Url, IReadOnlyList<BangumiRichTextNode> Children) : BangumiRichTextNode;

    public sealed record ImagePlaceholder(string? Url) : BangumiRichTextNode;

    public sealed record Emoji(string Code) : BangumiRichTextNode;

    public bool ContainsSpoiler() => this switch
    {
        Styled { Style: BangumiTextStyle.Spoiler } => true,
        Styled styled => styled.Children.Any(static child => child.ContainsSpoiler()),
        Link link => link.Children.Any(static child => child.ContainsSpoiler()),
        _ => false,
    };

    internal static string PlainText(IReadOnlyList<BangumiRichTextNode> nodes)
    {
        var builder = new StringBuilder();
        AppendPlainText(builder, nodes);
        return builder.ToString();
    }

    private static void AppendPlainText(StringBuilder builder, IReadOnlyList<BangumiRichTextNode> nodes)
    {
        foreach (var node in nodes)
        {
            switch (node)
            {
                case Text text:
                    builder.Append(text.Value);
                    break;
                case Styled styled:
                    AppendPlainText(builder, styled.Children);
                    break;
                case Link link:
                    AppendPlainText(builder, link.Children);
                    break;
                case ImagePlaceholder image:
                    builder.Append(image.Url ?? string.Empty);
                    break;
                case Emoji emoji:
                    builder.Append('(').Append(emoji.Code).Append(')');
                    break;
            }
        }
    }
}
