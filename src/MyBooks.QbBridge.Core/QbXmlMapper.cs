using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace MyBooks.QbBridge.Core;

public sealed class QbXmlMapperOptions
{
    /// <summary>Bundle `source` value. Default: quickbooks_desktop.</summary>
    public string Source { get; set; } = "quickbooks_desktop";

    /// <summary>
    /// Emit QuickBooks `Balance` values as opening balances. Off by default:
    /// with the full transaction history included, balances would be
    /// counted twice by the import service. See docs/contracts/qb-bundle.md.
    /// </summary>
    public bool IncludeOpeningBalances { get; set; }

    /// <summary>Fallback as-of date for check figures whose report carries none.</summary>
    public string? FallbackAsOf { get; set; }

    /// <summary>True when transaction queries were date-filtered (drives one explanatory warning).</summary>
    public bool TransactionsFiltered { get; set; }
}

/// <summary>
/// Pure qbXML → ImportBundle mapper. Input is the raw response strings the
/// Windows app collected from QuickBooks (any order — documents are
/// re-sorted into a canonical processing order); output is fully
/// determined by the input. No COM, no I/O, no clocks.
/// Identity is by QuickBooks ListID/TxnID; names are only stub fallbacks.
/// </summary>
public static partial class QbXmlMapper
{
    public static ImportBundle Map(IEnumerable<string> qbXmlResponses, QbXmlMapperOptions? options = null)
    {
        var state = new State(options ?? new QbXmlMapperOptions());
        return state.Run(qbXmlResponses);
    }

    /// <summary>Company name from a CompanyQuery response in the set, if any.</summary>
    public static string? ReadCompanyName(IEnumerable<string> qbXmlResponses)
    {
        foreach (var xml in qbXmlResponses)
        {
            try
            {
                var doc = QbXml.Parse(xml);
                var el = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "CompanyRet");
                var name = QbXml.Text(el, "CompanyName");
                if (!string.IsNullOrWhiteSpace(name)) return name;
            }
            catch (XmlException)
            {
                // Not a readable response; keep looking.
            }
        }
        return null;
    }

    private sealed class ItemInfo
    {
        public required ImportItem Item;
        public string? IncomeAccountListId;
        public string? ExpenseAccountListId;
        public string? AssetAccountListId;
        public string? AssetAccountRef;
    }

    private sealed partial class State
    {
        private readonly QbXmlMapperOptions _opts;
        private readonly BundleBuilder _b;

        private readonly Dictionary<string, ImportAccount> _acctByListId = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ImportAccount> _acctByPathKey = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ImportAccount> _acctByNameKey = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ImportAccount> _acctByNumber = new(StringComparer.Ordinal);

        private readonly Dictionary<string, ImportContact> _custByListId = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ImportContact> _vendByListId = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ImportContact> _contactByPathKey = new(StringComparer.Ordinal); // kind:path
        private readonly Dictionary<string, ImportContact> _contactByNameKey = new(StringComparer.Ordinal); // kind:name

        private readonly Dictionary<string, ItemInfo> _itemByListId = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ItemInfo> _itemByPathKey = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ItemInfo> _itemByNameKey = new(StringComparer.Ordinal);

        private readonly Dictionary<string, string> _termNameByListId = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _termDueDaysByListId = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _classNameByListId = new(StringComparer.Ordinal);

        // TxnID → customer ref for deposit lines that deposit a payment/receipt.
        private readonly Dictionary<string, string> _txnCustomerRefById = new(StringComparer.Ordinal);

        private readonly List<XElement> _allAccountEls = new();
        private readonly List<XElement> _allCustomerEls = new();
        private readonly List<XElement> _allVendorEls = new();

        private int _nonPostingCount;
        private int _currencyCount;
        private int _droppedVendorParents;
        private int _payeeStubCount;
        private readonly Dictionary<string, int> _txnSeqByType = new(StringComparer.Ordinal);

        internal State(QbXmlMapperOptions opts)
        {
            _opts = opts;
            _b = new BundleBuilder(opts.Source);
        }

        internal ImportBundle Run(IEnumerable<string> responses)
        {
            var docs = new List<XDocument>();
            foreach (var xml in responses)
            {
                try
                {
                    docs.Add(QbXml.Parse(xml));
                }
                catch (XmlException ex)
                {
                    _b.Warn("error", $"A qbXML response could not be parsed and was skipped ({ex.Message}).", "qbxml");
                }
            }

            // Error responses: warn once per failed *QueryRs and skip its records.
            foreach (var doc in docs)
            {
                foreach (var rs in doc.Descendants().Where(e => e.Name.LocalName.EndsWith("Rs", StringComparison.Ordinal)))
                {
                    if (!QbXml.IsOk(rs))
                    {
                        var message = QbXml.Attr(rs, "statusMessage") ?? QbXml.Attr(rs, "statusCode") ?? "unknown error";
                        _b.Warn("error", $"{rs.Name.LocalName} failed: {message}", rs.Name.LocalName);
                    }
                }
            }

            List<XElement> Collect(string name) =>
                docs.SelectMany(d => QbXml.AllByName(d, new HashSet<string> { name }))
                    .Where(el => !el.Ancestors().Any(a => a.Name.LocalName.EndsWith("QueryRs", StringComparison.Ordinal) && !QbXml.IsOk(a)))
                    .ToList();

            void CollectInto(string name, List<XElement> target) => target.AddRange(Collect(name));

            CollectInto("AccountRet", _allAccountEls);
            CollectInto("CustomerRet", _allCustomerEls);
            CollectInto("VendorRet", _allVendorEls);

            // Terms and classes first: contacts and lines resolve names through them.
            foreach (var el in Collect("TermsRet")) RegisterTerm(el);
            foreach (var el in Collect("ClassRet")) RegisterClass(el);

            foreach (var el in SortByFullName(_allAccountEls))
            {
                // QB's non-posting control accounts (Estimates, Purchase
                // Orders, Sales Orders) hold no postings and have no bundle
                // account type — emitting them fails import validation.
                // Skip them; anything referencing one gets a stub as usual.
                if (string.Equals(QbXml.Text(el, "AccountType")?.Trim(), "NonPosting", StringComparison.OrdinalIgnoreCase)) continue;
                RegisterAccount(el, new HashSet<string>(StringComparer.Ordinal));
            }
            foreach (var el in SortByFullName(_allCustomerEls)) RegisterCustomer(el, new HashSet<string>(StringComparer.Ordinal));
            foreach (var el in SortByFullName(_allVendorEls)) RegisterVendor(el, new HashSet<string>(StringComparer.Ordinal));

            var itemEls = new List<XElement>();
            foreach (var name in ItemElementNames) CollectInto(name, itemEls);
            foreach (var el in SortByFullName(itemEls)) RegisterItem(el);

            MapTransactions(docs);

            var reportEls = Collect("ReportRet");
            MapReports(reportEls, docs);

            AppendSummaryWarnings();
            return _b.Build();
        }

        // Both naming conventions: QB 24 responses use ItemInventoryRet /
        // ItemServiceRet / …; older/other SDK surfaces use InventoryItemRet
        // / ServiceItemRet (the Collected names MapItemType tolerates both).
        private static readonly string[] ItemElementNames =
        {
            "ItemInventoryRet", "ItemNonInventoryRet", "ItemServiceRet", "ItemOtherChargeRet",
            "ItemDiscountRet", "ItemPaymentRet", "ItemSalesTaxRet", "ItemGroupRet", "InventoryAssemblyRet",
            "ServiceItemRet", "NonInventoryItemRet", "InventoryItemRet", "OtherChargeItemRet",
            "DiscountItemRet", "PaymentItemRet", "SalesTaxItemRet", "InventoryAssemblyItemRet",
        };

        private static List<XElement> SortByFullName(IEnumerable<XElement> els) =>
            els.OrderBy(el => Slug.NormalizeNameKey(QbXml.FirstText(el, "FullName", "Name") ?? ""), StringComparer.Ordinal)
               .ThenBy(el => QbXml.Text(el, "ListID") ?? "", StringComparer.Ordinal)
               .ToList();

        private void AppendSummaryWarnings()
        {
            var stubAccounts = _b.AccountsList.Count(a => a.IsStub);
            if (stubAccounts > 0)
            {
                _b.Warn("warning", $"{stubAccounts} stub account(s) were created for accounts referenced but not listed (or named in reports); map them in the import preview if they should land elsewhere.", "qbxml");
            }
            var stubContacts = _b.ContactsList.Count(c => c.IsStub);
            if (stubContacts > 0)
            {
                _b.Warn("warning", $"{stubContacts} stub contact(s) were created for customers/vendors referenced but not listed.", "qbxml");
            }
            var stubItems = _b.ItemsList.Count(i => i.IsStub);
            if (stubItems > 0)
            {
                _b.Warn("warning", $"{stubItems} stub item(s) were created for items referenced but not listed.", "qbxml");
            }
            if (_nonPostingCount > 0)
            {
                _b.Warn("info", $"{_nonPostingCount} estimate/purchase-order transaction(s) are included as non-posting types; the current import service posts every bundle transaction as a journal entry.", "qbxml");
            }
            if (_currencyCount > 0)
            {
                _b.Warn("warning", $"{_currencyCount} transaction(s) carry a non-base CurrencyRef and are included at face amount; the bundle is base-currency only.", "qbxml");
            }
            if (_droppedVendorParents > 0)
            {
                _b.Warn("warning", $"{_droppedVendorParents} vendor(s) named a parent in QuickBooks; vendors have no parent in the bundle and were created flat.", "qbxml");
            }
            if (_opts.TransactionsFiltered && !_opts.IncludeOpeningBalances)
            {
                _b.Warn("warning", "Transactions were exported for a date range only and opening balances were omitted (they are current balances in QuickBooks, not opening ones); balances before the range are not carried, so check figures may differ in the import preview.", "qbxml");
            }
        }

        // ------------------------------------------------------------ terms/classes

        private void RegisterTerm(XElement el)
        {
            var listId = QbXml.Text(el, "ListID");
            var name = QbXml.FirstText(el, "Name", "FullName");
            if (listId is null || name is null) return;
            _termNameByListId[listId] = name;
            var dueRaw = QbXml.Text(el, "StdDueDays");
            if (int.TryParse(dueRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var days))
            {
                _termDueDaysByListId[listId] = days;
            }
        }

        private void RegisterClass(XElement el)
        {
            var listId = QbXml.Text(el, "ListID");
            var name = QbXml.FirstText(el, "FullName", "Name");
            if (listId is null || name is null) return;
            _classNameByListId[listId] = name;
        }

        private string? ResolveTermsName(string? listId, string? fullName)
        {
            if (listId is not null && _termNameByListId.TryGetValue(listId, out var byId)) return byId;
            return fullName;
        }

        private string? ResolveClassName(string? listId, string? fullName)
        {
            if (listId is not null && _classNameByListId.TryGetValue(listId, out var byId)) return byId;
            return fullName;
        }

        private string? ClassNameOf(XElement? el)
        {
            var (listId, fullName) = QbXml.Ref(el, "ClassRef");
            return ResolveClassName(listId, fullName);
        }

        // ------------------------------------------------------------ accounts

        private string PathKey(string fullName) => Slug.NormalizeNameKey(string.Join(":", Slug.SplitPath(fullName)));

        private ImportAccount RegisterAccount(XElement el, HashSet<string> visiting)
        {
            var listId = QbXml.Text(el, "ListID");
            if (listId is not null && _acctByListId.TryGetValue(listId, out var existing)) return existing;

            var fullName = QbXml.FirstText(el, "FullName", "Name") ?? "Unnamed account";
            var name = QbXml.Text(el, "Name") ?? Slug.SplitPath(fullName).LastOrDefault() ?? fullName;
            var typeRaw = QbXml.Text(el, "AccountType");
            var type = AccountTypes.MapQbAccountType(typeRaw);
            if (type is null)
            {
                if (typeRaw is not null)
                {
                    type = Slug.SnakeSlug(typeRaw);
                    _b.Warn("warning", $"Account \"{name}\" has unknown QuickBooks account type \"{typeRaw}\"; kept as \"{type}\".", "AccountRet");
                }
                else
                {
                    type = AccountTypes.InferAccountType(name);
                }
            }

            var visitKey = listId ?? ("path:" + PathKey(fullName));
            ImportAccount account;
            if (!visiting.Add(visitKey))
            {
                // Parent cycle in the source file: flat stub for the parent.
                account = EnsureAccountByPath(fullName, type);
                visiting.Remove(visitKey);
                return account;
            }

            // Parent first (parents-before-children ordering).
            string? parentRef = null;
            var (parentListId, parentFullName) = QbXml.Ref(el, "ParentRef");
            if (parentListId is not null)
            {
                var parentEl = _allAccountEls.FirstOrDefault(a => QbXml.Text(a, "ListID") == parentListId);
                parentRef = parentEl is not null
                    ? RegisterAccount(parentEl, visiting).Ref
                    : EnsureAccountByListOrName(parentListId, parentFullName, type).Ref;
            }
            else if (parentFullName is not null)
            {
                parentRef = EnsureAccountByPath(parentFullName, type).Ref;
            }

            account = new ImportAccount
            {
                Ref = _b.UniqueRef("account", fullName, $"account-list:{listId ?? PathKey(fullName)}"),
                Number = NullIfEmpty(QbXml.Text(el, "AccountNumber")),
                Name = name,
                Type = type,
                ParentRef = parentRef,
                Description = QbXml.FirstText(el, "Desc", "Notes", "Description"),
                OpeningBalance = OpeningBalanceOrNull(el, "AccountRet", fullName),
                IsStub = false,
            };
            _b.AccountsList.Add(account);
            IndexAccount(account, listId, fullName);
            visiting.Remove(visitKey);
            return account;
        }

        private void IndexAccount(ImportAccount account, string? listId, string fullName)
        {
            if (listId is not null) _acctByListId[listId] = account;
            _acctByPathKey.TryAdd(PathKey(fullName), account);
            _acctByNameKey.TryAdd(Slug.NormalizeNameKey(account.Name), account);
            if (!string.IsNullOrEmpty(account.Number))
            {
                _acctByNumber.TryAdd(account.Number!.Trim().ToLowerInvariant(), account);
            }
        }

        /// <summary>Find-or-create an account by ListID, falling back to FullName/name. Creates a stub when asked.</summary>
        private ImportAccount EnsureAccountByListOrName(string? listId, string? fullName, string? typeHint = null)
        {
            if (listId is not null && _acctByListId.TryGetValue(listId, out var byId)) return byId;
            if (!string.IsNullOrEmpty(fullName))
            {
                var found = FindAccountByPathOrName(fullName);
                if (found is not null) return found;
                return EnsureAccountByPath(fullName!, typeHint);
            }
            return EnsureAccountByPath("Unclassified Account", typeHint ?? "other_asset");
        }

        private ImportAccount? FindAccountByPathOrName(string fullName)
        {
            if (_acctByPathKey.TryGetValue(PathKey(fullName), out var byPath)) return byPath;
            var last = Slug.SplitPath(fullName).LastOrDefault() ?? fullName;
            if (_acctByNameKey.TryGetValue(Slug.NormalizeNameKey(last), out var byName)) return byName;
            var (number, _) = Slug.SplitAccountNumberName(fullName);
            if (number is not null && _acctByNumber.TryGetValue(number.Trim().ToLowerInvariant(), out var byNumber)) return byNumber;
            return null;
        }

        /// <summary>Create (if needed) a stub account for a colon path, parents included.</summary>
        private ImportAccount EnsureAccountByPath(string fullName, string? typeHint = null)
        {
            var existing = FindAccountByPathOrName(fullName);
            if (existing is not null) return existing;

            var segments = Slug.SplitPath(fullName);
            // SEC-FINAL E-04 (TS mirror): recursion depth + join cost are
            // bounded by keeping only the deepest 32 path levels.
            if (segments.Length > 32)
            {
                _b.Warn("warning", "Account path exceeded 32 levels; only the deepest levels were kept.");
                segments = segments[^32..];
            }
            var displayName = segments.LastOrDefault() ?? fullName.Trim();
            ImportAccount? parent = null;
            if (segments.Length > 1)
            {
                parent = EnsureAccountByPath(string.Join(":", segments[..^1]), typeHint);
            }
            var account = new ImportAccount
            {
                Ref = _b.UniqueRef("account", string.Join(":", segments), $"account-path:{PathKey(fullName)}"),
                Name = displayName,
                Type = typeHint ?? AccountTypes.InferAccountType(displayName),
                ParentRef = parent?.Ref,
                IsStub = true,
            };
            _b.AccountsList.Add(account);
            IndexAccount(account, null, fullName);
            return account;
        }

        /// <summary>Find-or-create a well-known stub account by display name ("Accounts Receivable", …).</summary>
        private ImportAccount StubAccountNamed(string name, string type)
        {
            var found = FindAccountByPathOrName(name);
            if (found is not null) return found;
            // Keep the well-known stubs flat even if the chart nests them oddly.
            var account = new ImportAccount
            {
                Ref = _b.UniqueRef("account", name, $"account-stub:{Slug.NormalizeNameKey(name)}"),
                Name = name,
                Type = type,
                IsStub = true,
            };
            _b.AccountsList.Add(account);
            IndexAccount(account, null, name);
            return account;
        }

        private ImportAccount AccountsReceivable() => StubAccountNamed("Accounts Receivable", "accounts_receivable");
        private ImportAccount AccountsPayable() => StubAccountNamed("Accounts Payable", "accounts_payable");
        private ImportAccount UndepositedFunds() => StubAccountNamed("Undeposited Funds", "other_current_asset");
        private ImportAccount SalesTaxPayable() => StubAccountNamed("Sales Tax Payable", "other_current_liability");

        // ------------------------------------------------------------ contacts

        private ImportContact RegisterCustomer(XElement el, HashSet<string> visiting) =>
            RegisterContact(el, "customer", _allCustomerEls, visiting);

        private ImportContact RegisterVendor(XElement el, HashSet<string> visiting) =>
            RegisterContact(el, "vendor", _allVendorEls, visiting);

        private ImportContact RegisterContact(XElement el, string kind, List<XElement> rawSet, HashSet<string> visiting)
        {
            var listId = QbXml.Text(el, "ListID");
            var byId = kind == "customer" ? _custByListId : _vendByListId;
            if (listId is not null && byId.TryGetValue(listId, out var existing)) return existing;

            var fullName = QbXml.FirstText(el, "FullName", "Name") ?? "Unnamed";
            var name = QbXml.Text(el, "Name") ?? Slug.SplitPath(fullName).LastOrDefault() ?? fullName;
            var visitKey = $"{kind}:{listId ?? PathKey(fullName)}";
            if (!visiting.Add(visitKey))
            {
                return EnsureContactByPathOrName(kind, fullName);
            }

            string? parentRef = null;
            var (parentListId, parentFullName) = QbXml.Ref(el, "ParentRef");
            if (kind == "customer")
            {
                if (parentListId is not null)
                {
                    var parentEl = rawSet.FirstOrDefault(a => QbXml.Text(a, "ListID") == parentListId);
                    parentRef = parentEl is not null
                        ? RegisterCustomer(parentEl, visiting).Ref
                        : EnsureContactByListOrName(kind, parentListId, parentFullName).Ref;
                }
                else if (parentFullName is not null)
                {
                    parentRef = EnsureContactByPathOrName(kind, parentFullName).Ref;
                }
            }
            else if (parentListId is not null || parentFullName is not null)
            {
                _droppedVendorParents++;
            }

            var companyName = QbXml.Text(el, "CompanyName");
            var (termsListId, termsFullName) = QbXml.Ref(el, "TermsRef");
            var contact = new ImportContact
            {
                Ref = _b.UniqueRef(kind, fullName, $"{kind}-list:{listId ?? PathKey(fullName)}"),
                Kind = kind,
                DisplayName = name,
                CompanyName = companyName is not null && companyName != name ? companyName : null,
                Email = QbXml.FirstText(el, "Email", "EmailAddress"),
                Phone = QbXml.FirstText(el, "Phone", "PrimaryPhone"),
                Address = BuildAddress(el, "BillAddress", "bill"),
                Terms = ResolveTermsName(termsListId, termsFullName),
                Is1099 = kind == "vendor"
                    ? QbXml.ParseBool(QbXml.FirstText(el, "Vendor1099", "Is1099"))
                    : null,
                ParentRef = parentRef,
                OpeningBalance = OpeningBalanceOrNull(el, kind == "customer" ? "CustomerRet" : "VendorRet", fullName),
                IsStub = false,
            };
            // ShippingAddress is a customer-only extra; vendors carry BillAddress only here.
            if (kind == "customer")
            {
                var ship = BuildAddress(el, "ShipAddress", "ship");
                if (ship is not null)
                {
                    contact.Address ??= new Dictionary<string, string>();
                    foreach (var kv in ship) contact.Address[kv.Key] = kv.Value;
                }
            }
            _b.ContactsList.Add(contact);
            IndexContact(contact, listId, fullName);
            visiting.Remove(visitKey);
            return contact;
        }

        private static Dictionary<string, string>? BuildAddress(XElement contactEl, string addressElement, string prefix)
        {
            var addr = QbXml.Child(contactEl, addressElement);
            if (addr is null) return null;
            var result = new Dictionary<string, string>();
            if (prefix == "bill")
            {
                // Canonical Maazan address keys (line1/line2/city/region/
                // postalCode/country) so stored billing addresses render
                // correctly everywhere; Addr3–5 fold into line2.
                var line2Parts = new List<string>();
                for (var i = 2; i <= 5; i++)
                {
                    var extra = QbXml.Text(addr, $"Addr{i}");
                    if (!string.IsNullOrWhiteSpace(extra)) line2Parts.Add(extra.Trim());
                }
                Put(result, "line1", QbXml.Text(addr, "Addr1"));
                if (line2Parts.Count > 0) result["line2"] = string.Join(" ", line2Parts);
                Put(result, "city", QbXml.Text(addr, "City"));
                Put(result, "region", QbXml.Text(addr, "State"));
                Put(result, "postalCode", QbXml.Text(addr, "PostalCode"));
                Put(result, "country", QbXml.Text(addr, "Country"));
                return result.Count > 0 ? result : null;
            }
            for (var i = 1; i <= 5; i++)
            {
                var line = QbXml.Text(addr, $"Addr{i}");
                if (line is not null) result[$"{prefix}_line_{i}"] = line;
            }
            Put(result, $"{prefix}_city", QbXml.Text(addr, "City"));
            Put(result, $"{prefix}_state", QbXml.Text(addr, "State"));
            Put(result, $"{prefix}_zip", QbXml.Text(addr, "PostalCode"));
            Put(result, $"{prefix}_country", QbXml.Text(addr, "Country"));
            return result.Count > 0 ? result : null;

            static void Put(Dictionary<string, string> dict, string key, string? value)
            {
                if (!string.IsNullOrEmpty(value)) dict[key] = value!;
            }
        }

        private void IndexContact(ImportContact contact, string? listId, string fullName)
        {
            if (listId is not null)
            {
                if (contact.Kind == "customer") _custByListId[listId] = contact;
                else _vendByListId[listId] = contact;
            }
            _contactByPathKey.TryAdd($"{contact.Kind}:{PathKey(fullName)}", contact);
            _contactByNameKey.TryAdd($"{contact.Kind}:{Slug.NormalizeNameKey(contact.DisplayName)}", contact);
        }

        private ImportContact? FindContact(string kind, string? listId, string? fullName)
        {
            if (listId is not null)
            {
                var byId = kind == "customer" ? _custByListId : _vendByListId;
                if (byId.TryGetValue(listId, out var found)) return found;
            }
            if (!string.IsNullOrEmpty(fullName))
            {
                if (_contactByPathKey.TryGetValue($"{kind}:{PathKey(fullName)}", out var byPath)) return byPath;
                var last = Slug.SplitPath(fullName).LastOrDefault() ?? fullName;
                if (_contactByNameKey.TryGetValue($"{kind}:{Slug.NormalizeNameKey(last)}", out var byName)) return byName;
            }
            return null;
        }

        private ImportContact EnsureContactByListOrName(string kind, string? listId, string? fullName)
        {
            var found = FindContact(kind, listId, fullName);
            if (found is not null) return found;
            return EnsureContactByPathOrName(kind, string.IsNullOrWhiteSpace(fullName) ? "Unknown" : fullName!);
        }

        private ImportContact EnsureContactByPathOrName(string kind, string fullName)
        {
            var found = FindContact(kind, null, fullName);
            if (found is not null) return found;
            var segments = Slug.SplitPath(fullName);
            // SEC-FINAL E-04 (TS mirror): bound recursion to the deepest 32 levels.
            if (segments.Length > 32)
            {
                _b.Warn("warning", "Contact path exceeded 32 levels; only the deepest levels were kept.");
                segments = segments[^32..];
            }
            var displayName = segments.LastOrDefault() ?? fullName.Trim();
            string? parentRef = null;
            if (kind == "customer" && segments.Length > 1)
            {
                parentRef = EnsureContactByPathOrName(kind, string.Join(":", segments[..^1])).Ref;
            }
            var contact = new ImportContact
            {
                Ref = _b.UniqueRef(kind, fullName, $"{kind}-path:{PathKey(fullName)}"),
                Kind = kind,
                DisplayName = displayName,
                ParentRef = parentRef,
                IsStub = true,
            };
            _b.ContactsList.Add(contact);
            IndexContact(contact, null, fullName);
            return contact;
        }

        private ImportContact EnsureCustomer(string? listId, string? fullName) =>
            EnsureContactByListOrName("customer", listId, fullName);

        private ImportContact EnsureVendor(string? listId, string? fullName) =>
            EnsureContactByListOrName("vendor", listId, fullName);

        // ------------------------------------------------------------ items

        private ItemInfo RegisterItem(XElement el)
        {
            var listId = QbXml.Text(el, "ListID");
            if (listId is not null && _itemByListId.TryGetValue(listId, out var existing)) return existing;

            var elementName = el.Name.LocalName;
            var type = AccountTypes.MapItemType(elementName);
            var fullName = QbXml.FirstText(el, "FullName", "Name") ?? "Unnamed item";

            string? accountRefOf(string refName, string? hint)
            {
                var (acctListId, acctFullName) = QbXml.Ref(el, refName);
                if (acctListId is null && acctFullName is null) return null;
                return EnsureAccountByListOrName(acctListId, acctFullName, hint).Ref;
            }

            // QB24 service/non-inventory/other-charge items carry their ONE
            // account inside SalesOrPurchase/AccountRef (no top-level
            // Income/ExpenseAccountRef) — it serves as both the sales income
            // account and the purchase expense account for those types.
            var sopEl = QbXml.Child(el, "SalesOrPurchase");
            string? salesOrPurchaseAccountRef(string? hint)
            {
                if (sopEl is null) return null;
                var (acctListId, acctFullName) = QbXml.Ref(sopEl, "AccountRef");
                if (acctListId is null && acctFullName is null) return null;
                return EnsureAccountByListOrName(acctListId, acctFullName, hint).Ref;
            }

            var priceTypes = type is "service" or "non_inventory" or "inventory" or "other_charge";
            var info = new ItemInfo
            {
                Item = new ImportItem
                {
                    Ref = _b.UniqueRef("item", fullName, $"item-list:{listId ?? Slug.NormalizeNameKey(fullName)}"),
                    Type = type,
                    Name = fullName,
                    Description = QbXml.FirstText(el, "Desc", "SalesDesc", "SalesDescription", "Description"),
                    SalesPrice = priceTypes ? (MoneyText.ParseDecimal(QbXml.FirstText(el, "SalesPrice", "Price"))
                        ?? MoneyText.ParseDecimal(sopEl is null ? null : QbXml.Text(sopEl, "Price"))) : null,
                    PurchaseCost = MoneyText.ParseDecimal(QbXml.FirstText(el, "PurchaseCost", "Cost")),
                    Taxable = TaxableOf(el),
                    IsStub = false,
                },
                IncomeAccountListId = TextOfRef(el, "IncomeAccountRef"),
                ExpenseAccountListId = TextOfRef(el, "ExpenseAccountRef"),
                AssetAccountListId = TextOfRef(el, "AssetAccountRef"),
            };
            info.Item.IncomeAccountRef = accountRefOf("IncomeAccountRef", "income") ?? salesOrPurchaseAccountRef("income");
            info.Item.ExpenseAccountRef = accountRefOf("ExpenseAccountRef", "expense") ?? salesOrPurchaseAccountRef("expense");
            info.AssetAccountRef = accountRefOf("AssetAccountRef", "other_current_asset");

            _b.ItemsList.Add(info.Item);
            if (listId is not null) _itemByListId[listId] = info;
            _itemByPathKey.TryAdd(Slug.NormalizeNameKey(fullName), info);
            var last = Slug.SplitPath(fullName).LastOrDefault() ?? fullName;
            _itemByNameKey.TryAdd(Slug.NormalizeNameKey(last), info);
            return info;
        }

        private static string? TextOfRef(XElement parent, string refName) => QbXml.Ref(parent, refName).ListId;

        private static bool? TaxableOf(XElement el)
        {
            var direct = QbXml.ParseBool(QbXml.Text(el, "IsTaxable"));
            if (direct is not null) return direct;
            var (_, taxCode) = QbXml.Ref(el, "TaxCodeRef");
            if (taxCode is null) return null;
            var norm = Slug.NormalizeNameKey(taxCode);
            if (norm == "tax") return true;
            if (norm == "non") return false;
            return null;
        }

        private ItemInfo? FindItem(string? listId, string? fullName)
        {
            if (listId is not null && _itemByListId.TryGetValue(listId, out var byId)) return byId;
            if (!string.IsNullOrEmpty(fullName))
            {
                if (_itemByPathKey.TryGetValue(Slug.NormalizeNameKey(fullName), out var byPath)) return byPath;
                var last = Slug.SplitPath(fullName).LastOrDefault() ?? fullName;
                if (_itemByNameKey.TryGetValue(Slug.NormalizeNameKey(last), out var byName)) return byName;
            }
            return null;
        }

        private ItemInfo EnsureItem(string? listId, string? fullName)
        {
            var found = FindItem(listId, fullName);
            if (found is not null) return found;
            var name = string.IsNullOrWhiteSpace(fullName) ? "Unknown item" : fullName!;
            // A repeated nameless reference must reuse the same stub, not duplicate its ref.
            found = FindItem(null, name);
            if (found is not null) return found;
            var info = new ItemInfo
            {
                Item = new ImportItem
                {
                    Ref = _b.UniqueRef("item", name, $"item-path:{Slug.NormalizeNameKey(name)}"),
                    Type = "service",
                    Name = name,
                    IsStub = true,
                },
            };
            _b.ItemsList.Add(info.Item);
            _itemByPathKey.TryAdd(Slug.NormalizeNameKey(name), info);
            var last = Slug.SplitPath(name).LastOrDefault() ?? name;
            _itemByNameKey.TryAdd(Slug.NormalizeNameKey(last), info);
            return info;
        }

        // ------------------------------------------------------------ shared bits

        private string? OpeningBalanceOrNull(XElement el, string source, string name)
        {
            if (!_opts.IncludeOpeningBalances) return null;
            var raw = QbXml.Text(el, "Balance");
            if (raw is null) return null;
            var parsed = MoneyText.ParseMoney(raw);
            if (parsed is null)
            {
                _b.Warn("warning", $"Unparseable balance \"{raw}\" for \"{name}\".", source);
            }
            return parsed;
        }

        private static string? NullIfEmpty(string? value) =>
            string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        /// <summary>Parse amount text to cents, warning on junk (empty stays silent).</summary>
        private BigInteger? AmountCentsOrWarn(string? raw, string what, string source)
        {
            if (raw is null || MoneyText.IsEmptyAmountCell(raw)) return null;
            var cents = MoneyText.ParseCents(raw);
            if (cents is null)
            {
                _b.Warn("warning", $"Unparseable {what} amount \"{raw}\".", source);
            }
            return cents;
        }

        /// <summary>
        /// Append a debit/credit line for a signed amount (positive = debit).
        /// Zero amounts are dropped. Returns whether a line was added.
        /// </summary>
        private static bool AddLine(
            List<ImportLine> lines,
            string accountRef,
            BigInteger signedCents,
            string? memo = null,
            string? customerRef = null,
            string? vendorRef = null,
            string? itemRef = null,
            string? quantity = null,
            string? unitPrice = null,
            string? className = null)
        {
            if (signedCents.IsZero) return false;
            var abs = MoneyText.FormatCents(BigInteger.Abs(signedCents));
            lines.Add(new ImportLine
            {
                AccountRef = accountRef,
                Debit = signedCents.Sign > 0 ? abs : null,
                Credit = signedCents.Sign > 0 ? null : abs,
                Memo = NullIfEmpty(memo),
                CustomerRef = customerRef,
                VendorRef = vendorRef,
                ItemRef = itemRef,
                Quantity = quantity,
                UnitPrice = unitPrice,
                ClassName = NullIfEmpty(className),
            });
            return true;
        }

        private static BigInteger NetSigned(List<ImportLine> lines) =>
            lines.Aggregate(BigInteger.Zero, (acc, l) =>
                acc + (MoneyText.ParseCents(l.Debit) ?? BigInteger.Zero) - (MoneyText.ParseCents(l.Credit) ?? BigInteger.Zero));

        /// <summary>Plug the residual to reach a zero net (balanced) on the given account, with a warning.</summary>
        private void BalanceWithPlug(
            List<ImportLine> lines,
            string plugAccountRef,
            string plugAccountName,
            string txnLabel,
            string source,
            string? customerRef = null,
            string? vendorRef = null)
        {
            var net = NetSigned(lines);
            if (net.IsZero) return;
            var added = AddLine(lines, plugAccountRef, -net, "Residual to balance", customerRef, vendorRef);
            if (added)
            {
                _b.Warn("warning",
                    $"{txnLabel} did not balance from its detail lines; residual {MoneyText.FormatCents(BigInteger.Abs(net))} was placed on \"{plugAccountName}\" so the entry balances — re-map that account in the import preview if it is wrong.",
                    source);
            }
        }

        private static DateOnly? ParseDate(string? raw)
        {
            var iso = QbDates.ParseQbDate(raw);
            return iso is not null && QbDates.TryParseIso(iso, out var d) ? d : null;
        }

        private string? DueDateOf(XElement el, DateOnly txnDate)
        {
            var dueRaw = QbDates.ParseQbDate(QbXml.Text(el, "DueDate"));
            if (dueRaw is not null) return dueRaw;
            var (termsListId, termsFullName) = QbXml.Ref(el, "TermsRef");
            if (termsListId is not null && _termDueDaysByListId.TryGetValue(termsListId, out var days))
            {
                return QbDates.AddDays(txnDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), days);
            }
            var termsName = ResolveTermsName(termsListId, termsFullName);
            if (termsName is not null)
            {
                var m = Regex.Match(termsName.Trim(), @"^net\s*(\d{1,3})$", RegexOptions.IgnoreCase);
                if (m.Success && int.TryParse(m.Groups[1].Value, out var netDays))
                {
                    return QbDates.AddDays(txnDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), netDays);
                }
            }
            return null;
        }
    }
}
