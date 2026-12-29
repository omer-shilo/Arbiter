using System.Text.Json;
using Arbiter.Backends;
using Arbiter.Protocol;
using Arbiter.State;
using Microsoft.Extensions.Logging;

namespace Arbiter.Routing.Compression;

/// <summary>
/// Compresses newly appended, oversized tool output via the local fast model before it reaches
/// the cloud. Never mutates messages the cloud has already seen (prompt-cache preservation).
/// Best-effort: any backend failure passes the original message through uncompressed.
/// </summary>
public static class ToolOutputCompressor
{
    public const int CompressionThresholdTokens = 4000;
    public const int MaxInputChars = 16000;
    public const string CompressedPrefix = "[compressed by arbiter]\n";

    public const string SummarizationPrompt =
        "Summarize this tool output. Preserve: error messages verbatim, file paths, exit codes, " +
        "and key values. Drop: progress noise, repeated output, ANSI codes.";

    public static async Task<List<ChatMessage>> CompressIfNeededAsync(
        List<ChatMessage> messages,
        SessionState state,
        IChatBackend fastBackend,
        string fastModel,
        CancellationToken ct,
        ILogger? logger = null,
        int compressionThresholdTokens = CompressionThresholdTokens)
    {
        if (state.Phase is not (SessionPhase.CloudLedActive or SessionPhase.CloudEscalated))
        {
            return messages;
        }

        var threshold = Math.Max(1, compressionThresholdTokens);
        var result = new List<ChatMessage>(messages.Count);
        var highestCompressedIndex = state.CompressedThroughIndex;

        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            if (!string.Equals(message.Role, "tool", StringComparison.OrdinalIgnoreCase) ||
                i <= state.CompressedThroughIndex)
            {
                result.Add(message);
                continue;
            }

            var text = message.Content?.ExtractText() ?? string.Empty;
            if (TokenEstimator.Estimate(text) <= threshold)
            {
                result.Add(message);
                continue;
            }

            var summary = await TrySummarizeAsync(text, fastBackend, fastModel, ct, logger);
            if (summary is null)
            {
                result.Add(message);
                continue;
            }

            result.Add(CloneWithContent(message, CompressedPrefix + summary));
            highestCompressedIndex = i;
        }

        state.CompressedThroughIndex = highestCompressedIndex;
        return result;
    }

    private static async Task<string?> TrySummarizeAsync(
        string text,
        IChatBackend fastBackend,
        string fastModel,
        CancellationToken ct,
        ILogger? logger)
    {
        var truncated = text.Length > MaxInputChars ? text[..MaxInputChars] : text;
        var request = new ChatCompletionRequest
        {
            Model = fastModel,
            Stream = false,
            Messages =
            [
                new ChatMessage
                {
                    Role = "user",
                    Content = MessageContent.FromJson(
                        JsonSerializer.SerializeToElement(SummarizationPrompt + "\n\n" + truncated))
                }
            ]
        };

        try
        {
            var completion = await fastBackend.CompleteAsync(request, fastModel, ct);
            var summary = completion.Choices?.FirstOrDefault()?.Message?.Content?.ExtractText();
            if (string.IsNullOrWhiteSpace(summary))
            {
                logger?.LogWarning(
                    "Tool-output compression returned an empty summary; passing message through.");
                return null;
            }

            return summary;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(
                ex, "Tool-output compression failed; passing message through uncompressed.");
            return null;
        }
    }

    private static ChatMessage CloneWithContent(ChatMessage message, string content)
    {
        return new ChatMessage
        {
            Role = message.Role,
            Content = MessageContent.FromJson(JsonSerializer.SerializeToElement(content)),
            ToolCalls = message.ToolCalls,
            ToolCallId = message.ToolCallId,
            Name = message.Name,
            Extra = new Dictionary<string, JsonElement>(message.Extra)
        };
    }
}
