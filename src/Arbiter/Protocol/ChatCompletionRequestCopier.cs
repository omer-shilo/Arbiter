using System.Text.Json;

namespace Arbiter.Protocol;

/// <summary>Creates shallow request copies so pipeline steps never mutate earlier request objects.</summary>
public static class ChatCompletionRequestCopier
{
    public static ChatCompletionRequest CopyWithMessages(
        ChatCompletionRequest source, List<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(messages);

        var copy = CopyBase(source);
        copy.Messages = messages;
        copy.Tools = source.Tools is null ? null : new List<ChatTool>(source.Tools);
        return copy;
    }

    public static ChatCompletionRequest CopyWithTools(
        ChatCompletionRequest source, List<ChatTool>? tools)
    {
        ArgumentNullException.ThrowIfNull(source);

        var copy = CopyBase(source);
        copy.Messages = source.Messages is null
            ? new List<ChatMessage>()
            : new List<ChatMessage>(source.Messages);
        copy.Tools = tools is null ? null : new List<ChatTool>(tools);
        return copy;
    }

    private static ChatCompletionRequest CopyBase(ChatCompletionRequest source) => new()
    {
        Model = source.Model,
        Messages = source.Messages ?? new List<ChatMessage>(),
        Tools = source.Tools is null ? null : new List<ChatTool>(source.Tools),
        ToolChoice = source.ToolChoice,
        Stream = source.Stream,
        StreamOptions = source.StreamOptions,
        MaxTokens = source.MaxTokens,
        Temperature = source.Temperature,
        User = source.User,
        Extra = new Dictionary<string, JsonElement>(source.Extra)
    };
}
