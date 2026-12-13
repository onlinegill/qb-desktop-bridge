using System.Numerics;
using MyBooks.QbBridge.Core;
using Xunit;

namespace MyBooks.QbBridge.Tests;

public sealed class MoneyTests
{
    [Theory]
    [InlineData("1234.50", "1234.50")]
    [InlineData("1,234.5", "1234.50")]
    [InlineData("$1,234.50", "1234.50")]
    [InlineData("(50.00)", "-50.00")]
    [InlineData("75.25-", "-75.25")]
    [InlineData("1000.00 CR", "-1000.00")]
    [InlineData("1000.00 DR", "1000.00")]
    [InlineData("-0.00", "0.00")]
    [InlineData("10.005", "10.00")] // half-even: 1000.5c → 1000 (even)
    [InlineData("10.015", "10.02")] // half-even: 1001.5c → 1002 (even)
    [InlineData("2.675", "2.68")]   // 267.5c → 268 (even)
    [InlineData(" 42 ", "42.00")]
    public void ParseMoney_Normalises(string raw, string expected) =>
        Assert.Equal(expected, MoneyText.ParseMoney(raw));

    [Theory]
    [InlineData("")]
    [InlineData("-")]
    [InlineData("abc")]
    [InlineData("12.34.56")]
    [InlineData("$")]
    public void ParseMoney_JunkIsNull(string raw) => Assert.Null(MoneyText.ParseMoney(raw));

    [Fact]
    public void ParseMoney_NullIsNull() => Assert.Null(MoneyText.ParseMoney(null));

    // SEC-FINAL E-04: digit-count caps mirror the TS importer — a huge
    // digit string is junk (null), never unbounded BigInteger work.
    [Fact]
    public void ParseMoney_OversizedDigitsAreNull()
    {
        Assert.Null(MoneyText.ParseMoney(new string('9', 100)));
        Assert.Null(MoneyText.ParseMoney("1." + new string('9', 100)));
        Assert.Null(MoneyText.ParseCents(new string('9', 100)));
    }

    // SEC-A5: non-ASCII digits are junk, never a crash or a silent value.
    // (Arabic-Indic digits pass char.IsDigit but are not ASCII decimal.)
    [Theory]
    [InlineData("١٢٣")]
    [InlineData("12٣.٤٥")]
    [InlineData("१२३")]
    public void ParseMoney_NonAsciiDigitsAreNull(string raw) =>
        Assert.Null(MoneyText.ParseMoney(raw));

    [Fact]
    public void ParseDecimal_NonAsciiDigitsAreNull() =>
        Assert.Null(MoneyText.ParseDecimal("١٢٣"));

    [Theory]
    [InlineData("2.500000", "2.5")]
    [InlineData("1,500.00", "1500")]
    [InlineData("0.3333334", "0.333333")] // >6dp rounds half-even down here
    [InlineData("-3.140000", "-3.14")]
    [InlineData("0", "0")]
    public void ParseDecimal_KeepsAtMost6Places(string raw, string expected) =>
        Assert.Equal(expected, MoneyText.ParseDecimal(raw));

    [Fact]
    public void MultiplyToCents_IsExact()
    {
        Assert.Equal(new BigInteger(21250), MoneyText.MultiplyToCents("2.5", "85.00"));
        // 3 × 33.335 = 100.005 → half-even to 10000 cents (10000 even).
        Assert.Equal(new BigInteger(10000), MoneyText.MultiplyToCents("3", "33.335"));
        Assert.Equal(new BigInteger(10002), MoneyText.MultiplyToCents("1", "100.015"));
        Assert.Null(MoneyText.MultiplyToCents("x", "1.00"));
    }

    [Fact]
    public void FormatCents_AlwaysTwoPlaces()
    {
        Assert.Equal("0.00", MoneyText.FormatCents(BigInteger.Zero));
        Assert.Equal("-0.01", MoneyText.FormatCents(BigInteger.Parse("-1")));
        Assert.Equal("1234567.89", MoneyText.FormatCents(BigInteger.Parse("123456789")));
    }
}

public sealed class SlugTests
{
    [Theory]
    [InlineData("A & B Co.", "a-b-co")]
    [InlineData("Café — Société!", "cafe-societe")]
    [InlineData("Café Zoé", "cafe-zoe")]
    [InlineData("Checking:Petty Cash", "checking-petty-cash")]
    [InlineData("  --Already--Slugged--  ", "already-slugged")]
    [InlineData("", "unnamed")]
    [InlineData("!!!", "unnamed")]
    public void SlugifyRef(string raw, string expected) => Assert.Equal(expected, Slug.SlugifyRef(raw));

    [Fact]
    public void SplitAccountNumberName_SplitsLeadingNumber()
    {
        Assert.Equal(("1000", "Checking"), Slug.SplitAccountNumberName("1000 Checking"));
        Assert.Equal(("2110", "Sales Tax Payable"), Slug.SplitAccountNumberName("2110 · Sales Tax Payable"));
        Assert.Equal((null, "Checking"), Slug.SplitAccountNumberName("Checking"));
        Assert.Equal((null, "1000"), Slug.SplitAccountNumberName("1000"));
    }

    [Fact]
    public void SnakeSlug_ConvertsCamelCase() =>
        Assert.Equal("sales_tax_item", Slug.SnakeSlug("salesTaxItem"));
}

public sealed class TypeMappingTests
{
    [Theory]
    [InlineData("Bank", "bank")]
    [InlineData("AccountsReceivable", "accounts_receivable")]
    [InlineData("AccountsPayable", "accounts_payable")]
    [InlineData("OtherCurrentAsset", "other_current_asset")]
    [InlineData("FixedAsset", "fixed_asset")]
    [InlineData("OtherAsset", "other_asset")]
    [InlineData("CreditCard", "credit_card")]
    [InlineData("OtherCurrentLiability", "other_current_liability")]
    [InlineData("LongTermLiability", "long_term_liability")]
    [InlineData("Equity", "equity")]
    [InlineData("Income", "income")]
    [InlineData("OtherIncome", "other_income")]
    [InlineData("CostOfGoodsSold", "cost_of_goods_sold")]
    [InlineData("Expense", "expense")]
    [InlineData("OtherExpense", "other_expense")]
    [InlineData("AR", "accounts_receivable")]
    [InlineData("CCard", "credit_card")]
    public void MapQbAccountType_CoversQbxmlValues(string raw, string expected) =>
        Assert.Equal(expected, AccountTypes.MapQbAccountType(raw));

    [Fact]
    public void MapQbAccountType_UnknownIsNull()
    {
        Assert.Null(AccountTypes.MapQbAccountType("SomethingOdd"));
        Assert.Null(AccountTypes.MapQbAccountType(null));
        Assert.Null(AccountTypes.MapQbAccountType(""));
    }

    [Theory]
    [InlineData("Sales Tax Payable", "other_current_liability")]
    [InlineData("Undeposited Funds", "other_current_asset")]
    [InlineData("Accounts Receivable", "accounts_receivable")]
    [InlineData("Office Expense", "expense")]
    [InlineData("Checking Account", "bank")]
    [InlineData("Mystery Bucket", "other_asset")]
    public void InferAccountType_FromNames(string name, string expected) =>
        Assert.Equal(expected, AccountTypes.InferAccountType(name));

    [Theory]
    [InlineData("ServiceItemRet", "service")]
    [InlineData("InventoryItemRet", "inventory")]
    [InlineData("NonInventoryItemRet", "non_inventory")]
    [InlineData("OtherChargeItemRet", "other_charge")]
    [InlineData("DiscountItemRet", "discount")]
    [InlineData("ItemGroupRet", "group")]
    [InlineData("InventoryAssemblyItemRet", "assembly")]
    [InlineData("SalesTaxItemRet", "sales_tax")]
    [InlineData("PaymentItemRet", "payment")]
    public void MapItemType_CoversElementNames(string raw, string expected) =>
        Assert.Equal(expected, AccountTypes.MapItemType(raw));
}

public sealed class DateTests
{
    [Theory]
    [InlineData("2026-01-05", "2026-01-05")]
    [InlineData("2026-01-05T10:30:00", "2026-01-05")]
    [InlineData("1/5/2026", "2026-01-05")]
    [InlineData("2026/01/05", "2026-01-05")]
    [InlineData("20260105", "2026-01-05")]
    public void ParseQbDate_AcceptsKnownForms(string raw, string expected) =>
        Assert.Equal(expected, QbDates.ParseQbDate(raw));

    [Theory]
    [InlineData("2026-02-30")]
    [InlineData("2026-13-01")]
    [InlineData("")]
    [InlineData("not a date")]
    public void ParseQbDate_RejectsImpossible(string raw) => Assert.Null(QbDates.ParseQbDate(raw));

    [Fact]
    public void AddDays_RollsMonth() => Assert.Equal("2026-02-04", QbDates.AddDays("2026-01-05", 30));

    // SEC-A5: an absurd StdDueDays from the file must not throw out of the mapper.
    [Fact]
    public void AddDays_OverflowReturnsInputUnchanged()
    {
        Assert.Equal("9999-12-31", QbDates.AddDays("9999-12-31", 30));
        Assert.Equal("0001-01-01", QbDates.AddDays("0001-01-01", -30));
        Assert.Equal("2026-01-05", QbDates.AddDays("2026-01-05", int.MaxValue));
    }
}
