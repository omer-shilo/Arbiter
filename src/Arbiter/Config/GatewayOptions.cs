namespace Arbiter.Config;

public class GatewayOptions
{
    public GatewayServerOptions Server { get; set; } = new();
    public GatewayBudgetOptions Budget { get; set; } = new();
    public GatewayLimitsOptions Limits { get; set; } = new();
    public GatewayOllamaOptions Ollama { get; set; } = new();
    public GatewayCloudOptions Cloud { get; set; } = new();
    public GatewayDatabaseOptions Database { get; set; } = new();
    public GatewayPrivacyOptions Privacy { get; set; } = new();
    public GatewayStage2Options Stage2 { get; set; } = new();
    public GatewayToolsOptions Tools { get; set; } = new();
    public GatewayFinOpsOptions FinOps { get; set; } = new();
}

public class GatewayFinOpsOptions
{
    // Keyed by model id (e.g. "gpt-4o"), or "backend/model" for provider-specific overrides.
    // The reserved key "frontier" overrides the counterfactual reference pricing.
    public Dictionary<string, GatewayFinOpsPricingOptions> Pricing { get; set; } = new();
}

public class GatewayFinOpsPricingOptions
{
    public decimal InputUsd { get; set; }
    public decimal CachedInputUsd { get; set; }
    public decimal OutputUsd { get; set; }
}

public class GatewayServerOptions
{
    public string Url { get; set; } = "http://127.0.0.1:5050";
}

public class GatewayBudgetOptions
{
    public double MaxSessionSpendUsd { get; set; } = 1.50;
    public double MaxDailySpendUsd { get; set; } = 10.00;
    public bool DegradeToLocalOnCap { get; set; } = false;
}

public class GatewayLimitsOptions
{
    public int LocalMaxSafeInputTokens { get; set; } = 24000;
    public int LocalFirstTurnCap { get; set; } = 8;
    public int LocalExecTurnCap { get; set; } = 12;
    public int ConsecutiveNoOpLimit { get; set; } = 2;
    public int CompressionThresholdTokens { get; set; } = 4000;
    public int MaxToolsPerTurn { get; set; } = 10;
    public int InFlightBufferMs { get; set; } = 400;
}

public class GatewayOllamaOptions
{
    public string BaseUrl { get; set; } = "http://127.0.0.1:11434";
    public string CoderModel { get; set; } = "devstral";
    public string FastModel { get; set; } = "qwen3:4b";
    public string SystemOneModel { get; set; } = "kev:4b";
    public string SystemOneEndpoint { get; set; } = "/v1/systemone";
    public bool SystemOneEnabled { get; set; } = true;
    public int MaxLoadedModels { get; set; } = 3;
}

public class GatewayCloudOptions
{
    public string DefaultProvider { get; set; } = "openai";
    public GatewayCloudOpenAiOptions OpenAi { get; set; } = new();
    public GatewayCloudAnthropicOptions Anthropic { get; set; } = new();
}

public class GatewayCloudOpenAiOptions
{
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "";
}

public class GatewayCloudAnthropicOptions
{
    public string BaseUrl { get; set; } = "https://api.anthropic.com/v1";
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "";
    public bool CachePrompt { get; set; } = true;
}

public class GatewayDatabaseOptions
{
    public string Path { get; set; } = "data/arbiter.db";
}

public class GatewayPrivacyOptions
{
    public string[] ProtectedGlobs { get; set; } = [".env", "*.pem", ".gw-local-only"];
    public bool StrictLocalOnly { get; set; } = false;
}

public class GatewayStage2Options
{
    public double ConfidenceThreshold { get; set; } = 0.70;
}

public class GatewayToolsOptions
{
    public string[] DestructiveNames { get; set; } = ["write_file", "edit_file", "apply_patch", "execute", "bash", "run_command", "delete_file", "rm"];
    public string DestructivePolicy { get; set; } = "block";
}