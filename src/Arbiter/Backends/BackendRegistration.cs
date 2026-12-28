using Arbiter.Config;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Arbiter.Backends;

public class BackendRegistry
{
    private readonly Dictionary<string, IChatBackend> _backends = new(StringComparer.Ordinal);

    public BackendRegistry()
    {
    }

    public BackendRegistry(IEnumerable<IChatBackend> backends)
    {
        foreach (var backend in backends)
        {
            Register(backend);
        }
    }

    public IReadOnlyCollection<string> Names => _backends.Keys;

    public void Register(IChatBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        _backends[backend.Name] = backend;
    }

    public bool TryGet(string name, out IChatBackend? backend) =>
        _backends.TryGetValue(name, out backend);

    public IChatBackend Get(string name)
    {
        if (_backends.TryGetValue(name, out var backend))
        {
            return backend;
        }

        throw new BackendNotConfiguredException(
            name, $"Backend '{name}' is not configured. Check gateway configuration for this provider.");
    }
}

public static class BackendRegistration
{
    public static IServiceCollection AddOpenAiCompatibleBackends(
        this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.Configure<GatewayOptions>(configuration.GetSection("gateway"));
        services.AddSingleton(sp =>
            CreateRegistry(sp.GetRequiredService<IOptions<GatewayOptions>>().Value));
        return services;
    }

    public static IServiceCollection AddOpenAiCompatibleBackends(
        this IServiceCollection services, GatewayOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        services.AddSingleton(CreateRegistry(options));
        return services;
    }

    private static BackendRegistry CreateRegistry(GatewayOptions options)
    {
        var registry = new BackendRegistry();

        if (!string.IsNullOrWhiteSpace(options.Ollama.BaseUrl))
        {
            registry.Register(new OpenAiCompatibleBackend(
                "ollama", options.Ollama.BaseUrl, null, CreateHttpClient()));
        }

        if (!string.IsNullOrWhiteSpace(options.Cloud.OpenAi.BaseUrl))
        {
            registry.Register(new OpenAiCompatibleBackend(
                "cloud-openai",
                options.Cloud.OpenAi.BaseUrl,
                options.Cloud.OpenAi.ApiKey,
                CreateHttpClient()));
        }

        if (!string.IsNullOrWhiteSpace(options.Cloud.Anthropic.BaseUrl))
        {
            // Registered even when the key is missing so callers get a clear call-time error.
            registry.Register(new AnthropicBackend(
                options.Cloud.Anthropic, CreateHttpClient()));
        }

        return registry;
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };

        return new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }
}
