using Arbiter.Backends;
using Arbiter.Protocol;
using Arbiter.State;

namespace Arbiter.Routing;

/// <summary>
/// Every cloud-bound payload — direct cloud routes AND escalated local→cloud handoffs — must pass
/// through this chain unconditionally. T22 registers the real implementation (tool-output
/// compression → pre-flight redaction → cloud backend); until then a pass-through default is used.
/// </summary>
public interface ICloudEgressChain
{
    Task<ChatCompletion> CompleteAsync(
        ChatCompletionRequest request, SessionState state, CancellationToken ct);

    IAsyncEnumerable<ChatCompletionChunk> StreamAsync(
        ChatCompletionRequest request, SessionState state, CancellationToken ct);
}

/// <summary>
/// Default egress chain: dispatches straight to the configured cloud backend with no transformation
/// steps. Replaced by T22's real compression + redaction chain.
/// </summary>
public sealed class PassThroughCloudEgressChain : ICloudEgressChain
{
    private readonly BackendResolver _resolver;
    private readonly BackendRegistry _backends;

    public PassThroughCloudEgressChain(BackendResolver resolver, BackendRegistry backends)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(backends);

        _resolver = resolver;
        _backends = backends;
    }

    public Task<ChatCompletion> CompleteAsync(
        ChatCompletionRequest request, SessionState state, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var target = _resolver.Resolve(BackendResolver.CloudModel);
        var backend = _backends.Get(target.BackendName);
        return backend.CompleteAsync(request, target.Model, ct);
    }

    public IAsyncEnumerable<ChatCompletionChunk> StreamAsync(
        ChatCompletionRequest request, SessionState state, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var target = _resolver.Resolve(BackendResolver.CloudModel);
        var backend = _backends.Get(target.BackendName);
        return backend.StreamAsync(request, target.Model, ct);
    }
}
