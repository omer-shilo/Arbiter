using System.Text;
using System.Text.Json;
using Arbiter.Protocol;

namespace Arbiter.Routing.Escalation;

/// <summary>
/// Blueprint §5 "Clean Handoff Compactor": builds a compact replacement history
/// for the cloud frontier model by keeping the original system prompt, initial
/// user goal, pinned plan (if any), and one handoff block; every failed
/// intermediate turn is dropped. Pure — the caller latches the session state.
/// </summary>
public sealed class HandoffCompactor
{
    public const int MaxHandoffTokens = 2000;
    public const int MaxFiles = 20;
    public const string NoneCaptured = "none captured";

    private static readonly HashSet<string> PathPropertyNames =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "path", "paths",
            "file", "files",
            "file_path", "file_paths", "filepath",
            "file_name", "filename",
            "target_file", "targetfile",
            "source_file", "sourcefile",
            "old_path", "oldpath",
            "new_path", "newpath",
            "relative_path", "relativepath",
            "absolute_path", "absolutepath"
        };

    public HandoffResult Compact(HandoffRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var files = ExtractFilesTouched(request.Messages);
        var hasError = !string.IsNullOrWhiteSpace(request.LatestError);
        var errorText = hasError ? request.LatestError! : NoneCaptured;
        var reason = request.Escalation.Kind.ToString();

        var block = BuildBlock(reason, files, errorText);
        if (TokenEstimator.Estimate(block) > MaxHandoffTokens)
        {
            block = TruncateToBudget(reason, files, errorText, hasError);
        }

        var messages = new List<ChatMessage>(4)
        {
            TextMessage("system", request.SystemPrompt),
            TextMessage("user", request.FirstUserMessage)
        };

        if (!string.IsNullOrWhiteSpace(request.State.PinnedPlanSummary))
        {
            messages.Add(TextMessage(
                "user",
                "Pinned plan from planning phase:\n" + request.State.PinnedPlanSummary));
        }

        messages.Add(TextMessage("user", block));

        return new HandoffResult
        {
            Messages = messages,
            HandoffBlock = block
        };
    }

    private static string TruncateToBudget(
        string reason,
        List<string> files,
        string errorText,
        bool hasError)
    {
        var error = errorText;
        var block = BuildBlock(reason, files, error);
        var maxChars = MaxHandoffTokens * 4;

        while (TokenEstimator.Estimate(block) > MaxHandoffTokens)
        {
            var excessChars = Math.Max(1, block.Length - maxChars);
            if (hasError && error.Length > 0)
            {
                var cut = Math.Min(excessChars, error.Length);
                error = error[cut..];
            }
            else if (files.Count > 0)
            {
                files.RemoveAt(files.Count - 1);
            }
            else
            {
                break;
            }

            block = BuildBlock(reason, files, error);
        }

        return block;
    }

    private static string BuildBlock(string reason, List<string> files, string errorText)
    {
        var filesText = files.Count == 0 ? NoneCaptured : string.Join(", ", files);
        var builder = new StringBuilder();
        builder.Append("[Arbiter escalation: ").Append(reason).Append("]\n");
        builder.Append("Files touched: ").Append(filesText).Append('\n');
        builder.Append("Latest failing error: ").Append(errorText).Append('\n');
        builder.Append("Request: continue from this point using a cloud frontier model.");
        return builder.ToString();
    }

    private static ChatMessage TextMessage(string role, string text) => new()
    {
        Role = role,
        Content = MessageContent.FromText(text)
    };

    private static List<string> ExtractFilesTouched(IReadOnlyList<ChatMessage>? messages)
    {
        var files = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (messages is null)
        {
            return files;
        }

        foreach (var message in messages)
        {
            if (message.ToolCalls is null)
            {
                continue;
            }

            foreach (var call in message.ToolCalls)
            {
                var arguments = call.Function?.Arguments;
                if (string.IsNullOrWhiteSpace(arguments))
                {
                    continue;
                }

                try
                {
                    using var document = JsonDocument.Parse(arguments);
                    CollectPaths(document.RootElement, files, seen);
                }
                catch (JsonException)
                {
                    // Malformed arguments still escalate, but carry no parseable file paths.
                }

                if (files.Count >= MaxFiles)
                {
                    return files;
                }
            }
        }

        return files;
    }

    private static void CollectPaths(
        JsonElement element,
        List<string> files,
        HashSet<string> seen)
    {
        if (files.Count >= MaxFiles)
        {
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (PathPropertyNames.Contains(property.Name))
                    {
                        AddPathValues(property.Value, files, seen);
                    }

                    if (files.Count >= MaxFiles)
                    {
                        return;
                    }

                    if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        CollectPaths(property.Value, files, seen);
                    }
                }

                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectPaths(item, files, seen);
                }

                break;
        }
    }

    private static void AddPathValues(
        JsonElement value,
        List<string> files,
        HashSet<string> seen)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            var path = value.GetString()?.Trim();
            if (!string.IsNullOrEmpty(path) && seen.Add(path))
            {
                files.Add(path);
            }

            return;
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var path = item.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(path) && seen.Add(path))
                    {
                        files.Add(path);
                    }
                }
            }
        }
    }
}
