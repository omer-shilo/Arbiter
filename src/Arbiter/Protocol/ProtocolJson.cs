using System.Text.Json;
using System.Text.Json.Serialization;

namespace Arbiter.Protocol;

public static class ProtocolJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters =
        {
            new MessageContentConverter()
        },
        // Allow unknown fields to be preserved
        PropertyNameCaseInsensitive = true
    };
}