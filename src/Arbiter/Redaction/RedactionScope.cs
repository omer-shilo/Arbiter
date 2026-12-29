using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Text.RegularExpressions;

namespace Arbiter.Redaction;

/// <summary>
/// Per-session accumulator of redaction maps across turns. In-memory and unbounded in v1
/// (a future version should add TTL/eviction).
/// </summary>
public sealed class RedactionScope
{
    private sealed class SessionEntry
    {
        public readonly object Gate = new();
        public readonly Dictionary<string, string> Placeholders = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> SecretToPlaceholder = new(StringComparer.Ordinal);
        public int NextIndex = 1;
    }

    private readonly ConcurrentDictionary<string, SessionEntry> _sessions = new(StringComparer.Ordinal);

    /// <summary>
    /// Accumulates a turn's <see cref="RedactionResult"/> into the session map. If a placeholder
    /// collides with one from an earlier turn, the incoming placeholder is renumbered in both its
    /// text and map so earlier turns' mappings stay intact. Returns the normalized result for this
    /// turn (use <see cref="GetPlaceholders"/> or <see cref="Rehydrate"/> for the full session map).
    /// </summary>
    public RedactionResult Add(string sessionId, RedactionResult result)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        ArgumentNullException.ThrowIfNull(result);

        var entry = _sessions.GetOrAdd(sessionId, _ => new SessionEntry());
        lock (entry.Gate)
        {
            var rewrites = new Dictionary<string, string>(StringComparer.Ordinal);
            var normalizedPlaceholders = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var (placeholder, secret) in result.Placeholders
                         .OrderBy(pair => ParsePlaceholderIndex(pair.Key))
                         .ThenBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (entry.SecretToPlaceholder.TryGetValue(secret, out var existingPlaceholder))
                {
                    if (!string.Equals(existingPlaceholder, placeholder, StringComparison.Ordinal))
                        rewrites[placeholder] = existingPlaceholder;
                    normalizedPlaceholders[existingPlaceholder] = secret;
                    continue;
                }

                string assigned;
                if (!entry.Placeholders.ContainsKey(placeholder))
                {
                    assigned = placeholder;
                    entry.NextIndex = Math.Max(entry.NextIndex, ParsePlaceholderIndex(placeholder) + 1);
                }
                else
                {
                    assigned = AllocatePlaceholder(entry);
                }

                entry.Placeholders[assigned] = secret;
                entry.SecretToPlaceholder[secret] = assigned;
                normalizedPlaceholders[assigned] = secret;
                if (!string.Equals(assigned, placeholder, StringComparison.Ordinal))
                    rewrites[placeholder] = assigned;
            }

            var redacted = rewrites.Count == 0
                ? result.Redacted
                : RewritePlaceholders(result.Redacted, rewrites);

            return new RedactionResult(redacted, normalizedPlaceholders);
        }
    }

    /// <summary>Returns a snapshot of all placeholders accumulated for the session.</summary>
    public IReadOnlyDictionary<string, string> GetPlaceholders(string sessionId)
    {
        ArgumentNullException.ThrowIfNull(sessionId);

        if (!_sessions.TryGetValue(sessionId, out var entry))
            return new ReadOnlyDictionary<string, string>(new Dictionary<string, string>());

        lock (entry.Gate)
        {
            return new ReadOnlyDictionary<string, string>(
                new Dictionary<string, string>(entry.Placeholders, StringComparer.Ordinal));
        }
    }

    /// <summary>Rehydrates text against every secret accumulated for the session.</summary>
    public string Rehydrate(string sessionId, string text)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        ArgumentNullException.ThrowIfNull(text);

        var placeholders = GetPlaceholders(sessionId);
        return SecretRehydrator.Rehydrate(text, new RedactionResult(string.Empty, placeholders));
    }

    /// <summary>Creates a streaming rehydrator seeded with the session's accumulated secrets.</summary>
    public StreamRehydrator CreateStreamRehydrator(string sessionId)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        return new StreamRehydrator(GetPlaceholders(sessionId));
    }

    private static string AllocatePlaceholder(SessionEntry entry)
    {
        string placeholder;
        do
        {
            placeholder = $"__SECRET_{entry.NextIndex:D2}__";
            entry.NextIndex++;
        } while (entry.Placeholders.ContainsKey(placeholder));
        return placeholder;
    }

    private static int ParsePlaceholderIndex(string placeholder)
    {
        var match = Regex.Match(placeholder, @"^__SECRET_(\d+)__$");
        return match.Success && int.TryParse(match.Groups[1].Value, out var index) ? index : int.MaxValue;
    }

    private static string RewritePlaceholders(string text, IReadOnlyDictionary<string, string> rewrites)
    {
        if (text.Length == 0)
            return text;

        return SecretRehydrator.PlaceholderPattern.Replace(text, match =>
            rewrites.TryGetValue(match.Value, out var replacement) ? replacement : match.Value);
    }
}
