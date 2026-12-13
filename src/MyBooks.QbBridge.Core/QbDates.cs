using System.Globalization;

namespace MyBooks.QbBridge.Core;

/// <summary>
/// Date parsing for qbXML values. QuickBooks dates arrive ISO
/// (YYYY-MM-DD, sometimes with a time part); a few tolerant numeric forms
/// are also accepted. Invalid calendar dates return null — never rolled
/// over to a neighbouring day.
/// </summary>
public static class QbDates
{
    private static readonly string[] Formats =
    {
        "yyyy-MM-dd", "yyyy/MM/dd", "yyyyMMdd",
        "M/d/yyyy", "MM/dd/yyyy", "M-d-yyyy", "MM-dd-yyyy",
        "M/d/yy", "MM/dd/yy",
    };

    /// <summary>Parse a QuickBooks date string to YYYY-MM-DD, or null if unparseable.</summary>
    public static string? ParseQbDate(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var s = input.Trim();
        // Drop a trailing time part ("2024-01-05T..." ISO suffix) and keep the date.
        var t = s.IndexOf('T');
        if (t > 0) s = s[..t].Trim();
        if (DateOnly.TryParseExact(s, Formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            return d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        return null;
    }

    /// <summary>Parse an ISO date already validated by <see cref="ParseQbDate"/>.</summary>
    public static bool TryParseIso(string? iso, out DateOnly date) =>
        DateOnly.TryParseExact(iso ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    /// <summary>
    /// Add whole days to a YYYY-MM-DD date. Returns the input unchanged when
    /// unparseable — or when the result would overflow the calendar (SEC-A5:
    /// a `StdDueDays` of int.MaxValue in the company file must not throw out
    /// of the mapper and abort the export).
    /// </summary>
    public static string AddDays(string isoDate, int days)
    {
        if (!TryParseIso(isoDate, out var d)) return isoDate;
        try
        {
            return d.AddDays(days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        catch (ArgumentOutOfRangeException)
        {
            return isoDate;
        }
    }
}
