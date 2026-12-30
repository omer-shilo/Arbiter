using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Arbiter.Backends;
using Arbiter.Protocol;

namespace Arbiter.Tests.Api;

/// <summary>
/// In-memory stand-in for a real provider backend. Echoes the last user message like the T05/T06
/// stub so higher-level API tests stay deterministic with no network access.
/// </summary>
public sealed class FakeChatBackend : IChatBackend
{
    public const string NoUserMessageText = "<no user message>";

    private static readonly Regex WordPieceRegex = new(@"\S+\s*", RegexOptions.Compiled);

    private readonly object _requestsGate = new();
    private readonly List<ChatCompletionRequest> _requests = new();
    private int _completeCalls;
    private int _streamCalls;

    public FakeChatBackend(string name = "ollama", Func<Exception>? failure = null)
    {
        Name = name;
        Failure = failure;
    }

    public string Name { get; }

    public Func<Exception>? Failure { get; }

    public int CompleteCalls => Volatile.Read(ref _completeCalls);
    public int StreamCalls => Volatile.Read(ref _streamCalls);

    public IReadOnlyList<ChatCompletionRequest> Requests
    {
        get
        {
            lock (_requestsGate)
            {
                return _requests.ToList();
            }
        }
    }
    public Usage? CompleteUsage { get; set; }
    public Usage? StreamUsage { get; set; }
    public Func<Exception>? StreamMidFailure { get; init; }
    public int StreamMidFailureAfterChunks { get; init; } = 1;
    public string? LastModel { get; private set; }
    public ChatCompletionRequest? LastRequest { get; private set; }

    public Task<ChatCompletion> CompleteAsync(
        ChatCompletionRequest request, string model, CancellationToken ct)
    {
        Interlocked.Increment(ref _completeCalls);
        LastModel = model;
        LastRequest = request;
        Record(request);

        if (Failure is not null)
        {
            throw Failure();
        }

        var content = BuildEchoText(request);
        return Task.FromResult(new ChatCompletion
        {
            Id = NewCompletionId(),
            Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Model = request.Model,
            Choices =
            [
                new ChatChoice
                {
                    Index = 0,
                    FinishReason = "stop",
                    Message = new ChatMessage
                    {
                        Role = "assistant",
                        Content = MessageContent.FromJson(JsonSerializer.SerializeToElement(content))
                    }
                }
            ],
            Usage = CompleteUsage ?? new Usage()
        });
    }

    public async IAsyncEnumerable<ChatCompletionChunk> StreamAsync(
        ChatCompletionRequest request, string model,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        Interlocked.Increment(ref _streamCalls);
        LastModel = model;
        LastRequest = request;
        Record(request);

        await Task.Yield();

        if (Failure is not null)
        {
            throw Failure();
        }

        var id = NewCompletionId();
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var pieces = SplitIntoWordPieces(BuildEchoText(request));

        for (var i = 0; i < pieces.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Yield();

            yield return new ChatCompletionChunk
            {
                Id = id,
                Created = created,
                Model = request.Model,
                Choices =
                [
                    new ChatChoiceDelta
                    {
                        Delta = new ChatDelta
                        {
                            Role = i == 0 ? "assistant" : null,
                            Content = MessageContent.FromJson(JsonSerializer.SerializeToElement(pieces[i]))
                        },
                        FinishReason = i == pieces.Count - 1 ? "stop" : null
                    }
                ]
            };

            if (StreamMidFailure is not null && i + 1 >= StreamMidFailureAfterChunks)
            {
                throw StreamMidFailure();
            }
        }

        if (StreamUsage is not null)
        {
            yield return new ChatCompletionChunk
            {
                Id = id,
                Created = created,
                Model = request.Model,
                Choices = [],
                Usage = StreamUsage
            };
        }
    }

    private void Record(ChatCompletionRequest request)
    {
        lock (_requestsGate)
        {
            _requests.Add(request);
        }
    }

    public static string NewCompletionId() =>
        "chatcmpl-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();

    public static string BuildEchoText(ChatCompletionRequest request)
    {
        var text = FindLastUserMessageText(request);
        return $"stub: {text ?? NoUserMessageText}";
    }

    private static List<string> SplitIntoWordPieces(string text)
    {
        var pieces = WordPieceRegex.Matches(text)
            .Select(match => match.Value)
            .ToList();
        if (pieces.Count == 0)
        {
            pieces.Add(text);
        }

        return pieces;
    }

    private static string? FindLastUserMessageText(ChatCompletionRequest request)
    {
        if (request.Messages is null)
        {
            return null;
        }

        for (var i = request.Messages.Count - 1; i >= 0; i--)
        {
            var message = request.Messages[i];
            if (message.Role != "user")
            {
                continue;
            }

            return message.Content is null ? null : message.Content.Value.ExtractText();
        }

        return null;
    }
}
