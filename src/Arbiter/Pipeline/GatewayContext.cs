using System.Text.Json;
using Arbiter.Protocol;
using Arbiter.Redaction;
using Arbiter.Routing;
using Arbiter.State;

namespace Arbiter.Pipeline;

/// <summary>Mutable metadata collected while a request moves through the gateway pipeline.</summary>
public sealed class ResponseMetadata
{
    private readonly System.Text.StringBuilder _responseText = new();

    /// <summary>Backend tier that served (or was selected to serve) the turn.</summary>
    public string? Tier { get; set; }

    /// <summary>Backend model id selected for the turn.</summary>
    public string? Model { get; set; }

    /// <summary>Router mode name for the turn log.</summary>
    public string? Mode { get; set; }

    public string? Phase { get; set; }

    public bool Escalated { get; set; }

    public string? EscalationReason { get; set; }

    public JsonElement? RoutingFeatures { get; set; }

    public string? RoutingFeaturesJson { get; set; }

    public Usage? Usage { get; set; }

    public Exception? Failure { get; set; }

    public bool Failed { get; set; }

    public bool WasLocal { get; set; }

    public bool ProducedToolCalls { get; set; }

    public bool HasMeaningfulContent { get; set; }

    public string ResponseText => _responseText.ToString();

    public void ObserveChunk(ChatCompletionChunk chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);

        if (chunk.Usage is not null)
        {
            Usage = chunk.Usage;
        }

        if (chunk.Choices is null)
        {
            return;
        }

        foreach (var choice in chunk.Choices)
        {
            if (choice.Delta?.Content is { } content)
            {
                var text = content.ExtractText();
                if (text.Length > 0)
                {
                    _responseText.Append(text);
                    HasMeaningfulContent = true;
                }
            }

            if (choice.Delta?.ToolCalls is { Count: > 0 })
            {
                ProducedToolCalls = true;
            }
        }
    }

    public void ObserveCompletion(ChatCompletion completion)
    {
        ArgumentNullException.ThrowIfNull(completion);

        if (completion.Usage is not null)
        {
            Usage = completion.Usage;
        }

        if (completion.Choices is null)
        {
            return;
        }

        foreach (var choice in completion.Choices)
        {
            if (choice.Message?.Content is { } content)
            {
                var text = content.ExtractText();
                if (text.Length > 0)
                {
                    _responseText.Append(text);
                    HasMeaningfulContent = true;
                }
            }

            if (choice.Message?.ToolCalls is { Count: > 0 })
            {
                ProducedToolCalls = true;
            }
        }
    }
}

/// <summary>Per-request mutable state shared by the gateway pipeline steps.</summary>
public sealed class GatewayContext
{
    public const string TierHeader = "X-GW-Tier";
    public const string PhaseHeader = "X-GW-Phase";
    public const string EscalatedHeader = "X-GW-Escalated";

    public required ChatCompletionRequest Request { get; set; }

    public required string SessionId { get; init; }

    public SessionState? SessionState { get; set; }

    public RouterDecision? Decision { get; set; }

    public ResponseMetadata ResponseMetadata { get; } = new();

    public required RedactionScope RedactionScope { get; init; }

    public required IGatewayResponseWriter ResponseWriter { get; init; }

    public CancellationToken CancellationToken { get; set; }

    public decimal SessionSpendUsd { get; set; }

    public decimal DailySpendUsd { get; set; }

    /// <summary>Header mutations exposed back to the endpoint for pre-flush application.</summary>
    public Dictionary<string, string> ResponseHeaders { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True once the endpoint has written/applied the response headers for the first time.</summary>
    public bool HeadersFlushed { get; set; }

    /// <summary>Copies the current response metadata into the pending HTTP header mutations.</summary>
    public void SyncResponseHeaders()
    {
        ResponseHeaders[TierHeader] = ResponseMetadata.Tier ?? "none";
        ResponseHeaders[PhaseHeader] = ResponseMetadata.Phase ?? "unknown";
        var escalated = ResponseMetadata.Escalated ||
            SessionState?.Phase == SessionPhase.CloudEscalated;
        ResponseHeaders[EscalatedHeader] = escalated ? "true" : "false";
    }
}
