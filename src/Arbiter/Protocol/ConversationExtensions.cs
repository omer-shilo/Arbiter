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

    /// <summary>Returns the text of the first message whose role is "system", or null when absent.</summary>
    public static string? FindFirstSystemText(this IReadOnlyList<ChatMessage>? messages)
        => FindFirstText(messages, "system");

    /// <summary>Returns the text of the first message whose role is "user", or null when absent.</summary>
    public static string? FindFirstUserText(this IReadOnlyList<ChatMessage>? messages)
        => FindFirstText(messages, "user");

    private static string? FindFirstText(IReadOnlyList<ChatMessage>? messages, string role)
    {
        if (messages is null)
        {
            return null;
        }

        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            if (string.Equals(message.Role, role, StringComparison.OrdinalIgnoreCase))
            {
                return message.Content?.ExtractText();
            }
        }

        return null;
    }
}
