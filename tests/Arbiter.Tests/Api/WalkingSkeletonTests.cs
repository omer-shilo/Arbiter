using System.Net;
using System.Text;
using System.Text.Json;
using Arbiter.Backends;
using Arbiter.Protocol;
using Arbiter.State;
using Arbiter.Storage;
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
        Assert.Equal("LocalLoopActive", row.Phase);
        Assert.Equal(SessionPhase.LocalLoopActive, SessionState.FromJson(row.StateJson).Phase);
        Assert.Equal(0, row.CloudLatched);
        Assert.False(string.IsNullOrWhiteSpace(row.LastActiveUtc));
        Assert.Equal(1, await CountRowsAsync(dbPath, "turns"));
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
        Assert.Equal("LocalLoopActive", row.Phase);
        Assert.Equal(SessionPhase.LocalLoopActive, SessionState.FromJson(row.StateJson).Phase);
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
        var message = root.GetProperty("error").GetProperty("message").GetString();
        Assert.Equal("Backend 'cloud-openai' failed with HTTP 500.", message);
        Assert.DoesNotContain("upstream exploded", message);

        var sessionId = Assert.Single(response.Headers.GetValues("X-GW-Session"));
        var store = factory.Services.GetRequiredService<SessionStore>();
        var turns = await store.GetSessionTurnsAsync(sessionId);
        var turn = Assert.Single(turns);
        Assert.Equal(1, turn.TurnIndex);
        Assert.Equal("cloud-openai", turn.Tier);
        Assert.Equal("CloudLedActive", turn.Phase);
        Assert.Equal("CloudLed", turn.Mode);
        Assert.Equal(0, turn.ActualUsd);
        Assert.Equal(0, turn.OutputTokens);
        Assert.True(turn.InputTokens > 0);
        Assert.False(turn.Escalated);
    }

    [Fact]
    public async Task CompletedTurns_RecordFinOpsRows_WithUsageAndFrontierCounterfactual()
    {
        var fake = new FakeChatBackend("ollama")
        {
            StreamUsage = new Usage
            {
                PromptTokens = 1000,
                CompletionTokens = 500,
                TotalTokens = 1500,
                PromptTokensDetails = new PromptTokensDetails { CachedTokens = 200 }
            }
        };
        var factory = CreateFactory(fake);
        using var client = factory.CreateClient();

        for (var i = 0; i < 2; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
            {
                Content = JsonContent("""
                    {
                      "model": "gw/local-fast",
                      "stream": true,
                      "messages": [ { "role": "user", "content": "record my turn" } ]
                    }
                    """)
            };
            request.Headers.Add("X-Session-Id", "finops-session");
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await response.Content.ReadAsStringAsync();
        }

        var store = factory.Services.GetRequiredService<SessionStore>();
        var turns = await store.GetSessionTurnsAsync("finops-session");
        Assert.Equal(2, turns.Count);
        Assert.Equal([1, 2], turns.Select(t => t.TurnIndex).ToArray());

        var turn = turns[0];
        Assert.Equal("LocalLoopActive", turn.Phase);
        Assert.Equal("LocalFirst", turn.Mode);
        Assert.Equal("ollama", turn.Tier);
        Assert.Equal("qwen3:4b", turn.Model);
        Assert.Equal(1000, turn.InputTokens);
        Assert.Equal(200, turn.CachedTokens);
        Assert.Equal(500, turn.OutputTokens);
        Assert.Equal(0.0, turn.ActualUsd);
        // (800*3.00 + 200*0.30 + 500*15.00) / 1M = 0.00996 USD at frontier pricing.
        Assert.Equal(0.00996, turn.CounterfactualFrontierUsd, 9);
        Assert.Equal(0, turn.FileCount);
        Assert.Equal(0, turn.ToolCount);
        Assert.False(turn.Escalated);
        Assert.Null(turn.EscalationReason);
        Assert.Contains("utility_fast_path", turn.RoutingFeaturesJson);
        Assert.True(turn.LatencyMs >= 0);
    }

    [Fact]
    public async Task CompletedTurns_ClampCachedTokensToInputAndRecordFailedMidStreamTurn()
    {
        var usageFake = new FakeChatBackend("ollama")
        {
            StreamUsage = new Usage
            {
                PromptTokens = 100,
                CompletionTokens = 50,
                TotalTokens = 150,
                PromptTokensDetails = new PromptTokensDetails { CachedTokens = 500 }
            }
        };
        var usageFactory = CreateFactory(usageFake);
        using var usageClient = usageFactory.CreateClient();
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent("""
                {
                  "model": "gw/local-fast",
                  "stream": true,
                  "messages": [ { "role": "user", "content": "clamp cached tokens" } ]
                }
                """)
        })
        {
            request.Headers.Add("X-Session-Id", "clamp-session");
            using var response = await usageClient.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await response.Content.ReadAsStringAsync();
        }

        var usageStore = usageFactory.Services.GetRequiredService<SessionStore>();
        var usageTurn = Assert.Single(await usageStore.GetSessionTurnsAsync("clamp-session"));
        Assert.Equal(100, usageTurn.InputTokens);
        Assert.Equal(100, usageTurn.CachedTokens);
        Assert.Equal(50, usageTurn.OutputTokens);
        // (0*3.00 + 100*0.30 + 50*15.00) / 1M = 0.00078 USD at frontier pricing.
        Assert.Equal(0.00078, usageTurn.CounterfactualFrontierUsd, 9);

        var failingFake = new FakeChatBackend("ollama")
        {
            StreamMidFailure = () => new BackendException("ollama", 503, "secret upstream body"),
            StreamMidFailureAfterChunks = 1
        };
        var failingFactory = CreateFactory(failingFake);
        using var failingClient = failingFactory.CreateClient();
        using var failingRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent("""
                {
                  "model": "gw/local-fast",
                  "stream": true,
                  "messages": [ { "role": "user", "content": "one two three four" } ]
                }
                """)
        };
        failingRequest.Headers.Add("X-Session-Id", "midstream-session");
        using var failingResponse = await failingClient.SendAsync(
            failingRequest, HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.OK, failingResponse.StatusCode);
        var body = await failingResponse.Content.ReadAsStringAsync();
        var events = body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.True(events.Length >= 2);
        Assert.StartsWith("data: ", events[0]);
        Assert.Equal("data: [DONE]", events[^1]);
        Assert.DoesNotContain("secret upstream body", body);

        var failingStore = failingFactory.Services.GetRequiredService<SessionStore>();
        var failedTurn = Assert.Single(await failingStore.GetSessionTurnsAsync("midstream-session"));
        Assert.Equal(1, failedTurn.TurnIndex);
        Assert.Equal("ollama", failedTurn.Tier);
        Assert.Equal(0, failedTurn.ActualUsd);
        Assert.Equal(0, failedTurn.OutputTokens);
        Assert.True(failedTurn.InputTokens > 0);
    }
}
