using System.Net;
using System.Text;
using System.Text.Json;
using Arbiter.Backends;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Arbiter.Tests.Api;

public class WalkingSkeletonTests : IDisposable
{
    private readonly string _tempDir;
    private readonly List<WebApplicationFactory<Program>> _factories = [];

    public WalkingSkeletonTests()
    {
        _tempDir = Directory.CreateTempSubdirectory("arbiter-skeleton-tests-").FullName;
    }

    public void Dispose()
    {
        foreach (var factory in _factories)
        {
            factory.Dispose();
        }

        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private WebApplicationFactory<Program> CreateFactory(
        FakeChatBackend ollama,
        Dictionary<string, string?>? extraConfig = null,
        params IChatBackend[] extraBackends)
    {
        var dbPath = Path.Combine(_tempDir, $"test-{Guid.NewGuid():N}.db");
        var config = new Dictionary<string, string?>
        {
            ["gateway:database:path"] = dbPath
        };
        if (extraConfig is not null)
        {
            foreach (var pair in extraConfig)
            {
                config[pair.Key] = pair.Value;
            }
        }

        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(config));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<BackendRegistry>();
                var backends = new List<IChatBackend> { ollama };
                backends.AddRange(extraBackends);
                services.AddSingleton(new BackendRegistry(backends));
            });
        });
        _factories.Add(factory);
        return factory;
    }

    private static StringContent JsonContent(string json) =>
        new(json, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.Clone();
    }

    private async Task<(string Phase, string StateJson, int CloudLatched, string CreatedUtc, string LastActiveUtc)>
        ReadSessionRowAsync(string dbPath, string sessionId)
    {
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString());
        await connection.OpenAsync();
        await using var command = new SqliteCommand(
            "SELECT phase, state_json, cloud_latched, created_utc, last_active_utc FROM sessions WHERE session_id = @id",
            connection);
        command.Parameters.AddWithValue("@id", sessionId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), $"Expected a sessions row for '{sessionId}'.");
        return (
            reader.GetString(0),
            reader.GetString(1),
            reader.GetInt32(2),
            reader.GetString(3),
            reader.GetString(4));
    }

    private static async Task<long> CountRowsAsync(string dbPath, string table)
    {
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString());
        await connection.OpenAsync();
        await using var command = new SqliteCommand($"SELECT COUNT(*) FROM {table}", connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static string DbPathOf(WebApplicationFactory<Program> factory) =>
        Path.GetFullPath(
            factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Arbiter.Config.GatewayOptions>>()
                .Value.Database.Path);

    [Fact]
    public async Task StreamLocalFast_FlowsThroughStubBackend_AndPersistsSession()
    {
        var fake = new FakeChatBackend("ollama");
        var factory = CreateFactory(fake);
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent("""
                {
                  "model": "gw/local-fast",
                  "stream": true,
                  "messages": [ { "role": "user", "content": "hello skeleton" } ]
                }
                """)
        };
        request.Headers.Add("X-Session-Id", "skeleton-session");

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.TryGetValues("X-GW-Session", out var sessionValues));
        Assert.Equal("skeleton-session", Assert.Single(sessionValues));

        var body = await response.Content.ReadAsStringAsync();
        var events = body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("data: [DONE]", events[^1]);

        var content = new StringBuilder();
        foreach (var line in events[..^1])
        {
            Assert.StartsWith("data: ", line);
            using var doc = JsonDocument.Parse(line["data: ".Length..]);
            var chunk = doc.RootElement;
            Assert.Equal("chat.completion.chunk", chunk.GetProperty("object").GetString());
            Assert.Equal("gw/local-fast", chunk.GetProperty("model").GetString());
            content.Append(chunk.GetProperty("choices")[0].GetProperty("delta").GetProperty("content").GetString());
        }

        Assert.Equal("stub: hello skeleton", content.ToString());
        Assert.Equal(1, fake.StreamCalls);
        Assert.Equal("qwen3:4b", fake.LastModel);

        var dbPath = DbPathOf(factory);
        var row = await ReadSessionRowAsync(dbPath, "skeleton-session");
        Assert.Equal("Init", row.Phase);
        Assert.Equal("{}", row.StateJson);
        Assert.Equal(0, row.CloudLatched);
        Assert.False(string.IsNullOrWhiteSpace(row.LastActiveUtc));
        Assert.Equal(0, await CountRowsAsync(dbPath, "turns"));
    }

    [Fact]
    public async Task CompleteLocalFast_FlowsThroughStubBackend_AndPersistsSession()
    {
        var fake = new FakeChatBackend("ollama");
        var factory = CreateFactory(fake);
        using var client = factory.CreateClient();

        using var response = await client.PostAsync("/v1/chat/completions", JsonContent("""
            {
              "model": "gw/local-fast",
              "messages": [ { "role": "user", "content": "plain complete" } ]
            }
            """));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        var root = await ReadJsonAsync(response);
        Assert.Equal("chat.completion", root.GetProperty("object").GetString());
        Assert.Equal(
            "stub: plain complete",
            root.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());
        Assert.Equal(1, fake.CompleteCalls);
        Assert.Equal("qwen3:4b", fake.LastModel);

        var sessionId = Assert.Single(response.Headers.GetValues("X-GW-Session"));
        var dbPath = DbPathOf(factory);
        var row = await ReadSessionRowAsync(dbPath, sessionId);
        Assert.Equal("Init", row.Phase);
        Assert.Equal("{}", row.StateJson);
    }

    [Fact]
    public async Task CloudRequest_WhenBackendNotConfigured_ReturnsClean502ErrorBody()
    {
        var fake = new FakeChatBackend("ollama");
        var factory = CreateFactory(fake, new Dictionary<string, string?>
        {
            ["gateway:cloud:defaultProvider"] = "openai",
            ["gateway:cloud:openai:baseUrl"] = ""
        });
        using var client = factory.CreateClient();

        foreach (var stream in new[] { false, true })
        {
            using var response = await client.PostAsync("/v1/chat/completions", JsonContent($$"""
                {
                  "model": "gw/cloud",
                  "stream": {{(stream ? "true" : "false")}},
                  "messages": [ { "role": "user", "content": "go cloud" } ]
                }
                """));

            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
            var root = await ReadJsonAsync(response);
            var error = root.GetProperty("error");
            Assert.Equal("backend_error", error.GetProperty("type").GetString());
            Assert.Contains("not configured", error.GetProperty("message").GetString());
            Assert.DoesNotContain(" at ", error.GetProperty("message").GetString());
        }

        Assert.Equal(0, fake.StreamCalls);
        Assert.Equal(0, fake.CompleteCalls);
    }

    [Fact]
    public async Task ProviderError_ReturnsClean502OpenAiShapedBody()
    {
        var failingCloud = new FakeChatBackend(
            "cloud-openai",
            () => new BackendException("cloud-openai", 500, "upstream exploded"));
        var factory = CreateFactory(
            new FakeChatBackend("ollama"),
            extraConfig: new Dictionary<string, string?>
            {
                ["gateway:cloud:defaultProvider"] = "openai"
            },
            extraBackends: failingCloud);
        using var client = factory.CreateClient();

        using var response = await client.PostAsync("/v1/chat/completions", JsonContent("""
            {
              "model": "gw/cloud",
              "messages": [ { "role": "user", "content": "fail upstream" } ]
            }
            """));

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        var root = await ReadJsonAsync(response);
        Assert.Equal("backend_error", root.GetProperty("error").GetProperty("type").GetString());
        Assert.Contains("cloud-openai", root.GetProperty("error").GetProperty("message").GetString());
    }
}
