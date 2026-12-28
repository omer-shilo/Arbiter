using System.Text.Json.Serialization;

namespace Arbiter.Api;

public sealed record ModelListResponse
{
    [JsonPropertyName("object")]
    public string Object { get; init; } = "list";

    [JsonPropertyName("data")]
    public IReadOnlyList<ModelCard> Data { get; init; } = [];
}

public sealed record ModelCard
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("object")]
    public string Object { get; init; } = "model";

    [JsonPropertyName("created")]
    public long Created { get; init; }

    [JsonPropertyName("owned_by")]
    public string OwnedBy { get; init; } = "arbiter";
}

public sealed record ErrorResponse
{
    [JsonPropertyName("error")]
    public required ErrorBody Error { get; init; }
}

public sealed record ErrorBody
{
    [JsonPropertyName("message")]
    public required string Message { get; init; }

    [JsonPropertyName("type")]
    public required string Type { get; init; }
}
