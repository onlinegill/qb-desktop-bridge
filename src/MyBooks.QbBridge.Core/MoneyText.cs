using System.Numerics;
using System.Text;

namespace MyBooks.QbBridge.Core;

/// <summary>
/// Exact decimal-string money handling. Amounts are parsed and formatted
/// with <see cref="BigInteger"/> integer arithmetic only — no
/// floating-point arithmetic anywhere (the C# mirror of the TypeScript
/// importers' bigint-cents rules in `packages/importers/.../amount.ts`).
/// Money output is always exactly 2 decimal places; quantities and unit
/// prices keep at most 6 places with trailing zeros trimmed. Rounding
/// beyond the target places is half-even.
/// </summary>
public static class MoneyText
{
    private static readonly HashSet<string> EmptyMarkers = new() { "", "-", "—", "–", "." };

    private sealed class Cleaned
    {
        public bool Negative;
        public string IntPart = "0";
        public string FracPart = "";
    }

    // ASCII digits only (SEC-A5): char.IsDigit also accepts e.g. Arabic-Indic
    // digits, which BigInteger.Parse then rejects with a FormatException that
    // escapes the mapper and aborts the whole export. Non-ASCII digits are
    // junk input here, exactly as in the TypeScript parsers' \d.
    private static bool IsAsciiDigit(char c) => c is >= '0' and <= '9';

    private static Cleaned? CleanNumeric(string? raw, bool allowCrDr)
    {
        if (raw is null) return null;
        var s = raw.Trim();
        if (EmptyMarkers.Contains(s)) return null;

        var negative = false;

        // Accounting parentheses: (1,234.50) is negative.
        if (s.StartsWith('(') && s.EndsWith(')'))
        {
            negative = true;
            s = s[1..^1].Trim();
        }
        // CR = credit (negative in debit-positive terms), DR = debit.
        if (allowCrDr && s.Length > 2)
        {
            var suffix = s[^2..];
            if (suffix.Equals("cr", StringComparison.OrdinalIgnoreCase) ||
                suffix.Equals("dr", StringComparison.OrdinalIgnoreCase))
            {
                var before = s[..^2].TrimEnd();
                if (before.Length > 0 && (IsAsciiDigit(before[^1]) || before[^1] is ')' or '.'))
                {
                    if (suffix.Equals("cr", StringComparison.OrdinalIgnoreCase)) negative = true;
                    s = before;
                }
            }
        }
        // Trailing minus: 1234.50-
        if (s.EndsWith('-'))
        {
            negative = true;
            s = s[..^1].Trim();
        }

        // Strip currency symbols, whitespace (incl. NBSP/thin spaces used as
        // grouping) and thousand separators.
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (ch is '$' or '€' or '£' or '¥' or '_' or ',') continue;
            if (char.IsWhiteSpace(ch)) continue;
            sb.Append(ch);
        }
        s = sb.ToString();

        if (s.StartsWith('+')) s = s[1..];
        if (s.StartsWith('-'))
        {
            negative = true;
            s = s[1..];
        }

        var hasDigit = false;
        var dotSeen = false;
        foreach (var ch in s)
        {
            if (IsAsciiDigit(ch)) { hasDigit = true; continue; }
            if (ch == '.' && !dotSeen) { dotSeen = true; continue; }
            return null;
        }
        if (!hasDigit) return null;

        var dot = s.IndexOf('.');
        var intPart = dot == -1 ? s : (s[..dot].Length == 0 ? "0" : s[..dot]);
        var fracPart = dot == -1 ? "" : s[(dot + 1)..];
        // SEC-FINAL E-04 (TS mirror, amount.ts): bound digit counts so a
        // crafted million-digit amount cannot force unbounded BigInteger
        // work (bundle money allows 15 whole digits; >18 fractional
        // places carry no cent information).
        if (intPart.Length > 15 || fracPart.Length > 18) return null;
        return new Cleaned
        {
            Negative = negative,
            IntPart = intPart,
            FracPart = fracPart,
        };
    }

    /// <summary>Round |int.frac| to <paramref name="places"/> decimals, half-even, as a scaled bigint.</summary>
    private static BigInteger RoundHalfEven(Cleaned c, int places)
    {
        var scale = BigInteger.Pow(10, places);
        var kept = (c.FracPart + new string('0', places)).Substring(0, places);
        var excess = c.FracPart.Length > places ? c.FracPart[places..] : "";
        var scaled = BigInteger.Parse(c.IntPart.Length == 0 ? "0" : c.IntPart) * scale
                     + (kept.Length == 0 ? BigInteger.Zero : BigInteger.Parse(kept));
        if (excess.Length > 0)
        {
            var half = "5" + new string('0', excess.Length - 1);
            // excess and half have the same length, so ordinal compare is numeric compare.
            var cmp = string.CompareOrdinal(excess, half);
            if (cmp > 0 || (cmp == 0 && !scaled.IsEven)) scaled += BigInteger.One;
        }
        return c.Negative ? -scaled : scaled;
    }

    /// <summary>Parse an amount string to signed bigint cents, or null if not an amount.</summary>
    public static BigInteger? ParseCents(string? raw)
    {
        var cleaned = CleanNumeric(raw, allowCrDr: true);
        return cleaned is null ? null : RoundHalfEven(cleaned, 2);
    }

    /// <summary>Parse an amount to the bundle money form ("1234.50"), or null.</summary>
    public static string? ParseMoney(string? raw)
    {
        var cents = ParseCents(raw);
        return cents is null ? null : FormatCents(cents.Value);
    }

    /// <summary>Format bigint cents as a decimal string ("1234.50").</summary>
    public static string FormatCents(BigInteger cents)
    {
        var negative = cents.Sign < 0;
        var abs = BigInteger.Abs(cents);
        var whole = abs / 100;
        var frac = (int)(abs % 100);
        return $"{(negative ? "-" : "")}{whole}.{frac:00}";
    }

    /// <summary>
    /// Parse a quantity / unit price to a normalized decimal string with at
    /// most 6 places (half-even beyond), trailing zeros trimmed:
    /// "1,500.00" → "1500", "2.500000" → "2.5". Null when not numeric.
    /// </summary>
    public static string? ParseDecimal(string? raw)
    {
        var cleaned = CleanNumeric(raw, allowCrDr: false);
        if (cleaned is null) return null;
        var scaled = RoundHalfEven(cleaned, 6); // micros
        if (scaled.IsZero) return "0";
        var negative = scaled.Sign < 0;
        var abs = BigInteger.Abs(scaled);
        var whole = abs / 1_000_000;
        var frac = (abs % 1_000_000).ToString().PadLeft(6, '0').TrimEnd('0');
        return $"{(negative ? "-" : "")}{whole}{(frac.Length > 0 ? "." + frac : "")}";
    }

    /// <summary>Parse a decimal string to a scaled bigint (places digits), half-even, or null.</summary>
    public static BigInteger? ParseScaled(string? raw, int places)
    {
        var cleaned = CleanNumeric(raw, allowCrDr: false);
        return cleaned is null ? null : RoundHalfEven(cleaned, places);
    }

    /// <summary>
    /// Quantity × unit price in exact integer cents (each scaled to 6dp
    /// first, product rounded half-even to cents) — the fallback when a
    /// qbXML line carries no explicit Amount. Null when either side is junk.
    /// </summary>
    public static BigInteger? MultiplyToCents(string? quantityRaw, string? priceRaw)
    {
        var q = ParseScaled(quantityRaw, 6);
        var p = ParseScaled(priceRaw, 6);
        if (q is null || p is null) return null;
        var product = q.Value * p.Value; // scale 10^12 (micros × micros)
        var negative = product.Sign < 0;
        var abs = BigInteger.Abs(product);
        var cents = abs / 10_000_000_000;
        var remainder = abs % 10_000_000_000;
        var half = BigInteger.Parse("5000000000");
        if (remainder > half || (remainder == half && !cents.IsEven)) cents += BigInteger.One;
        return negative ? -cents : cents;
    }

    /// <summary>True when the string is a plainly-empty amount cell (not junk).</summary>
    public static bool IsEmptyAmountCell(string? raw) =>
        raw is not null && EmptyMarkers.Contains(raw.Trim());

    /// <summary>Sum decimal amount strings exactly (integer cents). Junk counts as absent.</summary>
    public static BigInteger SumCents(IEnumerable<string?> values)
    {
        var total = BigInteger.Zero;
        foreach (var v in values)
        {
            var c = ParseCents(v);
            if (c is not null) total += c.Value;
        }
        return total;
    }
}
