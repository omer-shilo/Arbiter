using System.Text;
using System.Text.Json;
using Arbiter.Pipeline;
using Arbiter.Protocol;
using Arbiter.Streaming;
using Microsoft.AspNetCore.Http;

namespace Arbiter.Api;

/// <summary>
/// Endpoint-owned response sink. Applies the pending <c>X-GW-*</c> headers exactly once,
/// before the first response byte, and writes either JSON or OpenAI-compatible SSE.
/// </summary>
internal sealed class HttpGatewayResponseWriter : IGatewayResponseWriter
{
    private readonly HttpContext _http;
    private bool _streamStarted;
    private bool _headersApplied;

    public HttpGatewayResponseWriter(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        _http = http;
    }

    /// <summary>Copies pending gateway headers onto the HTTP response before any body write.</summary>
    public void ApplyPendingHeaders(GatewayContext ctx)
    {
        if (_headersApplied)
        {
            return;
        }

        foreach (var (name, value) in ctx.ResponseHeaders)
        {
            _http.Response.Headers[name] = value;
        }

        _headersApplied = true;
    }

    public async Task WriteCompletionAsync(
        GatewayContext ctx, ChatCompletion completion, CancellationToken ct)
    {
        _http.Response.StatusCode = StatusCodes.Status200OK;
        _http.Response.ContentType = "application/json; charset=utf-8";
        ApplyPendingHeaders(ctx);
        ctx.HeadersFlushed = true;

        var json = JsonSerializer.Serialize(completion, ProtocolJson.Options);
        var bytes = Encoding.UTF8.GetBytes(json);
        await _http.Response.Body.WriteAsync(bytes, ct).ConfigureAwait(false);
        await _http.Response.Body.FlushAsync(ct).ConfigureAwait(false);
    }

    public async Task WriteChunkAsync(
        GatewayContext ctx, ChatCompletionChunk chunk, CancellationToken ct)
    {
        EnsureStreamStarted(ctx);
        var json = JsonSerializer.Serialize(chunk, ProtocolJson.Options);
        await WriteRawAsync($"data: {json}\n\n", ct).ConfigureAwait(false);
    }

    public async Task WriteCommentAsync(GatewayContext ctx, string comment, CancellationToken ct)
    {
        EnsureStreamStarted(ctx);
        await WriteRawAsync($": {comment}\n\n", ct).ConfigureAwait(false);
    }

    public async Task EndStreamAsync(GatewayContext ctx, CancellationToken ct)
    {
        EnsureStreamStarted(ctx);
        await WriteRawAsync("data: [DONE]\n\n", ct).ConfigureAwait(false);
    }

    public async Task WriteHaltAsync(GatewayContext ctx, string reason, CancellationToken ct)
    {
        _http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        _http.Response.ContentType = "application/json; charset=utf-8";
        ApplyPendingHeaders(ctx);
        ctx.HeadersFlushed = true;

        var body = new ErrorResponse
        {
            Error = new ErrorBody
            {
                Message = string.IsNullOrWhiteSpace(reason) ? "Budget exceeded." : reason,
                Type = "budget_exceeded"
            }
        };
        var json = JsonSerializer.Serialize(body, ProtocolJson.Options);
        var bytes = Encoding.UTF8.GetBytes(json);
        await _http.Response.Body.WriteAsync(bytes, ct).ConfigureAwait(false);
        await _http.Response.Body.FlushAsync(ct).ConfigureAwait(false);
    }

    private void EnsureStreamStarted(GatewayContext ctx)
    {
        if (_streamStarted)
        {
            return;
        }

        SseChatStream.Start(_http.Response);
        ApplyPendingHeaders(ctx);
        _streamStarted = true;
        ctx.HeadersFlushed = true;
    }

    private async Task WriteRawAsync(string text, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        await _http.Response.Body.WriteAsync(bytes, ct).ConfigureAwait(false);
        await _http.Response.Body.FlushAsync(ct).ConfigureAwait(false);
    }
}
