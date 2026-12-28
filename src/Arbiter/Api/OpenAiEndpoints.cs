using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Arbiter.Protocol;
using Arbiter.Routing;

namespace Arbiter.Api;

public static class OpenAiEndpoints
{
    public const string SessionHeader = "X-GW-Session";
    public const string InvalidRequestErrorType = "invalid_request_error";

    private static readonly string[] VirtualModelIds =
    [
        "gw/auto",
        "gw/plan",
        "gw/exec",
        "gw/cloud",
        "gw/local-fast"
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

    public static async Task<IResult> ChatCompletions(HttpContext httpContext, CancellationToken cancellationToken)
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

        if (request!.Stream)
        {
            return await StreamCompletionAsync(httpContext, request, cancellationToken);
        }

        var completion = StubCompletionFactory.Create(request);
        return Results.Json(completion, ProtocolJson.Options);
    }

    private static async Task<IResult> StreamCompletionAsync(
        HttpContext httpContext, ChatCompletionRequest request, CancellationToken cancellationToken)
    {
        var response = httpContext.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";
        response.Headers["X-Accel-Buffering"] = "no";

        var id = StubCompletionFactory.NewCompletionId();
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        try
        {
            await SseFormatter.WriteAsync(
                BuildSseEvents(request, id, created, cancellationToken), response.Body, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Client aborted or the request was cancelled mid-stream: stop quietly.
        }

        return Results.Empty;
    }

    private static async IAsyncEnumerable<SseItem<string>> BuildSseEvents(
        ChatCompletionRequest request,
        string id,
        long created,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();

        foreach (var chunk in StubCompletionFactory.CreateStreamChunks(request, id, created))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new SseItem<string>(JsonSerializer.Serialize(chunk, ProtocolJson.Options));
        }

        cancellationToken.ThrowIfCancellationRequested();
        yield return new SseItem<string>("[DONE]");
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
}

public static class StubCompletionFactory
{
    public const string NoUserMessageText = "<no user message>";

    private static readonly Regex WordPieceRegex = new(@"\S+\s*", RegexOptions.Compiled);

    public static string NewCompletionId() =>
        "chatcmpl-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();

    public static string BuildEchoText(ChatCompletionRequest request)
    {
        var text = FindLastUserMessageText(request);
        return $"stub: {text ?? NoUserMessageText}";
    }

    public static ChatCompletion Create(ChatCompletionRequest request)
    {
        var content = BuildEchoText(request);

        return new ChatCompletion
        {
            Id = NewCompletionId(),
            Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Model = request.Model,
            Choices =
            [
                new ChatChoice
                {
                    Index = 0,
                    FinishReason = "stop",
                    Message = new ChatMessage
                    {
                        Role = "assistant",
                        Content = MessageContent.FromJson(JsonSerializer.SerializeToElement(content))
                    }
                }
            ],
            Usage = new Usage()
        };
    }

    public static IReadOnlyList<ChatCompletionChunk> CreateStreamChunks(
        ChatCompletionRequest request, string id, long created)
    {
        var pieces = SplitIntoWordPieces(BuildEchoText(request));
        var chunks = new List<ChatCompletionChunk>(pieces.Count);

        for (var i = 0; i < pieces.Count; i++)
        {
            chunks.Add(new ChatCompletionChunk
            {
                Id = id,
                Created = created,
                Model = request.Model,
                Choices =
                [
                    new ChatChoiceDelta
                    {
                        Delta = new ChatDelta
                        {
                            Role = i == 0 ? "assistant" : null,
                            Content = MessageContent.FromJson(JsonSerializer.SerializeToElement(pieces[i]))
                        },
                        FinishReason = i == pieces.Count - 1 ? "stop" : null
                    }
                ]
            });
        }

        return chunks;
    }

    private static List<string> SplitIntoWordPieces(string text)
    {
        var pieces = WordPieceRegex.Matches(text)
            .Select(match => match.Value)
            .ToList();
        if (pieces.Count == 0)
        {
            pieces.Add(text);
        }

        return pieces;
    }

    private static string? FindLastUserMessageText(ChatCompletionRequest request)
    {
        if (request.Messages is null)
        {
            return null;
        }

        for (var i = request.Messages.Count - 1; i >= 0; i--)
        {
            var message = request.Messages[i];
            if (message.Role != "user")
            {
                continue;
            }

            return message.Content is null ? null : message.Content.Value.ExtractText();
        }

        return null;
    }
}
