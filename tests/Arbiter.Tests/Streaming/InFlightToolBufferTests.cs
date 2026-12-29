using System.Text.Json;
using Arbiter.Config;
using Arbiter.Protocol;
using Arbiter.Routing.Escalation;
using Arbiter.State;
using Arbiter.Streaming;

namespace Arbiter.Tests.Streaming;

public class InFlightToolBufferTests
{
    private const string ReadFileParameters =
        """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""";

    private static ChatTool ReadFileTool() => new()
    {
        Function = new ChatFunction
        {
            Name = "read_file",
            Parameters = JsonSerializer.SerializeToElement(
                JsonDocument.Parse(ReadFileParameters).RootElement)
        }
    };

    private static ChatCompletionRequest RequestWithReadFileTool() => new()
    {
        Model = "devstral",
        Tools = [ReadFileTool()]
    };

    private static ChatCompletionChunk ContentChunk(string text, string? finish = null) => new()
    {
        Id = "chatcmpl-1",
        Model = "devstral",
        Choices =
        [
            new ChatChoiceDelta
            {
                Delta = new ChatDelta { Content = MessageContent.FromText(text) },
                FinishReason = finish
            }
        ]
    };

    private static ChatCompletionChunk ToolChunk(
        int index,
        string? id = null,
        string? name = null,
        string? arguments = null)
    {
        return new ChatCompletionChunk
        {
            Id = "chatcmpl-1",
            Model = "devstral",
            Choices =
            [
                new ChatChoiceDelta
                {
                    Delta = new ChatDelta
                    {
                        ToolCalls =
                        [
                            new ChatToolCallDelta
                            {
                                Index = index,
                                Id = id,
                                Type = id is null ? null : "function",
                                Function = new ChatToolCallDeltaFunction
                                {
                                    Name = name,
                                    Arguments = arguments
                                }
                            }
                        ]
                    }
                }
            ]
        };
    }

    private static ChatCompletionChunk FinishChunk(string finishReason = "tool_calls") => new()
    {
        Id = "chatcmpl-1",
        Model = "devstral",
        Choices =
        [
            new ChatChoiceDelta
            {
                Delta = new ChatDelta(),
                FinishReason = finishReason
            }
        ]
    };

    private static async IAsyncEnumerable<ChatCompletionChunk> StreamOf(
        params ChatCompletionChunk[] chunks)
    {
        await Task.Yield();
        foreach (var chunk in chunks)
        {
            yield return chunk;
        }
    }

    private static async IAsyncEnumerable<ChatCompletionChunk> StreamWithGate(
        ChatCompletionChunk first,
        Task gate,
        params ChatCompletionChunk[] remaining)
    {
        yield return first;
        await gate;
        foreach (var chunk in remaining)
        {
            yield return chunk;
        }
    }

    [Fact]
    public async Task FlushPath_TextIsIncrementalAndToolCallsPreserveOrderAfterValidation()
    {
        var buffer = new InFlightToolBuffer(new GatewayOptions { Limits = { InFlightBufferMs = 500 } });
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstText = ContentChunk("Hello ");
        var secondText = ContentChunk("world");
        var toolStart = ToolChunk(0, "call_1", "read_file", "{\"path\":");
        var toolArgs = ToolChunk(0, arguments: "\"a.txt\"}");
        var finish = FinishChunk();

        var emitted = new List<ChatCompletionChunk>();
        var firstTextSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var process = buffer.ProcessAsync(
            RequestWithReadFileTool(),
            StreamWithGate(firstText, gate.Task, secondText, toolStart, toolArgs, finish),
            new SessionState { SessionId = "s-1" },
            chunk =>
            {
                lock (emitted)
                {
                    emitted.Add(chunk);
                }

                if (ReferenceEquals(chunk, firstText))
                {
                    firstTextSeen.TrySetResult();
                }

                return ValueTask.CompletedTask;
            });

        await firstTextSeen.Task.WaitAsync(TimeSpan.FromSeconds(2));
        lock (emitted)
        {
            Assert.Single(emitted);
            Assert.Same(firstText, emitted[0]);
        }

        gate.SetResult();
        var outcome = await process.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(outcome.Escalated);
        Assert.Equal(
            [firstText, secondText, toolStart, toolArgs, finish],
            emitted);
    }

    [Fact]
    public async Task DiscardPath_MalformedToolCall_NeverEmitsBufferedChunksAndEscalates()
    {
        var buffer = new InFlightToolBuffer(new GatewayOptions());
        var text = ContentChunk("I will edit the file");
        var badTool = ToolChunk(0, "call_1", "read_file", "{\"path\":\"a.txt\"");
        var finish = FinishChunk();
        var state = new SessionState { SessionId = "s-1" };
        var emitted = new List<ChatCompletionChunk>();

        var outcome = await buffer.ProcessAsync(
            RequestWithReadFileTool(),
            StreamOf(text, badTool, finish),
            state,
            chunk =>
            {
                emitted.Add(chunk);
                return ValueTask.CompletedTask;
            });

        Assert.True(outcome.Escalated);
        Assert.Equal(EscalationSignalKind.MalformedToolCall, outcome.EscalationSignal!.Kind);
        Assert.Equal(EscalationSignalTiming.InFlight, outcome.EscalationSignal.Timing);
        Assert.Equal([text], emitted);
        Assert.DoesNotContain(badTool, emitted);
        Assert.DoesNotContain(finish, emitted);
        Assert.Empty(state.RecentToolHashes);
    }

    [Fact]
    public async Task Reassembly_InterleavedIndicesWithFragmentOnlyDeltas_ValidatesCompleteCalls()
    {
        var buffer = new InFlightToolBuffer(new GatewayOptions());
        var start0 = ToolChunk(0, "call_0", "read_file", "{\"path\":");
        var start1 = ToolChunk(1, "call_1", "read_file", "{\"path\":");
        var args0 = ToolChunk(0, arguments: "\"a.txt\"}");
        var args1 = ToolChunk(1, arguments: "\"b.txt\"}");
        var finish = FinishChunk("tool_calls");
        var state = new SessionState { SessionId = "s-1" };
        var emitted = new List<ChatCompletionChunk>();

        var outcome = await buffer.ProcessAsync(
            RequestWithReadFileTool(),
            StreamOf(start0, start1, args0, args1, finish),
            state,
            chunk =>
            {
                emitted.Add(chunk);
                return ValueTask.CompletedTask;
            });

        Assert.False(outcome.Escalated);
        Assert.Equal([start0, start1, args0, args1, finish], emitted);
        Assert.Equal(2, state.RecentToolHashes.Count);
        Assert.Equal(2, state.RecentToolHashes.Distinct().Count());
    }

    [Fact]
    public async Task TruncatedStreamEnd_EscalatesAndDiscardsBuffer()
    {
        var buffer = new InFlightToolBuffer(new GatewayOptions());
        var partial = ToolChunk(0, "call_1", "read_file", "{\"path\":\"a");
        var emitted = new List<ChatCompletionChunk>();

        var outcome = await buffer.ProcessAsync(
            RequestWithReadFileTool(),
            StreamOf(partial),
            new SessionState { SessionId = "s-1" },
            chunk =>
            {
                emitted.Add(chunk);
                return ValueTask.CompletedTask;
            });

        Assert.True(outcome.Escalated);
        Assert.Equal(EscalationSignalKind.MalformedToolCall, outcome.EscalationSignal!.Kind);
        Assert.Contains("truncated", outcome.EscalationSignal.Detail);
        Assert.Empty(emitted);
    }

    [Fact]
    public async Task IncompleteToolCallPastBufferWindow_EscalatesAsTruncated()
    {
        var buffer = new InFlightToolBuffer(new GatewayOptions
        {
            Limits = { InFlightBufferMs = 25 }
        });
        var partial = ToolChunk(0, "call_1", "read_file", "{\"path\":\"a");
        var source = new HangingAfterFirst(partial);
        var emitted = new List<ChatCompletionChunk>();

        var outcome = await buffer.ProcessAsync(
            RequestWithReadFileTool(),
            source,
            new SessionState { SessionId = "s-1" },
            chunk =>
            {
                emitted.Add(chunk);
                return ValueTask.CompletedTask;
            }).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(outcome.Escalated);
        Assert.Equal(EscalationSignalKind.MalformedToolCall, outcome.EscalationSignal!.Kind);
        Assert.Contains("25ms", outcome.EscalationSignal.Detail);
        Assert.Empty(emitted);
    }

    [Fact]
    public async Task RepeatedToolCall_OnSecondTurn_ProducesToolLoopEscalation()
    {
        var buffer = new InFlightToolBuffer(new GatewayOptions());
        var state = new SessionState { SessionId = "s-1" };
        var request = RequestWithReadFileTool();

        var first = await buffer.ProcessAsync(
            request,
            StreamOf(
                ToolChunk(0, "call_1", "read_file", "{\"path\":\"a.txt\"}"),
                FinishChunk()),
            state,
            _ => ValueTask.CompletedTask);
        Assert.False(first.Escalated);

        var secondEmitted = new List<ChatCompletionChunk>();
        var second = await buffer.ProcessAsync(
            request,
            StreamOf(
                ToolChunk(0, "call_2", "read_file", "{\"path\":\"a.txt\"}"),
                FinishChunk()),
            state,
            chunk =>
            {
                secondEmitted.Add(chunk);
                return ValueTask.CompletedTask;
            });

        Assert.True(second.Escalated);
        Assert.Equal(EscalationSignalKind.ToolLoop, second.EscalationSignal!.Kind);
        Assert.Empty(secondEmitted);
    }

    [Fact]
    public async Task NonToolContent_FlowsWithoutWaitingForToolCallValidation()
    {
        var buffer = new InFlightToolBuffer(new GatewayOptions { Limits = { InFlightBufferMs = 500 } });
        var text = ContentChunk("plain text", "stop");
        var emitted = new List<ChatCompletionChunk>();

        var outcome = await buffer.ProcessAsync(
            new ChatCompletionRequest(),
            StreamOf(text),
            new SessionState { SessionId = "s-1" },
            chunk =>
            {
                emitted.Add(chunk);
                return ValueTask.CompletedTask;
            });

        Assert.False(outcome.Escalated);
        Assert.Single(emitted);
        Assert.Same(text, emitted[0]);
    }

    private sealed class HangingAfterFirst(ChatCompletionChunk first)
        : IAsyncEnumerable<ChatCompletionChunk>
    {
        public IAsyncEnumerator<ChatCompletionChunk> GetAsyncEnumerator(
            CancellationToken cancellationToken = default) => new Enumerator(first);

        private sealed class Enumerator(ChatCompletionChunk first) : IAsyncEnumerator<ChatCompletionChunk>
        {
            private readonly ChatCompletionChunk _first = first;
            private bool _delivered;
            private readonly TaskCompletionSource<bool> _never = new();

            public ChatCompletionChunk Current { get; private set; } = null!;

            public ValueTask<bool> MoveNextAsync()
            {
                if (!_delivered)
                {
                    _delivered = true;
                    Current = _first;
                    return ValueTask.FromResult(true);
                }

                return new ValueTask<bool>(_never.Task);
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
