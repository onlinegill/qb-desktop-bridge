using System.Text.RegularExpressions;

namespace MyBooks.QbBridge.Core;

/// <summary>
/// QuickBooks → bundle account/item type mapping, mirroring
/// `packages/importers/src/quickbooks/refs.ts` (same table, plus the qbXML
/// long spellings which normalise to the same keys).
/// </summary>
public static class AccountTypes
{
    /// <summary>The ledger account types (mirror of `ACCOUNT_TYPES` in the db schema).</summary>
    public static readonly IReadOnlySet<string> KnownTypes = new HashSet<string>
    {
        "bank", "accounts_receivable", "other_current_asset", "fixed_asset", "other_asset",
        "accounts_payable", "credit_card", "other_current_liability", "long_term_liability",
        "equity", "income", "other_income", "cost_of_goods_sold", "expense", "other_expense",
    };

    private static string TypeKey(string? raw) =>
        raw is null ? "" : Regex.Replace(raw.ToLowerInvariant(), "[^a-z0-9]", "");

    private static readonly Dictionary<string, string> QbTypes = new()
    {
        // IIF codes.
        ["ap"] = "accounts_payable",
        ["ar"] = "accounts_receivable",
        ["bank"] = "bank",
        ["ccard"] = "credit_card",
        ["cogs"] = "cost_of_goods_sold",
        ["eq"] = "equity",
        ["exp"] = "expense",
        ["fixasset"] = "fixed_asset",
        ["income"] = "income",
        ["ltliab"] = "long_term_liability",
        ["oasset"] = "other_asset",
        ["ocurasset"] = "other_current_asset",
        ["ocurliab"] = "other_current_liability",
        ["oexp"] = "other_expense",
        ["oincome"] = "other_income",
        // Long spellings (qbXML AccountType values and report words).
        ["accountspayable"] = "accounts_payable",
        ["accountsreceivable"] = "accounts_receivable",
        ["creditcard"] = "credit_card",
        ["costofgoodssold"] = "cost_of_goods_sold",
        ["equity"] = "equity",
        ["expense"] = "expense",
        ["fixedasset"] = "fixed_asset",
        ["otherasset"] = "other_asset",
        ["othercurrentasset"] = "other_current_asset",
        ["othercurrentliability"] = "other_current_liability",
        ["longtermliability"] = "long_term_liability",
        ["otherexpense"] = "other_expense",
        ["otherincome"] = "other_income",
        ["retainedearnings"] = "equity",
    };

    /// <summary>Map a QuickBooks account-type value onto a bundle account type, or null.</summary>
    public static string? MapQbAccountType(string? raw)
    {
        var key = TypeKey(raw);
        return key.Length > 0 && QbTypes.TryGetValue(key, out var type) ? type : null;
    }

    private static readonly (Regex Pattern, string Type)[] InferRules =
    {
        (new Regex(@"sales tax", RegexOptions.IgnoreCase), "other_current_liability"),
        (new Regex(@"accounts? receivable|\breceivables?\b", RegexOptions.IgnoreCase), "accounts_receivable"),
        (new Regex(@"accounts? payable|\bpayables?\b", RegexOptions.IgnoreCase), "accounts_payable"),
        (new Regex(@"undeposited funds", RegexOptions.IgnoreCase), "other_current_asset"),
        (new Regex(@"credit ?card", RegexOptions.IgnoreCase), "credit_card"),
        (new Regex(@"interest expense", RegexOptions.IgnoreCase), "other_expense"),
        (new Regex(@"cost of goods|\bcogs\b", RegexOptions.IgnoreCase), "cost_of_goods_sold"),
        (new Regex(@"other income", RegexOptions.IgnoreCase), "other_income"),
        (new Regex(@"other expense", RegexOptions.IgnoreCase), "other_expense"),
        (new Regex(@"\bincome\b|\brevenue\b", RegexOptions.IgnoreCase), "income"),
        (new Regex(@"payroll (liabilit|liabilities)", RegexOptions.IgnoreCase), "other_current_liability"),
        (new Regex(@"retained earnings|opening balance equity|owner'?s equity|shareholder", RegexOptions.IgnoreCase), "equity"),
        (new Regex(@"\bequity\b", RegexOptions.IgnoreCase), "equity"),
        (new Regex(@"checking|savings account|bank account", RegexOptions.IgnoreCase), "bank"),
        (new Regex(@"inventory", RegexOptions.IgnoreCase), "other_current_asset"),
        (new Regex(@"prepaid", RegexOptions.IgnoreCase), "other_current_asset"),
        // Bounded lookahead (SEC-FINAL E-04, TS mirror): an unbounded
        // `.*expense` rescans the rest of a huge name at every occurrence.
        (new Regex(@"fixed asset|equipment|machinery|furniture(?![^\d]{0,24}expense)", RegexOptions.IgnoreCase), "fixed_asset"),
        (new Regex(@"expense", RegexOptions.IgnoreCase), "expense"),
        (new Regex(@"mortgage|long.?term|note payable|loan payable", RegexOptions.IgnoreCase), "long_term_liability"),
        (new Regex(@"liabilit", RegexOptions.IgnoreCase), "other_current_liability"),
        (new Regex(@"allowance|contra", RegexOptions.IgnoreCase), "other_asset"),
        (new Regex(@"\bsales\b", RegexOptions.IgnoreCase), "income"),
    };

    /// <summary>
    /// Best-effort account type from an account name (used for stub accounts
    /// that arrive without an account record). A caller-supplied hint wins
    /// when the name gives no signal.
    /// </summary>
    public static string InferAccountType(string name, string? hint = null)
    {
        foreach (var (pattern, type) in InferRules)
        {
            if (pattern.IsMatch(name)) return type;
        }
        return hint ?? "other_asset";
    }

    private static readonly Dictionary<string, string> ItemTypes = new()
    {
        ["service"] = "service",
        ["noninventory"] = "non_inventory",
        ["noninventorypart"] = "non_inventory",
        ["inventory"] = "inventory",
        ["inventorypart"] = "inventory",
        ["othercharge"] = "other_charge",
        ["discount"] = "discount",
        ["payment"] = "payment",
        ["salestax"] = "sales_tax",
        ["group"] = "group",
        ["assembly"] = "assembly",
        ["inventoryassembly"] = "assembly",
    };

    /// <summary>Map a QuickBooks item-type value (or item element name) onto a bundle item type.</summary>
    public static string MapItemType(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "service";
        var key = TypeKey(raw);
        // Tolerate qbXML element names: ServiceItemRet → service, ItemGroupRet → group,
        // InventoryAssemblyItemRet → assembly.
        if (key.EndsWith("ret", StringComparison.Ordinal)) key = key[..^3];
        if (ItemTypes.TryGetValue(key, out var byType)) return byType;
        if (key.EndsWith("item", StringComparison.Ordinal) &&
            ItemTypes.TryGetValue(key[..^4], out var bySuffix)) return bySuffix;
        if (key.StartsWith("item", StringComparison.Ordinal) &&
            ItemTypes.TryGetValue(key[4..], out var byPrefix)) return byPrefix;
        return Slug.SnakeSlug(raw);
    }

    /// <summary>Types whose balance increases with debits (mirror of the import service's set).</summary>
    public static bool IsDebitNormal(string type) => type switch
    {
        "bank" or "accounts_receivable" or "other_current_asset" or "fixed_asset" or "other_asset"
            or "cost_of_goods_sold" or "expense" or "other_expense" => true,
        _ => false,
    };
}
