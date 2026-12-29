using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Arbiter.Protocol;
using Arbiter.State;

namespace Arbiter.Routing.Stage2;

/// <summary>Compact, structured view of the session for the System One decision model.</summary>
public sealed record StateSummary
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    [JsonPropertyName("prompt_snippet")]
    public string PromptSnippet { get; init; } = string.Empty;

    [JsonPropertyName("file_count")]
    public int FileCount { get; init; }

    [JsonPropertyName("token_count")]
    public int TokenCount { get; init; }

    [JsonPropertyName("tool_count")]
    public int ToolCount { get; init; }

    [JsonPropertyName("languages")]
    public string[] Languages { get; init; } = Array.Empty<string>();

    [JsonPropertyName("phase")]
    public string Phase { get; init; } = string.Empty;

    [JsonPropertyName("turn_count")]
    public int TurnCount { get; init; }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);
}

/// <summary>
/// Builds the compact state summary sent to System One. Never includes full conversation history;
/// the serialized summary is contractually under 1,500 estimated tokens.
/// </summary>
public static class StateSummaryBuilder
{
    public const int MaxPromptSnippetChars = 800;
    public const int MaxSummaryTokens = 1500;
    private const int MaxLanguages = 32;

    private static readonly Regex FilePathPattern = new(
        @"(?<![\w./\\-])(?:[A-Za-z]:[/\\]?)?(?:[\w.-]+[/\\])*[\w-]+\.[A-Za-z][A-Za-z0-9]{0,9}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Dictionary<string, string> ExtensionLanguages =
        new(StringComparer.OrdinalIgnoreCase)
        {
            [".cs"] = "C#",
            [".csx"] = "C#",
            [".fs"] = "F#",
            [".vb"] = "Visual Basic",
            [".ts"] = "TypeScript",
            [".tsx"] = "TypeScript",
            [".mts"] = "TypeScript",
            [".cts"] = "TypeScript",
            [".js"] = "JavaScript",
            [".jsx"] = "JavaScript",
            [".mjs"] = "JavaScript",
            [".cjs"] = "JavaScript",
            [".py"] = "Python",
            [".pyi"] = "Python",
            [".go"] = "Go",
            [".rs"] = "Rust",
            [".java"] = "Java",
            [".kt"] = "Kotlin",
            [".kts"] = "Kotlin",
            [".rb"] = "Ruby",
            [".php"] = "PHP",
            [".c"] = "C",
            [".h"] = "C",
            [".cc"] = "C++",
            [".cpp"] = "C++",
            [".cxx"] = "C++",
            [".hpp"] = "C++",
            [".hh"] = "C++",
            [".swift"] = "Swift",
            [".scala"] = "Scala",
            [".dart"] = "Dart",
            [".lua"] = "Lua",
            [".r"] = "R",
            [".sh"] = "Shell",
            [".bash"] = "Shell",
            [".zsh"] = "Shell",
            [".ps1"] = "PowerShell",
            [".sql"] = "SQL",
            [".html"] = "HTML",
            [".htm"] = "HTML",
            [".css"] = "CSS",
            [".scss"] = "CSS",
            [".sass"] = "CSS",
            [".less"] = "CSS",
            [".json"] = "JSON",
            [".jsonc"] = "JSON",
            [".yaml"] = "YAML",
            [".yml"] = "YAML",
            [".toml"] = "TOML",
            [".xml"] = "XML",
            [".csproj"] = "MSBuild",
            [".props"] = "MSBuild",
            [".targets"] = "MSBuild",
            [".sln"] = "MSBuild",
            [".slnx"] = "MSBuild",
            [".md"] = "Markdown",
            [".mdx"] = "Markdown",
            [".dockerfile"] = "Dockerfile",
            [".proto"] = "Protocol Buffers",
            [".graphql"] = "GraphQL",
            [".vue"] = "Vue",
            [".svelte"] = "Svelte"
        };

    public static StateSummary Build(ChatCompletionRequest request, SessionState state)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(state);

        var messages = request.Messages ?? new List<ChatMessage>();
        var latestUserText = string.Empty;
        var conversationText = new System.Text.StringBuilder();
        var filePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var toolCount = 0;

        foreach (var message in messages)
        {
            var text = message.Content?.ExtractText() ?? string.Empty;
            if (text.Length > 0)
            {
                if (conversationText.Length > 0)
                {
                    conversationText.Append('\n');
                }

                conversationText.Append(text);
            }

            CollectFilePaths(text, filePaths);

            if (message.ToolCalls is { Count: > 0 } toolCalls)
            {
                toolCount += toolCalls.Count;
                foreach (var toolCall in toolCalls)
                {
                    var arguments = toolCall.Function?.Arguments ?? string.Empty;
                    if (arguments.Length > 0)
                    {
                        if (conversationText.Length > 0)
                        {
                            conversationText.Append('\n');
                        }

                        conversationText.Append(arguments);
                    }

                    CollectFilePaths(arguments, filePaths);
                }
            }

            if (string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase))
            {
                latestUserText = text;
            }
        }

        var snippet = latestUserText.Length <= MaxPromptSnippetChars
            ? latestUserText
            : latestUserText[..MaxPromptSnippetChars];

        var languages = filePaths
            .Select(GetLanguage)
            .Where(language => language is not null)
            .Select(language => language!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(language => language, StringComparer.OrdinalIgnoreCase)
            .Take(MaxLanguages)
            .ToArray();

        var summary = new StateSummary
        {
            PromptSnippet = snippet,
            FileCount = filePaths.Count,
            TokenCount = TokenEstimator.Estimate(conversationText.ToString()),
            ToolCount = toolCount,
            Languages = languages,
            Phase = state.Phase.ToString(),
            TurnCount = state.TurnCount
        };

        // The cap is contractual: shrink the snippet if an unusual path/language set pushes it over.
        while (snippet.Length > 0 && TokenEstimator.Estimate(summary.ToJson()) >= MaxSummaryTokens)
        {
            snippet = snippet[..(snippet.Length / 2)];
            summary = summary with { PromptSnippet = snippet };
        }

        return summary;
    }

    private static void CollectFilePaths(string text, HashSet<string> filePaths)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        foreach (Match match in FilePathPattern.Matches(text))
        {
            var path = NormalizeFilePath(match.Value);
            if (path is not null)
            {
                filePaths.Add(path);
            }
        }
    }

    private static string? NormalizeFilePath(string candidate)
    {
        var value = candidate.Trim().Trim('"', '\'', '`');
        if (value.Length == 0 || value.Contains("://", StringComparison.Ordinal))
        {
            return null;
        }

        var normalized = value.Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        var extension = Path.GetExtension(normalized);
        if (extension.Length < 2 || !char.IsLetter(extension[1]))
        {
            return null;
        }

        var hasSeparator = normalized.Contains('/');
        if (!hasSeparator && !ExtensionLanguages.ContainsKey(extension))
        {
            // Bare tokens such as "e.g" or "v1.0" are not file paths; only accept a bare
            // filename when its extension is a recognized language/file type.
            return null;
        }

        return normalized;
    }

    private static string? GetLanguage(string filePath)
    {
        var extension = Path.GetExtension(filePath);
        if (string.IsNullOrEmpty(extension))
        {
            return null;
        }

        return ExtensionLanguages.TryGetValue(extension, out var language)
            ? language
            : extension[1..].ToLowerInvariant();
    }
}
