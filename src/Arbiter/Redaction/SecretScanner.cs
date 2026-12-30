using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Arbiter.Protocol;

namespace Arbiter.Redaction;

/// <summary>
/// Deterministic pre-egress secret scanner. Replaces recognized secrets with session-scoped
/// placeholders (<c>__SECRET_01__</c>, <c>__SECRET_02__</c>, ...) in first-seen order.
/// </summary>
public sealed class SecretScanner
{
    private const int EntropyMinLength = 20;
    private const int EntropyMinSymbolFreeLength = 24;
    private const double EntropyMinBitsPerChar = 4.0;

    // Ordered named regex rules. Earlier rules win when spans overlap (e.g. Anthropic before OpenAI).
    private static readonly (string Name, Regex Pattern)[] RegexRules =
    {
        ("anthropic_key", new Regex(@"\bsk-ant-[A-Za-z0-9_\-]{16,}", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))),
        ("openai_key", new Regex(@"\bsk-(?!ant-)[A-Za-z0-9_\-]{16,}", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))),
        ("aws_access_key", new Regex(@"\bAKIA[0-9A-Z]{16}\b", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))),
        ("jwt", new Regex(@"\beyJ[A-Za-z0-9_\-]*\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))),
        ("connection_string", new Regex(@"(?i)\b(?:Server|Data Source)\s*=\s*[^\r\n]*?;\s*Password\s*=\s*(?:""[^""]*""|[^\s;\r\n]+);?", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))),
        ("connection_uri", new Regex(@"(?i)\b(?:postgres(?:ql)?|mysql|mongodb(?:\+srv)?)://[^\s:/@]+:[^\s@/]+@[^\s'""<>]+", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))),
        ("github_token", new Regex(@"\b(?:ghp|github_pat)_[A-Za-z0-9_]{20,}\b", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))),
        ("slack_token", new Regex(@"\bxox[baprs]-[A-Za-z0-9\-]+", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))),
    };

    // Candidate high-entropy tokens: ASCII token characters, at least 20 chars long.
    // Starts with an alphanumeric so labels like "key=..." do not become part of the candidate;
    // "=" is only accepted as trailing base64 padding.
    private static readonly Regex CandidateTokenPattern = new(
        @"[A-Za-z0-9][A-Za-z0-9+/\-_!@#$%^&*]{18,}={0,2}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private sealed class ScanContext
    {
        private readonly Dictionary<string, string> _secretToPlaceholder = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _placeholderToSecret = new(StringComparer.Ordinal);
        private int _nextIndex = 1;

        public ScanContext(IReadOnlyDictionary<string, string>? existingPlaceholders = null)
        {
            if (existingPlaceholders is null)
                return;

            foreach (var (placeholder, secret) in existingPlaceholders)
            {
                if (string.IsNullOrEmpty(placeholder) || string.IsNullOrEmpty(secret))
                    continue;

                _placeholderToSecret[placeholder] = secret;
                _secretToPlaceholder[secret] = placeholder;
                if (SecretPlaceholder.TryParseIndex(placeholder, out var index) && index >= _nextIndex)
                    _nextIndex = index + 1;
            }
        }

        public IReadOnlyDictionary<string, string> Placeholders => _placeholderToSecret;

        public string RedactSegment(string text)
        {
            if (string.IsNullOrEmpty(text))
                return text;

            var spans = new List<MatchSpan>();

            foreach (var (_, pattern) in RegexRules)
            {
                foreach (Match match in pattern.Matches(text))
                {
                    if (!match.Success || match.Length == 0)
                        continue;
                    var span = new MatchSpan(match.Index, match.Length, match.Value);
                    if (spans.Any(existing => Overlaps(existing, span)))
                        continue;
                    spans.Add(span);
                }
            }

            // Entropy pass: high-entropy tokens not already claimed by a regex rule.
            foreach (Match match in CandidateTokenPattern.Matches(text))
            {
                if (!match.Success || match.Length < EntropyMinLength)
                    continue;

                var span = new MatchSpan(match.Index, match.Length, match.Value);
                if (spans.Any(existing => Overlaps(existing, span)))
                    continue;
                if (!IsEntropyCandidate(match.Value))
                    continue;

                spans.Add(span);
            }

            if (spans.Count == 0)
                return text;

            spans.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : b.Length.CompareTo(a.Length));

            var builder = new StringBuilder(text.Length);
            var cursor = 0;
            foreach (var span in spans)
            {
                builder.Append(text, cursor, span.Start - cursor);
                builder.Append(GetOrCreatePlaceholder(span.Secret));
                cursor = span.Start + span.Length;
            }
            builder.Append(text, cursor, text.Length - cursor);
            return builder.ToString();
        }

        private string GetOrCreatePlaceholder(string secret)
        {
            if (_secretToPlaceholder.TryGetValue(secret, out var existing))
                return existing;

            string placeholder;
            do
            {
                placeholder = SecretPlaceholder.Format(_nextIndex);
                _nextIndex++;
            } while (_placeholderToSecret.ContainsKey(placeholder));

            _secretToPlaceholder[secret] = placeholder;
            _placeholderToSecret[placeholder] = secret;
            return placeholder;
        }
    }

    private readonly record struct MatchSpan(int Start, int Length, string Secret);

    private static bool Overlaps(MatchSpan a, MatchSpan b) =>
        a.Start < b.Start + b.Length && b.Start < a.Start + a.Length;

    /// <summary>
    /// Small, documented entropy heuristic:
    /// a candidate must be at least 20 chars long, contain upper case, lower case and a digit,
    /// have Shannon entropy &gt;= 4.0 bits/char, and not look like a mostly-letter English
    /// word/camelCase identifier (vowel ratio between 25% and 65%). A non-alphanumeric symbol is
    /// expected for 20–23 char tokens; longer mixed-case digit tokens (base64-style secrets) are
    /// still accepted without one.
    /// </summary>
    private static bool IsEntropyCandidate(string token)
    {
        bool hasLower = false, hasUpper = false, hasDigit = false, hasSymbol = false;
        foreach (var c in token)
        {
            if (char.IsLower(c)) hasLower = true;
            else if (char.IsUpper(c)) hasUpper = true;
            else if (char.IsDigit(c)) hasDigit = true;
            else hasSymbol = true;
        }

        if (!hasLower || !hasUpper || !hasDigit)
            return false;

        if (!hasSymbol && token.Length < EntropyMinSymbolFreeLength)
            return false;

        if (LooksLikeDictionaryWord(token))
            return false;

        return ShannonEntropy(token) >= EntropyMinBitsPerChar;
    }

    private static bool LooksLikeDictionaryWord(string token)
    {
        var letters = 0;
        var vowels = 0;
        foreach (var c in token)
        {
            if (!char.IsLetter(c))
                continue;
            letters++;
            if (c is 'a' or 'e' or 'i' or 'o' or 'u' or 'A' or 'E' or 'I' or 'O' or 'U')
                vowels++;
        }

        if (letters == 0 || letters < token.Length * 0.75)
            return false;

        var vowelRatio = (double)vowels / letters;
        return vowelRatio is >= 0.25 and <= 0.65;
    }

    private static double ShannonEntropy(string token)
    {
        Span<int> counts = stackalloc int[256];
        var length = token.Length;
        foreach (var c in token)
        {
            if (c <= 255)
                counts[c]++;
        }

        double entropy = 0;
        for (var i = 0; i < counts.Length; i++)
        {
            if (counts[i] == 0)
                continue;
            var p = (double)counts[i] / length;
            entropy -= p * Math.Log2(p);
        }
        return entropy;
    }

    /// <summary>Redacts secrets in a single string, starting placeholder numbering at 01.</summary>
    public RedactionResult Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var context = new ScanContext();
        var redacted = context.RedactSegment(text);
        return new RedactionResult(redacted, context.Placeholders);
    }

    /// <summary>
    /// Produces egress copies of the messages with secrets in text content parts and
    /// tool-call argument strings replaced by placeholders. The caller's message objects are
    /// never mutated. Non-text content parts are copied through untouched.
    /// </summary>
    public (List<ChatMessage> Messages, RedactionResult Redaction) RedactMessages(IReadOnlyList<ChatMessage> messages) =>
        RedactMessages(messages, existingPlaceholders: null);

    /// <summary>
    /// Same as <see cref="RedactMessages(IReadOnlyList{ChatMessage})"/>, but seeds placeholder
    /// allocation with the session's existing placeholder map so multi-turn egress copies keep
    /// stable, non-colliding placeholders.
    /// </summary>
    public (List<ChatMessage> Messages, RedactionResult Redaction) RedactMessages(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyDictionary<string, string>? existingPlaceholders)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var context = new ScanContext(existingPlaceholders);
        var redactedMessages = new List<ChatMessage>(messages.Count);
        var redactedSegments = new List<string>();

        foreach (var message in messages)
        {
            if (message is null)
                continue;

            MessageContent? redactedContent = message.Content is { } content
                ? RedactContent(content, context, redactedSegments)
                : null;

            List<ChatToolCall>? redactedToolCalls = null;
            if (message.ToolCalls is not null)
            {
                redactedToolCalls = new List<ChatToolCall>(message.ToolCalls.Count);
                foreach (var toolCall in message.ToolCalls)
                {
                    if (toolCall is null)
                        continue;

                    var function = toolCall.Function ?? new ChatToolCallFunction();
                    var arguments = function.Arguments ?? string.Empty;
                    var redactedArguments = context.RedactSegment(arguments);
                    redactedSegments.Add(redactedArguments);

                    redactedToolCalls.Add(new ChatToolCall
                    {
                        Id = toolCall.Id,
                        Type = toolCall.Type,
                        Function = new ChatToolCallFunction
                        {
                            Name = function.Name,
                            Arguments = redactedArguments,
                            Extra = new Dictionary<string, JsonElement>(function.Extra),
                        },
                        Extra = new Dictionary<string, JsonElement>(toolCall.Extra),
                    });
                }
            }

            redactedMessages.Add(message.Clone(redactedContent, redactedToolCalls));
        }

        var combined = string.Join("\n", redactedSegments);
        return (redactedMessages, new RedactionResult(combined, context.Placeholders));
    }

    private static MessageContent RedactContent(MessageContent content, ScanContext context, List<string> segments)
    {
        if (content.IsNull)
            return content;

        var raw = content.Raw;
        if (raw.ValueKind == JsonValueKind.String)
        {
            var redacted = context.RedactSegment(raw.GetString() ?? string.Empty);
            segments.Add(redacted);
            return MessageContent.FromText(redacted);
        }

        if (raw.ValueKind == JsonValueKind.Array)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartArray();
                foreach (var element in raw.EnumerateArray())
                {
                    if (element.ValueKind == JsonValueKind.Object &&
                        element.TryGetProperty("type", out var typeElement) &&
                        typeElement.ValueKind == JsonValueKind.String &&
                        typeElement.GetString() == "text" &&
                        element.TryGetProperty("text", out var textElement) &&
                        textElement.ValueKind == JsonValueKind.String)
                    {
                        writer.WriteStartObject();
                        foreach (var property in element.EnumerateObject())
                        {
                            if (property.NameEquals("text"))
                            {
                                var redacted = context.RedactSegment(property.Value.GetString() ?? string.Empty);
                                segments.Add(redacted);
                                writer.WriteString("text", redacted);
                            }
                            else
                            {
                                property.WriteTo(writer);
                            }
                        }
                        writer.WriteEndObject();
                    }
                    else
                    {
                        // Non-text part: copy through untouched.
                        element.WriteTo(writer);
                    }
                }
                writer.WriteEndArray();
            }

            using var document = JsonDocument.Parse(stream.ToArray());
            return MessageContent.FromJson(document.RootElement);
        }

        return content;
    }
}
