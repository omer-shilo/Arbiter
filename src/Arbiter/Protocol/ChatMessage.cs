using System.Text.Json;
using System.Text.Json.Serialization;

namespace Arbiter.Protocol;

public class ChatMessage
{
    [JsonPropertyName("role")]
    public string Role { get; set; } = string.Empty;

    [JsonPropertyName("content")]
    [JsonConverter(typeof(MessageContentConverter))]
    public MessageContent? Content { get; set; }

    [JsonPropertyName("tool_calls")]
    public List<ChatToolCall>? ToolCalls { get; set; }

    [JsonPropertyName("tool_call_id")]
    public string? ToolCallId { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonExtensionData]
    public IDictionary<string, JsonElement> Extra { get; set; } = new Dictionary<string, JsonElement>();

    /// <summary>
    /// Copies this message, optionally replacing <paramref name="content"/> and
    /// <paramref name="toolCalls"/>. Passing null keeps the original value.
    /// </summary>
    public ChatMessage Clone(
        MessageContent? content = null,
        List<ChatToolCall>? toolCalls = null)
    {
        return new ChatMessage
        {
            Role = Role,
            Content = content ?? Content,
            ToolCalls = toolCalls ?? ToolCalls,
            ToolCallId = ToolCallId,
            Name = Name,
            Extra = new Dictionary<string, JsonElement>(Extra)
        };
    }
}