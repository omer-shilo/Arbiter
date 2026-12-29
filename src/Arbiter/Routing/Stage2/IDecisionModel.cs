namespace Arbiter.Routing.Stage2;

public interface IDecisionModel
{
    Task<SystemOneDecision> DecideAsync(StateSummary summary, CancellationToken ct);
}
