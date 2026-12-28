using Arbiter.Protocol;
using Arbiter.State;

namespace Arbiter.Routing.Stage1;

/// <summary>Inputs a Stage 1 eligibility rule may read. Rules must not mutate it.</summary>
public sealed class RoutingContext
{
    public ChatCompletionRequest Request { get; init; } = new();
    public SessionState SessionState { get; init; } = new();
    public string VirtualModelId { get; init; } = string.Empty;
    public decimal SessionSpendUsd { get; init; }
    public decimal DailySpendUsd { get; init; }
    public int EstimatedInputTokens { get; init; }
}
