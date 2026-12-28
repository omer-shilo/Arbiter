using Arbiter.Backends;
using Arbiter.Config;
using Arbiter.Routing;

namespace Arbiter.Tests.Routing;

public class BackendResolverTests
{
    private static GatewayOptions DefaultOptions() => new()
    {
        Ollama = new GatewayOllamaOptions
        {
            FastModel = "qwen3:4b",
            CoderModel = "devstral"
        },
        Cloud = new GatewayCloudOptions
        {
            DefaultProvider = "openai",
            OpenAi = new GatewayCloudOpenAiOptions { Model = "gpt-4.1-mini" },
            Anthropic = new GatewayCloudAnthropicOptions { Model = "claude-sonnet-4-5" }
        }
    };

    [Fact]
    public void LocalFast_MapsToOllamaFastModel()
    {
        var resolver = new BackendResolver(DefaultOptions());

        var target = resolver.Resolve("gw/local-fast");

        Assert.Equal("ollama", target.BackendName);
        Assert.Equal("qwen3:4b", target.Model);
    }

    [Theory]
    [InlineData("gw/auto")]
    [InlineData("gw/plan")]
    [InlineData("gw/exec")]
    public void AutoPlanExec_MapToOllamaCoderModelPlaceholder(string virtualModel)
    {
        var resolver = new BackendResolver(DefaultOptions());

        var target = resolver.Resolve(virtualModel);

        Assert.Equal("ollama", target.BackendName);
        Assert.Equal("devstral", target.Model);
    }

    [Fact]
    public void Cloud_DefaultProviderOpenAi_MapsToCloudOpenAi()
    {
        var resolver = new BackendResolver(DefaultOptions());

        var target = resolver.Resolve("gw/cloud");

        Assert.Equal("cloud-openai", target.BackendName);
        Assert.Equal("gpt-4.1-mini", target.Model);
    }

    [Theory]
    [InlineData("anthropic")]
    [InlineData("Anthropic")]
    public void Cloud_DefaultProviderAnthropic_MapsToCloudAnthropic(string provider)
    {
        var options = DefaultOptions();
        options.Cloud.DefaultProvider = provider;
        var resolver = new BackendResolver(options);

        var target = resolver.Resolve("gw/cloud");

        Assert.Equal("cloud-anthropic", target.BackendName);
        Assert.Equal("claude-sonnet-4-5", target.Model);
    }

    [Fact]
    public void Cloud_UnknownDefaultProvider_ThrowsBackendNotConfigured()
    {
        var options = DefaultOptions();
        options.Cloud.DefaultProvider = "mystery";
        var resolver = new BackendResolver(options);

        Assert.Throws<BackendNotConfiguredException>(() => resolver.Resolve("gw/cloud"));
    }

    [Fact]
    public void UnknownVirtualModel_ThrowsBackendNotConfigured()
    {
        var resolver = new BackendResolver(DefaultOptions());

        Assert.Throws<BackendNotConfiguredException>(() => resolver.Resolve("gpt-4o"));
    }
}
