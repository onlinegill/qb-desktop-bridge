using System.Text.Json.Serialization;

namespace MyBooks.QbBridge.Core;

/// <summary>
/// The normalized import bundle, mirroring `packages/importers/src/bundle.ts`
/// field for field (names, order, optionality). Money is always a decimal
/// string (2dp for amounts, ≤6dp for quantities/prices), dates are
/// YYYY-MM-DD. Null properties are omitted from JSON, like the TypeScript
/// optional fields. Contract: docs/contracts/qb-bundle.md.
/// </summary>
public sealed class ImportBundle
{
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("accounts")] public List<ImportAccount> Accounts { get; set; } = new();
    [JsonPropertyName("contacts")] public List<ImportContact> Contacts { get; set; } = new();
    [JsonPropertyName("items")] public List<ImportItem> Items { get; set; } = new();
    [JsonPropertyName("transactions")] public List<ImportTransaction> Transactions { get; set; } = new();
    [JsonPropertyName("checkFigures")] public List<CheckFigure> CheckFigures { get; set; } = new();
    [JsonPropertyName("warnings")] public List<ImportWarning> Warnings { get; set; } = new();
}

public sealed class ImportAccount
{
    [JsonPropertyName("ref")] public string Ref { get; set; } = "";
    [JsonPropertyName("number"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Number { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("parentRef"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ParentRef { get; set; }
    [JsonPropertyName("description"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Description { get; set; }
    [JsonPropertyName("openingBalance"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? OpeningBalance { get; set; }
    [JsonPropertyName("openingDate"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? OpeningDate { get; set; }

    // Mapper bookkeeping (never serialized): true while this record is a
    // stub created from a transaction/report reference instead of a list row.
    [JsonIgnore] public bool IsStub { get; set; }
}

public sealed class ImportContact
{
    [JsonPropertyName("ref")] public string Ref { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = ""; // "customer" | "vendor"
    [JsonPropertyName("displayName")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("companyName"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? CompanyName { get; set; }
    [JsonPropertyName("email"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Email { get; set; }
    [JsonPropertyName("phone"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Phone { get; set; }
    [JsonPropertyName("address"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string, string>? Address { get; set; }
    [JsonPropertyName("terms"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Terms { get; set; }
    [JsonPropertyName("is1099"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Is1099 { get; set; }
    [JsonPropertyName("parentRef"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ParentRef { get; set; }
    [JsonPropertyName("openingBalance"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? OpeningBalance { get; set; }

    [JsonIgnore] public bool IsStub { get; set; }
}

public sealed class ImportItem
{
    [JsonPropertyName("ref")] public string Ref { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Description { get; set; }
    [JsonPropertyName("salesPrice"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SalesPrice { get; set; }
    [JsonPropertyName("purchaseCost"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? PurchaseCost { get; set; }
    [JsonPropertyName("incomeAccountRef"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? IncomeAccountRef { get; set; }
    [JsonPropertyName("expenseAccountRef"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ExpenseAccountRef { get; set; }
    [JsonPropertyName("taxable"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Taxable { get; set; }

    [JsonIgnore] public bool IsStub { get; set; }
}

public sealed class ImportLine
{
    [JsonPropertyName("accountRef")] public string AccountRef { get; set; } = "";
    [JsonPropertyName("debit"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Debit { get; set; }
    [JsonPropertyName("credit"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Credit { get; set; }
    [JsonPropertyName("memo"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Memo { get; set; }
    [JsonPropertyName("customerRef"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? CustomerRef { get; set; }
    [JsonPropertyName("vendorRef"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? VendorRef { get; set; }
    [JsonPropertyName("itemRef"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ItemRef { get; set; }
    [JsonPropertyName("quantity"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Quantity { get; set; }
    [JsonPropertyName("unitPrice"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? UnitPrice { get; set; }
    [JsonPropertyName("className"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ClassName { get; set; }
}

public sealed class ImportTransaction
{
    [JsonPropertyName("ref")] public string Ref { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("date")] public string Date { get; set; } = "";
    [JsonPropertyName("number"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Number { get; set; }
    [JsonPropertyName("memo"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Memo { get; set; }
    [JsonPropertyName("contactRef"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ContactRef { get; set; }
    [JsonPropertyName("dueDate"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? DueDate { get; set; }
    [JsonPropertyName("lines")] public List<ImportLine> Lines { get; set; } = new();
}

public sealed class CheckFigureRow
{
    [JsonPropertyName("ref")] public string Ref { get; set; } = "";
    [JsonPropertyName("amount")] public string Amount { get; set; } = "";
}

public sealed class CheckFigure
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = ""; // trial_balance | ar_aging | ap_aging
    [JsonPropertyName("asOf")] public string AsOf { get; set; } = "";
    [JsonPropertyName("rows")] public List<CheckFigureRow> Rows { get; set; } = new();
}

public sealed class ImportWarning
{
    [JsonPropertyName("severity")] public string Severity { get; set; } = ""; // info | warning | error
    [JsonPropertyName("message")] public string Message { get; set; } = "";
    [JsonPropertyName("source"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Source { get; set; }
    [JsonPropertyName("line"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Line { get; set; }
}
