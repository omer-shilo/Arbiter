using System.Text.RegularExpressions;

namespace Arbiter.Redaction;

/// <summary>Replaces placeholders in response text with their original secrets.</summary>
public static class SecretRehydrator
{
    internal static readonly Regex PlaceholderPattern = new(
        Regex.Escape(SecretPlaceholder.Prefix) + @"\d+" + Regex.Escape(SecretPlaceholder.Suffix),
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// Rehydrates every placeholder present in <paramref name="redaction"/>.
    /// Any <c>__SECRET_...__</c> token not in the map is passed through unchanged.
    /// </summary>
    public static string Rehydrate(string text, RedactionResult redaction)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(redaction);

        if (text.Length == 0 || redaction.Placeholders.Count == 0)
            return text;

        return ApplyPlaceholderMap(text, redaction.Placeholders);
    }

    internal static string ApplyPlaceholderMap(string text, IReadOnlyDictionary<string, string> placeholders)
    {
        if (text.Length == 0 || placeholders.Count == 0)
            return text;

        return PlaceholderPattern.Replace(text, match =>
            placeholders.TryGetValue(match.Value, out var secret) ? secret : match.Value);
    }
}

/// <summary>
/// Streaming rehydrator. Buffers at least <see cref="DefaultCarryOverBytes"/> characters
/// (the longest plausible placeholder plus margin) across chunks so placeholders split on
/// arbitrary token boundaries are still rehydrated. Call <see cref="Flush"/> at EOF.
/// </summary>
public sealed class StreamRehydrator
{
    /// <summary>Minimum carry-over kept across chunks (longest plausible placeholder + margin).</summary>
    public const int DefaultCarryOverBytes = 24;

    private readonly IReadOnlyDictionary<string, string> _placeholders;
    private readonly int _carryOver;
    private string _buffer = string.Empty;

    public StreamRehydrator(RedactionResult redaction, int carryOverBytes = DefaultCarryOverBytes)
        : this(redaction?.Placeholders ?? throw new ArgumentNullException(nameof(redaction)), carryOverBytes)
    {
    }

    public StreamRehydrator(IReadOnlyDictionary<string, string> placeholders, int carryOverBytes = DefaultCarryOverBytes)
    {
        ArgumentNullException.ThrowIfNull(placeholders);
        if (carryOverBytes < DefaultCarryOverBytes)
            throw new ArgumentOutOfRangeException(nameof(carryOverBytes), $"Carry-over must be at least {DefaultCarryOverBytes}.");

        _placeholders = placeholders;
        _carryOver = Math.Max(carryOverBytes, placeholders.Keys.Aggregate(0, (max, key) => Math.Max(max, key.Length)));
    }

    /// <summary>
    /// Feeds one chunk and returns the prefix that is safe to emit now (rehydrated).
    /// A trailing carry-over is retained until more data arrives or <see cref="Flush"/> is called.
    /// </summary>
    public string Append(string chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);

        if (chunk.Length == 0)
            return string.Empty;

        var combined = _buffer + chunk;
        if (combined.Length <= _carryOver)
        {
            _buffer = combined;
            return string.Empty;
        }

        var cut = combined.Length - _carryOver;

        // Never cut through a placeholder. Move the cut back to the placeholder start so the
        // whole placeholder stays in the carry-over buffer.
        var adjusted = true;
        while (adjusted)
        {
            adjusted = false;
            foreach (var placeholder in _placeholders.Keys)
            {
                var searchFrom = 0;
                while (searchFrom < cut)
                {
                    var index = combined.IndexOf(placeholder, searchFrom, StringComparison.Ordinal);
                    if (index < 0 || index >= cut)
                        break;

                    if (index < cut && cut < index + placeholder.Length)
                    {
                        cut = index;
                        adjusted = true;
                        break;
                    }
                    searchFrom = index + 1;
                }
                if (adjusted)
                    break;
            }
        }

        _buffer = combined[cut..];
        return SecretRehydrator.ApplyPlaceholderMap(combined[..cut], _placeholders);
    }

    /// <summary>
    /// EOF flush: emits the remaining buffer verbatim (rehydrating any complete placeholders),
    /// including any trailing partial <c>__SECRET_</c> token, without dropping characters.
    /// </summary>
    public string Flush()
    {
        var remaining = _buffer;
        _buffer = string.Empty;
        return SecretRehydrator.ApplyPlaceholderMap(remaining, _placeholders);
    }
}
