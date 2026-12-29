using System.Globalization;

namespace Arbiter.Redaction;

/// <summary>Single source of truth for the <c>__SECRET_NN__</c> placeholder format.</summary>
internal static class SecretPlaceholder
{
    public const string Prefix = "__SECRET_";
    public const string Suffix = "__";

    public static string Format(int index) =>
        $"{Prefix}{index.ToString("D2", CultureInfo.InvariantCulture)}{Suffix}";

    public static bool TryParseIndex(string placeholder, out int index)
    {
        index = 0;
        if (placeholder is null ||
            placeholder.Length <= Prefix.Length + Suffix.Length ||
            !placeholder.StartsWith(Prefix, StringComparison.Ordinal) ||
            !placeholder.EndsWith(Suffix, StringComparison.Ordinal))
        {
            return false;
        }

        var digits = placeholder.AsSpan(Prefix.Length, placeholder.Length - Prefix.Length - Suffix.Length);
        foreach (var c in digits)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out index);
    }
}
