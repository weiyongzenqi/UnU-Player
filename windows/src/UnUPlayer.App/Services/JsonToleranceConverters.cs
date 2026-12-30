using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace UnUPlayer.App.Services;

/// <summary>手改或旧版 settings.json 字段容错：数值字段接受数字/数字字符串，非法值返回 0 交给 Normalize 修正。</summary>
internal sealed class TolerantInt32JsonConverter : JsonConverter<int>
{
    public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number)
        {
            if (reader.TryGetInt32(out var value)) return value;
            if (reader.TryGetDouble(out var number)) return FromDouble(number);
            return NumberLooksNegative(ref reader) ? int.MinValue : int.MaxValue;
        }
        if (reader.TokenType == JsonTokenType.String)
        {
            var text = reader.GetString();
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)) return value;
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                ? FromDouble(number)
                : 0;
        }
        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
        {
            reader.Skip();
        }
        return 0;
    }

    public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options) =>
        writer.WriteNumberValue(value);

    private static int FromDouble(double value)
    {
        if (double.IsNaN(value)) return 0;
        if (value >= int.MaxValue) return int.MaxValue;
        if (value <= int.MinValue) return int.MinValue;
        return (int)Math.Round(value, MidpointRounding.AwayFromZero);
    }

    private static bool NumberLooksNegative(ref Utf8JsonReader reader)
    {
        try
        {
            var raw = reader.ValueSpan;
            return !raw.IsEmpty && raw[0] == (byte)'-';
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}

/// <summary>字符串设置字段容错：null/非字符串按空字符串处理，交给 Normalize 回落默认。</summary>
internal sealed class TolerantStringJsonConverter : JsonConverter<string>
{
    /// <summary>让字符串 null 也进入 Read 并归一为空字符串，而不是由框架直接返回 null。</summary>
    public override bool HandleNull => true;

    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String) return reader.GetString() ?? string.Empty;
        if (reader.TokenType == JsonTokenType.Null) return string.Empty;
        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) reader.Skip();
        return string.Empty;
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value);
}

/// <summary>网关设置区块容错：类型损坏的字段按空值/默认值读取，避免整份 settings.json 回退默认。</summary>
internal sealed class TolerantGatewaySettingsJsonConverter : JsonConverter<GatewaySettings>
{
    public override bool HandleNull => true;

    public override GatewaySettings Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var settings = new GatewaySettings();
        if (reader.TokenType == JsonTokenType.Null) return settings;
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return settings;
        }
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) return settings;
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                reader.Skip();
                continue;
            }
            var name = reader.GetString() ?? string.Empty;
            if (!reader.Read()) return settings;
            if (name.Equals("baseUrl", StringComparison.OrdinalIgnoreCase))
            {
                settings.BaseUrl = ReadString(ref reader);
            }
            else if (name.Equals("preferredIps", StringComparison.OrdinalIgnoreCase))
            {
                settings.PreferredIps = ReadString(ref reader);
            }
            else if (name.Equals("ipv6Enabled", StringComparison.OrdinalIgnoreCase))
            {
                settings.Ipv6Enabled = ReadBool(ref reader);
            }
            else if (name.Equals("apiKeyProtected", StringComparison.OrdinalIgnoreCase))
            {
                settings.ApiKeyProtected = ReadString(ref reader);
            }
            else if (name.Equals("apiKeyNeedsReentry", StringComparison.OrdinalIgnoreCase))
            {
                settings.ApiKeyNeedsReentry = ReadBool(ref reader);
            }
            else
            {
                reader.Skip();
            }
        }
        return settings;
    }

    public override void Write(Utf8JsonWriter writer, GatewaySettings value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("baseUrl", value.BaseUrl ?? string.Empty);
        writer.WriteString("preferredIps", value.PreferredIps ?? string.Empty);
        writer.WriteBoolean("ipv6Enabled", value.Ipv6Enabled);
        writer.WriteString("apiKeyProtected", value.ApiKeyProtected ?? string.Empty);
        writer.WriteBoolean("apiKeyNeedsReentry", value.ApiKeyNeedsReentry);
        writer.WriteEndObject();
    }

    private static string ReadString(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.String) return reader.GetString() ?? string.Empty;
        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) reader.Skip();
        return string.Empty;
    }

    private static bool ReadBool(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.True) return true;
        if (reader.TokenType == JsonTokenType.False) return false;
        if (reader.TokenType == JsonTokenType.String)
        {
            var text = reader.GetString();
            if (bool.TryParse(text, out var parsed)) return parsed;
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)) return number != 0;
            return false;
        }
        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) reader.Skip();
        return false;
    }
}
