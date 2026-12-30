using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace UnUPlayer.App.MediaServer;

[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(JellyfinPublicInfoDto))]
[JsonSerializable(typeof(JellyfinAuthenticateRequestDto))]
[JsonSerializable(typeof(JellyfinAuthenticationResultDto))]
[JsonSerializable(typeof(JellyfinItemsResultDto))]
[JsonSerializable(typeof(JellyfinItemDto))]
[JsonSerializable(typeof(JellyfinPlaybackRequestDto))]
[JsonSerializable(typeof(JellyfinPlaybackInfoDto))]
[JsonSerializable(typeof(JellyfinPlaybackProgressDto))]
[JsonSerializable(typeof(JellyfinPlaybackStoppedDto))]
[JsonSerializable(typeof(EmbyPublicInfoDto))]
[JsonSerializable(typeof(EmbyAuthenticateRequestDto))]
[JsonSerializable(typeof(EmbyAuthenticationResultDto))]
[JsonSerializable(typeof(EmbyItemsResultDto))]
[JsonSerializable(typeof(EmbyItemDto))]
[JsonSerializable(typeof(EmbyPlaybackRequestDto))]
[JsonSerializable(typeof(EmbyPlaybackInfoDto))]
[JsonSerializable(typeof(EmbyPlaybackProgressDto))]
[JsonSerializable(typeof(EmbyPlaybackStoppedDto))]
internal partial class MediaServerJsonContext : JsonSerializerContext
{
}

internal static class MediaServerJson
{
    public static string Serialize<T>(T value, JsonTypeInfo<T> typeInfo) => JsonSerializer.Serialize(value, typeInfo);

    public static T Deserialize<T>(string json, string operation, JsonTypeInfo<T> typeInfo)
    {
        try
        {
            return JsonSerializer.Deserialize(json, typeInfo) ?? throw new MediaServerProtocolException(operation);
        }
        catch (JsonException)
        {
            throw new MediaServerProtocolException(operation);
        }
        catch (NotSupportedException)
        {
            throw new MediaServerProtocolException(operation);
        }
        catch (InvalidOperationException)
        {
            throw new MediaServerProtocolException(operation);
        }
    }
}
