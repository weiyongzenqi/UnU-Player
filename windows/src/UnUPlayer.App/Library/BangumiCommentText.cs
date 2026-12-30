using System.Text;

namespace UnUPlayer.App.Library;

/// <summary>Bangumi 评论文本安全归一化：折叠 BBCode 样式与图片为可读纯文本，隐藏剧透内容并限制长度。</summary>
public static class BangumiCommentText
{
    public const int MaxInputChars = 12000;
    public const int MaxOutputChars = 4000;
    private const int MaxTagLength = 2048;

    public static string Normalize(string? source)
    {
        if (string.IsNullOrEmpty(source)) return string.Empty;
        var truncated = source.Length > MaxInputChars ? source[..MaxInputChars] : source;
        var builder = new StringBuilder(Math.Min(truncated.Length, MaxOutputChars));
        var stack = new List<string>();
        var suppressedDepth = 0;
        var index = 0;
        while (index < truncated.Length)
        {
            if (truncated[index] == '[')
            {
                var searchCount = Math.Min(MaxTagLength, truncated.Length - (index + 1));
                var close = searchCount > 0 ? truncated.IndexOf(']', index + 1, searchCount) : -1;
                if (close > index)
                {
                    var literal = truncated.Substring(index, close - index + 1);
                    var parsed = TryParseTag(literal, out var name, out var closing, out _);
                    if (parsed)
                    {
                        if (!closing && (name == "img" || name == "photo"))
                        {
                            var closingTag = name == "img" ? "[/img]" : "[/photo]";
                            var end = truncated.IndexOf(closingTag, close + 1, StringComparison.OrdinalIgnoreCase);
                            if (end >= 0)
                            {
                                if (suppressedDepth == 0) AppendMarker(builder, "[图片]");
                                index = end + closingTag.Length;
                                continue;
                            }
                        }
                        if (closing)
                        {
                            if (stack.Count > 0 && stack[^1] == name)
                            {
                                stack.RemoveAt(stack.Count - 1);
                                if (name is "spoiler" or "mask" && suppressedDepth > 0) suppressedDepth--;
                                index = close + 1;
                                continue;
                            }
                        }
                        else if (IsSupportedTag(name))
                        {
                            stack.Add(name);
                            if (name is "spoiler" or "mask")
                            {
                                if (suppressedDepth == 0) AppendMarker(builder, "[剧透内容]");
                                suppressedDepth++;
                            }
                            index = close + 1;
                            continue;
                        }
                    }
                    if (IsSpoilerPrefix(truncated, index))
                    {
                        if (suppressedDepth == 0) AppendMarker(builder, "[剧透内容]");
                        break;
                    }
                    if (!parsed)
                    {
                        AppendText(builder, "[", suppressedDepth > 0);
                        index++;
                        continue;
                    }
                    AppendText(builder, literal, suppressedDepth > 0);
                    index = close + 1;
                    continue;
                }
                if (IsSpoilerPrefix(truncated, index))
                {
                    if (suppressedDepth == 0) AppendMarker(builder, "[剧透内容]");
                    break;
                }
            }
            if (suppressedDepth > 0)
            {
                AdvanceOne(truncated, ref index);
                continue;
            }
            AppendOne(builder, truncated, ref index);
        }
        return FinalizeText(builder.ToString());
    }

    private static bool TryParseTag(string literal, out string name, out bool closing, out string? value)
    {
        name = string.Empty;
        closing = false;
        value = null;
        if (literal.Length < 3 || literal[0] != '[' || literal[^1] != ']') return false;
        var body = literal[1..^1].Trim();
        if (body.Length == 0 || body.Contains('[')) return false;
        closing = body[0] == '/';
        var content = closing ? body[1..].Trim() : body;
        if (content.Length == 0) return false;
        var equals = content.IndexOf('=');
        name = (equals >= 0 ? content[..equals] : content).Trim().ToLowerInvariant();
        if (name.Length == 0 || !name.All(char.IsLetter)) return false;
        if (equals >= 0)
        {
            if (closing) return false;
            value = content[(equals + 1)..].Trim();
        }
        return true;
    }

    private static bool IsSupportedTag(string name) =>
        name is "b" or "i" or "u" or "s" or "quote" or "mask" or "spoiler" or "url" or "color" or "size";

    private static bool IsSpoilerPrefix(string text, int index)
    {
        foreach (var name in new[] { "spoiler", "mask" })
        {
            var prefix = "[" + name;
            if (index + prefix.Length > text.Length) continue;
            if (!text.AsSpan(index, prefix.Length).Equals(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (index + prefix.Length == text.Length) return true;
            var next = text[index + prefix.Length];
            if (!char.IsLetter(next)) return true;
        }
        return false;
    }

    private static void AppendText(StringBuilder builder, string text, bool suppressed)
    {
        if (suppressed) return;
        var index = 0;
        while (index < text.Length)
        {
            AppendOne(builder, text, ref index);
        }
    }

    private static void AppendMarker(StringBuilder builder, string marker)
    {
        if (builder.Length + marker.Length <= MaxOutputChars)
        {
            builder.Append(marker);
        }
    }

    private static void AppendOne(StringBuilder builder, string text, ref int index)
    {
        var ch = text[index];
        if (ch == '\r')
        {
            if (index + 1 < text.Length && text[index + 1] == '\n') index++;
            if (builder.Length < MaxOutputChars) builder.Append('\n');
            index++;
            return;
        }
        if (ch == '\n')
        {
            if (builder.Length < MaxOutputChars) builder.Append('\n');
            index++;
            return;
        }
        if (ch == '\t')
        {
            if (builder.Length < MaxOutputChars) builder.Append(' ');
            index++;
            return;
        }
        if (char.IsHighSurrogate(ch))
        {
            if (index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
            {
                if (builder.Length + 2 <= MaxOutputChars)
                {
                    builder.Append(ch);
                    builder.Append(text[index + 1]);
                }
                index += 2;
                return;
            }
            index++;
            return;
        }
        if (char.IsLowSurrogate(ch) || char.IsControl(ch))
        {
            index++;
            return;
        }
        if (builder.Length < MaxOutputChars) builder.Append(ch);
        index++;
    }

    private static void AdvanceOne(string text, ref int index)
    {
        if (char.IsHighSurrogate(text[index]) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
        {
            index += 2;
            return;
        }
        index++;
    }

    private static string FinalizeText(string raw)
    {
        var normalized = new StringBuilder(raw.Length);
        var consecutiveNewlines = 0;
        var index = 0;
        while (index < raw.Length)
        {
            var ch = raw[index];
            if (ch == '\n')
            {
                if (consecutiveNewlines < 2) normalized.Append('\n');
                consecutiveNewlines++;
                index++;
                continue;
            }
            consecutiveNewlines = 0;
            if (char.IsHighSurrogate(ch) && index + 1 < raw.Length && char.IsLowSurrogate(raw[index + 1]))
            {
                normalized.Append(ch);
                normalized.Append(raw[index + 1]);
                index += 2;
                continue;
            }
            if (!char.IsControl(ch) && !char.IsSurrogate(ch)) normalized.Append(ch);
            index++;
        }
        var result = normalized.ToString().Trim();
        if (result.Length > MaxOutputChars)
        {
            var cut = MaxOutputChars;
            if (cut > 1 && char.IsHighSurrogate(result[cut - 1])) cut--;
            result = result[..cut].TrimEnd();
        }
        return result;
    }
}
