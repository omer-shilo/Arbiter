using Microsoft.Extensions.Options;
using Arbiter.Api;
using Arbiter.Backends;
using Arbiter.Config;
using Arbiter.Storage;

var builder = WebApplication.CreateBuilder(args);

// Configures GatewayOptions and registers the backends built from them.
builder.Services.AddOpenAiCompatibleBackends(builder.Configuration);

builder.Services.AddSingleton(sp =>
{
    var options = sp.GetRequiredService<IOptions<GatewayOptions>>().Value;
    return new SessionStore(Path.GetFullPath(options.Database.Path));
});

if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")) &&
    builder.Environment.EnvironmentName != "Testing")
{
    var serverUrl = builder.Configuration.GetSection("gateway:server")["url"]
        ?? new GatewayServerOptions().Url;
    builder.WebHost.UseUrls(serverUrl);
}

var app = builder.Build();

var store = app.Services.GetRequiredService<SessionStore>();
var dbDirectory = Path.GetDirectoryName(store.DatabasePath);
if (!string.IsNullOrEmpty(dbDirectory))
{
    Directory.CreateDirectory(dbDirectory);
}
await store.InitializeAsync();

app.MapGet("/", () => "Arbiter control plane");
app.MapOpenAiEndpoints();

await app.RunAsync();

public partial class Program { }
