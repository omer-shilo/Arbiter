using Arbiter.Config;
using Arbiter.FinOps;

namespace Arbiter.Tests.FinOps;

public class ModelPricingTests
{
    [Fact]
    public void LocalModels_AreFree()
    {
        var pricing = new ModelPricing(new GatewayOptions());

        Assert.Equal(Pricing.Zero, pricing.For("ollama", "qwen3:4b"));
        Assert.Equal(Pricing.Zero, pricing.For("ollama", "devstral"));
    }

    [Fact]
    public void BuiltInCloudModels_ReturnSeededPricing()
    {
        var pricing = new ModelPricing(new GatewayOptions());

        var gpt4o = pricing.For("cloud-openai", "gpt-4o");
        Assert.Equal(2.50m, gpt4o.InputUsd);
        Assert.Equal(1.25m, gpt4o.CachedInputUsd);
        Assert.Equal(10.00m, gpt4o.OutputUsd);

        var sonnet = pricing.For("cloud-anthropic", "claude-sonnet-4-5");
        Assert.Equal(3.00m, sonnet.InputUsd);
        Assert.Equal(0.30m, sonnet.CachedInputUsd);
        Assert.Equal(15.00m, sonnet.OutputUsd);
    }

    [Fact]
    public void ConfigOverrides_BuiltInPricingByModelAndBackendQualifiedKey()
    {
        var options = new GatewayOptions();
        options.FinOps.Pricing["gpt-4o"] = new GatewayFinOpsPricingOptions
        {
            InputUsd = 1.00m,
            CachedInputUsd = 0.25m,
            OutputUsd = 4.00m
        };
        options.FinOps.Pricing["cloud-anthropic/claude-sonnet-4-5"] = new GatewayFinOpsPricingOptions
        {
            InputUsd = 9.00m,
            CachedInputUsd = 0.90m,
            OutputUsd = 45.00m
        };
        var pricing = new ModelPricing(options);

        var gpt = pricing.For("cloud-openai", "gpt-4o");
        Assert.Equal(1.00m, gpt.InputUsd);
        Assert.Equal(0.25m, gpt.CachedInputUsd);
        Assert.Equal(4.00m, gpt.OutputUsd);

        var sonnet = pricing.For("cloud-anthropic", "claude-sonnet-4-5");
        Assert.Equal(9.00m, sonnet.InputUsd);
        Assert.Equal(0.90m, sonnet.CachedInputUsd);
        Assert.Equal(45.00m, sonnet.OutputUsd);
    }

    [Fact]
    public void Frontier_DefaultsToBuiltIn_AndCanBeOverriddenByConfig()
    {
        var defaultPricing = new ModelPricing(new GatewayOptions());
        Assert.Equal(ModelPricing.BuiltInFrontier, defaultPricing.Frontier);

        var options = new GatewayOptions();
        options.FinOps.Pricing["frontier"] = new GatewayFinOpsPricingOptions
        {
            InputUsd = 10m,
            CachedInputUsd = 1m,
            OutputUsd = 50m
        };
        var custom = new ModelPricing(options);
        Assert.Equal(new Pricing(10m, 1m, 50m), custom.Frontier);

        // Unknown cloud models conservatively fall back to frontier pricing.
        Assert.Equal(custom.Frontier, custom.For("cloud-openai", "mystery-model"));
    }
}
