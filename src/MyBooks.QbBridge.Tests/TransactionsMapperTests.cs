using MyBooks.QbBridge.Core;
using Xunit;

namespace MyBooks.QbBridge.Tests;

public sealed class TransactionsMapperTests
{
    private static ImportBundle All() => TestSupport.Map(
        "lists.xml", "invoices.xml", "payments.xml", "purchases.xml", "banking.xml", "journal.xml");

    [Fact]
    public void EveryTransactionBalances()
    {
        var bundle = All();
        // journal_entry JE-2 is deliberately unbalanced in the fixture.
        TestSupport.AssertAllBalanced(bundle, allowUnbalancedJournal: true);
        Assert.Contains(bundle.Transactions, t => t.Ref == "journal_entry-je-2");
        Assert.Contains(bundle.Warnings, w => w.Severity == "error" && w.Message.Contains("unbalanced"));
    }

    [Fact]
    public void Invoice_BuildsArIncomeAndTaxLines()
    {
        var bundle = All();
        var invoice = TestSupport.TxnByRef(bundle, "invoice-1001");
        Assert.Equal("2026-01-05", invoice.Date);
        Assert.Equal("2026-02-04", invoice.DueDate);
        Assert.Equal("customer-acme-widgets", invoice.ContactRef);
        Assert.Equal("January consulting", invoice.Memo);

        var ar = Assert.Single(invoice.Lines, l => l.AccountRef == "account-accounts-receivable");
        Assert.Equal("291.60", ar.Debit);
        Assert.Equal("customer-acme-widgets", ar.CustomerRef);

        var tax = Assert.Single(invoice.Lines, l => l.AccountRef == "account-sales-tax-payable");
        Assert.Equal("21.60", tax.Credit);

        var serviceLine = Assert.Single(invoice.Lines, l => l.ItemRef == "item-consulting-hours");
        Assert.Equal("170.00", serviceLine.Credit);
        Assert.Equal("account-consulting-income", serviceLine.AccountRef);
        Assert.Equal("2", serviceLine.Quantity);
        Assert.Equal("85", serviceLine.UnitPrice);
        Assert.Equal("Jobs:Kitchen", serviceLine.ClassName);

        var widgetLine = Assert.Single(invoice.Lines, l => l.ItemRef == "item-standard-widget");
        Assert.Equal("100.00", widgetLine.Credit);
    }

    [Fact]
    public void CreditMemo_MirrorsInvoice()
    {
        var bundle = All();
        var memo = TestSupport.TxnByRef(bundle, "credit_memo-2001");
        var ar = Assert.Single(memo.Lines, l => l.AccountRef == "account-accounts-receivable");
        Assert.Equal("54.00", ar.Credit);
        Assert.Equal("customer-acme-widgets", ar.CustomerRef);
        var income = Assert.Single(memo.Lines, l => l.ItemRef == "item-consulting-hours");
        Assert.Equal("50.00", income.Debit);
    }

    [Fact]
    public void SalesReceipt_DebitsDepositAccount()
    {
        var bundle = All();
        var receipt = TestSupport.TxnByRef(bundle, "sales_receipt-sr-1");
        var deposit = Assert.Single(receipt.Lines, l => l.Debit is not null);
        Assert.Equal("account-checking", deposit.AccountRef);
        Assert.Equal("30.00", deposit.Debit);
    }

    [Fact]
    public void Estimate_IsIncludedAsNonPostingType()
    {
        var bundle = All();
        var estimate = TestSupport.TxnByRef(bundle, "estimate-est-1");
        Assert.Equal("estimate", estimate.Type);
        Assert.Contains(bundle.Warnings, w => w.Message.Contains("estimate/purchase-order"));
    }

    [Fact]
    public void ReceivePayment_ApplicationsAndRemainder()
    {
        var bundle = All();
        var payment = TestSupport.Txn(bundle, "customer_payment");
        var deposit = Assert.Single(payment.Lines, l => l.AccountRef == "account-undeposited-funds");
        Assert.Equal("291.60", deposit.Debit);

        var applied = Assert.Single(payment.Lines, l => l.Memo == "Applied to Invoice 1001");
        Assert.Equal("200.00", applied.Credit);
        Assert.Equal("customer-acme-widgets", applied.CustomerRef);

        // Unapplied remainder plugs to AR with the customer attached.
        var remainder = Assert.Single(payment.Lines, l => l.Memo == "Residual to balance");
        Assert.Equal("91.60", remainder.Credit);
        Assert.Equal("customer-acme-widgets", remainder.CustomerRef);
    }

    [Fact]
    public void Bill_ExpenseAndItemLinesCreditAp()
    {
        var bundle = All();
        var bill = TestSupport.TxnByRef(bundle, "bill-b-77");
        Assert.Equal(3, bill.Lines.Count); // AP + rent expense + widget item; expense lines are not double-counted as item lines
        Assert.Equal("2026-02-16", bill.DueDate);
        Assert.Equal("vendor-millwork-ltd", bill.ContactRef);

        var ap = Assert.Single(bill.Lines, l => l.AccountRef == "account-accounts-payable");
        Assert.Equal("1250.00", ap.Credit);
        Assert.Equal("vendor-millwork-ltd", ap.VendorRef);

        var rent = Assert.Single(bill.Lines, l => l.AccountRef == "account-office-rent");
        Assert.Equal("1200.00", rent.Debit);

        // Inventory item line debits the item's asset account.
        var widget = Assert.Single(bill.Lines, l => l.ItemRef == "item-standard-widget");
        Assert.Equal("account-inventory-asset", widget.AccountRef);
        Assert.Equal("50.00", widget.Debit);
        Assert.Equal("10", widget.Quantity);
        Assert.Equal("5", widget.UnitPrice);
    }

    [Fact]
    public void VendorCredit_AndItemReceipt_AndPurchaseOrder()
    {
        var bundle = All();

        var credit = TestSupport.TxnByRef(bundle, "vendor_credit-vc-1");
        var ap = Assert.Single(credit.Lines, l => l.AccountRef == "account-accounts-payable");
        Assert.Equal("100.00", ap.Debit);
        var supplies = Assert.Single(credit.Lines, l => l.AccountRef == "account-office-supplies");
        Assert.Equal("100.00", supplies.Credit);

        var receipt = TestSupport.TxnByRef(bundle, "item_receipt-ir-1");
        Assert.Contains(receipt.Lines, l => l.AccountRef == "account-inventory-asset" && l.Debit == "200.00");

        var po = TestSupport.TxnByRef(bundle, "purchase_order-po-9");
        Assert.Equal("purchase_order", po.Type);
        Assert.Contains(po.Lines, l => l.Credit == "800.00");
    }

    [Fact]
    public void BillPayment_DebitsApCreditsBank()
    {
        var bundle = All();
        var payment = TestSupport.TxnByRef(bundle, "bill_payment-bp-1");
        var bank = Assert.Single(payment.Lines, l => l.AccountRef == "account-checking");
        Assert.Equal("3150.00", bank.Credit);
        var ap = Assert.Single(payment.Lines, l => l.AccountRef == "account-accounts-payable");
        Assert.Equal("3150.00", ap.Debit);
        Assert.Equal("vendor-millwork-ltd", ap.VendorRef);
        Assert.Equal("Applied to Bill B-77", ap.Memo);
    }

    [Fact]
    public void CheckAndCardTransactions()
    {
        var bundle = All();

        var check = TestSupport.TxnByRef(bundle, "check-1042");
        Assert.Equal(2, check.Lines.Count); // bank + one expense line
        Assert.Equal("vendor-millwork-ltd", check.ContactRef); // payee resolved by ListID
        Assert.Contains(check.Lines, l => l.AccountRef == "account-checking" && l.Credit == "250.00");
        Assert.Contains(check.Lines, l => l.AccountRef == "account-office-supplies" && l.Debit == "250.00");

        // AP-coded check expense line: payee (PayeeEntityRef) becomes the vendor.
        var apCheck = TestSupport.TxnByRef(bundle, "check-1043");
        Assert.Equal("vendor-millwork-ltd", apCheck.ContactRef);
        var apLine = Assert.Single(apCheck.Lines, l => l.AccountRef == "account-accounts-payable");
        Assert.Equal("vendor-millwork-ltd", apLine.VendorRef);

        var charge = TestSupport.TxnByRef(bundle, "credit_card_charge-ccc-1");
        Assert.Contains(charge.Lines, l => l.AccountRef == "account-business-credit-card" && l.Credit == "75.25");
        Assert.Contains(charge.Lines, l => l.Debit == "75.25");

        var credit = TestSupport.TxnByRef(bundle, "credit_card_credit-ccr-1");
        Assert.Contains(credit.Lines, l => l.AccountRef == "account-business-credit-card" && l.Debit == "25.00");
        Assert.Contains(credit.Lines, l => l.Credit == "25.00");
    }

    [Fact]
    public void Deposit_PaymentLineCreditsUndepositedWithCustomer()
    {
        var bundle = All();
        var deposit = TestSupport.TxnByRef(bundle, "deposit-dep-1");
        var main = Assert.Single(deposit.Lines, l => l.AccountRef == "account-checking");
        Assert.Equal("600.00", main.Debit);

        var rebate = Assert.Single(deposit.Lines, l => l.AccountRef == "account-other-income");
        Assert.Equal("400.00", rebate.Credit);
        Assert.Equal("Rebate", rebate.Memo);

        // RP-1 was exported in payments.xml, so the customer cross-reference resolves.
        var fromPayment = Assert.Single(deposit.Lines, l => l.AccountRef == "account-undeposited-funds");
        Assert.Equal("200.00", fromPayment.Credit);
        Assert.Equal("customer-acme-widgets", fromPayment.CustomerRef);
        Assert.Equal("Deposit of payment PAY-9", fromPayment.Memo);
    }

    [Fact]
    public void Transfer_MovesBetweenAccounts()
    {
        var bundle = All();
        var transfer = TestSupport.TxnByRef(bundle, "transfer-tr-1");
        Assert.Contains(transfer.Lines, l => l.AccountRef == "account-savings" && l.Debit == "500.00");
        Assert.Contains(transfer.Lines, l => l.AccountRef == "account-checking" && l.Credit == "500.00");
    }

    [Fact]
    public void JournalEntry_AsPostedWithEntityAndClass()
    {
        var bundle = All();
        var je = TestSupport.TxnByRef(bundle, "journal_entry-je-1");
        var ar = Assert.Single(je.Lines, l => l.AccountRef == "account-accounts-receivable");
        Assert.Equal("1000.00", ar.Debit);
        Assert.Equal("customer-acme-widgets", ar.CustomerRef);
        var income = Assert.Single(je.Lines, l => l.AccountRef == "account-consulting-income");
        Assert.Equal("1000.00", income.Credit);
        Assert.Equal("Jobs:Kitchen", income.ClassName);
    }

    [Fact]
    public void Transactions_WithoutLists_StillBalanceViaStubs()
    {
        var bundle = TestSupport.Map("invoices.xml");
        TestSupport.AssertAllBalanced(bundle);
        Assert.Contains(bundle.Accounts, a => a.Ref == "account-accounts-receivable" && a.IsStub);
        Assert.Contains(bundle.Warnings, w => w.Message.Contains("stub account"));
        // Item was not listed: stub item, income falls back to Unclassified Income.
        Assert.Contains(bundle.Items, i => i.IsStub);
        var invoice = TestSupport.TxnByRef(bundle, "invoice-1001");
        Assert.Contains(invoice.Lines, l => l.AccountRef == "account-unclassified-income");
    }

    [Fact]
    public void BadDateTransaction_IsSkippedWithError()
    {
        var xml = """
            <QBXML><QBOPResponse><InvoiceQueryRs><InvoiceRet>
              <TxnID>INV-BAD</TxnID><TxnDate>2026-02-30</TxnDate><RefNumber>9999</RefNumber>
              <TotalAmount>10.00</TotalAmount>
            </InvoiceRet></InvoiceQueryRs></QBOPResponse></QBXML>
            """;
        var bundle = QbXmlMapper.Map(new[] { xml });
        Assert.Empty(bundle.Transactions);
        Assert.Contains(bundle.Warnings, w => w.Severity == "error" && w.Message.Contains("no parseable date"));
    }

    [Fact]
    public void FailedQueryRs_WarnsAndSkipsRecords()
    {
        var xml = """
            <QBXML><QBOPResponse>
              <AccountQueryRs statusCode="3100" statusSeverity="Error" statusMessage="No accounts match">
                <AccountRet><ListID>Acc-X</ListID><Name>Nope</Name><FullName>Nope</FullName><AccountType>Bank</AccountType></AccountRet>
              </AccountQueryRs>
            </QBOPResponse></QBXML>
            """;
        var bundle = QbXmlMapper.Map(new[] { xml });
        Assert.Empty(bundle.Accounts);
        Assert.Contains(bundle.Warnings, w => w.Severity == "error" && w.Message.Contains("AccountQueryRs"));
    }
}
