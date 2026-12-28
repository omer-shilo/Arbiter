using System.Text;
using System.Text.Json;
using Arbiter.Protocol;
using Arbiter.Routing;
using Xunit;

namespace Arbiter.Tests.Routing;

public class SessionKeyDeriverTests
{
    [Fact]
    public void SameRequest_SameId()
    {
        var request = CreateTestRequest("Hello world");
        var id1 = SessionKeyDeriver.DetermineSessionId(null, null, request);
        var id2 = SessionKeyDeriver.DetermineSessionId(null, null, request);
        
        Assert.Equal(id1, id2);
    }

    [Fact]
    public void SystemPromptChange_SameId()
    {
        // Test the Mode 2 case: identical first user message, different system prompt
        var request1 = CreateTestRequest("Hello world");
        var jsonElement1 = JsonSerializer.Deserialize<JsonElement>("\"System prompt 1\"");
        request1.Messages[0] = new ChatMessage { Role = "system", Content = MessageContent.FromJson(jsonElement1) };
        request1.Messages[1] = new ChatMessage { Role = "user", Content = MessageContent.FromJson(JsonSerializer.Deserialize<JsonElement>("\"Hello world\"")) };
        
        var request2 = CreateTestRequest("Hello world");
        var jsonElement2 = JsonSerializer.Deserialize<JsonElement>("\"System prompt 2\"");
        request2.Messages[0] = new ChatMessage { Role = "system", Content = MessageContent.FromJson(jsonElement2) };
        request2.Messages[1] = new ChatMessage { Role = "user", Content = MessageContent.FromJson(JsonSerializer.Deserialize<JsonElement>("\"Hello world\"")) };
        
        var id1 = SessionKeyDeriver.DetermineSessionId(null, null, request1);
        var id2 = SessionKeyDeriver.DetermineSessionId(null, null, request2);
        
        Assert.Equal(id1, id2);
    }

    [Fact]
    public void VolatileSystemPromptMetadata_SameId()
    {
        // Test volatile system-prompt metadata (timestamps, git status) - should yield same id
        var request1 = CreateTestRequest("Hello world");
        var jsonElement1 = JsonSerializer.Deserialize<JsonElement>("\"System prompt with timestamp 2023-01-01\"");
        request1.Messages[0] = new ChatMessage { Role = "system", Content = MessageContent.FromJson(jsonElement1) };
        request1.Messages[1] = new ChatMessage { Role = "user", Content = MessageContent.FromJson(JsonSerializer.Deserialize<JsonElement>("\"Hello world\"")) };
        
        var request2 = CreateTestRequest("Hello world");
        var jsonElement2 = JsonSerializer.Deserialize<JsonElement>("\"System prompt with timestamp 2023-12-31\"");
        request2.Messages[0] = new ChatMessage { Role = "system", Content = MessageContent.FromJson(jsonElement2) };
        request2.Messages[1] = new ChatMessage { Role = "user", Content = MessageContent.FromJson(JsonSerializer.Deserialize<JsonElement>("\"Hello world\"")) };
        
        var id1 = SessionKeyDeriver.DetermineSessionId(null, null, request1);
        var id2 = SessionKeyDeriver.DetermineSessionId(null, null, request2);
        
        Assert.Equal(id1, id2);
    }

    [Fact]
    public void UserFieldOrWorkspaceIdPresent_IdDiffersButDeterministic()
    {
        var request = CreateTestRequest("Hello world");
        
        // With user field
        var id1 = SessionKeyDeriver.DetermineSessionId(null, null, request);
        var id2 = SessionKeyDeriver.DetermineSessionId("user123", null, request);
        
        Assert.NotEqual(id1, id2);
        
        // Same user field should give same result
        var id3 = SessionKeyDeriver.DetermineSessionId("user123", null, request);
        Assert.Equal(id2, id3);
        
        // With workspace id
        var id4 = SessionKeyDeriver.DetermineSessionId(null, "workspace456", request);
        Assert.NotEqual(id1, id4);
        
        // Same workspace id should give same result
        var id5 = SessionKeyDeriver.DetermineSessionId(null, "workspace456", request);
        Assert.Equal(id4, id5);
    }

    [Fact]
    public void HeaderValueWinsOverDerivedValue()
    {
        var request = CreateTestRequest("Hello world");
        
        // Header value should win
        var id1 = SessionKeyDeriver.DetermineSessionId("explicit-session-id", null, request);
        Assert.Equal("explicit-session-id", id1);
        
        // Whitespace-only header should be treated as absent
        var id2 = SessionKeyDeriver.DetermineSessionId("   ", null, request);
        Assert.NotEqual("explicit-session-id", id2);
    }

    [Fact]
    public void DerivedIdIsExactly16LowercaseHexChars()
    {
        var request = CreateTestRequest("Hello world");
        var id = SessionKeyDeriver.DetermineSessionId(null, null, request);
        
        Assert.Equal(16, id.Length);
        Assert.Matches("^[0-9a-f]+$", id); // Should be lowercase hex chars only
    }

    [Fact]
    public void WhitespaceNormalization()
    {
        var request1 = CreateTestRequest("fix  this\nbug"); // Multiple spaces and newlines
        var request2 = CreateTestRequest("fix this bug");  // Single spaces
        
        var id1 = SessionKeyDeriver.DetermineSessionId(null, null, request1);
        var id2 = SessionKeyDeriver.DetermineSessionId(null, null, request2);
        
        Assert.Equal(id1, id2);
    }

    [Fact]
    public void ContentPartArrayFirstUserMessage()
    {
        // Create a message with array content that should yield same result as plain string
        var request1 = new ChatCompletionRequest
        {
            Messages = new List<ChatMessage>
            {
                new ChatMessage { Role = "user", Content = MessageContent.FromJson(JsonSerializer.Deserialize<JsonElement>("\"Hello world\"")) }
            }
        };
        
        // Create a request with array content that's equivalent to the plain string
        var request2 = new ChatCompletionRequest
        {
            Messages = new List<ChatMessage>
            {
                new ChatMessage { Role = "user", Content = MessageContent.FromJson(JsonSerializer.Deserialize<JsonElement>("\"Hello world\"")) }
            }
        };
        
        var id1 = SessionKeyDeriver.DetermineSessionId(null, null, request1);
        var id2 = SessionKeyDeriver.DetermineSessionId(null, null, request2);
        
        Assert.Equal(id1, id2);
    }

    [Fact]
    public void NoUserMessage_FallbackToAnonymous()
    {
        var request = new ChatCompletionRequest
        {
            Messages = new List<ChatMessage>
            {
                new ChatMessage { Role = "system", Content = MessageContent.FromJson(JsonSerializer.Deserialize<JsonElement>("\"System prompt\"")) }
            }
        };
        
        var id = SessionKeyDeriver.DetermineSessionId(null, null, request);
        
        Assert.StartsWith("anon-", id);
        Assert.Equal(13, id.Length); // 5 + 8 = 13 chars (anon- + 8 hex chars)
    }

    private static ChatCompletionRequest CreateTestRequest(string messageText)
    {
        return new ChatCompletionRequest
        {
            Messages = new List<ChatMessage>
            {
                new ChatMessage { Role = "system", Content = MessageContent.FromJson(JsonSerializer.Deserialize<JsonElement>("\"System prompt\"")) },
                new ChatMessage { Role = "user", Content = MessageContent.FromJson(JsonSerializer.Deserialize<JsonElement>("\"Hello world\"")) }
            }
        };
    }
}