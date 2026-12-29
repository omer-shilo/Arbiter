using System.Globalization;
using System.Net;
using System.Text.Json;
using Arbiter.Config;
using Arbiter.Routing.Stage2;
using Arbiter.Tests.Backends;

namespace Arbiter.Tests.Routing.Stage2;

public class SystemOneClientTests
{
    private static GatewayOptions DefaultOptions(double threshold = 0.70)
    {
        var options = new GatewayOptions();
        options.Ollama.BaseUrl = "http://127.0.0.1:11434";
        options.Ollama.SystemOneEndpoint = "/v1/systemone";
        options.Ollama.SystemOneModel = "kev:4b";
        options.Stage2.ConfidenceThreshold = threshold;
        return options;
    }

    private static StateSummary Summary(string prompt = "fix a race condition") => new()
    {
        PromptSnippet = prompt,
        FileCount = 1,
        TokenCount = 42,
        ToolCount = 2,
        Languages = new[] { "C#" },
        Phase = "Init",
        TurnCount = 0
    };

    [Fact]
    public async Task DecideAsync_PostsExpectedEndpointAndRequestBodyShape()
    {
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.JsonResponse(
            """
            {
              "route": { "local_coder": 0.7, "plan_then_local": 0.1, "cloud_frontier": 0.1, "uncertain": 0.1 },
              "needs_deep_reasoning": 0.2,
              "safety_gate": 0.05
            }
            """));
        var options = DefaultOptions();
        var client = new SystemOneClient(new HttpClient(handler), options);

        var decision = await client.DecideAsync(Summary(), CancellationToken.None);

        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        Assert.Equal("http://127.0.0.1:11434/v1/systemone", handler.LastRequest.RequestUri!.ToString());
        Assert.DoesNotContain("/v1/v1/", handler.LastRequest.RequestUri.ToString());
        Assert.DoesNotContain("//v1", handler.LastRequest.RequestUri.AbsolutePath);

        using var body = JsonDocument.Parse(handler.LastRequestBody!);
        var root = body.RootElement;
        Assert.Equal("kev:4b", root.GetProperty("model").GetString());

        var state = root.GetProperty("state");
        Assert.Equal("fix a race condition", state.GetProperty("prompt_snippet").GetString());
        Assert.Equal(1, state.GetProperty("file_count").GetInt32());
        Assert.Equal(42, state.GetProperty("token_count").GetInt32());
        Assert.Equal(2, state.GetProperty("tool_count").GetInt32());
        Assert.Equal("C#", state.GetProperty("languages")[0].GetString());
        Assert.Equal("Init", state.GetProperty("phase").GetString());
        Assert.Equal(0, state.GetProperty("turn_count").GetInt32());

        var questions = root.GetProperty("questions");
        var route = questions.GetProperty("route");
        Assert.Equal("choice", route.GetProperty("type").GetString());
        var optionsArray = route.GetProperty("options")
            .EnumerateArray()
            .Select(e => e.GetString())
            .ToArray();
        Assert.Equal(
            new[] { "local_coder", "plan_then_local", "cloud_frontier", "uncertain" },
            optionsArray);
        Assert.Equal("noul", questions.GetProperty("needs_deep_reasoning").GetProperty("type").GetString());
        Assert.Equal("noul", questions.GetProperty("safety_gate").GetProperty("type").GetString());

        Assert.Equal(Route.LocalCoder, decision.Route);
        Assert.Equal(0.7, decision.RouteConfidence, 6);
        Assert.Equal(0.2, decision.NeedsDeepReasoning, 6);
        Assert.Equal(0.05, decision.SafetyGate, 6);
        Assert.NotNull(decision.Raw);
        Assert.Equal(JsonValueKind.Object, decision.Raw!.Value.ValueKind);
    }

    [Theory]
    [InlineData("http://127.0.0.1:11434", "/v1/systemone", "http://127.0.0.1:11434/v1/systemone")]
    [InlineData("http://127.0.0.1:11434/", "/v1/systemone", "http://127.0.0.1:11434/v1/systemone")]
    [InlineData("http://127.0.0.1:11434", "v1/systemone", "http://127.0.0.1:11434/v1/systemone")]
    [InlineData("http://127.0.0.1:11434///", "///v1/systemone", "http://127.0.0.1:11434/v1/systemone")]
    public void BuildEndpointUrl_JoinsSlashSafely_WithoutExtraV1(string baseUrl, string endpoint, string expected)
    {
        Assert.Equal(expected, SystemOneClient.BuildEndpointUrl(baseUrl, endpoint));
    }

    [Theory]
    [InlineData(0.72, Route.CloudFrontier)]
    [InlineData(0.70, Route.CloudFrontier)]
    [InlineData(0.65, Route.Uncertain)]
    public void ParseResponse_AppliesCalibrationThresholdToCloudFrontier(double confidence, Route expectedRoute)
    {
        var value = confidence.ToString(CultureInfo.InvariantCulture);
        var json = $$"""
            {
              "route": {
                "local_coder": 0.05,
                "plan_then_local": 0.05,
                "cloud_frontier": {{value}},
                "uncertain": 0.05
              },
              "needs_deep_reasoning": 0.8,
              "safety_gate": 0.1
            }
            """;

        var decision = SystemOneClient.ParseResponse(json, 0.70);

        Assert.Equal(expectedRoute, decision.Route);
        Assert.Equal(confidence, decision.RouteConfidence, 6);
        Assert.Equal(0.8, decision.NeedsDeepReasoning, 6);
        Assert.Equal(0.1, decision.SafetyGate, 6);
    }

    [Fact]
    public void ParseResponse_NonCloudRouteBelowThreshold_IsNotDegraded()
    {
        const string json = """
            {
              "route": { "local_coder": 0.4, "plan_then_local": 0.2, "cloud_frontier": 0.2, "uncertain": 0.2 },
              "needs_deep_reasoning": 0.1,
              "safety_gate": 0.0
            }
            """;

        var decision = SystemOneClient.ParseResponse(json, 0.70);

        Assert.Equal(Route.LocalCoder, decision.Route);
        Assert.Equal(0.4, decision.RouteConfidence, 6);
    }

    [Fact]
    public async Task DecideAsync_ReadsConfidenceThresholdFromConfig()
    {
        const string json = """
            {
              "route": { "cloud_frontier": 0.75, "local_coder": 0.25 },
              "needs_deep_reasoning": 0.9,
              "safety_gate": 0.1
            }
            """;
        var strictHandler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.JsonResponse(json));
        var strictClient = new SystemOneClient(new HttpClient(strictHandler), DefaultOptions(0.80));
        var relaxedHandler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.JsonResponse(json));
        var relaxedClient = new SystemOneClient(new HttpClient(relaxedHandler), DefaultOptions(0.70));

        var strictDecision = await strictClient.DecideAsync(Summary(), CancellationToken.None);
        var relaxedDecision = await relaxedClient.DecideAsync(Summary(), CancellationToken.None);

        Assert.Equal(Route.Uncertain, strictDecision.Route);
        Assert.Equal(Route.CloudFrontier, relaxedDecision.Route);
    }

    [Fact]
    public void ParseResponse_AcceptsChoiceObjectAndNoulObjectsAndMcpDomains()
    {
        const string json = """
            {
              "results": {
                "route": {
                  "choice": "cloud_frontier",
                  "confidence": 0.72
                },
                "needs_deep_reasoning": { "probability": 0.66 },
                "safety_gate": { "probability": 0.12 },
                "mcp_domains": { "filesystem": 0.9, "git": 0.4, "database": 0.8 }
              }
            }
            """;

        var decision = SystemOneClient.ParseResponse(json, 0.70);

        Assert.Equal(Route.CloudFrontier, decision.Route);
        Assert.Equal(0.72, decision.RouteConfidence, 6);
        Assert.Equal(0.66, decision.NeedsDeepReasoning, 6);
        Assert.Equal(0.12, decision.SafetyGate, 6);
        Assert.Equal(new[] { "filesystem", "database" }, decision.McpDomains);
    }

    [Fact]
    public async Task Failure404_FallsBackToHeuristic_NoExceptionEscapes_AndDegradesForSession()
    {
        var calls = 0;
        var handler = new StubHttpMessageHandler(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("not found")
            };
        });
        var client = new SystemOneClient(new HttpClient(handler), DefaultOptions(), new RecordingLogger<SystemOneClient>());

        var first = await client.DecideAsync(Summary("fix race condition in worker"), CancellationToken.None);

        Assert.Equal(Route.CloudFrontier, first.Route);
        Assert.Equal(1, calls);

        // Once degraded, the fallback is used for the rest of the session without further HTTP calls.
        var second = await client.DecideAsync(Summary("fix a typo"), CancellationToken.None);

        Assert.Equal(Route.LocalCoder, second.Route);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task InvalidJson_FallsBackToHeuristic_NoExceptionEscapes()
    {
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.JsonResponse("not json"));
        var client = new SystemOneClient(new HttpClient(handler), DefaultOptions());

        var decision = await client.DecideAsync(Summary("fix a typo"), CancellationToken.None);

        Assert.Equal(Route.LocalCoder, decision.Route);
    }

    [Fact]
    public async Task HttpTimeout_FallsBackToHeuristic_NoExceptionEscapes()
    {
        var handler = new StubHttpMessageHandler(_ => throw new TaskCanceledException("timeout"));
        var client = new SystemOneClient(new HttpClient(handler), DefaultOptions());

        var decision = await client.DecideAsync(Summary("add a unit test"), CancellationToken.None);

        Assert.Equal(Route.LocalCoder, decision.Route);
    }

    [Fact]
    public async Task CallerCancellation_IsNotSwallowed()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var handler = new StubHttpMessageHandler((_, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(StubHttpMessageHandler.JsonResponse("{}"));
        });
        var client = new SystemOneClient(new HttpClient(handler), DefaultOptions());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.DecideAsync(Summary(), cts.Token));
    }

    [Fact]
    public void DecisionModelFactory_UsesSystemOneWhenEnabled_AndHeuristicWhenDisabled()
    {
        var enabledOptions = DefaultOptions();
        enabledOptions.Ollama.SystemOneEnabled = true;
        var disabledOptions = DefaultOptions();
        disabledOptions.Ollama.SystemOneEnabled = false;
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.JsonResponse("{}"));
        using var http = new HttpClient(handler);

        var enabled = DecisionModelFactory.Create(enabledOptions, http);
        var disabled = DecisionModelFactory.Create(disabledOptions, http);

        Assert.IsType<SystemOneClient>(enabled);
        Assert.IsType<HeuristicFallbackDecisionModel>(disabled);
    }

    private sealed class RecordingLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public List<string> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
        }
    }
}
