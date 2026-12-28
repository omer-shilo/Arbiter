using System.Net;
using System.Text;
using System.Text.Json;
using Arbiter.Backends;
using Arbiter.Protocol;

namespace Arbiter.Tests.Backends;

public class AnthropicStreamingTests
{
    private const string TextOnlySse = """
        event: message_start
        data: {"type":"message_start","message":{"id":"msg_stream_1","type":"message","role":"assistant","model":"claude-sonnet","content":[],"stop_reason":null,"usage":{"input_tokens":25,"output_tokens":1,"cache_read_input_tokens":10}}}

        event: content_block_start
        data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Hello"}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":" world"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":0}

        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":7}}

        event: message_stop
        data: {"type":"message_stop"}

        """;

    private const string ToolUseSse = """
        event: message_start
        data: {"type":"message_start","message":{"id":"msg_tool_stream","type":"message","role":"assistant","model":"claude-sonnet","content":[],"stop_reason":null,"usage":{"input_tokens":20,"output_tokens":1,"cache_read_input_tokens":5}}}

        event: content_block_start
        data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Let me check."}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":0}

        event: content_block_start
        data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"toolu_A","name":"get_weather","input":{}}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"city\":"}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"\"Paris\"}"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":1}

        event: content_block_start
        data: {"type":"content_block_start","index":2,"content_block":{"type":"tool_use","id":"toolu_B","name":"get_time","input":{}}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":"{}"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":2}

        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"tool_use","stop_sequence":null},"usage":{"output_tokens":15}}

        event: message_stop
        data: {"type":"message_stop"}

        """;

    private static MessageContent Text(string value) =>
        MessageContent.FromJson(JsonSerializer.SerializeToElement(value));

    private static AnthropicBackend CreateBackend(
        StubHttpMessageHandler handler, bool cachePrompt = true)
    {
        return new AnthropicBackend(
            "https://api.anthropic.com/v1",
            "sk-ant-test",
            cachePrompt,
            handler.CreateClient());
    }

    private static async Task<List<ChatCompletionChunk>> Collect(
        IAsyncEnumerable<ChatCompletionChunk> stream)
    {
        var chunks = new List<ChatCompletionChunk>();
        await foreach (var chunk in stream)
        {
            chunks.Add(chunk);
        }

        return chunks;
    }

    private static ChatCompletionRequest StreamRequest() => new()
    {
        Model = "client-alias",
        Stream = true,
        Messages =
        {
            new ChatMessage { Role = "system", Content = Text("You are helpful.") },
            new ChatMessage { Role = "user", Content = Text("Hi") }
        }
    };

    [Fact]
    public async Task StreamAsync_TextOnly_EmitsOpenAiChunksFinishAndUsage()
    {
        var handler = new StubHttpMessageHandler(_ =>
            StubHttpMessageHandler.SseResponse(TextOnlySse));
        var backend = CreateBackend(handler);

        var chunks = await Collect(backend.StreamAsync(
            StreamRequest(), "claude-sonnet", CancellationToken.None));

        Assert.Equal(4, chunks.Count);

        Assert.Equal("msg_stream_1", chunks[0].Id);
        Assert.Equal("claude-sonnet", chunks[0].Model);
        Assert.Equal("assistant", chunks[0].Choices![0].Delta.Role);
        Assert.Null(chunks[1].Choices![0].Delta.Role);
        Assert.Equal(JsonValueKind.String, JsonDocument.Parse(
            JsonSerializer.Serialize(chunks[0], ProtocolJson.Options))
            .RootElement.GetProperty("choices")[0].GetProperty("delta")
            .GetProperty("content").ValueKind);

        var text = string.Concat(chunks
            .Where(c => c.Choices is { Count: > 0 })
            .Select(c => c.Choices![0].Delta.Content?.ExtractText() ?? string.Empty));
        Assert.Equal("Hello world", text);

        var finishChunk = chunks[2];
        Assert.Single(finishChunk.Choices!);
        Assert.Equal("stop", finishChunk.Choices![0].FinishReason);
        Assert.Null(finishChunk.Usage);

        var usageChunk = chunks[3];
        Assert.NotNull(usageChunk.Choices);
        Assert.Empty(usageChunk.Choices!);
        Assert.NotNull(usageChunk.Usage);
        Assert.Equal(25, usageChunk.Usage!.PromptTokens);
        Assert.Equal(7, usageChunk.Usage.CompletionTokens);
        Assert.Equal(32, usageChunk.Usage.TotalTokens);
        Assert.Equal(10, usageChunk.Usage.PromptTokensDetails?.CachedTokens);
        Assert.Equal("msg_stream_1", usageChunk.Id);

        // Streaming request body uses the same translation/cache marking as non-streaming.
        using var requestDoc = JsonDocument.Parse(handler.LastRequestBody!);
        var requestRoot = requestDoc.RootElement;
        Assert.True(requestRoot.GetProperty("stream").GetBoolean());
        Assert.Equal(
            "ephemeral",
            requestRoot.GetProperty("system")[0].GetProperty("cache_control")
                .GetProperty("type").GetString());
        var requestMessages = requestRoot.GetProperty("messages");
        var lastMessageContent = requestMessages[requestMessages.GetArrayLength() - 1]
            .GetProperty("content");
        Assert.Equal(JsonValueKind.Array, lastMessageContent.ValueKind);
        Assert.Equal(
            "ephemeral",
            lastMessageContent[lastMessageContent.GetArrayLength() - 1]
                .GetProperty("cache_control").GetProperty("type").GetString());
    }

    [Fact]
    public async Task StreamAsync_ToolUseTurn_EmitsStableIndicesAndReassemblesByIndex()
    {
        var handler = new StubHttpMessageHandler(_ =>
            StubHttpMessageHandler.SseResponse(ToolUseSse));
        var backend = CreateBackend(handler);

        var chunks = await Collect(backend.StreamAsync(
            StreamRequest(), "claude-sonnet", CancellationToken.None));

        var text = string.Concat(chunks
            .Where(c => c.Choices is { Count: > 0 })
            .Select(c => c.Choices![0].Delta.Content?.ExtractText() ?? string.Empty));
        Assert.Equal("Let me check.", text);

        var starts = new List<ChatToolCallDelta>();
        var fragments = new List<ChatToolCallDelta>();
        foreach (var chunk in chunks.Where(c => c.Choices is { Count: > 0 }))
        {
            foreach (var toolDelta in chunk.Choices![0].Delta.ToolCalls ?? [])
            {
                if (toolDelta.Id is not null)
                {
                    starts.Add(toolDelta);
                }
                else if (toolDelta.Function.Arguments is not null)
                {
                    fragments.Add(toolDelta);
                }
            }
        }

        Assert.Equal(2, starts.Count);
        Assert.Equal(0, starts[0].Index);
        Assert.Equal("toolu_A", starts[0].Id);
        Assert.Equal("function", starts[0].Type);
        Assert.Equal("get_weather", starts[0].Function.Name);
        Assert.Equal(1, starts[1].Index);
        Assert.Equal("toolu_B", starts[1].Id);
        Assert.Equal("function", starts[1].Type);
        Assert.Equal("get_time", starts[1].Function.Name);
        Assert.All(fragments, f => Assert.Null(f.Id));
        Assert.All(fragments, f => Assert.Null(f.Function.Name));
        Assert.All(fragments, f => Assert.InRange(f.Index, 0, 1));

        // Mimic T21's index-based reassembly of streaming tool-call deltas.
        var reassembled = new Dictionary<int, (string? Id, string? Name, StringBuilder Args)>();
        foreach (var chunk in chunks.Where(c => c.Choices is { Count: > 0 }))
        {
            foreach (var toolDelta in chunk.Choices![0].Delta.ToolCalls ?? [])
            {
                if (!reassembled.TryGetValue(toolDelta.Index, out var entry))
                {
                    entry = (null, null, new StringBuilder());
                }

                var id = toolDelta.Id ?? entry.Id;
                var name = toolDelta.Function.Name ?? entry.Name;
                entry.Args.Append(toolDelta.Function.Arguments ?? string.Empty);
                reassembled[toolDelta.Index] = (id, name, entry.Args);
            }
        }

        Assert.Equal(2, reassembled.Count);
        Assert.Equal("toolu_A", reassembled[0].Id);
        Assert.Equal("get_weather", reassembled[0].Name);
        Assert.Equal("{\"city\":\"Paris\"}", reassembled[0].Args.ToString());
        Assert.Equal("toolu_B", reassembled[1].Id);
        Assert.Equal("get_time", reassembled[1].Name);
        Assert.Equal("{}", reassembled[1].Args.ToString());

        var finishChunk = chunks.Single(c =>
            c.Choices is { Count: > 0 } && c.Choices[0].FinishReason is not null);
        Assert.Equal("tool_calls", finishChunk.Choices![0].FinishReason);

        var usageChunk = chunks[^1];
        Assert.Empty(usageChunk.Choices!);
        Assert.Equal(20, usageChunk.Usage!.PromptTokens);
        Assert.Equal(15, usageChunk.Usage.CompletionTokens);
        Assert.Equal(35, usageChunk.Usage.TotalTokens);
        Assert.Equal(5, usageChunk.Usage.PromptTokensDetails?.CachedTokens);
    }

    [Fact]
    public async Task StreamAsync_ErrorEvent_ThrowsBackendException()
    {
        const string sse = """
            event: message_start
            data: {"type":"message_start","message":{"id":"msg_err","type":"message","role":"assistant","model":"claude-sonnet","content":[],"usage":{"input_tokens":1,"output_tokens":0}}}

            event: error
            data: {"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}

            """;
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.SseResponse(sse));
        var backend = CreateBackend(handler);

        var ex = await Assert.ThrowsAsync<BackendException>(async () =>
        {
            await foreach (var _ in backend.StreamAsync(
                StreamRequest(), "claude-sonnet", CancellationToken.None))
            {
            }
        });

        Assert.Equal("cloud-anthropic", ex.BackendName);
        Assert.Contains("Overloaded", ex.BodyPreview);
    }

    [Fact]
    public async Task StreamAsync_NonSuccess_ThrowsBackendExceptionWithStatusAndPreview()
    {
        var handler = new StubHttpMessageHandler(_ =>
            StubHttpMessageHandler.SseResponse("upstream failure", HttpStatusCode.BadGateway));
        var backend = CreateBackend(handler);

        var ex = await Assert.ThrowsAsync<BackendException>(async () =>
        {
            await foreach (var _ in backend.StreamAsync(
                StreamRequest(), "claude-sonnet", CancellationToken.None))
            {
            }
        });

        Assert.Equal("cloud-anthropic", ex.BackendName);
        Assert.Equal(502, ex.StatusCode);
        Assert.Contains("upstream failure", ex.BodyPreview);
    }

    [Fact]
    public async Task StreamAsync_TruncatedWithoutMessageStop_ThrowsBackendException()
    {
        var stopIndex = TextOnlySse.IndexOf("event: message_stop", StringComparison.Ordinal);
        Assert.True(stopIndex > 0);
        var truncated = TextOnlySse[..stopIndex];
        var handler = new StubHttpMessageHandler(_ =>
            StubHttpMessageHandler.SseResponse(truncated));
        var backend = CreateBackend(handler);

        var ex = await Assert.ThrowsAsync<BackendException>(async () =>
        {
            await foreach (var _ in backend.StreamAsync(
                StreamRequest(), "claude-sonnet", CancellationToken.None))
            {
            }
        });

        Assert.Contains("message_stop", ex.Message);
    }

    [Fact]
    public async Task StreamAsync_MidStreamIoDisconnect_ThrowsBackendException()
    {
        var partial = """
            event: message_start
            data: {"type":"message_start","message":{"id":"msg_disconnect","type":"message","role":"assistant","model":"claude-sonnet","content":[],"usage":{"input_tokens":1,"output_tokens":0}}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Hi"}}

            """;
        var handler = new StubHttpMessageHandler(_ =>
        {
            var content = new StreamContent(new FaultingStream(partial + "\n"));
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(
                "text/event-stream");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        var backend = CreateBackend(handler);
        var received = new List<ChatCompletionChunk>();

        var ex = await Assert.ThrowsAsync<BackendException>(async () =>
        {
            await foreach (var chunk in backend.StreamAsync(
                StreamRequest(), "claude-sonnet", CancellationToken.None))
            {
                received.Add(chunk);
            }
        });

        Assert.NotEmpty(received);
        Assert.Contains("disconnected", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StreamAsync_CancellationMidStream_PropagatesCancellation()
    {
        var partial = """
            event: message_start
            data: {"type":"message_start","message":{"id":"msg_cancel","type":"message","role":"assistant","model":"claude-sonnet","content":[],"usage":{"input_tokens":1,"output_tokens":0}}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Hi"}}

            """;
        var handler = new StubHttpMessageHandler(_ =>
        {
            var content = new StreamContent(new BlockingAfterFirstReadStream(partial + "\n"));
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(
                "text/event-stream");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        var backend = CreateBackend(handler);
        using var cts = new CancellationTokenSource();
        var received = new List<ChatCompletionChunk>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var chunk in backend.StreamAsync(
                StreamRequest(), "claude-sonnet", cts.Token))
            {
                received.Add(chunk);
                cts.Cancel();
            }
        });

        Assert.Single(received);
        Assert.Equal("Hi", received[0].Choices![0].Delta.Content?.ExtractText());
    }

    private sealed class FaultingStream : Stream
    {
        private readonly byte[] _first;
        private int _offset;

        public FaultingStream(string first) => _first = Encoding.UTF8.GetBytes(first);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset < _first.Length)
            {
                var count = Math.Min(buffer.Length, _first.Length - _offset);
                _first.AsMemory(_offset, count).CopyTo(buffer);
                _offset += count;
                return new ValueTask<int>(count);
            }

            throw new IOException("connection reset");
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    private sealed class BlockingAfterFirstReadStream : Stream
    {
        private readonly byte[] _first;
        private int _offset;

        public BlockingAfterFirstReadStream(string first) =>
            _first = Encoding.UTF8.GetBytes(first);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset < _first.Length)
            {
                var count = Math.Min(buffer.Length, _first.Length - _offset);
                _first.AsMemory(_offset, count).CopyTo(buffer);
                _offset += count;
                return count;
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }
}
