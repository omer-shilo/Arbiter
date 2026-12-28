using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Arbiter.Backends;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Arbiter.Tests.Api;

public class ApiSurfaceTests : IDisposable
{
    private static readonly Regex CompletionIdPattern =
        new(@"^chatcmpl-[0-9a-f]{8}$", RegexOptions.Compiled);

    private static readonly string[] ExpectedModelIds =
    [
        "gw/auto",
        "gw/plan",
        "gw/exec",
        "gw/cloud",
        "gw/local-fast"
    ];

    private readonly string _tempDir;
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public ApiSurfaceTests()
    {
        _tempDir = Directory.CreateTempSubdirectory("arbiter-api-tests-").FullName;
        var dbPath = Path.Combine(_tempDir, "test.db");

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["gateway:database:path"] = dbPath
                });
            });
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<BackendRegistry>();
                services.AddSingleton(new BackendRegistry(new IChatBackend[] { new FakeChatBackend("ollama") }));
            });
        });

        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private static StringContent JsonContent(string json) =>
        new(json, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task GetModels_ReturnsExactlyTheFiveVirtualModels()
    {
        var response = await _client.GetAsync("/v1/models");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var root = await ReadJsonAsync(response);

        Assert.Equal("list", root.GetProperty("object").GetString());
        var data = root.GetProperty("data");
        Assert.Equal(JsonValueKind.Array, data.ValueKind);
        Assert.Equal(ExpectedModelIds.Length, data.GetArrayLength());

        var ids = new List<string>();
        foreach (var item in data.EnumerateArray())
        {
            ids.Add(item.GetProperty("id").GetString()!);
            Assert.Equal("model", item.GetProperty("object").GetString());
            Assert.Equal("arbiter", item.GetProperty("owned_by").GetString());
            Assert.True(item.GetProperty("created").GetInt64() > 0);
        }

        Assert.Equal(ExpectedModelIds, ids);
    }

    [Fact]
    public async Task PostChatCompletions_ValidRequest_ReturnsStubEnvelopeAndSessionHeader()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent("""
                {
                  "model": "gw/auto",
                  "messages": [
                    { "role": "system", "content": "be brief" },
                    { "role": "user", "content": "Hello world" }
                  ]
                }
                """)
        };
        request.Headers.Add("X-Session-Id", "session-abc");

        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.TryGetValues("X-GW-Session", out var values));
        Assert.Equal("session-abc", Assert.Single(values));

        var root = await ReadJsonAsync(response);
        Assert.Matches(CompletionIdPattern, root.GetProperty("id").GetString());
        Assert.Equal("chat.completion", root.GetProperty("object").GetString());
        Assert.Equal("gw/auto", root.GetProperty("model").GetString());
        Assert.True(root.GetProperty("created").GetInt64() > 0);

        var choices = root.GetProperty("choices");
        Assert.Equal(1, choices.GetArrayLength());
        var choice = choices[0];
        Assert.Equal(0, choice.GetProperty("index").GetInt32());
        Assert.Equal("stop", choice.GetProperty("finish_reason").GetString());
        var message = choice.GetProperty("message");
        Assert.Equal("assistant", message.GetProperty("role").GetString());
        Assert.Equal("stub: Hello world", message.GetProperty("content").GetString());

        var usage = root.GetProperty("usage");
        Assert.Equal(0, usage.GetProperty("prompt_tokens").GetInt32());
        Assert.Equal(0, usage.GetProperty("completion_tokens").GetInt32());
        Assert.Equal(0, usage.GetProperty("total_tokens").GetInt32());
    }

    [Fact]
    public async Task PostChatCompletions_UsesLastUserMessageTextArray_AndDerivesSessionId()
    {
        var response = await _client.PostAsync("/v1/chat/completions", JsonContent("""
            {
              "model": "gw/exec",
              "messages": [
                { "role": "user", "content": "first question" },
                { "role": "assistant", "content": "ignored" },
                { "role": "user", "content": [ { "type": "text", "text": "second question" } ] }
              ]
            }
            """));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.TryGetValues("X-GW-Session", out var values));
        Assert.False(string.IsNullOrWhiteSpace(Assert.Single(values)));

        var root = await ReadJsonAsync(response);
        var message = root.GetProperty("choices")[0].GetProperty("message");
        Assert.Equal("stub: second question", message.GetProperty("content").GetString());
    }

    [Fact]
    public async Task PostChatCompletions_WithoutUserMessage_ReturnsNoUserMessageStub()
    {
        var response = await _client.PostAsync("/v1/chat/completions", JsonContent("""
            {
              "model": "gw/local-fast",
              "messages": [ { "role": "system", "content": "only system" } ]
            }
            """));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var root = await ReadJsonAsync(response);
        Assert.Equal(
            "stub: <no user message>",
            root.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());
    }

    [Fact]
    public async Task PostChatCompletions_MalformedJson_Returns400InvalidRequestError()
    {
        var response = await _client.PostAsync(
            "/v1/chat/completions",
            JsonContent("{ \"model\": \"gw/auto\", \"messages\": ["));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var root = await ReadJsonAsync(response);
        var error = root.GetProperty("error");
        Assert.Equal("invalid_request_error", error.GetProperty("type").GetString());
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("message").GetString()));
    }

    [Fact]
    public async Task PostChatCompletions_MissingModel_Returns400InvalidRequestError()
    {
        var response = await _client.PostAsync("/v1/chat/completions", JsonContent("""
            {
              "messages": [ { "role": "user", "content": "hi" } ]
            }
            """));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var root = await ReadJsonAsync(response);
        var error = root.GetProperty("error");
        Assert.Equal("invalid_request_error", error.GetProperty("type").GetString());
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("message").GetString()));
    }

    [Fact]
    public async Task GetHealthz_Returns200Ok()
    {
        var response = await _client.GetAsync("/healthz");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ok", await response.Content.ReadAsStringAsync());
    }
}
