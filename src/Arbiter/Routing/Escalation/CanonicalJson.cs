using System.Text;
using System.Text.Json;

namespace Arbiter.Routing.Escalation;

/// <summary>
/// Minimal recursive canonicalizer: objects sorted by key, arrays in order,
/// numbers/strings/bools/null preserved. No insignificant whitespace.
/// </summary>
public static class CanonicalJson
{
    /// <summary>
    /// Produces a canonical JSON string from the given JSON.
    /// </summary>
    /// <param name="json">The JSON to canonicalize.</param>
    /// <returns>The canonical JSON string.</returns>
    public static string Canonicalize(string json)
    {
        using var document = JsonDocument.Parse(json);
        var builder = new StringBuilder();
        WriteElement(document.RootElement, builder);
        return builder.ToString();
    }

    /// <summary>
    /// Attempts to canonicalize <paramref name="json"/> without throwing.
    /// </summary>
    /// <param name="json">The JSON to canonicalize.</param>
    /// <param name="canonical">The canonical JSON string, or null when invalid.</param>
    /// <returns>True when the input is valid JSON; otherwise false.</returns>
    public static bool TryCanonicalize(string json, out string? canonical)
    {
        try
        {
            canonical = Canonicalize(json);
            return true;
        }
        catch (JsonException)
        {
            canonical = null;
            return false;
        }
    }

    private static void WriteElement(JsonElement element, StringBuilder builder)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                WriteObject(element, builder);
                break;
            case JsonValueKind.Array:
                WriteArray(element, builder);
                break;
            case JsonValueKind.String:
                // Re-serialize so the same value canonicalizes identically even when
                // escape styles differ (e.g. "A" vs "\u0041").
                builder.Append(JsonSerializer.Serialize(element.GetString()));
                break;
            default:
                // Numbers/bools/null preserved as written.
                builder.Append(element.GetRawText());
                break;
        }
    }

    private static void WriteObject(JsonElement obj, StringBuilder builder)
    {
        var properties = obj.EnumerateObject()
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToList();

        builder.Append('{');
        for (var i = 0; i < properties.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder.Append(JsonSerializer.Serialize(properties[i].Name));
            builder.Append(':');
            WriteElement(properties[i].Value, builder);
        }

        builder.Append('}');
    }

    private static void WriteArray(JsonElement arr, StringBuilder builder)
    {
        builder.Append('[');
        var first = true;
        foreach (var item in arr.EnumerateArray())
        {
            if (!first)
            {
                builder.Append(',');
            }

            WriteElement(item, builder);
            first = false;
        }

        builder.Append(']');
    }
}