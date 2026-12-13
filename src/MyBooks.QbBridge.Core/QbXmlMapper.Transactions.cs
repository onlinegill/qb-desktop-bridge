using System.Globalization;
using System.Numerics;
using System.Xml.Linq;

namespace MyBooks.QbBridge.Core;

/// <summary>
/// Transaction mapping (second partial of the mapper): each qbXML
/// transaction element becomes one balanced bundle transaction of ledger
/// lines. See docs/contracts/qb-bundle.md for the per-type table.
/// </summary>
public static partial class QbXmlMapper
{
    private sealed partial class State
    {
        private sealed record TxnHeader(
            string BundleType,
            string Source,
            string DateIso,
            DateOnly Date,
            string? TxnId,
            string? Number,
            string? Memo,
            string? ClassName,
            string? DueDate);

        private List<XElement> CollectElements(List<XDocument> docs, string name) =>
            docs.SelectMany(d => QbXml.AllByName(d, new HashSet<string> { name }))
                .Where(el => !el.Ancestors().Any(a =>
                    a.Name.LocalName.EndsWith("QueryRs", StringComparison.Ordinal) && !QbXml.IsOk(a)))
                .ToList();

        private void MapTransactions(List<XDocument> docs)
        {
            var defs = new (string Element, string BundleType)[]
            {
                ("InvoiceRet", "invoice"),
                ("CreditMemoRet", "credit_memo"),
                ("SalesReceiptRet", "sales_receipt"),
                ("ReceivePaymentRet", "customer_payment"),
                ("BillRet", "bill"),
                ("VendorCreditRet", "vendor_credit"),
                ("ItemReceiptRet", "item_receipt"),
                ("BillPaymentRet", "bill_payment"),
                ("BillPaymentCheckRet", "bill_payment"),
                ("CheckRet", "check"),
                ("CreditCardChargeRet", "credit_card_charge"),
                ("CreditCardCreditRet", "credit_card_credit"),
                ("DepositRet", "deposit"),
                ("TransferRet", "transfer"),
                ("JournalEntryRet", "journal_entry"),
                ("EstimateRet", "estimate"),
                ("PurchaseOrderRet", "purchase_order"),
            };

            var txns = new List<(XElement El, string BundleType)>();
            foreach (var (element, bundleType) in defs)
            {
                foreach (var el in CollectElements(docs, element))
                {
                    txns.Add((el, bundleType));
                }
            }

            // Canonical order regardless of response interleaving.
            var ordered = txns
                .OrderBy(t => QbDates.ParseQbDate(QbXml.Text(t.El, "TxnDate")) ?? "")
                .ThenBy(t => t.BundleType, StringComparer.Ordinal)
                .ThenBy(t => QbXml.Text(t.El, "RefNumber") ?? "", StringComparer.Ordinal)
                .ThenBy(t => QbXml.Text(t.El, "TxnID") ?? "", StringComparer.Ordinal)
                .ToList();

            // Cross-reference: TxnID → customer, for deposit payment lines.
            foreach (var (el, _) in ordered)
            {
                var txnId = QbXml.Text(el, "TxnID");
                if (txnId is null) continue;
                var (custListId, custFullName) = QbXml.Ref(el, "CustomerRef");
                if (custListId is not null || custFullName is not null)
                {
                    _txnCustomerRefById[txnId] = EnsureCustomer(custListId, custFullName).Ref;
                }
            }

            foreach (var (el, bundleType) in ordered)
            {
                switch (bundleType)
                {
                    case "invoice": MapSalesSide(el, "invoice", isCreditMemo: false, depositMain: false); break;
                    case "credit_memo": MapSalesSide(el, "credit_memo", isCreditMemo: true, depositMain: false); break;
                    case "estimate":
                        _nonPostingCount++;
                        MapSalesSide(el, "estimate", isCreditMemo: false, depositMain: false);
                        break;
                    case "sales_receipt": MapSalesSide(el, "sales_receipt", isCreditMemo: false, depositMain: true); break;
                    case "customer_payment": MapReceivePayment(el); break;
                    case "bill": MapPurchase(el, "bill", linesAreCredits: false); break;
                    case "item_receipt": MapPurchase(el, "item_receipt", linesAreCredits: false); break;
                    case "vendor_credit": MapPurchase(el, "vendor_credit", linesAreCredits: true); break;
                    case "purchase_order":
                        _nonPostingCount++;
                        MapPurchase(el, "purchase_order", linesAreCredits: false);
                        break;
                    case "bill_payment": MapBillPayment(el); break;
                    case "check": MapCheckLike(el, "check"); break;
                    case "credit_card_charge": MapCheckLike(el, "credit_card_charge"); break;
                    case "credit_card_credit": MapCheckLike(el, "credit_card_credit"); break;
                    case "deposit": MapDeposit(el); break;
                    case "transfer": MapTransfer(el); break;
                    case "journal_entry": MapJournalEntry(el); break;
                }
            }
        }

        private TxnHeader? ParseHeader(XElement el, string bundleType)
        {
            var rawDate = QbXml.Text(el, "TxnDate");
            var iso = QbDates.ParseQbDate(rawDate);
            if (iso is null || !QbDates.TryParseIso(iso, out var date))
            {
                _b.Warn("error",
                    $"{bundleType} transaction ({QbXml.Text(el, "RefNumber") ?? QbXml.Text(el, "TxnID") ?? "no number"}) has no parseable date (\"{rawDate ?? ""}\") and was skipped.",
                    el.Name.LocalName);
                return null;
            }
            if (QbXml.Child(el, "CurrencyRef") is not null) _currencyCount++;
            var due = DueDateOf(el, date);
            return new TxnHeader(
                bundleType,
                el.Name.LocalName,
                iso,
                date,
                QbXml.Text(el, "TxnID"),
                QbXml.Text(el, "RefNumber"),
                QbXml.Text(el, "Memo"),
                ClassNameOf(el),
                string.IsNullOrEmpty(due) ? null : due);
        }

        private void FinishTxn(TxnHeader header, List<ImportLine> lines, string? contactRef)
        {
            if (lines.Count == 0)
            {
                _b.Warn("warning",
                    $"{header.BundleType} transaction {header.Number ?? header.TxnId ?? "(unnumbered)"} on {header.DateIso} has no non-zero lines and was skipped.",
                    header.Source);
                return;
            }
            var net = NetSigned(lines);
            if (!net.IsZero)
            {
                _b.Warn("error",
                    $"{header.BundleType} transaction {header.Number ?? header.TxnId ?? "(unnumbered)"} on {header.DateIso} is unbalanced (net {MoneyText.FormatCents(net)}); it was kept for review.",
                    header.Source);
            }

            string baseRef;
            if (!string.IsNullOrEmpty(header.Number))
            {
                baseRef = $"{header.BundleType}-{Slug.SlugifyRef(header.Number!)}";
            }
            else if (!string.IsNullOrEmpty(header.TxnId))
            {
                baseRef = $"{header.BundleType}-{Slug.SlugifyRef(header.TxnId!)}";
            }
            else
            {
                _txnSeqByType.TryGetValue(header.BundleType, out var seq);
                _txnSeqByType[header.BundleType] = seq + 1;
                baseRef = $"{header.BundleType}-{seq + 1}";
            }

            _b.Transactions.Add(new ImportTransaction
            {
                Ref = _b.TransactionRef(baseRef),
                Type = header.BundleType,
                Date = header.DateIso,
                Number = NullIfEmpty(header.Number),
                Memo = NullIfEmpty(header.Memo),
                ContactRef = contactRef,
                DueDate = header.DueDate,
                Lines = lines,
            });
        }

        // ------------------------------------------------------------ line builders

        private string SalesAccountForItem(ItemInfo? item) =>
            item?.Item.IncomeAccountRef ?? StubAccountNamed("Unclassified Income", "income").Ref;

        private string PurchaseAccountForItem(ItemInfo? item)
        {
            if (item is not null && item.Item.Type == "inventory")
            {
                return item.AssetAccountRef ?? StubAccountNamed("Inventory Asset", "other_current_asset").Ref;
            }
            return item?.Item.ExpenseAccountRef ?? StubAccountNamed("Unclassified Expense", "expense").Ref;
        }

        // Item-bearing line elements only — ExpenseLineRet also ends in
        // "LineRet" and must not be treated as an item line.
        private static bool IsItemLineName(string localName) => localName switch
        {
            "InvoiceLineRet" or "CreditMemoLineRet" or "SalesReceiptLineRet" or "EstimateLineRet"
                or "ItemLineRet" or "SalesOrderLineRet" => true,
            _ => false,
        };

        private static bool IsItemGroupName(string localName) =>
            localName.Contains("Group", StringComparison.Ordinal) &&
            localName.EndsWith("LineGroupRet", StringComparison.Ordinal);

        private BigInteger? LineAmountCents(XElement lineEl, string source)
        {
            var amount = AmountCentsOrWarn(QbXml.Text(lineEl, "Amount"), "line", source);
            if (amount is not null) return amount;
            var qty = QbXml.Text(lineEl, "Quantity");
            var price = QbXml.FirstText(lineEl, "Rate", "Cost", "UnitPrice");
            var computed = MoneyText.MultiplyToCents(qty, price);
            if (computed is null && (qty is not null || price is not null))
            {
                _b.Warn("warning", $"Line in {source} has neither a parseable Amount nor Quantity×Price and was skipped.", source);
            }
            return computed;
        }

        private void ProcessItemLines(
            XElement el,
            List<ImportLine> lines,
            bool areDebits,
            string? headerClass,
            Func<ItemInfo?, string> accountForItem,
            string source)
        {
            foreach (var child in el.Elements())
            {
                var name = child.Name.LocalName;
                var isGroup = IsItemGroupName(name);
                var isLine = IsItemLineName(name);
                if (!isLine && !isGroup) continue;

                if (isGroup)
                {
                    var nested = child.Elements()
                        .Where(c => IsItemLineName(c.Name.LocalName))
                        .ToList();
                    if (nested.Count > 0)
                    {
                        foreach (var n in nested) ProcessOneItemLine(n, lines, areDebits, headerClass, accountForItem, source);
                        continue;
                    }
                    // Group total as a single unclassified line (no item).
                    var groupAmount = AmountCentsOrWarn(
                        QbXml.FirstText(child, "TotalAmount", "Amount"), "group line", source);
                    if (groupAmount is not null)
                    {
                        var signed = areDebits ? groupAmount.Value : -groupAmount.Value;
                        AddLine(lines, accountForItem(null),
                            signed, NullIfEmpty(QbXml.Text(child, "Desc")), className: ClassNameOf(child) ?? headerClass);
                    }
                    continue;
                }

                ProcessOneItemLine(child, lines, areDebits, headerClass, accountForItem, source);
            }
        }

        private void ProcessOneItemLine(
            XElement lineEl,
            List<ImportLine> lines,
            bool areDebits,
            string? headerClass,
            Func<ItemInfo?, string> accountForItem,
            string source)
        {
            var amount = LineAmountCents(lineEl, source);
            if (amount is null) return;
            var (itemListId, itemFullName) = QbXml.Ref(lineEl, "ItemRef");
            // Text-only lines (no ItemRef) stay item-less; no stub item is invented.
            var item = itemListId is null && itemFullName is null ? null : EnsureItem(itemListId, itemFullName);
            var signed = areDebits ? amount.Value : -amount.Value;
            string? customerRef = null;
            var (custId, custFull) = QbXml.Ref(lineEl, "CustomerRef");
            if (custId is not null || custFull is not null) customerRef = EnsureCustomer(custId, custFull).Ref;
            string? vendorRef = null;
            var (vendId, vendFull) = QbXml.Ref(lineEl, "VendorRef");
            if (vendId is not null || vendFull is not null) vendorRef = EnsureVendor(vendId, vendFull).Ref;

            AddLine(lines,
                accountForItem(item),
                signed,
                memo: QbXml.FirstText(lineEl, "Memo", "Desc"),
                customerRef: customerRef,
                vendorRef: vendorRef,
                itemRef: item?.Item.Ref,
                quantity: MoneyText.ParseDecimal(QbXml.Text(lineEl, "Quantity")),
                unitPrice: MoneyText.ParseDecimal(QbXml.FirstText(lineEl, "Rate", "Cost", "UnitPrice")),
                className: ClassNameOf(lineEl) ?? headerClass);
        }

        private void ProcessExpenseLines(
            XElement el,
            List<ImportLine> lines,
            bool areDebits,
            string? headerClass,
            string source)
        {
            foreach (var child in QbXml.Children(el, "ExpenseLineRet"))
            {
                var amount = LineAmountCents(child, source);
                if (amount is null) continue;
                var (acctListId, acctFullName) = QbXml.Ref(child, "AccountRef");
                if (acctListId is null && acctFullName is null)
                {
                    _b.Warn("warning", $"Expense line in {source} names no account and was skipped.", source);
                    continue;
                }
                var account = EnsureAccountByListOrName(acctListId, acctFullName, "expense");
                string? customerRef = null;
                var (custId, custFull) = QbXml.Ref(child, "CustomerRef");
                if (custId is not null || custFull is not null) customerRef = EnsureCustomer(custId, custFull).Ref;
                string? vendorRef = null;
                var (vendId, vendFull) = QbXml.Ref(child, "VendorRef");
                if (vendId is not null || vendFull is not null) vendorRef = EnsureVendor(vendId, vendFull).Ref;

                var signed = areDebits ? amount.Value : -amount.Value;
                AddLine(lines, account.Ref, signed,
                    memo: QbXml.FirstText(child, "Memo", "Desc"),
                    customerRef: customerRef,
                    vendorRef: vendorRef,
                    quantity: MoneyText.ParseDecimal(QbXml.Text(child, "Quantity")),
                    unitPrice: MoneyText.ParseDecimal(QbXml.FirstText(child, "Rate", "Cost", "UnitPrice")),
                    className: ClassNameOf(child) ?? headerClass);
            }
        }

        private static string AppliedMemo(XElement applied)
        {
            var type = QbXml.Text(applied, "TxnType");
            var number = QbXml.Text(applied, "RefNumber");
            var core = string.Join(" ", new[] { type, number }.Where(s => !string.IsNullOrEmpty(s)));
            return string.IsNullOrEmpty(core) ? "Applied amount" : $"Applied to {core}";
        }

        // ------------------------------------------------------------ sales side

        private void MapSalesSide(XElement el, string bundleType, bool isCreditMemo, bool depositMain)
        {
            var header = ParseHeader(el, bundleType);
            if (header is null) return;

            var (custListId, custFullName) = QbXml.Ref(el, "CustomerRef");
            var customer = custListId is not null || custFullName is not null
                ? EnsureCustomer(custListId, custFullName)
                : null;

            var details = new List<ImportLine>();
            ProcessItemLines(el, details, areDebits: isCreditMemo, header.ClassName, SalesAccountForItem, header.Source);

            var tax = AmountCentsOrWarn(QbXml.Text(el, "TaxAmount"), "sales tax", header.Source) ?? BigInteger.Zero;
            if (!tax.IsZero)
            {
                AddLine(details, SalesTaxPayable().Ref, isCreditMemo ? tax : -tax, "Sales tax");
            }
            var shipping = AmountCentsOrWarn(QbXml.Text(el, "ShippingAmount"), "shipping", header.Source) ?? BigInteger.Zero;
            if (!shipping.IsZero)
            {
                AddLine(details, StubAccountNamed("Shipping Income", "other_income").Ref,
                    isCreditMemo ? shipping : -shipping, "Shipping");
            }
            var discount = AmountCentsOrWarn(QbXml.Text(el, "DiscountAmount"), "discount", header.Source) ?? BigInteger.Zero;
            if (!discount.IsZero)
            {
                AddLine(details, StubAccountNamed("Sales Discounts", "income").Ref,
                    isCreditMemo ? -discount : discount, "Sales discount");
            }

            var total = AmountCentsOrWarn(QbXml.Text(el, "TotalAmount"), "total", header.Source);
            var mainSigned = total is not null
                ? (isCreditMemo ? -total.Value : total.Value)
                : -NetSigned(details);

            string mainAccountRef;
            string? mainCustomerRef = null;
            if (depositMain)
            {
                var (depListId, depFullName) = QbXml.Ref(el, "DepositToAccountRef");
                mainAccountRef = depListId is not null || depFullName is not null
                    ? EnsureAccountByListOrName(depListId, depFullName, "bank").Ref
                    : UndepositedFunds().Ref;
            }
            else
            {
                mainAccountRef = AccountsReceivable().Ref;
                mainCustomerRef = customer?.Ref;
            }

            var lines = new List<ImportLine>();
            AddLine(lines, mainAccountRef, mainSigned, customerRef: mainCustomerRef);
            lines.AddRange(details);
            BalanceWithPlug(lines, StubAccountNamed("Unclassified Income", "income").Ref, "Unclassified Income",
                $"{bundleType} {header.Number ?? header.TxnId ?? ""}".Trim(), header.Source);
            FinishTxn(header, lines, customer?.Ref);
        }

        private void MapReceivePayment(XElement el)
        {
            var header = ParseHeader(el, "customer_payment");
            if (header is null) return;
            var (custListId, custFullName) = QbXml.Ref(el, "CustomerRef");
            var customer = custListId is not null || custFullName is not null
                ? EnsureCustomer(custListId, custFullName)
                : null;

            var details = new List<ImportLine>();
            var appliedSum = BigInteger.Zero;
            foreach (var applied in QbXml.Children(el, "AppliedToTxnRet"))
            {
                var amount = AmountCentsOrWarn(QbXml.Text(applied, "Amount"), "applied amount", header.Source);
                if (amount is null) continue;
                appliedSum += amount.Value;
                AddLine(details, AccountsReceivable().Ref, -amount.Value, AppliedMemo(applied),
                    customerRef: customer?.Ref, className: header.ClassName);
            }

            var total = AmountCentsOrWarn(QbXml.Text(el, "TotalAmount"), "total", header.Source) ?? appliedSum;
            var (depListId, depFullName) = QbXml.Ref(el, "DepositToAccountRef");
            var depositAccount = depListId is not null || depFullName is not null
                ? EnsureAccountByListOrName(depListId, depFullName, "bank")
                : UndepositedFunds();

            var lines = new List<ImportLine>();
            AddLine(lines, depositAccount.Ref, total);
            lines.AddRange(details);
            BalanceWithPlug(lines, AccountsReceivable().Ref, "Accounts Receivable",
                $"customer_payment {header.Number ?? header.TxnId ?? ""}".Trim(), header.Source,
                customerRef: customer?.Ref);
            FinishTxn(header, lines, customer?.Ref);
        }

        // ------------------------------------------------------------ purchases side

        private void MapPurchase(XElement el, string bundleType, bool linesAreCredits)
        {
            var header = ParseHeader(el, bundleType);
            if (header is null) return;
            var (vendListId, vendFullName) = QbXml.Ref(el, "VendorRef");
            var vendor = vendListId is not null || vendFullName is not null
                ? EnsureVendor(vendListId, vendFullName)
                : null;

            var areDebits = !linesAreCredits;
            var details = new List<ImportLine>();
            ProcessExpenseLines(el, details, areDebits, header.ClassName, header.Source);
            ProcessItemLines(el, details, areDebits, header.ClassName, PurchaseAccountForItem, header.Source);

            var total = AmountCentsOrWarn(QbXml.Text(el, "TotalAmount"), "total", header.Source);
            var mainSigned = total is not null
                ? (linesAreCredits ? total.Value : -total.Value)
                : -NetSigned(details);

            var lines = new List<ImportLine>();
            AddLine(lines, AccountsPayable().Ref, mainSigned, vendorRef: vendor?.Ref);
            lines.AddRange(details);
            BalanceWithPlug(lines, StubAccountNamed("Unclassified Expense", "expense").Ref, "Unclassified Expense",
                $"{bundleType} {header.Number ?? header.TxnId ?? ""}".Trim(), header.Source,
                vendorRef: vendor?.Ref);
            FinishTxn(header, lines, vendor?.Ref);
        }

        private void MapBillPayment(XElement el)
        {
            var header = ParseHeader(el, "bill_payment");
            if (header is null) return;
            // Real QB24 bill-payment checks name the payee in PayeeEntityRef;
            // VendorRef is the older/alternate surface.
            var (vendListId, vendFullName) = QbXml.Ref(el, "PayeeEntityRef");
            if (vendListId is null && vendFullName is null) (vendListId, vendFullName) = QbXml.Ref(el, "VendorRef");
            var vendor = vendListId is not null || vendFullName is not null
                ? EnsureVendor(vendListId, vendFullName)
                : null;

            var details = new List<ImportLine>();
            var appliedSum = BigInteger.Zero;
            foreach (var applied in QbXml.Children(el, "AppliedToTxnRet"))
            {
                var amount = AmountCentsOrWarn(QbXml.Text(applied, "Amount"), "applied amount", header.Source);
                if (amount is null) continue;
                appliedSum += amount.Value;
                AddLine(details, AccountsPayable().Ref, amount.Value, AppliedMemo(applied),
                    vendorRef: vendor?.Ref, className: header.ClassName);
            }

            var total = AmountCentsOrWarn(QbXml.Text(el, "TotalAmount"), "total", header.Source) ?? appliedSum;

            ImportAccount mainAccount;
            var (bankListId, bankFullName) = QbXml.Ref(el, "BankAccountRef");
            var (cardListId, cardFullName) = QbXml.Ref(el, "CreditCardAccountRef");
            if (bankListId is not null || bankFullName is not null)
            {
                mainAccount = EnsureAccountByListOrName(bankListId, bankFullName, "bank");
            }
            else if (cardListId is not null || cardFullName is not null)
            {
                mainAccount = EnsureAccountByListOrName(cardListId, cardFullName, "credit_card");
            }
            else
            {
                _b.Warn("warning", $"bill_payment {header.Number ?? header.TxnId ?? ""} names no bank/credit-card account; \"Bank Account\" stub created.", header.Source);
                mainAccount = StubAccountNamed("Bank Account", "bank");
            }

            var lines = new List<ImportLine>();
            AddLine(lines, mainAccount.Ref, -total);
            lines.AddRange(details);
            BalanceWithPlug(lines, AccountsPayable().Ref, "Accounts Payable",
                $"bill_payment {header.Number ?? header.TxnId ?? ""}".Trim(), header.Source,
                vendorRef: vendor?.Ref);
            FinishTxn(header, lines, vendor?.Ref);
        }

        private ImportContact ResolvePayee(string? listId, string? fullName)
        {
            var vendor = FindContact("vendor", listId, fullName);
            if (vendor is not null) return vendor;
            var customer = FindContact("customer", listId, fullName);
            if (customer is not null) return customer;
            _payeeStubCount++;
            return EnsureVendor(listId, fullName);
        }

        private void MapCheckLike(XElement el, string bundleType)
        {
            var header = ParseHeader(el, bundleType);
            if (header is null) return;
            var isCredit = bundleType == "credit_card_credit";

            var details = new List<ImportLine>();
            ProcessExpenseLines(el, details, areDebits: !isCredit, header.ClassName, header.Source);
            ProcessItemLines(el, details, areDebits: !isCredit, header.ClassName, PurchaseAccountForItem, header.Source);

            var amount = AmountCentsOrWarn(QbXml.Text(el, "Amount"), "amount", header.Source)
                         ?? AmountCentsOrWarn(QbXml.Text(el, "TotalAmount"), "total", header.Source);
            var mainSigned = amount is not null
                ? (isCredit ? amount.Value : -amount.Value)
                : -NetSigned(details);

            var (acctListId, acctFullName) = QbXml.Ref(el, "AccountRef");
            ImportAccount mainAccount;
            if (acctListId is not null || acctFullName is not null)
            {
                mainAccount = EnsureAccountByListOrName(acctListId, acctFullName,
                    bundleType == "check" ? "bank" : "credit_card");
            }
            else
            {
                mainAccount = StubAccountNamed(bundleType == "check" ? "Bank Account" : "Credit Card", bundleType == "check" ? "bank" : "credit_card");
                _b.Warn("warning", $"{bundleType} {header.Number ?? header.TxnId ?? ""} names no account; a stub account was created.", header.Source);
            }

            // Real QB24 checks name the payee in PayeeEntityRef.
            var (payeeListId, payeeFullName) = QbXml.Ref(el, "PayeeEntityRef");
            if (payeeListId is null && payeeFullName is null) (payeeListId, payeeFullName) = QbXml.Ref(el, "PayeeRef");
            if (payeeListId is null && payeeFullName is null) (payeeListId, payeeFullName) = QbXml.Ref(el, "EntityRef");
            ImportContact? payee = null;
            if (payeeListId is not null || payeeFullName is not null)
            {
                payee = ResolvePayee(payeeListId, payeeFullName);
            }

            var lines = new List<ImportLine>();
            AddLine(lines, mainAccount.Ref, mainSigned);
            lines.AddRange(details);

            // AP-coded expense lines must carry a vendor (subledger rule);
            // when the line itself names none, the check's payee is the vendor.
            if (payeeListId is not null || payeeFullName is not null)
            {
                var apVendorRef = payee?.Kind == "vendor" ? payee.Ref : EnsureVendor(payeeListId, payeeFullName).Ref;
                foreach (var l in lines)
                {
                    if (string.IsNullOrEmpty(l.VendorRef)
                        && _b.AccountsList.FirstOrDefault(a => a.Ref == l.AccountRef)?.Type == "accounts_payable")
                    {
                        l.VendorRef = apVendorRef;
                    }
                }
            }
            BalanceWithPlug(lines, StubAccountNamed("Unclassified Expense", "expense").Ref, "Unclassified Expense",
                $"{bundleType} {header.Number ?? header.TxnId ?? ""}".Trim(), header.Source);
            FinishTxn(header, lines, payee?.Ref);
        }

        // ------------------------------------------------------------ banking / other

        private void MapDeposit(XElement el)
        {
            var header = ParseHeader(el, "deposit");
            if (header is null) return;

            var details = new List<ImportLine>();
            var detailSum = BigInteger.Zero;
            foreach (var line in QbXml.Children(el, "DepositLineRet"))
            {
                var paymentLine = QbXml.Child(line, "PaymentTxnLineRet");
                // A payment-deposit line carries its amount inside PaymentTxnLineRet.
                var amount = AmountCentsOrWarn(
                    paymentLine is not null ? QbXml.Text(paymentLine, "Amount") : QbXml.Text(line, "Amount"),
                    "deposit line", header.Source);
                if (amount is null) continue;
                detailSum += amount.Value;

                if (paymentLine is not null)
                {
                    var payTxnId = QbXml.Text(paymentLine, "TxnID");
                    var custRef = payTxnId is not null && _txnCustomerRefById.TryGetValue(payTxnId, out var r) ? r : null;
                    var payNumber = QbXml.Text(paymentLine, "RefNumber");
                    AddLine(details, UndepositedFunds().Ref, -amount.Value,
                        string.IsNullOrEmpty(payNumber) ? "Deposit of payment" : $"Deposit of payment {payNumber}",
                        customerRef: custRef, className: ClassNameOf(line) ?? header.ClassName);
                    continue;
                }

                var (acctListId, acctFullName) = QbXml.Ref(line, "AccountRef");
                ImportAccount account;
                if (acctListId is not null || acctFullName is not null)
                {
                    account = EnsureAccountByListOrName(acctListId, acctFullName, null);
                }
                else
                {
                    _b.Warn("warning", $"Deposit line in deposit {header.Number ?? header.TxnId ?? ""} names no account; \"Unclassified Income\" stub used.", header.Source);
                    account = StubAccountNamed("Unclassified Income", "income");
                }

                string? customerRef = null;
                string? vendorRef = null;
                var (entListId, entFullName) = QbXml.Ref(line, "EntityRef");
                if (entListId is not null || entFullName is not null)
                {
                    var knownCustomer = FindContact("customer", entListId, entFullName);
                    var knownVendor = FindContact("vendor", entListId, entFullName);
                    if (knownCustomer is not null) customerRef = knownCustomer.Ref;
                    else if (knownVendor is not null) vendorRef = knownVendor.Ref;
                    else if (account.Type == "accounts_receivable") customerRef = EnsureCustomer(entListId, entFullName).Ref;
                    else if (account.Type == "accounts_payable") vendorRef = EnsureVendor(entListId, entFullName).Ref;
                }

                AddLine(details, account.Ref, -amount.Value,
                    memo: QbXml.Text(line, "Memo"),
                    customerRef: customerRef,
                    vendorRef: vendorRef,
                    className: ClassNameOf(line) ?? header.ClassName);
            }

            var total = AmountCentsOrWarn(QbXml.Text(el, "TotalAmount"), "total", header.Source) ?? detailSum;
            var (depListId, depFullName) = QbXml.Ref(el, "DepositToAccountRef");
            ImportAccount mainAccount;
            if (depListId is not null || depFullName is not null)
            {
                mainAccount = EnsureAccountByListOrName(depListId, depFullName, "bank");
            }
            else
            {
                _b.Warn("warning", $"deposit {header.Number ?? header.TxnId ?? ""} names no destination account; \"Bank Account\" stub created.", header.Source);
                mainAccount = StubAccountNamed("Bank Account", "bank");
            }

            var lines = new List<ImportLine>();
            AddLine(lines, mainAccount.Ref, total);
            lines.AddRange(details);
            BalanceWithPlug(lines, StubAccountNamed("Unclassified Income", "income").Ref, "Unclassified Income",
                $"deposit {header.Number ?? header.TxnId ?? ""}".Trim(), header.Source);
            FinishTxn(header, lines, null);
        }

        private void MapTransfer(XElement el)
        {
            var header = ParseHeader(el, "transfer");
            if (header is null) return;
            // Real QB24 names are TransferFromAccountRef/TransferToAccountRef;
            // From/ToAccountRef kept as fallback for older surfaces.
            var (fromListId, fromFullName) = QbXml.Ref(el, "TransferFromAccountRef");
            if (fromListId is null && fromFullName is null) (fromListId, fromFullName) = QbXml.Ref(el, "FromAccountRef");
            var (toListId, toFullName) = QbXml.Ref(el, "TransferToAccountRef");
            if (toListId is null && toFullName is null) (toListId, toFullName) = QbXml.Ref(el, "ToAccountRef");
            if ((fromListId is null && fromFullName is null) || (toListId is null && toFullName is null))
            {
                _b.Warn("error", $"transfer {header.Number ?? header.TxnId ?? ""} does not name both accounts and was skipped.", header.Source);
                return;
            }
            var fromAccount = EnsureAccountByListOrName(fromListId, fromFullName, "bank");
            var toAccount = EnsureAccountByListOrName(toListId, toFullName, "bank");
            var amount = AmountCentsOrWarn(QbXml.Text(el, "Amount"), "transfer amount", header.Source) ?? BigInteger.Zero;

            var lines = new List<ImportLine>();
            AddLine(lines, toAccount.Ref, amount, className: header.ClassName);
            AddLine(lines, fromAccount.Ref, -amount, className: header.ClassName);
            FinishTxn(header, lines, null);
        }

        private void MapJournalEntry(XElement el)
        {
            var header = ParseHeader(el, "journal_entry");
            if (header is null) return;

            var lines = new List<ImportLine>();
            var candidates = new List<XElement>();
            // Real QB24: JournalDebitLine/JournalCreditLine as DIRECT children
            // of JournalEntryRet (no Ret suffix, no wrapper). The Ret/wrapper
            // forms are kept for older surfaces.
            foreach (var child in el.Elements())
            {
                if (child.Name.LocalName is "JournalLineRet" or "JournalLine")
                {
                    candidates.AddRange(child.Elements().Where(c =>
                        c.Name.LocalName is "JournalDebitLineRet" or "JournalCreditLineRet" or "JournalDebitLine" or "JournalCreditLine"));
                }
                else if (child.Name.LocalName is "JournalDebitLineRet" or "JournalCreditLineRet" or "JournalDebitLine" or "JournalCreditLine")
                {
                    candidates.Add(child);
                }
            }

            foreach (var lineEl in candidates)
            {
                var isDebit = lineEl.Name.LocalName.Contains("Debit", StringComparison.Ordinal);
                var amount = AmountCentsOrWarn(QbXml.Text(lineEl, "Amount"), "journal line", header.Source);
                if (amount is null) continue;
                var (acctListId, acctFullName) = QbXml.Ref(lineEl, "AccountRef");
                if (acctListId is null && acctFullName is null)
                {
                    _b.Warn("warning", $"Journal line in entry {header.Number ?? header.TxnId ?? ""} names no account and was skipped.", header.Source);
                    continue;
                }
                var account = EnsureAccountByListOrName(acctListId, acctFullName, null);

                string? customerRef = null;
                string? vendorRef = null;
                var (entListId, entFullName) = QbXml.Ref(lineEl, "EntityRef");
                if (entListId is not null || entFullName is not null)
                {
                    var knownCustomer = FindContact("customer", entListId, entFullName);
                    var knownVendor = FindContact("vendor", entListId, entFullName);
                    if (knownCustomer is not null) customerRef = knownCustomer.Ref;
                    else if (knownVendor is not null) vendorRef = knownVendor.Ref;
                    else if (account.Type == "accounts_receivable") customerRef = EnsureCustomer(entListId, entFullName).Ref;
                    else if (account.Type == "accounts_payable") vendorRef = EnsureVendor(entListId, entFullName).Ref;
                    // Other accounts with an unknown entity: no ref is guessed.
                }

                var signed = isDebit ? amount.Value : -amount.Value;
                AddLine(lines, account.Ref, signed,
                    memo: QbXml.Text(lineEl, "Memo"),
                    customerRef: customerRef,
                    vendorRef: vendorRef,
                    className: ClassNameOf(lineEl) ?? header.ClassName);
            }

            // Journal entries are taken exactly as posted (no residual plug);
            // FinishTxn warns when QuickBooks itself holds one unbalanced.
            FinishTxn(header, lines, null);
        }
    }
}
