namespace Arbiter.Protocol;

public static class ConversationExtensions
{
    /// <summary>Returns the text of the last message whose role is "user", or null when absent.</summary>
    public static string? FindLatestUserText(this IReadOnlyList<ChatMessage>? messages)
    {
        if (messages is null)
        {
            return null;
        }

        for (var i = messages.Count - 1; i >= 0; i--)
        {
            var message = messages[i];
            if (string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase))
            {
                return message.Content?.ExtractText();
            }
        }

        return null;
    }
}
