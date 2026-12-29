using System.Text;
using Arbiter.Config;
using Arbiter.Protocol;
using Arbiter.Routing.Escalation;
using Arbiter.State;

namespace Arbiter.Streaming;

public sealed record InFlightBufferOutcome
{
    public EscalationSignal? EscalationSignal { get; init; }

    public bool Escalated => EscalationSignal is not null;

    public static InFlightBufferOutcome Completed { get; } = new();

    public static InFlightBufferOutcome Escalate(EscalationSignal signal) =>
        new() { EscalationSignal = signal };
}

/// <summary>
/// Buffers streaming tool-call deltas from a local backend until the tool-call sequence is
/// complete, validates them with the T13 detectors, then either flushes the original chunks in
/// order or silently discards the buffer and surfaces an <see cref="EscalationSignal"/>.
/// Plain text chunks pass through immediately.
/// </summary>
/// <remarks>
/// <c>gateway:limits:InFlightBufferMs</c> (default 400 ms) is a v1 heuristic bound on how long an
/// incomplete tool-call sequence may hold back the stream. It is tunable: slower local models or
/// very large tool-call argument payloads may need a larger value to avoid false-positive
/// truncation escalations.
/// </remarks>
public sealed class InFlightToolBuffer
{
    private readonly MalformedToolCallDetector _malformed;
    private readonly ToolLoopDetector _loop;
    private readonly int _inFlightBufferMs;

    public InFlightToolBuffer(GatewayOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _malformed = new MalformedToolCallDetector();
        _loop = new ToolLoopDetector();
        _inFlightBufferMs = Math.Max(1, options.Limits.InFlightBufferMs);
    }

    public InFlightToolBuffer(
        MalformedToolCallDetector malformed,
        ToolLoopDetector loop,
        int inFlightBufferMs)
    {
        ArgumentNullException.ThrowIfNull(malformed);
        ArgumentNullException.ThrowIfNull(loop);

        _malformed = malformed;
        _loop = loop;
        _inFlightBufferMs = Math.Max(1, inFlightBufferMs);
    }

    public async Task<InFlightBufferOutcome> ProcessAsync(
        ChatCompletionRequest request,
        IAsyncEnumerable<ChatCompletionChunk> source,
        SessionState state,
        Func<ChatCompletionChunk, ValueTask> emit,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(emit);

        var buffer = new List<ChatCompletionChunk>();
        var calls = new SortedDictionary<int, ToolCallAccumulator>();
        DateTime? deadline = null;

        var enumerator = source.GetAsyncEnumerator(ct);
        try
        {
            while (true)
            {
                bool hasNext;
                if (deadline is not null)
                {
                    var remaining = deadline.Value - DateTime.UtcNow;
                    if (remaining <= TimeSpan.Zero)
                    {
                        return InFlightBufferOutcome.Escalate(Truncated());
                    }

                    try
                    {
                        hasNext = await enumerator.MoveNextAsync()
                            .AsTask()
                            .WaitAsync(remaining, ct);
                    }
                    catch (TimeoutException)
                    {
                        return InFlightBufferOutcome.Escalate(Truncated());
                    }
                }
                else
                {
                    hasNext = await enumerator.MoveNextAsync();
                }

                if (!hasNext)
                {
                    if (buffer.Count > 0)
                    {
                        return InFlightBufferOutcome.Escalate(Truncated());
                    }

                    return InFlightBufferOutcome.Completed;
                }

                ct.ThrowIfCancellationRequested();
                var chunk = enumerator.Current;
                var hasToolCalls = HasToolCalls(chunk);
                var hasFinishReason = HasFinishReason(chunk);

                if (hasToolCalls || (buffer.Count > 0 && hasFinishReason))
                {
                    deadline ??= DateTime.UtcNow.AddMilliseconds(_inFlightBufferMs);
                    buffer.Add(chunk);
                    Accumulate(chunk, calls);

                    if (hasFinishReason)
                    {
                        var outcome = await ValidateAndFlush(
                            request, state, buffer, calls, emit, ct);
                        if (outcome is not null)
                        {
                            return outcome;
                        }

                        buffer.Clear();
                        calls.Clear();
                        deadline = null;
                    }
                }
                else
                {
                    await emit(chunk);
                }
            }
        }
        finally
        {
            await enumerator.DisposeAsync();
        }
    }

    private async Task<InFlightBufferOutcome?> ValidateAndFlush(
        ChatCompletionRequest request,
        SessionState state,
        List<ChatCompletionChunk> buffer,
        SortedDictionary<int, ToolCallAccumulator> calls,
        Func<ChatCompletionChunk, ValueTask> emit,
        CancellationToken ct)
    {
        var toolCalls = calls.Values.Select(call => call.Build()).ToList();
        var signal = toolCalls.Count == 0
            ? null
            : _malformed.Detect(toolCalls, request.Tools);
        signal ??= toolCalls.Count == 0
            ? null
            : _loop.Observe(toolCalls, state);

        if (signal is not null)
        {
            return InFlightBufferOutcome.Escalate(signal);
        }

        foreach (var chunk in buffer)
        {
            ct.ThrowIfCancellationRequested();
            await emit(chunk);
        }

        return null;
    }

    private EscalationSignal Truncated() => new()
    {
        Kind = EscalationSignalKind.MalformedToolCall,
        Detail = $"tool call incomplete after {_inFlightBufferMs}ms (truncated)",
        Timing = EscalationSignalTiming.InFlight
    };

    private static bool HasToolCalls(ChatCompletionChunk chunk)
    {
        if (chunk.Choices is null)
        {
            return false;
        }

        foreach (var choice in chunk.Choices)
        {
            if (choice.Delta?.ToolCalls is { Count: > 0 })
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasFinishReason(ChatCompletionChunk chunk)
    {
        if (chunk.Choices is null)
        {
            return false;
        }

        foreach (var choice in chunk.Choices)
        {
            if (choice.FinishReason is not null)
            {
                return true;
            }
        }

        return false;
    }

    private static void Accumulate(
        ChatCompletionChunk chunk, SortedDictionary<int, ToolCallAccumulator> calls)
    {
        if (chunk.Choices is null)
        {
            return;
        }

        foreach (var choice in chunk.Choices)
        {
            if (choice.Delta?.ToolCalls is null)
            {
                continue;
            }

            foreach (var delta in choice.Delta.ToolCalls)
            {
                if (!calls.TryGetValue(delta.Index, out var accumulator))
                {
                    accumulator = new ToolCallAccumulator();
                    calls[delta.Index] = accumulator;
                }

                accumulator.Apply(delta);
            }
        }
    }

    private sealed class ToolCallAccumulator
    {
        private string? _id;
        private string? _type;
        private string? _name;
        private readonly StringBuilder _arguments = new();

        public void Apply(ChatToolCallDelta delta)
        {
            if (!string.IsNullOrEmpty(delta.Id))
            {
                _id ??= delta.Id;
            }

            if (!string.IsNullOrEmpty(delta.Type))
            {
                _type ??= delta.Type;
            }

            var function = delta.Function;
            if (function is null)
            {
                return;
            }

            if (!string.IsNullOrEmpty(function.Name))
            {
                _name ??= function.Name;
            }

            if (function.Arguments is not null)
            {
                _arguments.Append(function.Arguments);
            }
        }

        public ChatToolCall Build() => new()
        {
            Id = _id,
            Type = _type,
            Function = new ChatToolCallFunction
            {
                Name = _name,
                Arguments = _arguments.ToString()
            }
        };
    }
}
