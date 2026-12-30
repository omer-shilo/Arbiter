using System.Runtime.CompilerServices;
using System.Text.Json;
using Arbiter.Backends;
using Arbiter.Config;
using Arbiter.Protocol;
using Arbiter.Redaction;
using Arbiter.Routing;
using Arbiter.Routing.Compression;
using Arbiter.State;
using Microsoft.Extensions.Logging;

namespace Arbiter.Pipeline.Egress;

/// <summary>
/// The single egress path for every cloud-bound payload (direct cloud routes and escalated
/// local→cloud handoffs): tool-output compression → pre-flight redaction of an egress copy →
/// cloud backend dispatch → response rehydration.
/// </summary>
public sealed class CloudEgressChain : ICloudEgressChain
{
    private readonly GatewayOptions _options;
    private readonly BackendRegistry _backends;
    private readonly SecretScanner _scanner;
    private readonly RedactionScope _redactionScope;
    private readonly ILogger<CloudEgressChain>? _logger;

    public CloudEgressChain(
        GatewayOptions options,
        BackendRegistry backends,
        SecretScanner scanner,
        RedactionScope redactionScope,
        ILogger<CloudEgressChain>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(backends);
        ArgumentNullException.ThrowIfNull(scanner);
        ArgumentNullException.ThrowIfNull(redactionScope);

        _options = options;
        _backends = backends;
        _scanner = scanner;
        _redactionScope = redactionScope;
        _logger = logger;
    }

    public async Task<ChatCompletion> CompleteAsync(
        ChatCompletionRequest request, SessionState state, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(state);

        var egress = await PrepareAsync(request, state, ct);
        var target = BackendResolver.ResolveCloudTarget(_options);
        var backend = _backends.Get(target.BackendName);
        var completion = await backend.CompleteAsync(egress, target.Model, ct);
        return RehydrateCompletion(completion, state.SessionId);
    }

    public IAsyncEnumerable<ChatCompletionChunk> StreamAsync(
        ChatCompletionRequest request, SessionState state, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(state);
        return StreamCoreAsync(request, state, ct);
    }

    private async Task<ChatCompletionRequest> PrepareAsync(
        ChatCompletionRequest request, SessionState state, CancellationToken ct)
    {
        var messages = request.Messages ?? new List<ChatMessage>();

        // Compression only applies to cloud-active phases (T19 gates internally), and is
        // best-effort. A missing local fast backend simply skips compression.
        if (_backends.TryGet("ollama", out var fastBackend) && fastBackend is not null)
        {
            messages = await ToolOutputCompressor.CompressIfNeededAsync(
                messages,
                state,
                fastBackend,
                _options.Ollama.FastModel,
                ct,
                _logger,
                _options.Limits.CompressionThresholdTokens);
        }

        var existing = _redactionScope.GetPlaceholders(state.SessionId);
        var (redactedMessages, result) = _scanner.RedactMessages(messages, existing);
        _redactionScope.Add(state.SessionId, result);

        return ChatCompletionRequestCopier.CopyWithMessages(request, redactedMessages);
    }

    private async IAsyncEnumerable<ChatCompletionChunk> StreamCoreAsync(
        ChatCompletionRequest request,
        SessionState state,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var egress = await PrepareAsync(request, state, ct);
        var target = BackendResolver.ResolveCloudTarget(_options);
        var backend = _backends.Get(target.BackendName);
        var placeholders = _redactionScope.GetPlaceholders(state.SessionId);

        if (placeholders.Count == 0)
        {
            await foreach (var chunk in backend.StreamAsync(egress, target.Model, ct)
                               .WithCancellation(ct))
            {
                yield return chunk;
            }

            yield break;
        }

        var rehydrator = new StreamRehydrator(placeholders);
        var pendingTail = new List<ChatCompletionChunk>();
        ChatCompletionChunk? lastMetadata = null;

        await foreach (var chunk in backend.StreamAsync(egress, target.Model, ct).WithCancellation(ct))
        {
            lastMetadata = chunk;
            var rawText = ExtractChunkText(chunk);

            if (rawText.Length > 0)
            {
                var safeText = rehydrator.Append(rawText);
                var terminal = IsTerminal(chunk);
                var hasNonContent = HasNonContentPayload(chunk);

                if (safeText.Length > 0 || hasNonContent)
                {
                    yield return BuildContentChunk(chunk, safeText);
                }

                if (terminal)
                {
                    pendingTail.Add(BuildTerminalChunk(chunk));
                }
            }
            else if (IsTerminal(chunk))
            {
                pendingTail.Add(chunk);
            }
            else
            {
                yield return chunk;
            }
        }

        var flushed = rehydrator.Flush();
        if (flushed.Length > 0 && lastMetadata is not null)
        {
            yield return CreateTextChunk(lastMetadata, flushed);
        }

        foreach (var tail in pendingTail)
        {
            yield return tail;
        }
    }

    private ChatCompletion RehydrateCompletion(ChatCompletion completion, string sessionId)
    {
        if (completion.Choices is null || completion.Choices.Count == 0)
        {
            return completion;
        }

        var choices = new List<ChatChoice>(completion.Choices.Count);
        foreach (var choice in completion.Choices)
        {
            var message = choice.Message;
            if (message is null)
            {
                choices.Add(choice);
                continue;
            }

            var rehydratedMessage = message.Clone(
                content: RehydrateContent(message.Content, sessionId),
                toolCalls: RehydrateToolCalls(message.ToolCalls, sessionId));

            choices.Add(new ChatChoice
            {
                Index = choice.Index,
                FinishReason = choice.FinishReason,
                Message = rehydratedMessage
            });
        }

        return new ChatCompletion
        {
            Id = completion.Id,
            Object = completion.Object,
            Created = completion.Created,
            Model = completion.Model,
            Choices = choices,
            Usage = completion.Usage,
            Extra = new Dictionary<string, JsonElement>(completion.Extra)
        };
    }

    private MessageContent? RehydrateContent(MessageContent? content, string sessionId)
    {
        if (content is not { IsNull: false } value)
        {
            return content;
        }

        var text = value.ExtractText();
        return text.Length == 0
            ? content
            : MessageContent.FromText(_redactionScope.Rehydrate(sessionId, text));
    }

    private List<ChatToolCall>? RehydrateToolCalls(
        List<ChatToolCall>? toolCalls, string sessionId)
    {
        if (toolCalls is null)
        {
            return null;
        }

        var result = new List<ChatToolCall>(toolCalls.Count);
        foreach (var call in toolCalls)
        {
            var function = call.Function ?? new ChatToolCallFunction();
            result.Add(new ChatToolCall
            {
                Id = call.Id,
                Type = call.Type,
                Function = new ChatToolCallFunction
                {
                    Name = function.Name,
                    Arguments = _redactionScope.Rehydrate(
                        sessionId, function.Arguments ?? string.Empty),
                    Extra = new Dictionary<string, JsonElement>(function.Extra)
                },
                Extra = new Dictionary<string, JsonElement>(call.Extra)
            });
        }

        return result;
    }

    private static string ExtractChunkText(ChatCompletionChunk chunk)
    {
        if (chunk.Choices is null || chunk.Choices.Count == 0)
        {
            return string.Empty;
        }

        var text = new System.Text.StringBuilder();
        foreach (var choice in chunk.Choices)
        {
            if (choice.Delta?.Content is { } content)
            {
                text.Append(content.ExtractText());
            }
        }

        return text.ToString();
    }

    private static bool IsTerminal(ChatCompletionChunk chunk) =>
        chunk.Usage is not null ||
        (chunk.Choices?.Any(choice => choice.FinishReason is not null) ?? false);

    private static bool HasNonContentPayload(ChatCompletionChunk chunk) =>
        chunk.Choices?.Any(choice =>
            !string.IsNullOrEmpty(choice.Delta?.Role) ||
            choice.Delta?.ToolCalls is { Count: > 0 }) ?? false;

    private static ChatCompletionChunk BuildContentChunk(
        ChatCompletionChunk source, string rehydratedText)
    {
        var choices = new List<ChatChoiceDelta>();
        var textAssigned = false;
        if (source.Choices is not null)
        {
            foreach (var choice in source.Choices)
            {
                var originalHadText = !string.IsNullOrEmpty(choice.Delta?.Content?.ExtractText());
                MessageContent? content = null;
                if (rehydratedText.Length > 0 && originalHadText && !textAssigned)
                {
                    content = MessageContent.FromText(rehydratedText);
                    textAssigned = true;
                }

                choices.Add(new ChatChoiceDelta
                {
                    Delta = new ChatDelta
                    {
                        Role = choice.Delta?.Role,
                        Content = content,
                        ToolCalls = choice.Delta?.ToolCalls
                    }
                });
            }

            if (rehydratedText.Length > 0 && !textAssigned && choices.Count > 0)
            {
                choices[0].Delta.Content = MessageContent.FromText(rehydratedText);
            }
        }

        return new ChatCompletionChunk
        {
            Id = source.Id,
            Object = source.Object,
            Created = source.Created,
            Model = source.Model,
            Choices = choices,
            Extra = new Dictionary<string, JsonElement>(source.Extra)
        };
    }

    private static ChatCompletionChunk BuildTerminalChunk(ChatCompletionChunk source)
    {
        List<ChatChoiceDelta>? choices = null;
        if (source.Choices is not null)
        {
            choices = new List<ChatChoiceDelta>(source.Choices.Count);
            foreach (var choice in source.Choices)
            {
                choices.Add(new ChatChoiceDelta
                {
                    FinishReason = choice.FinishReason,
                    Delta = new ChatDelta()
                });
            }
        }

        return new ChatCompletionChunk
        {
            Id = source.Id,
            Object = source.Object,
            Created = source.Created,
            Model = source.Model,
            Choices = choices,
            Usage = source.Usage,
            Extra = new Dictionary<string, JsonElement>(source.Extra)
        };
    }

    private static ChatCompletionChunk CreateTextChunk(
        ChatCompletionChunk metadata, string text) => new()
        {
            Id = metadata.Id,
            Object = metadata.Object,
            Created = metadata.Created,
            Model = metadata.Model,
            Choices =
            [
                new ChatChoiceDelta
                {
                    Delta = new ChatDelta { Content = MessageContent.FromText(text) }
                }
            ]
        };
}
