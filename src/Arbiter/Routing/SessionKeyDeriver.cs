using System.Security.Cryptography;
using System.Text;
using Arbiter.Protocol;

namespace Arbiter.Routing;

public static class SessionKeyDeriver
{
    private static readonly char[] WhitespaceChars = [' ', '\t', '\n', '\r'];

    // sessionIdHeader: raw X-Session-Id (null/empty ⇒ derive).
    // workspaceIdHeader: raw X-Workspace-Id (optional stable client/workspace identifier).
    public static string DetermineSessionId(
        string? sessionIdHeader, string? workspaceIdHeader, ChatCompletionRequest request)
    {
        // If sessionIdHeader is non-whitespace, use it trimmed. It always wins.
        if (!string.IsNullOrWhiteSpace(sessionIdHeader))
        {
            return sessionIdHeader.Trim();
        }

        // Find the first user message
        var firstUserMessage = GetFirstUserMessage(request);
        
        // If there's no user message at all, fall back to anonymous session
        if (firstUserMessage == null || firstUserMessage.Value.IsNull)
        {
            return "anon-" + Guid.NewGuid().ToString("N")[..8];
        }

        // Determine prefix: the request's user field if non-blank, else workspaceIdHeader if non-blank, else ""
        var prefix = !string.IsNullOrWhiteSpace(request.User)
            ? request.User.Trim()
            : !string.IsNullOrWhiteSpace(workspaceIdHeader)
                ? workspaceIdHeader.Trim()
                : "";

        // Hash input = prefix + "\n" + normalizedFirstUserMessage
        var normalizedFirstUserMessage = NormalizeMessageContent(firstUserMessage.Value);
        var hashInput = $"{prefix}\n{normalizedFirstUserMessage}";

        // SHA-256 → first 16 hex characters (lowercase)
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(hashInput));
        return Convert.ToHexStringLower(hashBytes)[..16];
    }

    private static MessageContent? GetFirstUserMessage(ChatCompletionRequest request)
    {
        if (request.Messages == null)
            return null;

        foreach (var message in request.Messages)
        {
            if (message.Role == "user")
            {
                return message.Content;
            }
        }

        return null;
    }

    private static string NormalizeMessageContent(MessageContent content)
    {
        if (content.IsNull)
            return string.Empty;
            
        var text = content.ExtractText();
        // Collapse internal whitespace runs to single spaces
        return string.Join(" ", text.Split(WhitespaceChars, StringSplitOptions.RemoveEmptyEntries));
    }
}