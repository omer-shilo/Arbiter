using System.Text.Json;
using Arbiter.Backends;
using Arbiter.Pipeline;
using Arbiter.Protocol;
using Arbiter.Redaction;
using Arbiter.Routing;
using Microsoft.Extensions.Logging;

namespace Arbiter.Api;

public static partial class OpenAiEndpoints
{
    public const string SessionHeader = "X-GW-Session";
    public const string InvalidRequestErrorType = "invalid_request_error";
    public const string BackendErrorType = "backend_error";

    private static readonly string[] VirtualModelIds =
    [
        BackendResolver.AutoModel,
        BackendResolver.PlanModel,
        BackendResolver.ExecModel,
        BackendResolver.CloudModel,
        BackendResolver.OllamaFastModel
    ];

    public static void MapOpenAiEndpoints(this WebApplication app)
    {
        app.MapGet("/healthz", () => Results.Text("ok"));
        app.MapGet("/v1/models", ListModels);
        app.MapPost("/v1/chat/completions", ChatCompletions);
    }

    public static IResult ListModels()
    {
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var data = VirtualModelIds
            .Select(id => new ModelCard { Id = id, Created = created })
            .ToList();
        return Results.Json(new ModelListResponse { Data = data }, ProtocolJson.Options);
    }

    public static async Task<IResult> ChatCompletions(
        HttpContext httpContext,
        GatewayPipeline pipeline,
        RedactionScope redactionScope,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var (request, parseError) = await ReadCompletionRequestAsync(httpContext, cancellationToken);
        if (parseError is not null)
        {
            return parseError;
        }

        var sessionId = SessionKeyDeriver.DetermineSessionId(
            httpContext.Request.Headers["X-Session-Id"].FirstOrDefault(),
            httpContext.Request.Headers["X-Workspace-Id"].FirstOrDefault(),
            request!);
        httpContext.Response.Headers[SessionHeader] = sessionId;

        var writer = new HttpGatewayResponseWriter(httpContext);
        var ctx = new GatewayContext
        {
            Request = request!,
            SessionId = sessionId,
            RedactionScope = redactionScope,
            ResponseWriter = writer,
            CancellationToken = cancellationToken
        };
        var logger = loggerFactory.CreateLogger("Arbiter.Api.OpenAiEndpoints");

        try
        {
            await pipeline.InvokeAsync(ctx, cancellationToken);
            return Results.Empty;
        }
        catch (OperationCanceledException)
        {
            // Client abort or cancellation: stop quietly without surfacing an unhandled error.
            return Results.Empty;
        }
        catch (IOException) when (httpContext.RequestAborted.IsCancellationRequested)
        {
            return Results.Empty;
        }
        catch (Exception ex) when (ex is BackendNotConfiguredException or BackendException)
        {
            writer.ApplyPendingHeaders(ctx);
            return BackendError(ex, logger, sessionId);
        }
    }

    private static async Task<(ChatCompletionRequest? Request, IResult? Error)> ReadCompletionRequestAsync(
        HttpContext httpContext, CancellationToken cancellationToken)
    {
        ChatCompletionRequest? request;
        try
        {
            request = await JsonSerializer.DeserializeAsync<ChatCompletionRequest>(
                httpContext.Request.Body,
                ProtocolJson.Options,
                cancellationToken);
        }
        catch (JsonException)
        {
            return (null, InvalidRequest("Invalid JSON in request body."));
        }

        if (request is null)
        {
            return (null, InvalidRequest("Request body must be a JSON object."));
        }

        if (string.IsNullOrWhiteSpace(request.Model))
        {
            return (null, InvalidRequest("The 'model' field is required."));
        }

        return (request, null);
    }

    private static IResult InvalidRequest(string message) =>
        Results.Json(
            new ErrorResponse
            {
                Error = new ErrorBody { Message = message, Type = InvalidRequestErrorType }
            },
            ProtocolJson.Options,
            statusCode: StatusCodes.Status400BadRequest);

    private static IResult BackendError(Exception exception, ILogger logger, string sessionId)
    {
        LogBackendFailure(logger, exception, sessionId);
        var message = exception switch
        {
            BackendNotConfiguredException => exception.Message,
            BackendException backendException =>
                $"Backend '{backendException.BackendName}' failed with HTTP {backendException.StatusCode}.",
            _ => "Upstream backend request failed."
        };

        return Results.Json(
            new ErrorResponse
            {
                Error = new ErrorBody { Message = message, Type = BackendErrorType }
            },
            ProtocolJson.Options,
            statusCode: StatusCodes.Status502BadGateway);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Backend request failed for session {SessionId}.")]
    private static partial void LogBackendFailure(ILogger logger, Exception exception, string sessionId);
}
