using System.Globalization;
using System.Xml;

namespace UnUPlayer.App.Danmaku;

/// <summary>
/// B 站 XML 弹幕解析：&lt;d p="time,mode,fontsize,color,..."&gt;text&lt;/d&gt;。
/// 只取 p 前 4 段，禁用 DTD 与外部解析器，非法条目跳过，结果按时间升序排序。
/// </summary>
public static class BiliXmlParser
{
    public const int MaxEntries = 200_000;
    public const int MaxTextLength = 2000;
    private const int MaxPValueLength = 512;

    public static IReadOnlyList<DanmakuEntry> Parse(string xml)
    {
        if (string.IsNullOrEmpty(xml)) return [];
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = false,
            CloseInput = true,
            MaxCharactersFromEntities = 0,
            MaxCharactersInDocument = 64L * 1024 * 1024,
        };
        var entries = new List<DanmakuEntry>();
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), settings);
            reader.MoveToContent();
            while (!reader.EOF)
            {
                if (reader.NodeType == XmlNodeType.Element &&
                    reader.LocalName.Equals("d", StringComparison.OrdinalIgnoreCase))
                {
                    var p = reader.GetAttribute("p");
                    var text = reader.ReadElementContentAsString();
                    if (entries.Count >= MaxEntries) continue;
                    if (TryParseEntry(p, text, out var entry)) entries.Add(entry);
                    continue;
                }
                reader.Read();
            }
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException("弹幕 XML 解析失败", ex);
        }
        entries.Sort(static (left, right) => left.TimeSec.CompareTo(right.TimeSec));
        return entries;
    }

    private static bool TryParseEntry(string? p, string? text, out DanmakuEntry entry)
    {
        entry = null!;
        if (string.IsNullOrWhiteSpace(p) || p.Length > MaxPValueLength) return false;
        var parts = p.Split(',');
        if (parts.Length < 4) return false;
        if (!double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var time) ||
            !double.IsFinite(time) || time < 0)
        {
            return false;
        }
        if (!int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var mode) ||
            !int.TryParse(parts[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var fontSize) ||
            !int.TryParse(parts[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var color))
        {
            return false;
        }
        var normalizedText = text ?? string.Empty;
        if (normalizedText.Length > MaxTextLength) normalizedText = normalizedText[..MaxTextLength];
        if (string.IsNullOrWhiteSpace(normalizedText)) return false;
        entry = new DanmakuEntry(
            time,
            DanmakuModeExtensions.FromCode(mode),
            color,
            normalizedText,
            DanmakuSource.Bilibili,
            fontSize);
        return true;
    }
}
