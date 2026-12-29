using System.Collections.Concurrent;
using Arbiter.Backends;
using Arbiter.Config;
using Microsoft.Extensions.Logging;

namespace Arbiter.Routing;

public sealed record BackendTarget(string BackendName, string Model);

/// <summary>
/// Static mapping from virtual gateway model ids to a registered backend name and backend model id.
/// No routing intelligence lives here; T20 replaces the gw/auto placeholder with the hybrid router.
/// </summary>
public sealed partial class BackendResolver
{
    public const string OllamaFastModel = "gw/local-fast";
    public const string AutoModel = "gw/auto";
    public const string PlanModel = "gw/plan";
    public const string ExecModel = "gw/exec";
    public const string CloudModel = "gw/cloud";

    private readonly ConcurrentDictionary<string, byte> _warnedModels = new(StringComparer.Ordinal);
    private readonly GatewayOptions _options;
    private readonly ILogger<BackendResolver>? _logger;

    public BackendResolver(GatewayOptions options, ILogger<BackendResolver>? logger = null)
    {
        _options = options;
        _logger = logger;
    }

    public BackendTarget Resolve(string virtualModelId)
    {
        switch (virtualModelId)
        {
            case OllamaFastModel:
                return new BackendTarget("ollama", _options.Ollama.FastModel);
            case AutoModel:
            case PlanModel:
            case ExecModel:
                WarnAutoRoutingInactiveOnce(virtualModelId);
                return new BackendTarget("ollama", _options.Ollama.CoderModel);
            case CloudModel:
                return ResolveCloud();
            default:
                throw new BackendNotConfiguredException(
                    virtualModelId, $"Unknown model '{virtualModelId}'.");
        }
    }

    private BackendTarget ResolveCloud() => ResolveCloudTarget(_options);

    public static BackendTarget ResolveCloudTarget(GatewayOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var provider = (options.Cloud.DefaultProvider ?? string.Empty).Trim();
        if (string.Equals(provider, "anthropic", StringComparison.OrdinalIgnoreCase))
        {
            return new BackendTarget("cloud-anthropic", options.Cloud.Anthropic.Model);
        }

        if (string.Equals(provider, "openai", StringComparison.OrdinalIgnoreCase))
        {
            return new BackendTarget("cloud-openai", options.Cloud.OpenAi.Model);
        }

        throw new BackendNotConfiguredException(
            "cloud",
            $"Unsupported gateway:cloud:defaultProvider '{provider}'. Expected 'openai' or 'anthropic'.");
    }

    private void WarnAutoRoutingInactiveOnce(string virtualModelId)
    {
        if (_logger is not null && _warnedModels.TryAdd(virtualModelId, 0))
        {
            LogAutoRoutingInactive(_logger, virtualModelId);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Model '{Model}' is routed to the local coder placeholder; auto-routing is not active yet.")]
    private static partial void LogAutoRoutingInactive(ILogger logger, string model);
}
