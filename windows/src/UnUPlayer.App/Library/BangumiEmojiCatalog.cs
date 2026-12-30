using System.Globalization;

namespace UnUPlayer.App.Library;

/// <summary>Bangumi 表情码到站内图片路径的映射；无效区间或畸形码返回 null 由界面回落文本。</summary>
public static class BangumiEmojiCatalog
{
    internal static readonly string[] ClassicTextStickerCodes =
    [
        "=A=", "=w=", "-w=", "S_S", "=v=", "@_@", "=W=", "TAT",
        "T_T", "='=", "=3=", "= ='", "=///=", "=.,=", ":P", "LOL",
    ];

    private static readonly Dictionary<string, int> ClassicTextStickerFiles = BuildClassicMap();

    private static readonly Dictionary<int, string> Tv500StickerExtensions = new()
    {
        [500] = "gif", [501] = "gif", [502] = "png", [503] = "png", [504] = "png",
        [505] = "gif", [506] = "png", [507] = "png", [508] = "png", [509] = "png",
        [510] = "png", [511] = "png", [512] = "png", [513] = "png", [514] = "png",
        [515] = "gif", [516] = "gif", [517] = "gif", [518] = "gif", [519] = "gif",
        [520] = "png", [521] = "gif", [522] = "gif", [523] = "gif", [524] = "png",
        [525] = "png", [526] = "png", [527] = "png", [528] = "png", [529] = "png",
    };

    public static string? ImagePath(string? code)
    {
        if (string.IsNullOrEmpty(code)) return null;
        if (ClassicTextStickerFiles.TryGetValue(code, out var classicFile))
        {
            return $"img/smiles/{classicFile}.gif";
        }
        if (code.StartsWith("bgm", StringComparison.Ordinal))
        {
            return BgmImagePath(code[3..]);
        }
        foreach (var prefix in new[] { "musume_", "blake_" })
        {
            if (!code.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (!TryParseDigits(code[prefix.Length..], out var number) || number is < 1 or > 118)
            {
                return null;
            }
            var name = prefix[..^1];
            return $"img/smiles/{name}/{prefix}{number.ToString("00", CultureInfo.InvariantCulture)}.gif";
        }
        return null;
    }

    private static string? BgmImagePath(string numberPart)
    {
        if (!TryParseDigits(numberPart, out var number)) return null;
        var name = number.ToString("00", CultureInfo.InvariantCulture);
        return number switch
        {
            >= 1 and <= 10 => $"img/smiles/bgm/{name}.png",
            11 => "img/smiles/bgm/11.gif",
            >= 12 and <= 22 => $"img/smiles/bgm/{name}.png",
            23 => "img/smiles/bgm/23.gif",
            >= 24 and <= 125 => $"img/smiles/tv/{(number - 23).ToString("00", CultureInfo.InvariantCulture)}.gif",
            >= 200 and <= 238 => $"img/smiles/tv_vs/bgm_{number}.png",
            >= 500 and <= 529 when Tv500StickerExtensions.TryGetValue(number, out var extension) =>
                $"img/smiles/tv_500/bgm_{number}.{extension}",
            _ => null,
        };
    }

    private static bool TryParseDigits(string value, out int number)
    {
        number = 0;
        if (value.Length == 0) return false;
        foreach (var ch in value)
        {
            if (ch is < '0' or > '9') return false;
        }
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }

    private static Dictionary<string, int> BuildClassicMap()
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < ClassicTextStickerCodes.Length; index++)
        {
            map[ClassicTextStickerCodes[index]] = index + 1;
        }
        return map;
    }
}
