using System.Collections.ObjectModel;

namespace Arbiter.Redaction;

/// <summary>
/// Result of a redaction pass: the redacted text plus the mapping from each generated
/// placeholder to the original secret it replaced.
/// </summary>
public sealed class RedactionResult
{
    public string Redacted { get; }

    /// <summary>Placeholder -> original secret.</summary>
    public IReadOnlyDictionary<string, string> Placeholders { get; }

    public RedactionResult(string redacted, IReadOnlyDictionary<string, string> placeholders)
    {
        ArgumentNullException.ThrowIfNull(redacted);
        ArgumentNullException.ThrowIfNull(placeholders);

        Redacted = redacted;
        Placeholders = placeholders is ReadOnlyDictionary<string, string>
            ? placeholders
            : new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(placeholders));
    }

    public static RedactionResult Empty { get; } =
        new(string.Empty, new ReadOnlyDictionary<string, string>(new Dictionary<string, string>()));
}
