using System.Net;
using System.Text.Json;
using Arbiter.Backends;
using Arbiter.Protocol;

namespace Arbiter.Tests.Backends;

public class AnthropicBackendTests
{
    private const string AnthropicResponseJson = """
        {
          "id": "msg_123",
          "type": "message",
          "role": "assistant",
          "model": "claude-3-5-sonnet",
          "content": [
            { "type": "text", "text": "It is " },
            { "type": "text", "text": "sunny." },
            {
              "type": "tool_use",
              "id": "toolu_1",
              "name": "get_weather",
              "input": { "city": "Paris" }
            }
          ],
          "stop_reason": "tool_use",
          "usage": {
            "input_tokens": 100,
            "output_tokens": 20,
            "cache_read_input_tokens": 40
          }
        }
        """;

    private static MessageContent Text(string value) =>
        MessageContent.FromJson(JsonSerializer.SerializeToElement(value));

    private static AnthropicBackend CreateBackend(
        StubHttpMessageHandler handler,
        string baseUrl = "https://api.anthropic.com/v1",
        string apiKey = "sk-ant-test",
        bool cachePrompt = true)
    {
        return new AnthropicBackend(baseUrl, apiKey, cachePrompt, handler.CreateClient());
    }

    private static ChatCompletionRequest TranslationRequest()
    {
        var request = new ChatCompletionRequest
        {
            Model = "client-alias",
            Temperature = 0.4,
            Messages =
            {
                new ChatMessage { Role = "system", Content = Text("You are helpful.") },
                new ChatMessage { Role = "developer", Content = Text("Be concise.") },
                new ChatMessage { Role = "user", Content = Text("Hi") },
                new ChatMessage
                {
                    Role = "assistant",
                    ToolCalls = new List<ChatToolCall>
                    {
                        new()
                        {
                            Id = "call_1",
                            Type = "function",
                            Function = new ChatToolCallFunction
                            {
                                Name = "get_weather",
                                Arguments = "{\"city\":\"Paris\"}"
                            }
                        },
                        new()
                        {
                            Id = "call_2",
                            Type = "function",
                            Function = new ChatToolCallFunction
                            {
                                Name = "broken",
                                Arguments = "{not json"
                            }
                        }
                    }
                },
                new ChatMessage
                {
                    Role = "tool",
                    ToolCallId = "call_1",
                    Content = Text("sunny")
                },
                new ChatMessage { Role = "user", Content = Text("Thanks") }
            },
            Tools = new List<ChatTool>
            {
                new ChatTool
                {
                    Type = "function",
                    Function = new ChatFunction
                    {
                        Name = "get_weather",
                        Description = "Get weather",
                        Parameters = JsonSerializer.SerializeToElement(new
                        {
                            type = "object",
                            properties = new { city = new { type = "string" } }
                        })
                    }
                }
            }
        };

        request.Extra["top_p"] = JsonSerializer.SerializeToElement(0.9);
        request.Extra["reasoning_effort"] = JsonSerializer.SerializeToElement("high");
        return request;
    }

    private static int CountProperty(JsonElement element, string propertyName)
    {
        var count = 0;
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name == propertyName)
                {
                    count++;
                }

                count += CountProperty(property.Value, propertyName);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                count += CountProperty(item, propertyName);
            }
        }

        return count;
    }

    [Fact]
    public async Task CompleteAsync_TranslatesRequestAndResponse()
    {
        var handler = new StubHttpMessageHandler(_ =>
            StubHttpMessageHandler.JsonResponse(AnthropicResponseJson));
        var backend = CreateBackend(handler);

        var completion = await backend.CompleteAsync(
            TranslationRequest(), "claude-3-5-sonnet", CancellationToken.None);

        // Response translation
        Assert.Equal("msg_123", completion.Id);
        Assert.Equal("claude-3-5-sonnet", completion.Model);
        Assert.Equal("tool_calls", completion.Choices[0].FinishReason);
        Assert.Equal("It is sunny.", completion.Choices[0].Message?.Content?.ExtractText());
        var toolCall = Assert.Single(completion.Choices[0].Message!.ToolCalls!);
        Assert.Equal("toolu_1", toolCall.Id);
        Assert.Equal("function", toolCall.Type);
        Assert.Equal("get_weather", toolCall.Function.Name);
        using (var args = JsonDocument.Parse(toolCall.Function.Arguments))
        {
            Assert.Equal("Paris", args.RootElement.GetProperty("city").GetString());
        }

        Assert.NotNull(completion.Usage);
        Assert.Equal(100, completion.Usage!.PromptTokens);
        Assert.Equal(20, completion.Usage.CompletionTokens);
        Assert.Equal(120, completion.Usage.TotalTokens);
        Assert.Equal(40, completion.Usage.PromptTokensDetails?.CachedTokens);

        // Request translation
        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        Assert.Equal("https://api.anthropic.com/v1/messages", handler.LastRequest.RequestUri!.ToString());
        Assert.Equal(
            "sk-ant-test",
            Assert.Single(handler.LastRequest.Headers.GetValues("x-api-key")));
        Assert.Equal(
            "2023-06-01",
            Assert.Single(handler.LastRequest.Headers.GetValues("anthropic-version")));
        Assert.Equal(
            "application/json",
            handler.LastRequest.Content!.Headers.ContentType?.MediaType);

        using var doc = JsonDocument.Parse(handler.LastRequestBody!);
        var root = doc.RootElement;

        Assert.Equal("claude-3-5-sonnet", root.GetProperty("model").GetString());
        Assert.Equal(8192, root.GetProperty("max_tokens").GetInt32());
        Assert.Equal(0.4, root.GetProperty("temperature").GetDouble());
        Assert.False(root.GetProperty("stream").GetBoolean());
        Assert.False(root.TryGetProperty("top_p", out _));
        Assert.False(root.TryGetProperty("reasoning_effort", out _));

        // System + developer are extracted into system and cache-marked.
        var system = root.GetProperty("system");
        Assert.Equal(JsonValueKind.Array, system.ValueKind);
        Assert.Equal(1, system.GetArrayLength());
        var systemText = system[0].GetProperty("text").GetString()!;
        Assert.Contains("You are helpful.", systemText);
        Assert.Contains("Be concise.", systemText);
        Assert.Equal("ephemeral", system[0].GetProperty("cache_control").GetProperty("type").GetString());

        var messages = root.GetProperty("messages");
        Assert.Equal(4, messages.GetArrayLength());
        Assert.Equal("user", messages[0].GetProperty("role").GetString());
        Assert.Equal("Hi", messages[0].GetProperty("content").GetString());

        Assert.Equal("assistant", messages[1].GetProperty("role").GetString());
        var assistantBlocks = messages[1].GetProperty("content");
        Assert.Equal(2, assistantBlocks.GetArrayLength());
        Assert.Equal("tool_use", assistantBlocks[0].GetProperty("type").GetString());
        Assert.Equal("call_1", assistantBlocks[0].GetProperty("id").GetString());
        Assert.Equal("get_weather", assistantBlocks[0].GetProperty("name").GetString());
        Assert.Equal("Paris", assistantBlocks[0].GetProperty("input").GetProperty("city").GetString());
        Assert.Equal("tool_use", assistantBlocks[1].GetProperty("type").GetString());
        Assert.Equal("call_2", assistantBlocks[1].GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.String, assistantBlocks[1].GetProperty("input").ValueKind);
        Assert.Equal("{not json", assistantBlocks[1].GetProperty("input").GetString());

        Assert.Equal("user", messages[2].GetProperty("role").GetString());
        var toolResult = messages[2].GetProperty("content")[0];
        Assert.Equal("tool_result", toolResult.GetProperty("type").GetString());
        Assert.Equal("call_1", toolResult.GetProperty("tool_use_id").GetString());
        Assert.Equal("sunny", toolResult.GetProperty("content").GetString());
        Assert.False(toolResult.GetProperty("is_error").GetBoolean());

        // Cache marker only on system and last content block of last message.
        Assert.Equal(2, CountProperty(root, "cache_control"));
        var lastMessage = messages[3];
        Assert.Equal("Thanks", lastMessage.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal(
            "ephemeral",
            lastMessage.GetProperty("content")[0].GetProperty("cache_control").GetProperty("type").GetString());

        var tools = root.GetProperty("tools");
        Assert.Equal(1, tools.GetArrayLength());
        Assert.Equal("get_weather", tools[0].GetProperty("name").GetString());
        Assert.Equal("Get weather", tools[0].GetProperty("description").GetString());
        Assert.Equal("object", tools[0].GetProperty("input_schema").GetProperty("type").GetString());
    }

    [Fact]
    public async Task CompleteAsync_ConsecutiveToolMessages_AreGroupedIntoOneUserMessage()
    {
        var handler = new StubHttpMessageHandler(_ =>
            StubHttpMessageHandler.JsonResponse(AnthropicResponseJson));
        var backend = CreateBackend(handler);
        var request = new ChatCompletionRequest
        {
            Messages =
            {
                new ChatMessage { Role = "user", Content = Text("weather?") },
                new ChatMessage
                {
                    Role = "assistant",
                    ToolCalls = new List<ChatToolCall>
                    {
                        new()
                        {
                            Id = "call_1",
                            Type = "function",
                            Function = new ChatToolCallFunction { Name = "get_weather", Arguments = "{}" }
                        },
                        new()
                        {
                            Id = "call_2",
                            Type = "function",
                            Function = new ChatToolCallFunction { Name = "get_time", Arguments = "{}" }
                        }
                    }
                },
                new ChatMessage { Role = "tool", ToolCallId = "call_1", Content = Text("sunny") },
                new ChatMessage { Role = "tool", ToolCallId = "call_2", Content = Text("noon") }
            }
        };

        await backend.CompleteAsync(request, "claude-3-5-sonnet", CancellationToken.None);

        using var doc = JsonDocument.Parse(handler.LastRequestBody!);
        var messages = doc.RootElement.GetProperty("messages");
        Assert.Equal(3, messages.GetArrayLength());

        var toolResults = messages[2];
        Assert.Equal("user", toolResults.GetProperty("role").GetString());
        var content = toolResults.GetProperty("content");
        Assert.Equal(2, content.GetArrayLength());
        Assert.Equal("call_1", content[0].GetProperty("tool_use_id").GetString());
        Assert.Equal("call_2", content[1].GetProperty("tool_use_id").GetString());
    }

    [Fact]
    public async Task CompleteAsync_CachePromptFalse_EmitsNoCacheControl()
    {
        var handler = new StubHttpMessageHandler(_ =>
            StubHttpMessageHandler.JsonResponse(AnthropicResponseJson));
        var backend = CreateBackend(handler, cachePrompt: false);
        var request = new ChatCompletionRequest
        {
            Messages =
            {
                new ChatMessage { Role = "system", Content = Text("sys") },
                new ChatMessage { Role = "developer", Content = Text("dev") },
                new ChatMessage { Role = "user", Content = Text("hello") }
            }
        };

        await backend.CompleteAsync(request, "claude-3-5-sonnet", CancellationToken.None);

        Assert.DoesNotContain("cache_control", handler.LastRequestBody!);
        using var doc = JsonDocument.Parse(handler.LastRequestBody!);
        var root = doc.RootElement;
        Assert.Equal(JsonValueKind.String, root.GetProperty("system").ValueKind);
        Assert.Contains("sys", root.GetProperty("system").GetString());
        Assert.Contains("dev", root.GetProperty("system").GetString());
    }

    [Theory]
    [InlineData("https://api.anthropic.com/v1", "https://api.anthropic.com/v1/messages")]
    [InlineData("https://api.anthropic.com/v1/", "https://api.anthropic.com/v1/messages")]
    [InlineData("https://api.anthropic.com", "https://api.anthropic.com/v1/messages")]
    public void ResolveMessagesPath_HandlesRootAndV1Bases(string baseUrl, string expected)
    {
        Assert.Equal(expected, AnthropicBackend.ResolveMessagesPath(baseUrl));
    }

    [Fact]
    public async Task CompleteAsync_NonSuccess_ThrowsBackendExceptionWithStatusAndPreview()
    {
        var handler = new StubHttpMessageHandler(_ =>
            StubHttpMessageHandler.JsonResponse(
                "{\"error\":{\"message\":\"overloaded\"}}", HttpStatusCode.TooManyRequests));
        var backend = CreateBackend(handler);

        var ex = await Assert.ThrowsAsync<BackendException>(() =>
            backend.CompleteAsync(new ChatCompletionRequest(), "claude", CancellationToken.None));

        Assert.Equal("cloud-anthropic", ex.BackendName);
        Assert.Equal(429, ex.StatusCode);
        Assert.Contains("overloaded", ex.BodyPreview);
    }

    [Fact]
    public async Task CompleteAsync_MissingApiKey_ThrowsBackendNotConfiguredException()
    {
        var handler = new StubHttpMessageHandler(_ =>
            StubHttpMessageHandler.JsonResponse(AnthropicResponseJson));
        var backend = CreateBackend(handler, apiKey: "");

        var ex = await Assert.ThrowsAsync<BackendNotConfiguredException>(() =>
            backend.CompleteAsync(new ChatCompletionRequest(), "claude", CancellationToken.None));

        Assert.Contains("API key", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StreamAsync_MissingApiKey_ThrowsBackendNotConfiguredException()
    {
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.SseResponse(""));
        var backend = CreateBackend(handler, apiKey: "");

        var ex = await Assert.ThrowsAsync<BackendNotConfiguredException>(async () =>
        {
            await foreach (var _ in backend.StreamAsync(
                new ChatCompletionRequest(), "claude", CancellationToken.None))
            {
            }
        });

        Assert.Contains("API key", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
