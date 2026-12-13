using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MyBooks.QbBridge.Core;

/// <summary>
/// Stable reference generation helpers, mirroring
/// `packages/importers/src/quickbooks/refs.ts`: slugs are NFKD-normalised
/// with combining marks stripped, lowercased, runs of non-letter/non-digit
/// collapsed to one `-`. Names themselves are never altered — only refs.
/// </summary>
public static partial class Slug
{
    /// <summary>"A &amp; B Co." → "a-b-co"; "Café — Société!" → "cafe-societe". Empty → "unnamed".</summary>
    public static string SlugifyRef(string name)
    {
        var decomposed = name.Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(decomposed.Length);
        var lastWasSeparator = true; // trims leading separators for free
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
                lastWasSeparator = false;
            }
            else if (!lastWasSeparator)
            {
                sb.Append('-');
                lastWasSeparator = true;
            }
        }
        var slug = sb.ToString().TrimEnd('-');
        return slug.Length == 0 ? "unnamed" : slug;
    }

    /// <summary>Normalize a name (or colon-separated path) for identity comparisons.</summary>
    public static string NormalizeNameKey(string name) =>
        string.Join(" ", name.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .ToLowerInvariant();

    /// <summary>Split "Parent : Child" into trimmed segments, dropping empty ones.</summary>
    public static string[] SplitPath(string name) =>
        name.Split(':')
            .Select(s => string.Join(" ", s.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
            .Where(s => s.Length > 0)
            .ToArray();

    [GeneratedRegex(@"^(\d{3,6})\s*(?:[·.\-:–—]\s*)?(.+)$")]
    private static partial Regex AccountNumberNameRegex();

    /// <summary>
    /// Split an account cell like "1000 Checking" into a leading account
    /// number and the remaining name. Returns the cell unchanged as name
    /// when there is no plausible leading number.
    /// </summary>
    public static (string? Number, string Name) SplitAccountNumberName(string cell)
    {
        var trimmed = string.Join(" ", cell.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var m = AccountNumberNameRegex().Match(trimmed);
        if (!m.Success) return (null, trimmed);
        var rest = m.Groups[2].Value.Trim();
        if (rest.Length == 0 || rest.All(char.IsDigit)) return (null, trimmed);
        return (m.Groups[1].Value, rest);
    }

    /// <summary>snake_case slug for unknown QuickBooks type values ("salesTax" → "sales_tax").</summary>
    public static string SnakeSlug(string raw)
    {
        var spaced = Regex.Replace(raw.Trim(), "([a-z])([A-Z])", "$1_$2");
        var slug = SlugifyRef(spaced).Replace('-', '_');
        return slug.Trim('_').Length == 0 ? "transaction" : slug.Trim('_');
    }
}
