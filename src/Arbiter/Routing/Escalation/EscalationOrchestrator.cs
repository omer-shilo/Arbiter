using System.Text.Json;
using Arbiter.Protocol;
using Arbiter.State;

namespace Arbiter.Routing.Escalation;

public sealed class EscalationHandoff
{
    public required ChatCompletionRequest CompactedRequest { get; init; }
    public required IAsyncEnumerable<ChatCompletionChunk> Stream { get; init; }
    public string HandoffBlock { get; init; } = string.Empty;
}

/// <summary>
/// Composes an escalation: latches the session, builds the compact replacement context through
/// <see cref="HandoffCompactor"/>, and dispatches it through <see cref="ICloudEgressChain"/> —
/// never directly to a raw cloud backend.
/// </summary>
public sealed class EscalationOrchestrator
{
    private readonly HandoffCompactor _compactor;
    private readonly ICloudEgressChain _egressChain;

    public EscalationOrchestrator(
        HandoffCompactor compactor, ICloudEgressChain egressChain)
    {
        ArgumentNullException.ThrowIfNull(compactor);
        ArgumentNullException.ThrowIfNull(egressChain);

        _compactor = compactor;
        _egressChain = egressChain;
    }

    public Task<EscalationHandoff> EscalateStreamAsync(
        ChatCompletionRequest originalRequest,
        EscalationSignal signal,
        SessionState state,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(originalRequest);
        ArgumentNullException.ThrowIfNull(signal);
        ArgumentNullException.ThrowIfNull(state);
        ct.ThrowIfCancellationRequested();

        var (compacted, handoffBlock) = BuildCompactedRequest(originalRequest, signal, state);
        var stream = _egressChain.StreamAsync(compacted, state, ct);
        return Task.FromResult(new EscalationHandoff
        {
            CompactedRequest = compacted,
            Stream = stream,
            HandoffBlock = handoffBlock
        });
    }

    public async Task<ChatCompletion> EscalateCompleteAsync(
        ChatCompletionRequest originalRequest,
        EscalationSignal signal,
        SessionState state,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(originalRequest);
        ArgumentNullException.ThrowIfNull(signal);
        ArgumentNullException.ThrowIfNull(state);
        ct.ThrowIfCancellationRequested();

        var (compacted, _) = BuildCompactedRequest(originalRequest, signal, state);
        return await _egressChain.CompleteAsync(compacted, state, ct);
    }

    private (ChatCompletionRequest Compacted, string HandoffBlock) BuildCompactedRequest(
        ChatCompletionRequest originalRequest,
        EscalationSignal signal,
        SessionState state)
    {
        state.LatchCloud(signal.Kind.ToString());

        var messages = originalRequest.Messages ?? new List<ChatMessage>();
        var handoff = _compactor.Compact(new HandoffRequest
        {
            SystemPrompt = messages.FindFirstSystemText() ?? string.Empty,
            FirstUserMessage = messages.FindFirstUserText() ?? string.Empty,
            State = state,
            Messages = messages,
            Escalation = signal,
            LatestError = FindLatestError(signal, messages)
        });

        var compacted = new ChatCompletionRequest
        {
            Model = originalRequest.Model,
            Messages = handoff.Messages,
            Tools = originalRequest.Tools is null
                ? null
                : new List<ChatTool>(originalRequest.Tools),
            ToolChoice = originalRequest.ToolChoice,
            Stream = originalRequest.Stream,
            StreamOptions = originalRequest.StreamOptions,
            MaxTokens = originalRequest.MaxTokens,
            Temperature = originalRequest.Temperature,
            User = originalRequest.User,
            Extra = new Dictionary<string, JsonElement>(originalRequest.Extra)
        };

        return (compacted, handoff.HandoffBlock);
    }

    private static string? FindLatestError(
        EscalationSignal signal, IReadOnlyList<ChatMessage> messages)
    {
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            var message = messages[i];
            if (!string.Equals(message.Role, "tool", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var text = message.Content?.ExtractText();
            if (!string.IsNullOrWhiteSpace(text) && LooksLikeError(text))
            {
                return text;
            }
        }

        return signal.Kind is EscalationSignalKind.MalformedToolCall
            or EscalationSignalKind.ToolLoop
            or EscalationSignalKind.ErrorFingerprint
            ? signal.Detail
            : null;
    }

    private static bool LooksLikeError(string text) =>
        text.Contains("error", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("fail", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("exception", StringComparison.OrdinalIgnoreCase);
}
