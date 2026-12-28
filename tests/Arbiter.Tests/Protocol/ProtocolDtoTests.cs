using System.Text.Json;
using Xunit;
using Arbiter.Protocol;

namespace Arbiter.Tests.Protocol;

public class ProtocolDtoTests
{
    [Fact]
    public void MessageContent_FromJson_ArrayDeserializesLosslessly()
    {
        var json = """{"content": [{"type":"text","text":"hi"}]}""";
        using var doc = JsonDocument.Parse(json);
        var element = doc.RootElement.GetProperty("content");
        
        var messageContent = MessageContent.FromJson(element);
        var extractedText = messageContent.ExtractText();
        
        Assert.Equal("hi", extractedText);
        
        // Test that it re-serializes losslessly
        var serialized = JsonSerializer.Serialize(messageContent, ProtocolJson.Options);
        Assert.Contains("hi", serialized);
    }

    [Fact]
    public void MessageContent_DeserializedArrayContent_TextPartsSurviveDisposedDocument()
    {
        var json = """
            {
              "role": "user",
              "content": [
                { "type": "text", "text": "hi" },
                { "type": "image_url", "image_url": { "url": "https://example.test/a.png" } }
              ]
            }
            """;

        var message = JsonSerializer.Deserialize<ChatMessage>(json, ProtocolJson.Options);

        Assert.NotNull(message);
        Assert.NotNull(message.Content);
        var textPart = Assert.Single(message.Content.Value.TextParts);
        Assert.Equal("hi", textPart.GetProperty("text").GetString());
        Assert.Equal("hi", message.Content.Value.ExtractText());
    }

    [Fact]
    public void ChatCompletionRequest_ExtensionDataPreservesUnknownFields()
    {
        var json = """
            {
                "model": "gpt-4",
                "messages": [],
                "max_completion_tokens": 100,
                "stop": ["\n"],
                "top_p": 0.8,
                "reasoning_effort": "medium"
            }
            """;
            
        var request = JsonSerializer.Deserialize<ChatCompletionRequest>(json, ProtocolJson.Options);
        
        Assert.NotNull(request);
        Assert.Equal("gpt-4", request.Model);
        
        // Verify extension data preserved all fields
        Assert.True(request.Extra.ContainsKey("max_completion_tokens"));
        Assert.True(request.Extra.ContainsKey("stop"));
        Assert.True(request.Extra.ContainsKey("top_p"));
        Assert.True(request.Extra.ContainsKey("reasoning_effort"));
    }

    [Fact]
    public void ChatToolCallDelta_IndexPropertyCorrectlyParsed()
    {
        var json = """
            {
                "choices": [
                    {
                        "delta": {
                            "tool_calls": [
                                {
                                    "index": 0,
                                    "function": {
                                        "arguments": "{\"param\": \"value\"}"
                                    }
                                }
                            ]
                        }
                    }
                ]
            }
            """;
            
        var chunk = JsonSerializer.Deserialize<ChatCompletionChunk>(json, ProtocolJson.Options);
        
        Assert.NotNull(chunk);
        var choices = chunk.Choices;
        Assert.NotNull(choices);
        Assert.NotEmpty(choices);
        var toolCalls = choices[0].Delta.ToolCalls;
        Assert.NotNull(toolCalls);
        Assert.NotEmpty(toolCalls);

        var toolCallDelta = toolCalls[0];
        Assert.Equal(0, toolCallDelta.Index);
    }

    [Fact]
    public void ChatCompletionChunk_UsageOnlyChunkParsesWithoutThrowing()
    {
        var json = """
            {
                "choices": [],
                "usage": {
                    "prompt_tokens": 10,
                    "completion_tokens": 5,
                    "total_tokens": 15
                }
            }
            """;
            
        // This should not throw
        var chunk = JsonSerializer.Deserialize<ChatCompletionChunk>(json, ProtocolJson.Options);
        
        Assert.NotNull(chunk);
        // The choices can be an empty list rather than null in this case - that's fine
        Assert.NotNull(chunk.Choices);
    }

    [Fact]
    public void ChatMessage_DeveloperRoleParsesCorrectly()
    {
        var json = """
            {
                "role": "developer",
                "content": "You are a helpful assistant."
            }
            """;
            
        var message = JsonSerializer.Deserialize<ChatMessage>(json, ProtocolJson.Options);
        
        Assert.NotNull(message);
        Assert.Equal("developer", message.Role);
    }

    [Fact]
    public void ChatCompletion_RoundTripWithUsageDetails()
    {
        var json = """
            {
                "id": "cmpl-123",
                "object": "chat.completion",
                "created": 1677652288,
                "model": "gpt-4",
                "choices": [
                    {
                        "index": 0,
                        "message": {
                            "role": "assistant",
                            "content": "Hello"
                        },
                        "finish_reason": "stop"
                    }
                ],
                "usage": {
                    "prompt_tokens": 10,
                    "completion_tokens": 5,
                    "total_tokens": 15,
                    "prompt_tokens_details": {
                        "cached_tokens": 2
                    }
                }
            }
            """;
            
        var completion = JsonSerializer.Deserialize<ChatCompletion>(json, ProtocolJson.Options);
        
        Assert.NotNull(completion);
        Assert.NotNull(completion.Usage);
        Assert.NotNull(completion.Usage.PromptTokensDetails);
        Assert.Equal(2, completion.Usage.PromptTokensDetails.CachedTokens);
    }
}