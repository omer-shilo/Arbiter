using System.Collections.Frozen;
using Arbiter.Config;

namespace Arbiter.FinOps;

/// <summary>USD per 1M tokens.</summary>
public readonly record struct Pricing(decimal InputUsd, decimal CachedInputUsd, decimal OutputUsd)
{
    public static readonly Pricing Zero = new(0m, 0m, 0m);
}

/// <summary>
/// Config-backed pricing table. Config keys under <c>gateway:finops:pricing</c> are model ids
/// (or <c>backend/model</c>), with the reserved key <c>frontier</c> overriding the counterfactual
/// reference pricing. Local (ollama) models are always free; unknown cloud models fall back to
/// frontier pricing so budgets never under-count.
/// </summary>
public class ModelPricing
{
    public const decimal PerMillion = 1_000_000m;

    public static readonly Pricing BuiltInFrontier = new(3.00m, 0.30m, 15.00m);

    private static readonly Dictionary<string, Pricing> BuiltInTable = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gpt-4o"] = new(2.50m, 1.25m, 10.00m),
        ["gpt-4o-mini"] = new(0.15m, 0.075m, 0.60m),
        ["gpt-4.1"] = new(2.00m, 0.50m, 8.00m),
        ["gpt-4.1-mini"] = new(0.40m, 0.10m, 1.60m),
        ["gpt-5"] = new(1.25m, 0.125m, 10.00m),
        ["o3"] = new(2.00m, 0.50m, 8.00m),
        ["o4-mini"] = new(1.10m, 0.275m, 4.40m),
        ["claude-sonnet-4-5"] = new(3.00m, 0.30m, 15.00m),
        ["claude-opus-4-1"] = new(15.00m, 1.50m, 75.00m),
        ["claude-haiku-4-5"] = new(1.00m, 0.10m, 5.00m)
    };

    private readonly FrozenDictionary<string, Pricing> _table;

    public ModelPricing(GatewayOptions options)
        : this(options.FinOps)
    {
    }

    public ModelPricing(GatewayFinOpsOptions? finOpsOptions)
    {
        var table = new Dictionary<string, Pricing>(BuiltInTable, StringComparer.OrdinalIgnoreCase);
        var frontier = BuiltInFrontier;

        if (finOpsOptions?.Pricing is not null)
        {
            foreach (var (key, entry) in finOpsOptions.Pricing)
            {
                if (entry is null || string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                var pricing = new Pricing(entry.InputUsd, entry.CachedInputUsd, entry.OutputUsd);
                if (string.Equals(key, "frontier", StringComparison.OrdinalIgnoreCase))
                {
                    frontier = pricing;
                }
                else
                {
                    table[key] = pricing;
                }
            }
        }

        _table = table.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        Frontier = frontier;
    }

    public Pricing Frontier { get; }

    public Pricing For(string backendName, string model)
    {
        if (string.IsNullOrWhiteSpace(backendName) ||
            backendName.Contains("ollama", StringComparison.OrdinalIgnoreCase))
        {
            return Pricing.Zero;
        }

        if (!string.IsNullOrWhiteSpace(model))
        {
            var qualified = $"{backendName}/{model}";
            if (_table.TryGetValue(qualified, out var qualifiedPricing))
            {
                return qualifiedPricing;
            }

            if (_table.TryGetValue(model, out var modelPricing))
            {
                return modelPricing;
            }
        }

        return Frontier;
    }
}
