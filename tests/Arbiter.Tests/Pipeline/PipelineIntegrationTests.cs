using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Arbiter.Backends;
using Arbiter.Protocol;
using Arbiter.Routing.Stage2;
using Arbiter.State;
using Arbiter.Storage;
using Arbiter.Tests.Api;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Arbiter.Tests.Pipeline;

public class PipelineIntegrationTests : IDisposable
{
    private const string AnthropicKey = "sk-ant-api03-AbCdEfGhIjKlMnOpQrStUvWxYz0123456789";

    private readonly string _tempDir;
    private readonly List<WebApplicationFactory<Program>> _factories = [];

    public PipelineIntegrationTests()
    {
        _tempDir = Directory.CreateTempSubdirectory("arbiter-pipeline-tests-").FullName;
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

    private (WebApplicationFactory<Program> Factory, string DbPath) CreateFactory(
        IChatBackend[] backends,
        Dictionary<string, string?>? extraConfig = null,
        IDecisionModel? decisionModel = null,
        string? dbPath = null)
    {
        dbPath ??= Path.Combine(_tempDir, $"test-{Guid.NewGuid():N}.db");
        var config = new Dictionary<string, string?>
        {
            ["gateway:database:path"] = dbPath,
            ["gateway:ollama:systemOne:enabled"] = "false",
            ["gateway:cloud:defaultProvider"] = "openai",
            ["gateway:cloud:openai:model"] = "gpt-test"
        };
        if (extraConfig is not null)
        {
            foreach (var (key, value) in extraConfig)
            {
                config[key] = value;
            }
        }

        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(config));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<BackendRegistry>();
                services.AddSingleton(new BackendRegistry(backends));

                if (decisionModel is not null)
                {
                    services.RemoveAll<IDecisionModel>();
                    services.AddSingleton(decisionModel);
                }
            });
        });
        _factories.Add(factory);
        return (factory, dbPath);
    }

    private static StringContent JsonContent(ChatCompletionRequest request) =>
        new(
            JsonSerializer.Serialize(request, ProtocolJson.Options),
            Encoding.UTF8,
            "application/json");

    private static async Task<(HttpResponseMessage Response, string Body)> PostAsync(
        HttpClient client,
        ChatCompletionRequest request,
        string? sessionId = null)
    {
        using var http = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent(request)
        };
        if (sessionId is not null)
        {
            http.Headers.Add("X-Session-Id", sessionId);
        }

        var response = await client.SendAsync(http, HttpCompletionOption.ResponseHeadersRead);
        var body = await response.Content.ReadAsStringAsync();
        return (response, body);
    }

    private static string Header(HttpResponseMessage response, string name) =>
        Assert.Single(response.Headers.GetValues(name));

    private static string ReadSseContent(string body)
    {
        var builder = new StringBuilder();
        foreach (var line in body.Split('\n'))
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal))
            {
                continue;
            }

            var payload = line["data: ".Length..];
            if (payload == "[DONE]")
            {
                break;
            }

            using var doc = JsonDocument.Parse(payload);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var choice in choices.EnumerateArray())
            {
                if (choice.TryGetProperty("delta", out var delta) &&
                    delta.TryGetProperty("content", out var content) &&
                    content.ValueKind == JsonValueKind.String)
                {
                    builder.Append(content.GetString());
                }
            }
        }

        return builder.ToString();
    }

    private static async Task SeedSessionAsync(string dbPath, SessionState state)
    {
        var store = new SessionStore(dbPath);
        await store.InitializeAsync();
        var now = Timestamps.UtcNow();
        await store.UpsertSessionAsync(new SessionRecord
        {
            SessionId = state.SessionId,
            Phase = state.Phase.ToString(),
            CloudLatched = state.CloudLatched,
            StateJson = state.ToJson(),
            CreatedUtc = now,
            LastActiveUtc = now
        });
    }

    private static async Task SeedSpendAsync(string dbPath, string sessionId, double usd)
    {
        var store = new SessionStore(dbPath);
        await store.InitializeAsync();
        await store.AppendTurnWithNextIndexAsync(new TurnRecord
        {
            SessionId = sessionId,
            Tier = "cloud-openai",
            Model = "gpt-test",
            ActualUsd = usd,
            CounterfactualFrontierUsd = usd,
            InputTokens = 100,
            OutputTokens = 10
        });
    }

    private static JsonElement RawFeatures(string json) =>
        JsonDocument.Parse(json).RootElement.Clone();

    private static List<ChatTool> MakeTools(int count, string prefix = "tool") =>
        Enumerable.Range(0, count)
            .Select(i => new ChatTool
            {
                Function = new ChatFunction
                {
                    Name = $"{prefix}_{i}",
                    Description = $"Utility number {i} for repository operations."
                }
            })
            .ToList();

    [Fact]
    public async Task AutoSmallFix_TurnOne_LocalCoderServed_WithHeadersAndTurnRow()
    {
        var local = new FakeChatBackend("ollama");
        var cloud = new FakeChatBackend("cloud-openai");
        var decisionModel = new StubDecisionModel(
            Route.LocalCoder,
            RawFeatures("""
                {"route":{"local_coder":0.93,"plan_then_local":0.03,"cloud_frontier":0.02,"uncertain":0.02}}
                """));
        var (factory, _) = CreateFactory([local, cloud], decisionModel: decisionModel);
        using var client = factory.CreateClient();

        var (response, body) = await PostAsync(
            client,
            new ChatCompletionRequest
            {
                Model = "gw/auto",
                Stream = true,
                Messages =
                [
                    new ChatMessage
                    {
                        Role = "user",
                        Content = MessageContent.FromText("fix the typo in src/App.cs")
                    }
                ]
            },
            "small-fix-session");

        using (response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal("ollama", Header(response, "X-GW-Tier"));
            Assert.Equal("LocalLoopActive", Header(response, "X-GW-Phase"));
            Assert.Equal("false", Header(response, "X-GW-Escalated"));
            Assert.Equal("stub: fix the typo in src/App.cs", ReadSseContent(body));
            Assert.EndsWith("data: [DONE]\n\n", body);
        }

        Assert.Equal(1, decisionModel.Calls);
        Assert.Equal(1, local.StreamCalls);
        Assert.Equal(0, cloud.StreamCalls);
        Assert.Equal(0, cloud.CompleteCalls);
        Assert.Equal("devstral", local.LastModel);

        var store = factory.Services.GetRequiredService<SessionStore>();
        var turn = Assert.Single(await store.GetSessionTurnsAsync("small-fix-session"));
        Assert.Equal("LocalFirst", turn.Mode);
        Assert.Equal("LocalLoopActive", turn.Phase);
        Assert.Equal("ollama", turn.Tier);
        Assert.Equal("devstral", turn.Model);
        Assert.False(turn.Escalated);
        Assert.Contains("stage2_local_coder", turn.RoutingFeaturesJson);
        Assert.Contains("local_coder", turn.RoutingFeaturesJson);

        var session = await store.GetSessionAsync("small-fix-session");
        Assert.NotNull(session);
        Assert.Equal("LocalLoopActive", session.Phase);
        Assert.False(session.CloudLatched);
        var state = SessionState.FromJson(session.StateJson);
        Assert.Equal(1, state.TurnCount);
        Assert.True(state.LastLocalTurn);
    }

    [Fact]
    public async Task AutoHugeContext_RoutesCloudWithContextCeilingReason()
    {
        var local = new FakeChatBackend("ollama");
        var cloud = new FakeChatBackend("cloud-openai");
        var decisionModel = new StubDecisionModel(Route.LocalCoder, RawFeatures("{}"));
        var (factory, _) = CreateFactory([local, cloud], decisionModel: decisionModel);
        using var client = factory.CreateClient();

        var hugePrompt = new string('a', 100_000);
        var (response, body) = await PostAsync(
            client,
            new ChatCompletionRequest
            {
                Model = "gw/auto",
                Stream = true,
                Messages =
                [
                    new ChatMessage
                    {
                        Role = "user",
                        Content = MessageContent.FromText(hugePrompt)
                    }
                ]
            },
            "huge-context-session");

        using (response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("cloud-openai", Header(response, "X-GW-Tier"));
            Assert.Equal("CloudLedActive", Header(response, "X-GW-Phase"));
            Assert.Equal("false", Header(response, "X-GW-Escalated"));
            Assert.StartsWith("stub: aaaa", ReadSseContent(body));
        }

        Assert.Equal(0, decisionModel.Calls);
        Assert.Equal(0, local.StreamCalls);
        Assert.Equal(0, local.CompleteCalls);
        Assert.Equal(1, cloud.StreamCalls);
        Assert.Equal("gpt-test", cloud.LastModel);

        var store = factory.Services.GetRequiredService<SessionStore>();
        var turn = Assert.Single(await store.GetSessionTurnsAsync("huge-context-session"));
        Assert.Equal("CloudLed", turn.Mode);
        Assert.Equal("CloudLedActive", turn.Phase);
        Assert.Equal("cloud-openai", turn.Tier);
        Assert.Contains("context_ceiling", turn.RoutingFeaturesJson);

        var session = await store.GetSessionAsync("huge-context-session");
        Assert.NotNull(session);
        Assert.True(session.CloudLatched);
    }

    [Fact]
    public async Task BudgetExceeded_PreSeededSpend_HaltsWithoutCallingBackends()
    {
        var dbPath = Path.Combine(_tempDir, "budget.db");
        await SeedSpendAsync(dbPath, "budget-session", 2.00);

        var local = new FakeChatBackend("ollama");
        var cloud = new FakeChatBackend("cloud-openai");
        var (factory, _) = CreateFactory([local, cloud], dbPath: dbPath);
        using var client = factory.CreateClient();

        var (response, body) = await PostAsync(
            client,
            new ChatCompletionRequest
            {
                Model = "gw/auto",
                Stream = true,
                Messages =
                [
                    new ChatMessage
                    {
                        Role = "user",
                        Content = MessageContent.FromText("do expensive work")
                    }
                ]
            },
            "budget-session");

        using (response)
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
            Assert.Equal("none", Header(response, "X-GW-Tier"));
            Assert.Equal("BudgetHalted", Header(response, "X-GW-Phase"));
            Assert.Equal("false", Header(response, "X-GW-Escalated"));

            using var doc = JsonDocument.Parse(body);
            var error = doc.RootElement.GetProperty("error");
            Assert.Equal("budget_exceeded", error.GetProperty("type").GetString());
            Assert.Contains("session budget exceeded", error.GetProperty("message").GetString());
        }

        Assert.Equal(0, local.CompleteCalls);
        Assert.Equal(0, local.StreamCalls);
        Assert.Equal(0, cloud.CompleteCalls);
        Assert.Equal(0, cloud.StreamCalls);

        var store = factory.Services.GetRequiredService<SessionStore>();
        var turns = await store.GetSessionTurnsAsync("budget-session");
        var haltTurn = Assert.Single(turns, turn => turn.Mode == "BudgetHalted");
        Assert.Equal("BudgetHalted", haltTurn.Phase);
        Assert.False(haltTurn.Escalated);
        Assert.Equal(0.0, haltTurn.ActualUsd);
    }

    [Fact]
    public async Task CloudRequest_RedactionRoundTrip_PlaceholderSentAndRehydratedToClient()
    {
        var local = new FakeChatBackend("ollama");
        var cloud = new FakeChatBackend("cloud-openai");
        var (factory, _) = CreateFactory([local, cloud]);
        using var client = factory.CreateClient();

        var (response, body) = await PostAsync(
            client,
            new ChatCompletionRequest
            {
                Model = "gw/cloud",
                Stream = true,
                Messages =
                [
                    new ChatMessage
                    {
                        Role = "user",
                        Content = MessageContent.FromText($"use key {AnthropicKey} please")
                    }
                ]
            },
            "redaction-session");

        using (response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var content = ReadSseContent(body);
            Assert.Equal($"stub: use key {AnthropicKey} please", content);
            Assert.DoesNotContain("__SECRET_", content);
        }

        var cloudRequest = Assert.Single(cloud.Requests);
        var sentText = cloudRequest.Messages[0].Content!.Value.ExtractText();
        Assert.DoesNotContain(AnthropicKey, sentText);
        Assert.Matches(new Regex(@"__SECRET_\d{2}__"), sentText);
        Assert.Contains("please", sentText);
    }

    [Fact]
    public async Task Escalation_RedactionSecurity_CloudHandoffHasPlaceholderNotRawSecret()
    {
        var local = new ScriptedStreamBackend(
            "ollama",
            (_, model) => MalformedToolCallStream(model, emitTextFirst: false));
        var cloud = new FakeChatBackend("cloud-openai");
        var (factory, _) = CreateFactory([local, cloud]);
        using var client = factory.CreateClient();

        var (response, body) = await PostAsync(
            client,
            new ChatCompletionRequest
            {
                Model = "gw/local-fast",
                Stream = true,
                Messages =
                [
                    new ChatMessage
                    {
                        Role = "system",
                        Content = MessageContent.FromText("You are a coding assistant.")
                    },
                    new ChatMessage
                    {
                        Role = "user",
                        Content = MessageContent.FromText("Fix the deploy script.")
                    },
                    new ChatMessage
                    {
                        Role = "tool",
                        ToolCallId = "call_0",
                        Content = MessageContent.FromText($"Error: deploy failed using key {AnthropicKey}")
                    }
                ]
            },
            "escalation-security-session");

        using (response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("cloud-openai", Header(response, "X-GW-Tier"));
            Assert.Equal("CloudEscalated", Header(response, "X-GW-Phase"));
            Assert.Equal("true", Header(response, "X-GW-Escalated"));
            Assert.Contains("data: ", body);
        }

        Assert.Equal(1, local.StreamCalls);
        var cloudRequest = Assert.Single(cloud.Requests);
        var allCloudText = string.Join(
            "\n",
            cloudRequest.Messages.Select(message =>
                message.Content?.ExtractText() ?? string.Empty));
        Assert.DoesNotContain(AnthropicKey, allCloudText);
        Assert.Matches(new Regex(@"__SECRET_\d{2}__"), allCloudText);
        Assert.Contains("[Arbiter escalation: MalformedToolCall]", allCloudText);

        var store = factory.Services.GetRequiredService<SessionStore>();
        var turn = Assert.Single(await store.GetSessionTurnsAsync("escalation-security-session"));
        Assert.Equal("CloudEscalated", turn.Mode);
        Assert.True(turn.Escalated);
        Assert.Equal("MalformedToolCall", turn.EscalationReason);
        Assert.Equal("cloud-openai", turn.Tier);

        var session = await store.GetSessionAsync("escalation-security-session");
        Assert.NotNull(session);
        Assert.True(session.CloudLatched);
        Assert.Equal("CloudEscalated", session.Phase);
        Assert.Equal("MalformedToolCall", SessionState.FromJson(session.StateJson).EscalationReason);
    }

    [Fact]
    public async Task Escalation_AfterFirstFlush_EmitsSseCommentAndLeavesHeadersFrozen()
    {
        var local = new ScriptedStreamBackend(
            "ollama",
            (_, model) => MalformedToolCallStream(model, emitTextFirst: true));
        var cloud = new FakeChatBackend("cloud-openai");
        var (factory, _) = CreateFactory([local, cloud]);
        using var client = factory.CreateClient();

        var (response, body) = await PostAsync(
            client,
            new ChatCompletionRequest
            {
                Model = "gw/local-fast",
                Stream = true,
                Messages =
                [
                    new ChatMessage
                    {
                        Role = "user",
                        Content = MessageContent.FromText("Try the local model first.")
                    }
                ]
            },
            "post-flush-session");

        using (response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("ollama", Header(response, "X-GW-Tier"));
            Assert.Equal("LocalLoopActive", Header(response, "X-GW-Phase"));
            Assert.Equal("false", Header(response, "X-GW-Escalated"));
            Assert.Contains(": escalated MalformedToolCall\n\n", body);
            Assert.Contains("local progress ", body);
            Assert.Contains("data: [DONE]\n\n", body);
        }

        Assert.Equal(1, cloud.StreamCalls);
        var store = factory.Services.GetRequiredService<SessionStore>();
        var turn = Assert.Single(await store.GetSessionTurnsAsync("post-flush-session"));
        Assert.Equal("CloudEscalated", turn.Mode);
        Assert.True(turn.Escalated);
        Assert.Equal("MalformedToolCall", turn.EscalationReason);
        Assert.Equal("cloud-openai", turn.Tier);
    }

    [Fact]
    public async Task LatchedSession_ToolPinning_SendsSameToolsOnSubsequentTurn()
    {
        var dbPath = Path.Combine(_tempDir, "tool-pin.db");
        await SeedSessionAsync(dbPath, new SessionState
        {
            SessionId = "pin-session",
            Phase = SessionPhase.CloudLedActive,
            CloudLatched = true,
            TurnCount = 4
        });

        var local = new FakeChatBackend("ollama");
        var cloud = new FakeChatBackend("cloud-openai");
        var (factory, _) = CreateFactory([local, cloud], dbPath: dbPath);
        using var client = factory.CreateClient();

        var tools = MakeTools(20);
        var first = await PostAsync(
            client,
            new ChatCompletionRequest
            {
                Model = "gw/auto",
                Stream = false,
                Tools = tools,
                Messages =
                [
                    new ChatMessage
                    {
                        Role = "user",
                        Content = MessageContent.FromText("Investigate alpha deployment failure.")
                    }
                ]
            },
            "pin-session");
        first.Response.Dispose();

        var second = await PostAsync(
            client,
            new ChatCompletionRequest
            {
                Model = "gw/auto",
                Stream = false,
                Tools = tools,
                Messages =
                [
                    new ChatMessage
                    {
                        Role = "user",
                        Content = MessageContent.FromText("Now inspect beta metrics and settings.")
                    }
                ]
            },
            "pin-session");
        second.Response.Dispose();

        Assert.Equal(2, cloud.Requests.Count);
        var firstNames = cloud.Requests[0].Tools!.Select(tool => tool.Function.Name).ToList();
        var secondNames = cloud.Requests[1].Tools!.Select(tool => tool.Function.Name).ToList();
        Assert.NotEmpty(firstNames);
        Assert.True(firstNames.Count <= 10);
        Assert.Equal(firstNames, secondNames);

        var store = factory.Services.GetRequiredService<SessionStore>();
        var session = await store.GetSessionAsync("pin-session");
        Assert.NotNull(session);
        Assert.Equal(firstNames, SessionState.FromJson(session.StateJson).PinnedToolNames);
    }

    [Fact]
    public async Task McpToolPruning_60Tools_BackendReceivesAtMostTen()
    {
        var local = new FakeChatBackend("ollama");
        var cloud = new FakeChatBackend("cloud-openai");
        var (factory, _) = CreateFactory([local, cloud]);
        using var client = factory.CreateClient();

        var (response, _) = await PostAsync(
            client,
            new ChatCompletionRequest
            {
                Model = "gw/local-fast",
                Stream = false,
                Tools = MakeTools(60),
                Messages =
                [
                    new ChatMessage
                    {
                        Role = "user",
                        Content = MessageContent.FromText("Run the repository checks.")
                    }
                ]
            },
            "prune-session");
        response.Dispose();

        Assert.Equal(1, local.CompleteCalls);
        Assert.NotNull(local.LastRequest?.Tools);
        Assert.InRange(local.LastRequest!.Tools!.Count, 1, 10);
    }

    [Fact]
    public async Task PreTurnFrustration_AfterLocalTurn_RoutesCloudHandoffAndSkipsLocal()
    {
        var local = new FakeChatBackend("ollama");
        var cloud = new FakeChatBackend("cloud-openai");
        var decisionModel = new StubDecisionModel(
            Route.LocalCoder,
            RawFeatures("""{"route":{"local_coder":0.95}}"""));
        var (factory, _) = CreateFactory([local, cloud], decisionModel: decisionModel);
        using var client = factory.CreateClient();

        var first = await PostAsync(
            client,
            new ChatCompletionRequest
            {
                Model = "gw/auto",
                Stream = true,
                Messages =
                [
                    new ChatMessage
                    {
                        Role = "user",
                        Content = MessageContent.FromText("fix the typo in README.md")
                    }
                ]
            },
            "frustration-session");
        using (first.Response)
        {
            Assert.Equal(HttpStatusCode.OK, first.Response.StatusCode);
        }

        Assert.Equal(1, local.StreamCalls);

        var second = await PostAsync(
            client,
            new ChatCompletionRequest
            {
                Model = "gw/auto",
                Stream = true,
                Messages =
                [
                    new ChatMessage
                    {
                        Role = "user",
                        Content = MessageContent.FromText("still broken")
                    }
                ]
            },
            "frustration-session");
        using (second.Response)
        {
            Assert.Equal(HttpStatusCode.OK, second.Response.StatusCode);
            Assert.Equal("cloud-openai", Header(second.Response, "X-GW-Tier"));
            Assert.Equal("CloudEscalated", Header(second.Response, "X-GW-Phase"));
            Assert.Equal("true", Header(second.Response, "X-GW-Escalated"));
        }

        Assert.Equal(1, local.StreamCalls);
        Assert.Equal(0, local.CompleteCalls);
        Assert.Equal(1, cloud.StreamCalls);
        var cloudRequest = Assert.Single(cloud.Requests);
        Assert.Contains(
            "[Arbiter escalation: Frustration]",
            string.Join("\n", cloudRequest.Messages.Select(m => m.Content?.ExtractText() ?? string.Empty)));

        var store = factory.Services.GetRequiredService<SessionStore>();
        var turns = await store.GetSessionTurnsAsync("frustration-session");
        Assert.Equal(2, turns.Count);
        Assert.Equal("LocalFirst", turns[0].Mode);
        Assert.False(turns[0].Escalated);
        Assert.Equal("CloudEscalated", turns[1].Mode);
        Assert.True(turns[1].Escalated);
        Assert.Equal("Frustration", turns[1].EscalationReason);

        var session = await store.GetSessionAsync("frustration-session");
        Assert.NotNull(session);
        Assert.True(session.CloudLatched);
        Assert.Equal("CloudEscalated", session.Phase);
    }

    [Fact]
    public async Task CloudLed_CompressesOversizedToolOutputBeforeCloudEgress()
    {
        var local = new FakeChatBackend("ollama");
        var cloud = new FakeChatBackend("cloud-openai");
        var (factory, _) = CreateFactory([local, cloud]);
        using var client = factory.CreateClient();

        var hugeToolOutput = new string('z', 20_000);
        var (response, _) = await PostAsync(
            client,
            new ChatCompletionRequest
            {
                Model = "gw/cloud",
                Stream = false,
                Messages =
                [
                    new ChatMessage
                    {
                        Role = "user",
                        Content = MessageContent.FromText("Inspect the test output.")
                    },
                    new ChatMessage
                    {
                        Role = "tool",
                        ToolCallId = "call_1",
                        Content = MessageContent.FromText(hugeToolOutput)
                    }
                ]
            },
            "compression-session");
        response.Dispose();

        Assert.Equal(1, local.CompleteCalls);
        Assert.Equal(1, cloud.CompleteCalls);
        var cloudRequest = Assert.Single(cloud.Requests);
        var toolMessage = cloudRequest.Messages.Single(m => m.Role == "tool");
        var compressed = toolMessage.Content!.Value.ExtractText();
        Assert.StartsWith("[compressed by arbiter]\n", compressed);
        Assert.True(compressed.Length < hugeToolOutput.Length);
    }

    private sealed class StubDecisionModel : IDecisionModel
    {
        private readonly Route _route;
        private readonly JsonElement? _raw;
        private int _calls;

        public StubDecisionModel(Route route, JsonElement? raw = null)
        {
            _route = route;
            _raw = raw;
        }

        public int Calls => Volatile.Read(ref _calls);

        public Task<SystemOneDecision> DecideAsync(StateSummary summary, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new SystemOneDecision
            {
                Route = _route,
                RouteConfidence = 0.92,
                Raw = _raw
            });
        }
    }

    private sealed class ScriptedStreamBackend : IChatBackend
    {
        private readonly Func<ChatCompletionRequest, string, IAsyncEnumerable<ChatCompletionChunk>> _script;
        private int _streamCalls;

        public ScriptedStreamBackend(
            string name,
            Func<ChatCompletionRequest, string, IAsyncEnumerable<ChatCompletionChunk>> script)
        {
            Name = name;
            _script = script;
        }

        public string Name { get; }

        public int StreamCalls => Volatile.Read(ref _streamCalls);

        public Task<ChatCompletion> CompleteAsync(
            ChatCompletionRequest request, string model, CancellationToken ct)
        {
            throw new NotSupportedException("ScriptedStreamBackend only streams.");
        }

        public IAsyncEnumerable<ChatCompletionChunk> StreamAsync(
            ChatCompletionRequest request, string model, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _streamCalls);
            return _script(request, model);
        }
    }

    private static async IAsyncEnumerable<ChatCompletionChunk> MalformedToolCallStream(
        string model, bool emitTextFirst,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        const string id = "chatcmpl-scripted";
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        if (emitTextFirst)
        {
            yield return new ChatCompletionChunk
            {
                Id = id,
                Model = model,
                Created = created,
                Choices =
                [
                    new ChatChoiceDelta
                    {
                        Delta = new ChatDelta
                        {
                            Role = "assistant",
                            Content = MessageContent.FromText("local progress ")
                        }
                    }
                ]
            };
        }

        yield return new ChatCompletionChunk
        {
            Id = id,
            Model = model,
            Created = created,
            Choices =
            [
                new ChatChoiceDelta
                {
                    Delta = new ChatDelta
                    {
                        Role = emitTextFirst ? null : "assistant",
                        ToolCalls =
                        [
                            new ChatToolCallDelta
                            {
                                Index = 0,
                                Id = "call_1",
                                Type = "function",
                                Function = new ChatToolCallDeltaFunction
                                {
                                    Name = "unknown_tool",
                                    Arguments = """{"path":"README.md"}"""
                                }
                            }
                        ]
                    }
                }
            ]
        };

        yield return new ChatCompletionChunk
        {
            Id = id,
            Model = model,
            Created = created,
            Choices =
            [
                new ChatChoiceDelta
                {
                    Delta = new ChatDelta(),
                    FinishReason = "tool_calls"
                }
            ]
        };
    }
}
