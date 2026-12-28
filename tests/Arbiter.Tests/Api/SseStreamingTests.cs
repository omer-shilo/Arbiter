using System.Net;
using System.Text;
using System.Text.Json;
using Arbiter.Api;
using Arbiter.Backends;
using Arbiter.FinOps;
using Arbiter.Routing;
using Arbiter.State;
using Arbiter.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Arbiter.Tests.Api;

public class SseStreamingTests : IDisposable
{
    private readonly string _tempDir;
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public SseStreamingTests()
    {
        _tempDir = Directory.CreateTempSubdirectory("arbiter-sse-tests-").FullName;
        var dbPath = Path.Combine(_tempDir, "test.db");

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["gateway:database:path"] = dbPath
                });
            });
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<BackendRegistry>();
                services.AddSingleton(new BackendRegistry(new IChatBackend[] { new FakeChatBackend("ollama") }));
            });
        });

        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        SqliteConnection.ClearAllPools();
        for (var attempt = 0; attempt < 20 && Directory.Exists(_tempDir); attempt++)
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch (IOException)
            {
                // An aborted request may still be finishing its turn write; retry briefly.
                Thread.Sleep(25);
            }
        }
    }

    private static StringContent JsonContent(string json) =>
        new(json, Encoding.UTF8, "application/json");

    private static string BuildStreamRequest(string userText, bool stream = true) =>
        JsonSerializer.Serialize(new
        {
            model = "gw/auto",
            stream,
            messages = new[] { new { role = "user", content = userText } }
        });

    [Fact]
    public async Task PostChatCompletions_StreamTrue_EmitsByteExactSseChunksThenDone()
    {
        var response = await _client.PostAsync(
            "/v1/chat/completions",
            JsonContent(BuildStreamRequest("hello streaming world")));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoCache);
        Assert.True(response.Headers.TryGetValues("X-Accel-Buffering", out var accel));
        Assert.Equal("no", Assert.Single(accel));
        Assert.False(response.Headers.Contains("Connection"));

        var body = await response.Content.ReadAsStringAsync();
        Assert.StartsWith("data: ", body);
        Assert.EndsWith("data: [DONE]\n\n", body);

        var events = body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(body, string.Join("\n\n", events) + "\n\n");
        Assert.Equal("data: [DONE]", events[^1]);

        var chunkEvents = events[..^1];
        Assert.Equal(4, chunkEvents.Length); // "stub: ", "hello ", "streaming ", "world"
    }

    [Fact]
    public async Task PostChatCompletions_StreamTrue_ChunksConcatenateToStubEcho()
    {
        var response = await _client.PostAsync(
            "/v1/chat/completions",
            JsonContent(BuildStreamRequest("hello streaming world")));

        var body = await response.Content.ReadAsStringAsync();
        var events = body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        var chunkEvents = events[..^1];

        Assert.True(chunkEvents.Length >= 3);

        var echo = new StringBuilder();
        string? firstId = null;
        long firstCreated = 0;
        string? firstModel = null;

        for (var i = 0; i < chunkEvents.Length; i++)
        {
            var line = chunkEvents[i];
            Assert.StartsWith("data: ", line);

            using var doc = JsonDocument.Parse(line["data: ".Length..]);
            var root = doc.RootElement;
            Assert.Equal("chat.completion.chunk", root.GetProperty("object").GetString());

            var id = root.GetProperty("id").GetString();
            var created = root.GetProperty("created").GetInt64();
            var model = root.GetProperty("model").GetString();
            firstId ??= id;
            if (firstCreated == 0) firstCreated = created;
            firstModel ??= model;
            Assert.Equal(firstId, id);
            Assert.Equal(firstCreated, created);
            Assert.Equal(firstModel, model);

            var choices = root.GetProperty("choices");
            Assert.Equal(1, choices.GetArrayLength());
            var choice = choices[0];
            var delta = choice.GetProperty("delta");
            var content = delta.GetProperty("content");
            Assert.Equal(JsonValueKind.String, content.ValueKind);
            echo.Append(content.GetString());

            var finishReason = choice.GetProperty("finish_reason");
            if (i == chunkEvents.Length - 1)
            {
                Assert.Equal("stop", finishReason.GetString());
            }
            else
            {
                Assert.Equal(JsonValueKind.Null, finishReason.ValueKind);
            }
        }

        Assert.Equal("stub: hello streaming world", echo.ToString());
    }

    [Fact]
    public async Task PostChatCompletions_StreamTrue_FlushesEachChunkIncrementally()
    {
        var longText = string.Join(' ', Enumerable.Repeat("token", 2000));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent(BuildStreamRequest(longText))
        };

        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        await using var stream = await response.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream);

        // The first chunk must arrive before the full body has been consumed.
        var firstLine = await reader.ReadLineAsync();
        Assert.NotNull(firstLine);
        Assert.StartsWith("data: ", firstLine);
        using (var firstDoc = JsonDocument.Parse(firstLine!["data: ".Length..]))
        {
            var delta = firstDoc.RootElement.GetProperty("choices")[0].GetProperty("delta");
            Assert.Equal(JsonValueKind.String, delta.GetProperty("content").ValueKind);
        }

        // Drain the rest and confirm the stream ends properly.
        var rest = await reader.ReadToEndAsync();
        Assert.Contains("data: [DONE]", rest);
    }

    [Fact]
    public async Task PostChatCompletions_StreamFalse_StillReturnsT05Envelope()
    {
        var response = await _client.PostAsync(
            "/v1/chat/completions",
            JsonContent(BuildStreamRequest("regression check", stream: false)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);

        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.Equal("chat.completion", root.GetProperty("object").GetString());
        Assert.Equal(
            "stub: regression check",
            root.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());
    }

    [Fact]
    public async Task Streaming_CancellationMidStream_StopsCleanlyWithoutThrowing()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(
            Encoding.UTF8.GetBytes(BuildStreamRequest("one two three four five six")));
        var responseBody = new CancelOnSecondWriteStream();
        context.Response.Body = responseBody;

        using var cts = new CancellationTokenSource();
        context.RequestAborted = cts.Token;

        // Must not throw OperationCanceledException out to Kestrel/host.
        var services = _factory.Services;
        var result = await OpenAiEndpoints.ChatCompletions(
            context,
            services.GetRequiredService<BackendResolver>(),
            services.GetRequiredService<BackendRegistry>(),
            services.GetRequiredService<SessionStateRepository>(),
            services.GetRequiredService<TurnRecorder>(),
            services.GetRequiredService<ModelPricing>(),
            services.GetRequiredService<ILoggerFactory>(),
            cts.Token);

        Assert.NotNull(result);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal("text/event-stream", context.Response.ContentType);

        var written = Encoding.UTF8.GetString(responseBody.ToArray());
        Assert.StartsWith("data: ", written);
        Assert.DoesNotContain("data: [DONE]", written);
    }

    [Fact]
    public async Task Streaming_ClientAbortMidStream_ServerStaysHealthy()
    {
        var longText = string.Join(' ', Enumerable.Repeat("token", 5000));
        using var cts = new CancellationTokenSource();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent(BuildStreamRequest(longText))
        };

        using var response = await _client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream);

        var firstLine = await reader.ReadLineAsync(cts.Token);
        Assert.StartsWith("data: ", firstLine);

        // Abort the client side mid-stream.
        cts.Cancel();

        // The host must remain responsive and not leak an unhandled cancellation.
        var health = await _client.GetAsync("/healthz");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    private sealed class CancelOnSecondWriteStream : MemoryStream
    {
        private int _writeCount;

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (++_writeCount > 1)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            await base.WriteAsync(buffer, cancellationToken);
        }
    }
}
