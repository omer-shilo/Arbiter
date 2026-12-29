using System.Diagnostics;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;
using Arbiter.Backends;
using Arbiter.FinOps;
using Arbiter.Protocol;
using Arbiter.Routing;
using Arbiter.State;
using Arbiter.Streaming;
using Microsoft.Extensions.Logging;

namespace Arbiter.Api;

public static partial class OpenAiEndpoints
{
    public const string SessionHeader = "X-GW-Session";
    public const string InvalidRequestErrorType = "invalid_request_error";
    public const string BackendErrorType = "backend_error";

    private static int _missingStreamUsageWarned;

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
        BackendResolver backendResolver,
        BackendRegistry backends,
        SessionStateRepository sessions,
        TurnRecorder turnRecorder,
        ModelPricing pricing,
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

        var state = await sessions.GetOrCreateAsync(sessionId, cancellationToken);
        var logger = loggerFactory.CreateLogger("Arbiter.Api.OpenAiEndpoints");
        var stopwatch = Stopwatch.StartNew();

        BackendTarget target;
        IChatBackend backend;
        try
        {
            target = backendResolver.Resolve(request!.Model);
            backend = backends.Get(target.BackendName);
        }
        catch (Exception ex) when (ex is BackendNotConfiguredException or BackendException)
        {
            stopwatch.Stop();
            await RecordFailedTurnAsync(
                turnRecorder, sessionId, state, target: null, request!, stopwatch.ElapsedMilliseconds);
            return BackendError(ex, logger, sessionId);
        }

        if (request!.Stream)
        {
            return await StreamCompletionAsync(
                httpContext,
                request,
                target,
                backend,
                sessionId,
                state,
                pricing,
                turnRecorder,
                logger,
                stopwatch,
                cancellationToken);
        }

        try
        {
            var completion = await backend.CompleteAsync(request, target.Model, cancellationToken);
            stopwatch.Stop();
            var responseText = ExtractResponseText(completion);
            var turn = TurnRecordFactory.Success(
                sessionId,
                state.Phase.ToString(),
                target.BackendName,
                target.Model,
                request,
                completion.Usage,
                responseText,
                stopwatch.ElapsedMilliseconds,
                pricing);
            await turnRecorder.RecordAsync(turn, CancellationToken.None);
            return Results.Json(completion, ProtocolJson.Options);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            stopwatch.Stop();
            await RecordFailedTurnAsync(
                turnRecorder, sessionId, state, target, request, stopwatch.ElapsedMilliseconds);
            return Results.Empty;
        }
        catch (Exception ex) when (ex is BackendNotConfiguredException or BackendException)
        {
            stopwatch.Stop();
            await RecordFailedTurnAsync(
                turnRecorder, sessionId, state, target, request, stopwatch.ElapsedMilliseconds);
            return BackendError(ex, logger, sessionId);
        }
    }

    private static async Task<IResult> StreamCompletionAsync(
        HttpContext httpContext,
        ChatCompletionRequest request,
        BackendTarget target,
        IChatBackend backend,
        string sessionId,
        SessionState state,
        ModelPricing pricing,
        TurnRecorder turnRecorder,
        ILogger logger,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        var stream = backend.StreamAsync(request, target.Model, cancellationToken)
            .GetAsyncEnumerator(cancellationToken);

        try
        {
            // Pull the first chunk before committing SSE headers so a startup failure can still
            // be returned as a clean 502 JSON error.
            ChatCompletionChunk? first = null;
            try
            {
                if (await stream.MoveNextAsync())
                {
                    first = stream.Current;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                stopwatch.Stop();
                await RecordFailedTurnAsync(
                    turnRecorder, sessionId, state, target, request, stopwatch.ElapsedMilliseconds);
                return Results.Empty;
            }
            catch (OperationCanceledException ex)
            {
                stopwatch.Stop();
                await RecordFailedTurnAsync(
                    turnRecorder, sessionId, state, target, request, stopwatch.ElapsedMilliseconds);
                return BackendError(ex, logger, sessionId);
            }
            catch (Exception ex) when (ex is BackendNotConfiguredException or BackendException)
            {
                stopwatch.Stop();
                await RecordFailedTurnAsync(
                    turnRecorder, sessionId, state, target, request, stopwatch.ElapsedMilliseconds);
                return BackendError(ex, logger, sessionId);
            }

            var metrics = new StreamedCompletionCapture();
            SseChatStream.Start(httpContext.Response);

            try
            {
                await SseFormatter.WriteAsync(
                    SseChatStream.BuildEventsAsync(first, stream, metrics, cancellationToken),
                    httpContext.Response.Body,
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Response writes only cancel when the client aborts or the request ends:
                // stop quietly instead of surfacing an unhandled exception to the host.
            }

            stopwatch.Stop();
            if (metrics.Failure is not null)
            {
                LogStreamFailure(logger, metrics.Failure, sessionId);
                await RecordFailedTurnAsync(
                    turnRecorder, sessionId, state, target, request, stopwatch.ElapsedMilliseconds);
                return Results.Empty;
            }

            if (first is not null && metrics.Usage is null)
            {
                WarnMissingStreamUsageOnce(logger);
            }

            var turn = TurnRecordFactory.Success(
                sessionId,
                state.Phase.ToString(),
                target.BackendName,
                target.Model,
                request,
                metrics.Usage,
                metrics.Text.ToString(),
                stopwatch.ElapsedMilliseconds,
                pricing);
            await turnRecorder.RecordAsync(turn, CancellationToken.None);

            return Results.Empty;
        }
        finally
        {
            await stream.DisposeAsync();
        }
    }

    private static void WarnMissingStreamUsageOnce(ILogger logger)
    {
        if (Interlocked.Exchange(ref _missingStreamUsageWarned, 1) == 0)
        {
            LogMissingStreamUsage(logger);
        }
    }

    private static async Task RecordFailedTurnAsync(
        TurnRecorder turnRecorder,
        string sessionId,
        SessionState state,
        BackendTarget? target,
        ChatCompletionRequest request,
        long latencyMs)
    {
        var turn = TurnRecordFactory.Failure(
            sessionId,
            state.Phase.ToString(),
            target?.BackendName,
            target?.Model ?? request.Model,
            request,
            latencyMs);
        await turnRecorder.RecordAsync(turn, CancellationToken.None);
    }

    private static string ExtractResponseText(ChatCompletion completion)
    {
        if (completion.Choices is null || completion.Choices.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        foreach (var choice in completion.Choices)
        {
            if (choice.Message?.Content is { } content)
            {
                builder.Append(content.ExtractText());
            }
        }

        return builder.ToString();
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Streaming response had no usage chunk; falling back to chars/4 token estimation.")]
    private static partial void LogMissingStreamUsage(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Backend request failed for session {SessionId}.")]
    private static partial void LogBackendFailure(ILogger logger, Exception exception, string sessionId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Backend stream failed mid-stream for session {SessionId}.")]
    private static partial void LogStreamFailure(ILogger logger, Exception exception, string sessionId);
}
