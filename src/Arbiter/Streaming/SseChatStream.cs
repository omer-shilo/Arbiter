using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Arbiter.Backends;
using Arbiter.Protocol;
using Microsoft.AspNetCore.Http;

namespace Arbiter.Streaming;

/// <summary>Writes chat-completion chunks as OpenAI-compatible SSE events.</summary>
public static class SseChatStream
{
    public static void Start(HttpResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);

        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";
        response.Headers["X-Accel-Buffering"] = "no";
    }

    public static async IAsyncEnumerable<SseItem<string>> BuildEventsAsync(
        ChatCompletionChunk? first,
        IAsyncEnumerator<ChatCompletionChunk> stream,
        StreamedCompletionCapture capture,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(capture);

        if (first is null)
        {
            yield return new SseItem<string>("[DONE]");
            yield break;
        }

        capture.Observe(first);
        yield return new SseItem<string>(JsonSerializer.Serialize(first, ProtocolJson.Options));

        while (true)
        {
            bool hasNext = false;
            Exception? streamFailure = null;
            try
            {
                hasNext = await stream.MoveNextAsync();
            }
            catch (Exception ex) when (ex is BackendNotConfiguredException or BackendException)
            {
                streamFailure = ex;
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                streamFailure = ex;
            }

            if (streamFailure is not null)
            {
                // Headers are already committed; terminate the stream cleanly for the client
                // and record the failure instead of treating the partial response as success.
                capture.Failure = streamFailure;
                yield return new SseItem<string>("[DONE]");
                yield break;
            }

            if (!hasNext)
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var chunk = stream.Current;
            capture.Observe(chunk);
            yield return new SseItem<string>(JsonSerializer.Serialize(chunk, ProtocolJson.Options));
        }

        cancellationToken.ThrowIfCancellationRequested();
        yield return new SseItem<string>("[DONE]");
    }
}
