using System.Text;
using Arbiter.FinOps;
using Arbiter.Protocol;

namespace Arbiter.Streaming;

/// <summary>
/// Accumulates response text, the final usage chunk, and any mid-stream failure while a
/// completion is being pumped to the client.
/// </summary>
public sealed class StreamedCompletionCapture
{
    public StringBuilder Text { get; } = new();

    public Usage? Usage { get; private set; }

    public Exception? Failure { get; set; }

    public void Observe(ChatCompletionChunk chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);

        if (UsageAccounting.HasUsage(chunk.Usage))
        {
            Usage = chunk.Usage;
        }

        if (chunk.Choices is null)
        {
            return;
        }

        foreach (var choice in chunk.Choices)
        {
            if (choice.Delta.Content is { } content)
            {
                Text.Append(content.ExtractText());
            }
        }
    }
}
