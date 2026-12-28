using System.Net;
using System.Text;
using System.Text.Json;
using Arbiter.Backends;
using Arbiter.Config;
using Arbiter.Protocol;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Arbiter.Tests.Backends;

public class OpenAiCompatibleBackendTests
{
    private const string CompletionJson = """
        {
          "id": "chatcmpl-123",
          "object": "chat.completion",
          "created": 1700000000,
          "model": "gpt-4o-mini",
          "choices": [
            {
              "index": 0,
              "message": { "role": "assistant", "content": "Hello there" },
              "finish_reason": "stop"
            }
          ],
          "usage": {
            "prompt_tokens": 12,
            "completion_tokens": 8,
            "total_tokens": 20,
            "prompt_tokens_details": { "cached_tokens": 4 }
          }
        }
        """;

    private static OpenAiCompatibleBackend CreateBackend(
        StubHttpMessageHandler handler,
        string baseUrl = "https://api.openai.com/v1",
        string? apiKey = "sk-test",
        string name = "cloud-openai")
    {
        return new OpenAiCompatibleBackend(name, baseUrl, apiKey, handler.CreateClient());
    }

    private static ChatCompletionRequest SimpleRequest(bool stream = false) => new()
    {
        Model = "client-model",
        Stream = stream,
        Messages =
        {
            new ChatMessage
            {
                Role = "user",
                Content = MessageContent.FromJson(JsonSerializer.SerializeToElement("hi"))
            }
        }
    };

    private static async Task<List<ChatCompletionChunk>> Collect(
        IAsyncEnumerable<ChatCompletionChunk> stream)
    {
        var chunks = new List<ChatCompletionChunk>();
        await foreach (var chunk in stream)
        {
            chunks.Add(chunk);
        }

        return chunks;
    }

    [Fact]
    public async Task CompleteAsync_MapsCannedResponseIncludingCachedTokens()
    {
        var handler = new StubHttpMessageHandler(_ =>
            StubHttpMessageHandler.JsonResponse(CompletionJson));
        var backend = CreateBackend(handler);

        var completion = await backend.CompleteAsync(SimpleRequest(), "gpt-4o-mini", CancellationToken.None);

        Assert.Equal("chatcmpl-123", completion.Id);
        Assert.Equal("gpt-4o-mini", completion.Model);
        Assert.Equal("stop", completion.Choices[0].FinishReason);
        Assert.Equal("Hello there", completion.Choices[0].Message?.Content?.ExtractText());
        Assert.NotNull(completion.Usage);
        Assert.Equal(12, completion.Usage!.PromptTokens);
        Assert.Equal(8, completion.Usage.CompletionTokens);
        Assert.Equal(20, completion.Usage.TotalTokens);
        Assert.Equal(4, completion.Usage.PromptTokensDetails?.CachedTokens);

        Assert.NotNull(handler.LastRequest);
        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        Assert.Equal("https://api.openai.com/v1/chat/completions", handler.LastRequest.RequestUri!.ToString());
        Assert.Equal("Bearer sk-test", handler.LastRequest.Headers.Authorization?.ToString());

        using var doc = JsonDocument.Parse(handler.LastRequestBody!);
        Assert.Equal("gpt-4o-mini", doc.RootElement.GetProperty("model").GetString());
        Assert.False(doc.RootElement.GetProperty("stream").GetBoolean());
    }

    [Fact]
    public async Task CompleteAsync_DoesNotSendAuthorizationWhenApiKeyIsEmpty()
    {
        var handler = new StubHttpMessageHandler(_ =>
            StubHttpMessageHandler.JsonResponse(CompletionJson));
        var backend = CreateBackend(handler, apiKey: "");

        await backend.CompleteAsync(SimpleRequest(), "gpt-4o-mini", CancellationToken.None);

        Assert.Null(handler.LastRequest!.Headers.Authorization);
    }

    [Theory]
    [InlineData("http://127.0.0.1:11434", "http://127.0.0.1:11434/v1/chat/completions")]
    [InlineData("http://127.0.0.1:11434/", "http://127.0.0.1:11434/v1/chat/completions")]
    [InlineData("https://api.openai.com/v1", "https://api.openai.com/v1/chat/completions")]
    [InlineData("https://api.openai.com/v1/", "https://api.openai.com/v1/chat/completions")]
    [InlineData("https://openrouter.ai/api/v1", "https://openrouter.ai/api/v1/chat/completions")]
    public void ResolveChatCompletionsPath_HandlesRootAndV1Bases(string baseUrl, string expected)
    {
        Assert.Equal(expected, OpenAiCompatibleBackend.ResolveChatCompletionsPath(baseUrl));
    }

    [Fact]
    public async Task StreamAsync_ParsesSseChunksInOrder_StopsAtDone_SurfacesUsageChunk()
    {
        var sse = """
            data: {"id":"chatcmpl-1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"delta":{"content":"Hel"},"finish_reason":null}]}

            data: {"id":"chatcmpl-1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"delta":{"content":"lo"},"finish_reason":"stop"}]}

            data: {"id":"chatcmpl-1","object":"chat.completion.chunk","created":1,"model":"m","choices":[],"usage":{"prompt_tokens":5,"completion_tokens":2,"total_tokens":7}}

            data: [DONE]

            data: {"id":"chatcmpl-after-done","choices":[]}

            """;
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.SseResponse(sse));
        var backend = CreateBackend(handler);

        var chunks = await Collect(backend.StreamAsync(SimpleRequest(stream: true), "m", CancellationToken.None));

        Assert.Equal(3, chunks.Count);
        Assert.Equal("Hel", chunks[0].Choices![0].Delta.Content?.ExtractText());
        Assert.Equal("lo", chunks[1].Choices![0].Delta.Content?.ExtractText());
        Assert.Equal("stop", chunks[1].Choices![0].FinishReason);
        Assert.NotNull(chunks[2].Choices);
        Assert.Empty(chunks[2].Choices!);
        var usage = chunks[2].Usage;
        Assert.NotNull(usage);
        Assert.Equal(5, usage!.PromptTokens);
        Assert.Equal(2, usage.CompletionTokens);
        Assert.Equal(7, usage.TotalTokens);
    }

    [Fact]
    public async Task StreamAsync_InjectsStreamOptionsIncludeUsage_WhenAbsent()
    {
        var sse = "data: [DONE]\n\n";
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.SseResponse(sse));
        var backend = CreateBackend(handler, baseUrl: "http://127.0.0.1:11434");

        await Collect(backend.StreamAsync(SimpleRequest(stream: true), "devstral", CancellationToken.None));

        Assert.Equal(
            "http://127.0.0.1:11434/v1/chat/completions",
            handler.LastRequest!.RequestUri!.ToString());
        using var doc = JsonDocument.Parse(handler.LastRequestBody!);
        Assert.True(doc.RootElement.GetProperty("stream").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        Assert.Equal("devstral", doc.RootElement.GetProperty("model").GetString());
    }

    [Fact]
    public async Task StreamAsync_PreservesClientSuppliedStreamOptions_AsIs()
    {
        var sse = "data: [DONE]\n\n";
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.SseResponse(sse));
        var backend = CreateBackend(handler);
        var request = SimpleRequest(stream: true);
        request.StreamOptions = new StreamOptions { IncludeUsage = false };

        await Collect(backend.StreamAsync(request, "m", CancellationToken.None));

        using var doc = JsonDocument.Parse(handler.LastRequestBody!);
        Assert.False(doc.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        Assert.Equal(1, handler.LastRequestBody!.Split("\"stream_options\"").Length - 1);
    }

    [Fact]
    public async Task StreamAsync_RemovesConflictingExtraStreamOptions_BeforeInjecting()
    {
        var sse = "data: [DONE]\n\n";
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.SseResponse(sse));
        var backend = CreateBackend(handler);
        var request = SimpleRequest(stream: true);
        request.StreamOptions = null;
        request.Extra["stream_options"] =
            JsonSerializer.SerializeToElement(new { include_usage = false });

        await Collect(backend.StreamAsync(request, "m", CancellationToken.None));

        Assert.Equal(1, handler.LastRequestBody!.Split("\"stream_options\"").Length - 1);
        using var doc = JsonDocument.Parse(handler.LastRequestBody!);
        Assert.True(doc.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
    }

    [Fact]
    public async Task Request_IsLossless_RoundTripsExtensionFieldsAndContentParts()
    {
        var requestJson = """
            {
              "model": "client-alias",
              "messages": [
                {
                  "role": "user",
                  "content": [
                    { "type": "text", "text": "hi" },
                    { "type": "image_url", "image_url": { "url": "data:image/png;base64,AAAA" } }
                  ]
                }
              ],
              "max_completion_tokens": 128,
              "reasoning_effort": "high",
              "temperature": 0.2,
              "stream": false
            }
            """;
        var request = JsonSerializer.Deserialize<ChatCompletionRequest>(
            requestJson, ProtocolJson.Options)!;
        var handler = new StubHttpMessageHandler(_ =>
            StubHttpMessageHandler.JsonResponse(CompletionJson));
        var backend = CreateBackend(handler);

        await backend.CompleteAsync(request, "gpt-4o", CancellationToken.None);

        using var doc = JsonDocument.Parse(handler.LastRequestBody!);
        var root = doc.RootElement;
        Assert.Equal("gpt-4o", root.GetProperty("model").GetString());
        Assert.Equal(128, root.GetProperty("max_completion_tokens").GetInt32());
        Assert.Equal("high", root.GetProperty("reasoning_effort").GetString());
        Assert.Equal(0.2, root.GetProperty("temperature").GetDouble());

        var parts = root.GetProperty("messages")[0].GetProperty("content");
        Assert.Equal(JsonValueKind.Array, parts.ValueKind);
        Assert.Equal(2, parts.GetArrayLength());
        Assert.Equal("hi", parts[0].GetProperty("text").GetString());
        Assert.Equal("image_url", parts[1].GetProperty("type").GetString());
        Assert.Equal(
            "data:image/png;base64,AAAA",
            parts[1].GetProperty("image_url").GetProperty("url").GetString());
    }

    [Fact]
    public async Task CompleteAsync_NonSuccess_ThrowsBackendExceptionWithStatusAndPreview()
    {
        var handler = new StubHttpMessageHandler(_ =>
            StubHttpMessageHandler.JsonResponse(
                "{\"error\":{\"message\":\"rate limited\"}}", HttpStatusCode.TooManyRequests));
        var backend = CreateBackend(handler);

        var ex = await Assert.ThrowsAsync<BackendException>(() =>
            backend.CompleteAsync(SimpleRequest(), "m", CancellationToken.None));

        Assert.Equal("cloud-openai", ex.BackendName);
        Assert.Equal(429, ex.StatusCode);
        Assert.Contains("rate limited", ex.BodyPreview);
    }

    [Fact]
    public async Task StreamAsync_NonSuccess_ThrowsBackendExceptionWithStatusAndPreview()
    {
        var handler = new StubHttpMessageHandler(_ =>
            StubHttpMessageHandler.SseResponse("upstream unavailable", HttpStatusCode.BadGateway));
        var backend = CreateBackend(handler);

        var ex = await Assert.ThrowsAsync<BackendException>(async () =>
        {
            await foreach (var _ in backend.StreamAsync(SimpleRequest(stream: true), "m", CancellationToken.None))
            {
            }
        });

        Assert.Equal("cloud-openai", ex.BackendName);
        Assert.Equal(502, ex.StatusCode);
        Assert.Contains("upstream unavailable", ex.BodyPreview);
    }

    [Fact]
    public async Task CompleteAsync_EmptyBaseUrl_ThrowsBackendNotConfiguredException()
    {
        var handler = new StubHttpMessageHandler(_ =>
            StubHttpMessageHandler.JsonResponse(CompletionJson));
        var backend = CreateBackend(handler, baseUrl: "");

        var ex = await Assert.ThrowsAsync<BackendNotConfiguredException>(() =>
            backend.CompleteAsync(SimpleRequest(), "m", CancellationToken.None));

        Assert.Contains("base URL", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Registration_RegistersOllamaAndCloudOpenAiFromConfig()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["gateway:ollama:baseUrl"] = "http://127.0.0.1:11434",
                ["gateway:cloud:openAi:baseUrl"] = "https://api.openai.com/v1",
                ["gateway:cloud:openAi:apiKey"] = "sk-cloud"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddOpenAiCompatibleBackends(configuration);
        using var provider = services.BuildServiceProvider();

        var registry = provider.GetRequiredService<BackendRegistry>();

        Assert.Equal("ollama", registry.Get("ollama").Name);
        Assert.Equal("cloud-openai", registry.Get("cloud-openai").Name);
    }

    [Fact]
    public void Registration_SkipsBackendsWithEmptyBaseUrl_AndGetThrowsClearException()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["gateway:ollama:baseUrl"] = "",
                ["gateway:cloud:openAi:baseUrl"] = "",
                ["gateway:cloud:anthropic:baseUrl"] = ""
            })
            .Build();
        var services = new ServiceCollection();
        services.AddOpenAiCompatibleBackends(configuration);
        using var provider = services.BuildServiceProvider();

        var registry = provider.GetRequiredService<BackendRegistry>();

        var ollamaEx = Assert.Throws<BackendNotConfiguredException>(() => registry.Get("ollama"));
        Assert.Contains("ollama", ollamaEx.Message);
        var cloudEx = Assert.Throws<BackendNotConfiguredException>(() => registry.Get("cloud-openai"));
        Assert.Contains("cloud-openai", cloudEx.Message);
        Assert.Throws<BackendNotConfiguredException>(() => registry.Get("cloud-anthropic"));
    }
}
