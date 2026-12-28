using System.Globalization;

namespace Arbiter.Storage;

public static class Timestamps
{
    public const string Format = "yyyy-MM-ddTHH:mm:ss.fffZ";

    /// <summary>Current UTC time as a fixed-width ISO-8601 string (lexicographically sortable).</summary>
    public static string UtcNow() => DateTime.UtcNow.ToString(Format, CultureInfo.InvariantCulture);

    /// <summary>
    /// Formats a UTC wall-clock value (or a UTC calendar date with time 00:00:00) in the strict
    /// ISO-8601 UTC format. DateTime kind is ignored; callers pass UTC values or date-only values.
    /// </summary>
    public static string FormatDateTime(DateTime dateTime) =>
        dateTime.ToString(Format, CultureInfo.InvariantCulture);
}
