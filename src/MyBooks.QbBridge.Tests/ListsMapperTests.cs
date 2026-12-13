using MyBooks.QbBridge.Core;
using Xunit;

namespace MyBooks.QbBridge.Tests;

public sealed class ListsMapperTests
{
    [Fact]
    public void Accounts_MapWithParentsNumbersAndTypes()
    {
        var bundle = TestSupport.Map("lists.xml");

        var checking = TestSupport.Account(bundle, "account-checking");
        Assert.Equal("1000", checking.Number);
        Assert.Equal("bank", checking.Type);
        Assert.Null(checking.OpeningBalance); // omitted by default (full history carried instead)

        var petty = TestSupport.Account(bundle, "account-checking-petty-cash");
        Assert.Equal("Petty Cash", petty.Name);
        Assert.Equal(checking.Ref, petty.ParentRef);

        Assert.Equal("accounts_receivable", TestSupport.Account(bundle, "account-accounts-receivable").Type);
        Assert.Equal("accounts_payable", TestSupport.Account(bundle, "account-accounts-payable").Type);
        Assert.Equal("other_current_liability", TestSupport.Account(bundle, "account-sales-tax-payable").Type);
        Assert.Equal("cost_of_goods_sold", TestSupport.Account(bundle, "account-cost-of-goods-sold").Type);
        Assert.Equal("credit_card", TestSupport.Account(bundle, "account-business-credit-card").Type);
        Assert.Equal("quickbooks_desktop", bundle.Source);
        // QB non-posting control accounts are skipped (no bundle type exists).
        Assert.DoesNotContain(bundle.Accounts, a => a.Name == "Estimates");
    }

    [Fact]
    public void Accounts_ParentsComeBeforeChildren()
    {
        var bundle = TestSupport.Map("lists.xml");
        var parentIndex = bundle.Accounts.FindIndex(a => a.Ref == "account-checking");
        var childIndex = bundle.Accounts.FindIndex(a => a.Ref == "account-checking-petty-cash");
        Assert.True(parentIndex >= 0 && childIndex > parentIndex);
    }

    [Fact]
    public void OpeningBalances_OnlyWhenRequested()
    {
        var bundle = TestSupport.MapWithOptions(
            new QbXmlMapperOptions { IncludeOpeningBalances = true }, "lists.xml");
        Assert.Equal("5000.00", TestSupport.Account(bundle, "account-checking").OpeningBalance);
        Assert.Equal("1250.00", TestSupport.Contact(bundle, "customer-acme-widgets").OpeningBalance);
        Assert.Equal("3150.00", TestSupport.Contact(bundle, "vendor-millwork-ltd").OpeningBalance);
    }

    [Fact]
    public void Customers_MapTermsAddressAndSubCustomers()
    {
        var bundle = TestSupport.Map("lists.xml");

        var acme = TestSupport.Contact(bundle, "customer-acme-widgets");
        Assert.Equal("customer", acme.Kind);
        Assert.Equal("Acme Widgets Inc.", acme.CompanyName);
        Assert.Equal("ap@acme.example", acme.Email);
        Assert.Equal("555-0100", acme.Phone);
        Assert.Equal("Net 30", acme.Terms); // resolved via TermsRef ListID
        Assert.NotNull(acme.Address);
        Assert.Equal("1 Widget Way", acme.Address!["bill_line_1"]);
        Assert.Equal("Springfield", acme.Address["bill_city"]);
        Assert.Equal("IL", acme.Address["bill_state"]);
        Assert.Equal("62701", acme.Address["bill_zip"]);
        Assert.Equal("USA", acme.Address["bill_country"]);

        var kitchen = TestSupport.Contact(bundle, "customer-acme-widgets-kitchen-remodel");
        Assert.Equal("Kitchen Remodel", kitchen.DisplayName);
        Assert.Equal(acme.Ref, kitchen.ParentRef);

        var cafe = TestSupport.Contact(bundle, "customer-cafe-zoe");
        Assert.Equal("Café Zoé", cafe.DisplayName); // Unicode preserved in names
    }

    [Fact]
    public void Vendors_Map1099AndTerms()
    {
        var bundle = TestSupport.Map("lists.xml");
        var mill = TestSupport.Contact(bundle, "vendor-millwork-ltd");
        Assert.Equal("vendor", mill.Kind);
        Assert.Equal(true, mill.Is1099);
        Assert.Equal("Net 15", mill.Terms);
        Assert.Null(mill.CompanyName); // same as display name → omitted

        Assert.Equal(false, TestSupport.Contact(bundle, "vendor-paperworks").Is1099);
    }

    [Fact]
    public void Items_MapTypesAccountsAndTaxable()
    {
        var bundle = TestSupport.Map("lists.xml");
        var byName = bundle.Items.ToDictionary(i => i.Name);

        var service = byName["Consulting Hours"];
        Assert.Equal("service", service.Type);
        Assert.Equal("85", service.SalesPrice);
        Assert.Equal("account-consulting-income", service.IncomeAccountRef);
        Assert.Equal(true, service.Taxable); // TaxCodeRef "Tax"

        var inventory = byName["Standard Widget"];
        Assert.Equal("inventory", inventory.Type);
        Assert.Equal("10", inventory.SalesPrice);
        Assert.Equal("5", inventory.PurchaseCost);
        Assert.Equal("account-cost-of-goods-sold", inventory.ExpenseAccountRef);

        Assert.Equal("non_inventory", byName["Delivery Service"].Type);
        Assert.Equal("discount", byName["Loyalty Discount"].Type);
        Assert.Null(byName["Loyalty Discount"].SalesPrice); // a rate is not a price
    }

    [Fact]
    public void Refs_AreDeterministicAcrossRuns()
    {
        var a = TestSupport.Map("lists.xml", "invoices.xml");
        var b = TestSupport.Map("lists.xml", "invoices.xml");
        Assert.Equal(
            a.Accounts.Select(x => x.Ref).ToList(),
            b.Accounts.Select(x => x.Ref).ToList());
        Assert.Equal(
            a.Transactions.Select(x => x.Ref).ToList(),
            b.Transactions.Select(x => x.Ref).ToList());
    }
}
