namespace Arbiter.Pipeline;

/// <summary>A single control-plane step in the gateway pipeline.</summary>
public interface IGatewayMiddleware
{
    Task RunAsync(
        GatewayContext ctx,
        Func<GatewayContext, Task> next,
        CancellationToken ct);
}

/// <summary>Endpoint-owned response writing callbacks (JSON, SSE, error/halt mapping).</summary>
public interface IGatewayResponseWriter
{
    Task WriteCompletionAsync(
        GatewayContext ctx, Arbiter.Protocol.ChatCompletion completion, CancellationToken ct);

    Task WriteChunkAsync(
        GatewayContext ctx, Arbiter.Protocol.ChatCompletionChunk chunk, CancellationToken ct);

    Task WriteCommentAsync(GatewayContext ctx, string comment, CancellationToken ct);

    Task EndStreamAsync(GatewayContext ctx, CancellationToken ct);

    Task WriteHaltAsync(GatewayContext ctx, string reason, CancellationToken ct);
}
