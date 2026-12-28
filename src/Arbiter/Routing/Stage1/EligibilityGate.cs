using Arbiter.Config;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Arbiter.Routing.Stage1;

/// <summary>Evaluates Stage 1 rules strictly in blueprint priority order.</summary>
public sealed class EligibilityGate
{
    private readonly IReadOnlyList<IEligibilityRule> _rules;

    public EligibilityGate(IEnumerable<IEligibilityRule> rules)
    {
        _rules = rules.ToList();
    }

    public IReadOnlyList<IEligibilityRule> Rules => _rules;

    public RoutingDecision? Evaluate(RoutingContext ctx)
    {
        foreach (var rule in _rules)
        {
            var decision = rule.Evaluate(ctx);
            if (decision is not null)
            {
                return decision;
            }
        }

        return null;
    }
}

public static class Stage1Registration
{
    public static IServiceCollection AddStage1EligibilityGate(this IServiceCollection services)
    {
        // Registration order is contractual: it is the blueprint §5 Stage 1 priority order.
        services.AddSingleton<IEligibilityRule>(sp =>
            new BudgetBreakerRule(sp.GetRequiredService<IOptions<GatewayOptions>>().Value));
        services.AddSingleton<IEligibilityRule, UtilityFastPathRule>();
        services.AddSingleton<IEligibilityRule, ExplicitOverrideRule>();
        services.AddSingleton<IEligibilityRule>(sp =>
            new PrivacyHardGateRule(sp.GetRequiredService<IOptions<GatewayOptions>>().Value));
        services.AddSingleton<IEligibilityRule, CloudLatchRule>();
        services.AddSingleton<IEligibilityRule>(sp =>
            new ContextCeilingRule(sp.GetRequiredService<IOptions<GatewayOptions>>().Value));
        services.AddSingleton<EligibilityGate>();
        return services;
    }
}
