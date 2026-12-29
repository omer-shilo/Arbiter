using System.Text.RegularExpressions;
using Arbiter.Config;
using Arbiter.Protocol;
using Arbiter.State;
using Microsoft.Extensions.Logging;

namespace Arbiter.Tools;

/// <summary>
/// Deterministic keyword-based MCP tool pruner with destructive-tool policy and cloud pinning.
/// Pure function of its inputs and options, except for pinning <c>state.PinnedToolNames</c> on
/// the first latched prune.
/// </summary>
public sealed class ToolPruner
{
    private const double VerbatimNameBoost = 10.0;
    private const double VerbatimPathBoost = 5.0;

    private static readonly Regex CamelBoundaryRegex = new(
        @"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])",
        RegexOptions.Compiled);

    private static readonly Regex TokenSeparatorRegex = new(
        @"[^A-Za-z0-9]+",
        RegexOptions.Compiled);

    private static readonly Regex PathWithSeparatorRegex = new(
        @"[A-Za-z0-9_.\-]+(?:[\\/][A-Za-z0-9_.\-]+)+",
        RegexOptions.Compiled);

    private static readonly Regex FilePathRegex = new(
        @"\b[A-Za-z0-9_\-]+\.(?:cs|csproj|sln|slnx|ts|tsx|js|jsx|json|md|py|go|java|rb|rs|yaml|yml|toml|sql|html|css|xml|sh|txt|cfg|ini|env|lock)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly GatewayOptions _options;
    private readonly ILogger<ToolPruner>? _logger;

    public ToolPruner(GatewayOptions options, ILogger<ToolPruner>? logger = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger;
    }

    public PruningResult Prune(List<ChatTool>? tools, List<ChatMessage> messages, SessionState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        messages ??= new List<ChatMessage>();

        if (tools is null || tools.Count == 0)
        {
            return new PruningResult
            {
                Selected = tools is null ? new List<ChatTool>() : new List<ChatTool>(tools)
            };
        }

        if (state.CloudLatched)
        {
            if (state.PinnedToolNames is null || state.PinnedToolNames.Count == 0)
            {
                var fresh = PruneFresh(tools, messages, state);
                state.PinnedToolNames = fresh.Selected
                    .Select(t => t.Function.Name)
                    .ToList();
                return fresh;
            }

            return PrunePinned(tools, messages, state);
        }

        return PruneFresh(tools, messages, state);
    }

    private PruningResult PruneFresh(List<ChatTool> tools, List<ChatMessage> messages, SessionState state)
    {
        var blockedFlags = new bool[tools.Count];
        var selectedFlags = new bool[tools.Count];
        var destructiveNames = BuildDestructiveSet();
        var blockDestructive = IsDestructiveBlocked();
        var maxTools = Math.Max(0, _options.Limits.MaxToolsPerTurn);

        var continuityNames = GetContinuityToolNames(messages);
        var continuitySet = new HashSet<string>(continuityNames, StringComparer.OrdinalIgnoreCase);

        var context = BuildContext(messages);

        // Continuity tools are force-included and occupy part of the cap.
        var forcedIndices = new List<int>();
        for (var i = 0; i < tools.Count; i++)
        {
            if (IsBlocked(tools[i], destructiveNames, blockDestructive))
            {
                blockedFlags[i] = true;
                continue;
            }

            if (continuitySet.Contains(tools[i].Function.Name))
            {
                forcedIndices.Add(i);
                selectedFlags[i] = true;
            }
        }

        var candidates = new List<ScoredTool>();
        for (var i = 0; i < tools.Count; i++)
        {
            if (blockedFlags[i] || selectedFlags[i])
            {
                continue;
            }

            var score = ScoreTool(tools[i], context);
            candidates.Add(new ScoredTool(i, tools[i], score));
        }

        candidates.Sort((a, b) =>
        {
            var scoreComparison = b.Score.CompareTo(a.Score);
            return scoreComparison != 0 ? scoreComparison : a.Index.CompareTo(b.Index);
        });

        var remainingSlots = Math.Max(0, maxTools - forcedIndices.Count);
        var picked = 0;
        foreach (var candidate in candidates)
        {
            if (picked >= remainingSlots)
            {
                break;
            }

            selectedFlags[candidate.Index] = true;
            picked++;
        }

        return BuildResult(tools, selectedFlags, blockedFlags);
    }

    private PruningResult PrunePinned(List<ChatTool> tools, List<ChatMessage> messages, SessionState state)
    {
        var destructiveNames = BuildDestructiveSet();
        var blockDestructive = IsDestructiveBlocked();

        var blockedFlags = new bool[tools.Count];
        var selectedFlags = new bool[tools.Count];
        var availableByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < tools.Count; i++)
        {
            if (IsBlocked(tools[i], destructiveNames, blockDestructive))
            {
                blockedFlags[i] = true;
                continue;
            }

            var name = tools[i].Function.Name;
            if (!string.IsNullOrEmpty(name))
            {
                availableByName.TryAdd(name, i);
            }
        }

        var pinnedNames = new List<string>();
        var pinnedNameSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pinnedName in state.PinnedToolNames!)
        {
            if (!string.IsNullOrWhiteSpace(pinnedName) && pinnedNameSet.Add(pinnedName))
            {
                pinnedNames.Add(pinnedName);
            }
        }

        var selectedTools = new List<ChatTool>();
        var selectedNameSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var pinnedName in pinnedNames)
        {
            if (availableByName.TryGetValue(pinnedName, out var index) &&
                selectedFlags[index] == false &&
                selectedNameSet.Add(tools[index].Function.Name))
            {
                selectedFlags[index] = true;
                selectedTools.Add(tools[index]);
            }
        }

        // Strictly-required continuity exception: a collaboratively-used tool missing from the
        // pin may be appended, at the cost of invalidating the cloud prompt cache prefix.
        var appendedContinuity = new List<string>();
        var continuityNames = GetContinuityToolNames(messages);
        foreach (var continuityName in continuityNames)
        {
            if (pinnedNameSet.Contains(continuityName))
            {
                continue;
            }

            if (!availableByName.TryGetValue(continuityName, out var index))
            {
                continue;
            }

            if (selectedFlags[index] || !selectedNameSet.Add(tools[index].Function.Name))
            {
                continue;
            }

            selectedFlags[index] = true;
            selectedTools.Add(tools[index]);
            appendedContinuity.Add(continuityName);
        }

        if (appendedContinuity.Count > 0)
        {
            _logger?.LogWarning(
                "Pinned tool list missing continuity tool(s) {ToolNames}; appending and invalidating the cloud prompt cache prefix.",
                string.Join(", ", appendedContinuity));
        }

        var result = BuildResult(tools, selectedFlags, blockedFlags);
        result.Selected = selectedTools;
        return result;
    }

    private PruningResult BuildResult(List<ChatTool> tools, bool[] selectedFlags, bool[] blockedFlags)
    {
        var result = new PruningResult();
        for (var i = 0; i < tools.Count; i++)
        {
            var name = tools[i].Function.Name;
            if (selectedFlags[i])
            {
                result.Selected.Add(tools[i]);
            }
            else if (blockedFlags[i])
            {
                result.BlockedDestructive.Add(name);
            }
            else
            {
                result.Dropped.Add(name);
            }
        }

        return result;
    }

    private HashSet<string> BuildDestructiveSet()
    {
        var names = _options.Tools.DestructiveNames ?? Array.Empty<string>();
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            if (!string.IsNullOrWhiteSpace(name))
            {
                set.Add(name.Trim());
            }
        }

        return set;
    }

    private bool IsDestructiveBlocked()
    {
        // Fail safe: anything other than an explicit "allow" blocks destructive tools.
        return !string.Equals(
            _options.Tools.DestructivePolicy?.Trim(),
            "allow",
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsBlocked(ChatTool tool, HashSet<string> destructiveNames, bool blockDestructive)
    {
        return blockDestructive && destructiveNames.Contains(tool.Function.Name);
    }

    private List<string> GetContinuityToolNames(List<ChatMessage> messages)
    {
        // The "immediately preceding" assistant message is the last assistant message in history.
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            var message = messages[i];
            if (!string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var names = new List<string>();
            if (message.ToolCalls is not null)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var call in message.ToolCalls)
                {
                    var name = call.Function?.Name;
                    if (!string.IsNullOrWhiteSpace(name) && seen.Add(name))
                    {
                        names.Add(name);
                    }
                }
            }

            return names;
        }

        return new List<string>();
    }

    private static ContextInfo BuildContext(List<ChatMessage> messages)
    {
        var latestUserText = string.Empty;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (string.Equals(messages[i].Role, "user", StringComparison.OrdinalIgnoreCase))
            {
                latestUserText = ExtractText(messages[i]);
                break;
            }
        }

        var lastAssistantText = string.Empty;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (string.Equals(messages[i].Role, "assistant", StringComparison.OrdinalIgnoreCase))
            {
                lastAssistantText = ExtractText(messages[i]);
                break;
            }
        }

        var pathMentions = new List<string>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var message in messages)
        {
            foreach (var path in ExtractPaths(ExtractText(message)))
            {
                if (seenPaths.Add(path))
                {
                    pathMentions.Add(path);
                }
            }
        }

        var turnText = latestUserText + "\n" + lastAssistantText;
        var rawText = turnText + "\n" + string.Join("\n", pathMentions);

        var tokens = new HashSet<string>(Tokenize(turnText), StringComparer.Ordinal);
        foreach (var path in pathMentions)
        {
            tokens.Add(path.ToLowerInvariant());
            foreach (var token in Tokenize(path))
            {
                tokens.Add(token);
            }
        }

        return new ContextInfo(rawText, tokens, pathMentions);
    }

    private static double ScoreTool(ChatTool tool, ContextInfo context)
    {
        var name = tool.Function?.Name ?? string.Empty;
        var description = tool.Function?.Description ?? string.Empty;

        var toolTokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in Tokenize(name))
        {
            toolTokens.Add(token);
        }

        foreach (var token in Tokenize(description))
        {
            toolTokens.Add(token);
        }

        double score = 0;
        foreach (var token in toolTokens)
        {
            if (context.Tokens.Contains(token))
            {
                score += 1.0;
            }
        }

        if (ContainsVerbatim(context.RawText, name))
        {
            score += VerbatimNameBoost;
        }

        var toolText = name + " " + description;
        foreach (var path in context.Paths)
        {
            if (toolText.Contains(path, StringComparison.OrdinalIgnoreCase))
            {
                score += VerbatimPathBoost;
                break;
            }
        }

        foreach (var path in ExtractPaths(toolText))
        {
            if (context.RawText.Contains(path, StringComparison.OrdinalIgnoreCase))
            {
                score += VerbatimPathBoost;
                break;
            }
        }

        return score;
    }

    private static string ExtractText(ChatMessage message)
    {
        var parts = new List<string>();
        if (message.Content is { IsNull: false } content)
        {
            parts.Add(content.ExtractText());
        }

        if (message.ToolCalls is not null)
        {
            foreach (var call in message.ToolCalls)
            {
                var arguments = call.Function?.Arguments;
                if (!string.IsNullOrEmpty(arguments))
                {
                    parts.Add(arguments);
                }
            }
        }

        return string.Join("\n", parts);
    }

    private static List<string> ExtractPaths(string text)
    {
        var paths = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return paths;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in PathWithSeparatorRegex.Matches(text))
        {
            var value = TrimPath(match.Value);
            if (value.Length > 0 && seen.Add(value))
            {
                paths.Add(value);
            }
        }

        foreach (Match match in FilePathRegex.Matches(text))
        {
            var value = match.Value;
            if (value.Length > 0 && seen.Add(value))
            {
                paths.Add(value);
            }
        }

        return paths;
    }

    private static string TrimPath(string path)
    {
        return path.Trim('.', '/', '\\').Length > 0 ? path.TrimEnd('.', ',', ';', ':', ')', ']', '}') : string.Empty;
    }

    private static bool ContainsVerbatim(string text, string term)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(term))
        {
            return false;
        }

        var pattern = @"(?<![A-Za-z0-9_])" + Regex.Escape(term) + @"(?![A-Za-z0-9_])";
        return Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase);
    }

    private static List<string> Tokenize(string? text)
    {
        var tokens = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return tokens;
        }

        var spaced = CamelBoundaryRegex.Replace(text, " ");
        foreach (var part in TokenSeparatorRegex.Split(spaced))
        {
            if (part.Length >= 2)
            {
                tokens.Add(part.ToLowerInvariant());
            }
        }

        return tokens;
    }

    private readonly record struct ScoredTool(int Index, ChatTool Tool, double Score);

    private sealed record ContextInfo(string RawText, HashSet<string> Tokens, List<string> Paths);
}
