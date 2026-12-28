using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;
using Arbiter.Config;

namespace Arbiter.Tests.Config;

public class GatewayOptionsTests
{
    [Fact]
    public void AllDefaultsAreSetCorrectly()
    {
        // Test that the options can be created and all default values are set correctly
        var options = new GatewayOptions();
        
        // Test Server section
        Assert.Equal("http://127.0.0.1:5050", options.Server.Url);
        
        // Test Budget section
        Assert.Equal(1.50, options.Budget.MaxSessionSpendUsd);
        Assert.Equal(10.00, options.Budget.MaxDailySpendUsd);
        Assert.False(options.Budget.DegradeToLocalOnCap);
        
        // Test Limits section
        Assert.Equal(24000, options.Limits.LocalMaxSafeInputTokens);
        Assert.Equal(8, options.Limits.LocalFirstTurnCap);
        Assert.Equal(12, options.Limits.LocalExecTurnCap);
        Assert.Equal(2, options.Limits.ConsecutiveNoOpLimit);
        Assert.Equal(4000, options.Limits.CompressionThresholdTokens);
        Assert.Equal(10, options.Limits.MaxToolsPerTurn);
        Assert.Equal(400, options.Limits.InFlightBufferMs);
        
        // Test Ollama section
        Assert.Equal("http://127.0.0.1:11434", options.Ollama.BaseUrl);
        Assert.Equal("devstral", options.Ollama.CoderModel);
        Assert.Equal("qwen3:4b", options.Ollama.FastModel);
        Assert.Equal("kev:4b", options.Ollama.SystemOneModel);
        Assert.Equal("/v1/systemone", options.Ollama.SystemOneEndpoint);
        Assert.True(options.Ollama.SystemOneEnabled);
        Assert.Equal(3, options.Ollama.MaxLoadedModels);
        
        // Test Cloud section
        Assert.Equal("openai", options.Cloud.DefaultProvider);
        
        // Test OpenAI cloud settings
        Assert.Equal("https://api.openai.com/v1", options.Cloud.OpenAi.BaseUrl);
        Assert.Equal("", options.Cloud.OpenAi.ApiKey);
        Assert.Equal("", options.Cloud.OpenAi.Model);
        
        // Test Anthropic cloud settings
        Assert.Equal("https://api.anthropic.com/v1", options.Cloud.Anthropic.BaseUrl);
        Assert.Equal("", options.Cloud.Anthropic.ApiKey);
        Assert.Equal("", options.Cloud.Anthropic.Model);
        Assert.True(options.Cloud.Anthropic.CachePrompt);
        
        // Test Database section
        Assert.Equal("data/arbiter.db", options.Database.Path);
        
        // Test Privacy section
        Assert.Equal(".env", options.Privacy.ProtectedGlobs[0]);
        Assert.Equal("*.pem", options.Privacy.ProtectedGlobs[1]);
        Assert.Equal(".gw-local-only", options.Privacy.ProtectedGlobs[2]);
        Assert.False(options.Privacy.StrictLocalOnly);
        
        // Test Stage2 section
        Assert.Equal(0.70, options.Stage2.ConfidenceThreshold);
        
        // Test Tools section
        Assert.Equal("write_file", options.Tools.DestructiveNames[0]);
        Assert.Equal("edit_file", options.Tools.DestructiveNames[1]);
        Assert.Equal("apply_patch", options.Tools.DestructiveNames[2]);
        Assert.Equal("execute", options.Tools.DestructiveNames[3]);
        Assert.Equal("bash", options.Tools.DestructiveNames[4]);
        Assert.Equal("run_command", options.Tools.DestructiveNames[5]);
        Assert.Equal("delete_file", options.Tools.DestructiveNames[6]);
        Assert.Equal("rm", options.Tools.DestructiveNames[7]);
        Assert.Equal("block", options.Tools.DestructivePolicy);
    }
}