using System.Text.Json.Serialization;

namespace Arbiter.State;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SessionPhase
{
    Init,
    LocalLoopActive,
    CloudPlanning,
    LocalExecutingPlan,
    CloudLedActive,
    CloudEscalated,
    BudgetHalted
}
