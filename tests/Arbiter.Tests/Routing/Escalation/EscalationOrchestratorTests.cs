using Arbiter.Backends;
using Arbiter.Config;
using Arbiter.Protocol;
using Arbiter.Routing;
using Arbiter.Routing.Escalation;
using Arbiter.State;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Arbiter.Tests.Routing.Escalation;

public class EscalationOrchestratorTests
{
    private static ChatMessage Message(string role, string text) => new()
    {
        Role = role,
        Content = MessageContent.FromText(text)
    };

    private static ChatMessage ToolCall(string path) => new()
    {
        Role = "assistant",
        ToolCalls =
        [
            new ChatToolCall
            {
                Id = "call_1",
                Type = "function",
                Function = new ChatToolCallFunction
                {
                    Name = "edit_file",
                    Arguments = $$"""{"path":"{{path}}"}"""
                }
            }
        ]
    };

    private static ChatCompletionRequest FailedLocalRequest() => new()
    {
        Model = "gw/exec",
        Stream = true,
        Messages =
        [
            Message("system", "You are a precise coding agent."),
            Message("user", "Fix the build in src/App.cs."),
            ToolCall("src/App.cs"),
            Message("tool", "FAIL DROPPED_LOCAL_DETAIL cs1002: ; expected"),
            Message("assistant", "Trying again DROPPED_LOCAL_DETAIL"),
            Message("user", "still broken")
        ],
        Tools = [new ChatTool { Function = new ChatFunction { Name = "edit_file" } }]
    };

    private static EscalationSignal Signal() => new()
    {
        Kind = EscalationSignalKind.MalformedToolCall,
        Detail = "arguments is not a valid JSON object",
        Timing = EscalationSignalTiming.InFlight
    };

    private static ChatCompletionChunk CloudChunk(string text = "cloud response") => new()
    {
        Id = "chatcmpl-cloud",
        Model = "gpt-frontier",
        Choices =
        [
            new ChatChoiceDelta
            {
                Delta = new ChatDelta { Content = MessageContent.FromText(text) },
                FinishReason = "stop"
            }
        ]
    };

    private sealed class SpyEgressChain : ICloudEgressChain
    {
        public int StreamCalls { get; private set; }
        public int CompleteCalls { get; private set; }
        public ChatCompletionRequest? LastRequest { get; private set; }
        public SessionState? LastState { get; private set; }
        public ChatCompletionChunk Chunk { get; } = CloudChunk();

        public Task<ChatCompletion> CompleteAsync(
            ChatCompletionRequest request, SessionState state, CancellationToken ct)
        {
            CompleteCalls++;
            LastRequest = request;
            LastState = state;
            return Task.FromResult(new ChatCompletion());
        }

        public IAsyncEnumerable<ChatCompletionChunk> StreamAsync(
            ChatCompletionRequest request, SessionState state, CancellationToken ct)
        {
            StreamCalls++;
            LastRequest = request;
            LastState = state;
            return Stream();

            async IAsyncEnumerable<ChatCompletionChunk> Stream()
            {
                await Task.Yield();
                yield return Chunk;
            }
        }
    }

    private sealed class FailingEgressChain : ICloudEgressChain
    {
        public int StreamCalls { get; private set; }

        public Task<ChatCompletion> CompleteAsync(
            ChatCompletionRequest request, SessionState state, CancellationToken ct) =>
            throw new InvalidOperationException("cloud complete failed");

        public IAsyncEnumerable<ChatCompletionChunk> StreamAsync(
            ChatCompletionRequest request, SessionState state, CancellationToken ct)
        {
            StreamCalls++;
            throw new InvalidOperationException("cloud stream failed");
        }
    }

    private sealed class FakeBackend(string name) : IChatBackend
    {
        public string Name { get; } = name;
        public int CompleteCalls { get; private set; }
        public int StreamCalls { get; private set; }
        public string? LastModel { get; private set; }
        public ChatCompletionRequest? LastRequest { get; private set; }

        public Task<ChatCompletion> CompleteAsync(
            ChatCompletionRequest request, string model, CancellationToken ct)
        {
            CompleteCalls++;
            LastModel = model;
            LastRequest = request;
            return Task.FromResult(new ChatCompletion
            {
                Id = "chatcmpl-cloud",
                Model = model,
                Choices =
                [
                    new ChatChoice
                    {
                        Message = Message("assistant", "cloud complete"),
                        FinishReason = "stop"
                    }
                ]
            });
        }

        public IAsyncEnumerable<ChatCompletionChunk> StreamAsync(
            ChatCompletionRequest request, string model, CancellationToken ct)
        {
            StreamCalls++;
            LastModel = model;
            LastRequest = request;
            return Stream();

            async IAsyncEnumerable<ChatCompletionChunk> Stream()
            {
                await Task.Yield();
                yield return CloudChunk();
            }
        }
    }

    [Fact]
    public async Task Escalate_LatchesState_BuildsHandoff_AndDispatchesThroughEgressChain()
    {
        var spy = new SpyEgressChain();
        var orchestrator = new EscalationOrchestrator(new HandoffCompactor(), spy);
        var state = new SessionState
        {
            SessionId = "s-1",
            Phase = SessionPhase.LocalLoopActive,
            TurnCount = 3,
            PinnedPlanSummary = "Pinned plan: edit src/App.cs"
        };
        var original = FailedLocalRequest();
        var signal = Signal();

        var handoff = await orchestrator.EscalateStreamAsync(original, signal, state);

        Assert.True(state.CloudLatched);
        Assert.Equal(SessionPhase.CloudEscalated, state.Phase);
        Assert.Equal(nameof(EscalationSignalKind.MalformedToolCall), state.EscalationReason);
        Assert.Equal(1, spy.StreamCalls);
        Assert.Same(state, spy.LastState);
        Assert.NotNull(spy.LastRequest);
        Assert.Same(handoff.CompactedRequest, spy.LastRequest);

        var compacted = spy.LastRequest!;
        Assert.NotSame(original, compacted);
        Assert.Equal("gw/exec", compacted.Model);
        Assert.True(compacted.Stream);

        var texts = compacted.Messages
            .Select(m => m.Content?.ExtractText() ?? string.Empty)
            .ToList();
        Assert.Equal("You are a precise coding agent.", texts[0]);
        Assert.Equal("Fix the build in src/App.cs.", texts[1]);
        Assert.Contains("Pinned plan: edit src/App.cs", texts[2]);
        Assert.Contains("[Arbiter escalation: MalformedToolCall]", handoff.HandoffBlock);
        Assert.Contains("Files touched: src/App.cs", handoff.HandoffBlock);
        Assert.Contains("FAIL DROPPED_LOCAL_DETAIL", handoff.HandoffBlock);
        Assert.Contains(handoff.HandoffBlock, texts[^1]);
        Assert.DoesNotContain(
            compacted.Messages,
            m => (m.Content?.ExtractText() ?? string.Empty).Contains("Trying again"));
        Assert.DoesNotContain(
            compacted.Messages,
            m => string.Equals(m.Role, "tool", StringComparison.OrdinalIgnoreCase));

        await using var enumerator = handoff.Stream.GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Same(spy.Chunk, enumerator.Current);
        Assert.False(await enumerator.MoveNextAsync());
    }

    [Fact]
    public async Task PassThroughDefault_DispatchesToConfiguredCloudBackendModel()
    {
        var options = new GatewayOptions();
        options.Cloud.DefaultProvider = "openai";
        options.Cloud.OpenAi.Model = "gpt-frontier";
        var cloud = new FakeBackend("cloud-openai");
        var ollama = new FakeBackend("ollama");
        var registry = new BackendRegistry([cloud, ollama]);
        var chain = new PassThroughCloudEgressChain(new BackendResolver(options), registry);
        var orchestrator = new EscalationOrchestrator(new HandoffCompactor(), chain);
        var state = new SessionState { SessionId = "s-1" };

        var handoff = await orchestrator.EscalateStreamAsync(
            FailedLocalRequest(), Signal(), state);

        Assert.Equal(1, cloud.StreamCalls);
        Assert.Equal("gpt-frontier", cloud.LastModel);
        Assert.Equal(0, ollama.StreamCalls);
        Assert.Same(handoff.CompactedRequest, cloud.LastRequest);

        await using var enumerator = handoff.Stream.GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal("cloud response", enumerator.Current.Choices![0].Delta.Content!.Value.ExtractText());
    }

    [Fact]
    public async Task PassThroughDefault_CompleteAsync_DispatchesToConfiguredCloudBackend()
    {
        var options = new GatewayOptions();
        options.Cloud.DefaultProvider = "anthropic";
        options.Cloud.Anthropic.Model = "claude-frontier";
        var cloud = new FakeBackend("cloud-anthropic");
        var chain = new PassThroughCloudEgressChain(
            new BackendResolver(options),
            new BackendRegistry([cloud]));

        var completion = await chain.CompleteAsync(
            new ChatCompletionRequest { Model = "gw/cloud" },
            new SessionState { SessionId = "s-1" },
            CancellationToken.None);

        Assert.Equal(1, cloud.CompleteCalls);
        Assert.Equal("claude-frontier", cloud.LastModel);
        Assert.Equal("cloud complete", completion.Choices![0].Message!.Content!.Value.ExtractText());
    }

    [Fact]
    public async Task RoutingRegistration_RegistersRealCloudEgressChainAsDefault()
    {
        var options = new GatewayOptions();
        options.Cloud.DefaultProvider = "openai";
        options.Cloud.OpenAi.Model = "gpt-frontier";
        var cloud = new FakeBackend("cloud-openai");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions();
        services.Configure<GatewayOptions>(_ => { });
        services.AddSingleton<IOptions<GatewayOptions>>(Options.Create(options));
        services.AddSingleton(new BackendRegistry([cloud]));
        services.AddArbiterRouting();

        await using var provider = services.BuildServiceProvider();
        var chain = provider.GetRequiredService<ICloudEgressChain>();
        Assert.IsType<Arbiter.Pipeline.Egress.CloudEgressChain>(chain);

        var orchestrator = provider.GetRequiredService<EscalationOrchestrator>();
        var state = new SessionState { SessionId = "s-1" };
        var handoff = await orchestrator.EscalateStreamAsync(
            FailedLocalRequest(), Signal(), state);
        await foreach (var _ in handoff.Stream)
        {
            // Drain the lazy egress stream so the configured cloud backend is dispatched.
        }

        Assert.True(state.CloudLatched);
        Assert.Equal(1, cloud.StreamCalls);
        Assert.Equal("gpt-frontier", cloud.LastModel);
        Assert.NotNull(handoff.CompactedRequest);
    }

    [Fact]
    public async Task CloudFailure_PropagatesWithoutRetry()
    {
        var failing = new FailingEgressChain();
        var orchestrator = new EscalationOrchestrator(new HandoffCompactor(), failing);
        var state = new SessionState { SessionId = "s-1" };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => orchestrator.EscalateStreamAsync(FailedLocalRequest(), Signal(), state));

        Assert.Equal("cloud stream failed", exception.Message);
        Assert.Equal(1, failing.StreamCalls);
        Assert.True(state.CloudLatched);
    }
}
