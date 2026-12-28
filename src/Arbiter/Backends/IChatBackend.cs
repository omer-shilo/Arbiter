using Arbiter.Protocol;

namespace Arbiter.Backends;

public interface IChatBackend
{
    string Name { get; }

    Task<ChatCompletion> CompleteAsync(
        ChatCompletionRequest request, string model, CancellationToken ct);

    IAsyncEnumerable<ChatCompletionChunk> StreamAsync(
        ChatCompletionRequest request, string model, CancellationToken ct);
}
