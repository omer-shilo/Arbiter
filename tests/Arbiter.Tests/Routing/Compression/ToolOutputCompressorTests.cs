using System.Text.Json;
using Arbiter.Backends;
using Arbiter.Protocol;
using Arbiter.Routing.Compression;
using Arbiter.State;

namespace Arbiter.Tests.Routing.Compression;

public class ToolOutputCompressorTests
{
    private const string Summary = "summary: exit code 1 at /repo/file.cs";

    private static MessageContent Text(string value) =>
        MessageContent.FromJson(JsonSerializer.SerializeToElement(value));

    private static ChatMessage ToolMessage(string text) =>
        new() { Role = "tool", ToolCallId = "call_1", Content = Text(text) };

    private static SessionState CloudState(SessionPhase phase = SessionPhase.CloudLedActive) =>
        new() { Phase = phase };

    // 4 chars per token by TokenEstimator.
    private static string TextOfTokens(int tokens) => new('x', tokens * 4);

    private sealed class StubChatBackend : IChatBackend
    {
        private readonly Func<ChatCompletionRequest, string, ChatCompletion> _handler;

        public StubChatBackend(string summary = Summary, Exception? failure = null)
        {
            _handler = (request, model) =>
            {
                if (failure is not null)
                {
                    throw failure;
                }

                return new ChatCompletion
                {
                    Model = model,
                    Choices =
                    [
                        new ChatChoice
                        {
                            Index = 0,
                            FinishReason = "stop",
                            Message = new ChatMessage
                            {
                                Role = "assistant",
                                Content = Text(summary)
                            }
                        }
                    ]
                };
            };
        }

        public string Name => "stub-fast";

        public List<ChatCompletionRequest> Requests { get; } = new();
        public List<string> Models { get; } = new();
        public int CompleteCalls => Requests.Count;

        public Task<ChatCompletion> CompleteAsync(
            ChatCompletionRequest request, string model, CancellationToken ct)
        {
            Requests.Add(request);
            Models.Add(model);
            return Task.FromResult(_handler(request, model));
        }

        public IAsyncEnumerable<ChatCompletionChunk> StreamAsync(
            ChatCompletionRequest request, string model, CancellationToken ct)
        {
            throw new InvalidOperationException("Compression must use non-streaming CompleteAsync.");
        }
    }

    [Theory]
    [InlineData(SessionPhase.Init)]
    [InlineData(SessionPhase.LocalLoopActive)]
    [InlineData(SessionPhase.CloudPlanning)]
    [InlineData(SessionPhase.LocalExecutingPlan)]
    [InlineData(SessionPhase.BudgetHalted)]
    public async Task InactivePhase_ReturnsInputUnchanged_AndNeverCallsBackend(SessionPhase phase)
    {
        var messages = new List<ChatMessage> { ToolMessage(TextOfTokens(5000)) };
        var originalContent = messages[0].Content!.Value.ExtractText();
        var state = new SessionState { Phase = phase };
        var backend = new StubChatBackend();

        var result = await ToolOutputCompressor.CompressIfNeededAsync(
            messages, state, backend, "qwen3:4b", CancellationToken.None);

        Assert.Same(messages, result);
        Assert.Equal(0, backend.CompleteCalls);
        Assert.Equal(originalContent, messages[0].Content!.Value.ExtractText());
        Assert.Equal(-1, state.CompressedThroughIndex);
    }

    [Theory]
    [InlineData(SessionPhase.CloudLedActive)]
    [InlineData(SessionPhase.CloudEscalated)]
    public async Task ActivePhase_CompressesOversizedToolMessage(SessionPhase phase)
    {
        var messages = new List<ChatMessage> { ToolMessage(TextOfTokens(5000)) };
        var state = CloudState(phase);
        var backend = new StubChatBackend();

        var result = await ToolOutputCompressor.CompressIfNeededAsync(
            messages, state, backend, "qwen3:4b", CancellationToken.None);

        Assert.Equal(1, backend.CompleteCalls);
        Assert.Equal(ToolOutputCompressor.CompressedPrefix + Summary, result[0].Content!.Value.ExtractText());
        Assert.Equal(0, state.CompressedThroughIndex);
    }

    [Fact]
    public async Task Threshold_OnlyOverThresholdToolMessagesAreCompressed()
    {
        var big = ToolMessage(TextOfTokens(5000));
        var small = ToolMessage(TextOfTokens(1000));
        var messages = new List<ChatMessage> { big, small };
        var state = CloudState();
        var backend = new StubChatBackend();

        var result = await ToolOutputCompressor.CompressIfNeededAsync(
            messages, state, backend, "qwen3:4b", CancellationToken.None);

        Assert.Equal(1, backend.CompleteCalls);
        Assert.Equal(ToolOutputCompressor.CompressedPrefix + Summary, result[0].Content!.Value.ExtractText());
        Assert.Equal(TextOfTokens(1000), result[1].Content!.Value.ExtractText());
        Assert.Same(small, result[1]);
        Assert.Equal(0, state.CompressedThroughIndex);
    }

    [Fact]
    public async Task Threshold_ExactlyAtThresholdIsNotCompressed()
    {
        var messages = new List<ChatMessage> { ToolMessage(TextOfTokens(4000)) };
        var state = CloudState();
        var backend = new StubChatBackend();

        var result = await ToolOutputCompressor.CompressIfNeededAsync(
            messages, state, backend, "qwen3:4b", CancellationToken.None);

        Assert.Equal(0, backend.CompleteCalls);
        Assert.Equal(TextOfTokens(4000), result[0].Content!.Value.ExtractText());
        Assert.Equal(-1, state.CompressedThroughIndex);
    }

    [Fact]
    public async Task Threshold_CanBeSuppliedFromConfiguredLimit()
    {
        var message = ToolMessage(TextOfTokens(5000));
        var messages = new List<ChatMessage> { message };
        var state = CloudState();
        var backend = new StubChatBackend();

        var result = await ToolOutputCompressor.CompressIfNeededAsync(
            messages, state, backend, "qwen3:4b", CancellationToken.None,
            compressionThresholdTokens: 6000);

        Assert.Equal(0, backend.CompleteCalls);
        Assert.Same(message, result[0]);
        Assert.Equal(-1, state.CompressedThroughIndex);
    }

    [Fact]
    public async Task ToolRole_IsMatchedCaseInsensitively()
    {
        var message = new ChatMessage
        {
            Role = "Tool",
            ToolCallId = "call_1",
            Content = Text(TextOfTokens(5000))
        };
        var state = CloudState();
        var backend = new StubChatBackend();

        var result = await ToolOutputCompressor.CompressIfNeededAsync(
            new List<ChatMessage> { message }, state, backend, "qwen3:4b", CancellationToken.None);

        Assert.Equal(1, backend.CompleteCalls);
        Assert.Equal(ToolOutputCompressor.CompressedPrefix + Summary, result[0].Content!.Value.ExtractText());
    }

    [Fact]
    public async Task BackendRequest_UsesSummarizationPrompt_TruncatedText_AndFastModel()
    {
        var tail = "TAIL_MARKER";
        var longText = TextOfTokens(5000) + tail;
        var messages = new List<ChatMessage> { ToolMessage(longText) };
        var state = CloudState();
        var backend = new StubChatBackend();

        await ToolOutputCompressor.CompressIfNeededAsync(
            messages, state, backend, "fast-model-x", CancellationToken.None);

        Assert.Equal(1, backend.CompleteCalls);
        Assert.Equal("fast-model-x", backend.Models[0]);
        var request = backend.Requests[0];
        Assert.Equal("fast-model-x", request.Model);
        Assert.False(request.Stream);
        Assert.Single(request.Messages);
        var prompt = request.Messages[0].Content!.Value.ExtractText();
        Assert.StartsWith(ToolOutputCompressor.SummarizationPrompt, prompt);
        Assert.DoesNotContain(tail, prompt);
        // Prompt prefix plus at most 16k chars of the tool output.
        Assert.True(prompt.Length <= ToolOutputCompressor.SummarizationPrompt.Length + 2 + 16000);
    }

    [Fact]
    public async Task CacheRule_MessagesAtOrBelowCompressedThroughIndexAreUntouched()
    {
        var alreadyCompressed = ToolMessage(TextOfTokens(20000));
        var alreadyCompressedText = alreadyCompressed.Content!.Value.ExtractText();
        var atAncient = ToolMessage(TextOfTokens(20000));
        var fresh = ToolMessage(TextOfTokens(5000));
        var messages = new List<ChatMessage> { atAncient, ToolMessage(TextOfTokens(20000)), alreadyCompressed, fresh };
        var state = CloudState();
        state.CompressedThroughIndex = 2;
        var backend = new StubChatBackend();

        var result = await ToolOutputCompressor.CompressIfNeededAsync(
            messages, state, backend, "qwen3:4b", CancellationToken.None);

        Assert.Equal(1, backend.CompleteCalls);
        Assert.Same(atAncient, result[0]);
        Assert.Same(alreadyCompressed, result[2]);
        Assert.Equal(alreadyCompressedText, result[2].Content!.Value.ExtractText());
        Assert.Equal(ToolOutputCompressor.CompressedPrefix + Summary, result[3].Content!.Value.ExtractText());
        Assert.Equal(3, state.CompressedThroughIndex);
    }

    [Fact]
    public async Task ReturnsNewList_DoesNotMutateCallerListOrOriginalMessages()
    {
        var original = ToolMessage(TextOfTokens(5000));
        var originalText = original.Content!.Value.ExtractText();
        var messages = new List<ChatMessage> { original };
        var state = CloudState();
        var backend = new StubChatBackend();

        var result = await ToolOutputCompressor.CompressIfNeededAsync(
            messages, state, backend, "qwen3:4b", CancellationToken.None);

        Assert.NotSame(messages, result);
        Assert.Single(messages);
        Assert.Same(original, messages[0]);
        Assert.Equal(originalText, original.Content!.Value.ExtractText());
        Assert.NotSame(original, result[0]);
        Assert.Equal(ToolOutputCompressor.CompressedPrefix + Summary, result[0].Content!.Value.ExtractText());
        Assert.Equal(original.ToolCallId, result[0].ToolCallId);
        Assert.Equal(original.Role, result[0].Role);
    }

    [Fact]
    public async Task FailurePassthrough_BackendThrows_OriginalContentPreserved_NoExceptionEscapes()
    {
        var messages = new List<ChatMessage> { ToolMessage(TextOfTokens(5000)) };
        var state = CloudState();
        var backend = new StubChatBackend(failure: new InvalidOperationException("fast backend down"));

        var result = await ToolOutputCompressor.CompressIfNeededAsync(
            messages, state, backend, "qwen3:4b", CancellationToken.None);

        Assert.Equal(1, backend.CompleteCalls);
        Assert.Single(result);
        Assert.Same(messages[0], result[0]);
        Assert.Equal(TextOfTokens(5000), result[0].Content!.Value.ExtractText());
        Assert.Equal(-1, state.CompressedThroughIndex);
    }

    [Fact]
    public async Task CompressedThroughIndex_AdvancesCorrectlyAcrossTwoCalls()
    {
        var first = ToolMessage(TextOfTokens(5000));
        var second = ToolMessage(TextOfTokens(5000));
        var firstBatch = new List<ChatMessage> { first, second };
        var state = CloudState();
        var backend = new StubChatBackend();

        var result1 = await ToolOutputCompressor.CompressIfNeededAsync(
            firstBatch, state, backend, "qwen3:4b", CancellationToken.None);
        Assert.Equal(1, state.CompressedThroughIndex);
        Assert.Equal(2, backend.CompleteCalls);

        var third = ToolMessage(TextOfTokens(5000));
        var result2Messages = new List<ChatMessage>(result1) { third };
        var result2 = await ToolOutputCompressor.CompressIfNeededAsync(
            result2Messages, state, backend, "qwen3:4b", CancellationToken.None);

        Assert.Equal(3, backend.CompleteCalls);
        Assert.Equal(2, state.CompressedThroughIndex);
        Assert.Same(result1[0], result2[0]);
        Assert.Same(result1[1], result2[1]);
        Assert.Equal(ToolOutputCompressor.CompressedPrefix + Summary, result2[2].Content!.Value.ExtractText());
    }

    [Fact]
    public async Task NonToolRoles_NeverCompressed()
    {
        var huge = TextOfTokens(5000);
        var messages = new List<ChatMessage>
        {
            new() { Role = "system", Content = Text(huge) },
            new() { Role = "user", Content = Text(huge) },
            new() { Role = "assistant", Content = Text(huge) }
        };
        var state = CloudState();
        var backend = new StubChatBackend();

        var result = await ToolOutputCompressor.CompressIfNeededAsync(
            messages, state, backend, "qwen3:4b", CancellationToken.None);

        Assert.Equal(0, backend.CompleteCalls);
        Assert.Equal(huge, result[0].Content!.Value.ExtractText());
        Assert.Equal(huge, result[1].Content!.Value.ExtractText());
        Assert.Equal(huge, result[2].Content!.Value.ExtractText());
        Assert.Equal(-1, state.CompressedThroughIndex);
    }
}
