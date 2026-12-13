using MyBooks.QbBridge.Core;
using Xunit;

namespace MyBooks.QbBridge.Tests;

/// <summary>
/// Cross-checks a full-fixture bundle against the rules the import
/// service validates (unique refs, resolvable refs, one-sided positive
/// money lines, known account types, parent type match) — the shape
/// P2-IMPORTS will enforce on commit.
/// </summary>
public sealed class BundleInvariantsTests
{
    private static ImportBundle Full() => TestSupport.Map(
        "lists.xml", "invoices.xml", "payments.xml", "purchases.xml", "reports.xml", "banking.xml", "journal.xml");

    // SEC-FINAL E-04: the warning log is bounded (1000 entries, 500-char
    // messages) with a suppression summary, mirroring the TS builder.
    [Fact]
    public void Warn_IsBoundedAndTruncated()
    {
        var b = new BundleBuilder("quickbooks_desktop");
        for (var i = 0; i < 1200; i++) b.Warn("warning", new string('x', 600));
        var bundle = b.Build();
        Assert.True(bundle.Warnings.Count <= 1001, $"expected <=1001 warnings, got {bundle.Warnings.Count}");
        Assert.All(bundle.Warnings.Take(1000), w => Assert.True(w.Message.Length <= 500));
        Assert.Contains(bundle.Warnings, w => w.Message.Contains("suppressed"));
    }

    // SEC-FINAL E-04: same-slug ref allocation stays correct (and fast)
    // under many collisions via the per-base counters.
    [Fact]
    public void UniqueRef_ManyCollisionsStayUnique()
    {
        var b = new BundleBuilder("quickbooks_desktop");
        var refs = new HashSet<string>();
        for (var i = 0; i < 500; i++) refs.Add(b.UniqueRef("account", "Suspense", $"owner-{i}"));
        Assert.Equal(500, refs.Count);
    }

    [Fact]
    public void RefsAreUniqueWithinEachKind()
    {
        var bundle = Full();
        static void AssertUnique<T>(IEnumerable<T> items, Func<T, string> refOf, string what)
        {
            var dupes = items.GroupBy(refOf).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            Assert.True(dupes.Count == 0, $"{what} duplicate refs: {string.Join(", ", dupes)}");
        }
        AssertUnique(bundle.Accounts, a => a.Ref, "account");
        AssertUnique(bundle.Items, i => i.Ref, "item");
        AssertUnique(bundle.Transactions, t => t.Ref, "transaction");
        // Contact refs must not collide across kinds (import service rejects ambiguous refs).
        var byRef = bundle.Contacts.GroupBy(c => c.Ref).Where(g => g.Count() > 1);
        Assert.False(byRef.Any(), "a contact ref is used by both a customer and a vendor");
    }

    [Fact]
    public void EveryLineRefResolves()
    {
        var bundle = Full();
        var accountRefs = bundle.Accounts.Select(a => a.Ref).ToHashSet();
        var itemRefs = bundle.Items.Select(i => i.Ref).ToHashSet();
        var customers = bundle.Contacts.Where(c => c.Kind == "customer").Select(c => c.Ref).ToHashSet();
        var vendors = bundle.Contacts.Where(c => c.Kind == "vendor").Select(c => c.Ref).ToHashSet();

        foreach (var txn in bundle.Transactions)
        {
            if (txn.ContactRef is not null)
            {
                Assert.True(customers.Contains(txn.ContactRef) || vendors.Contains(txn.ContactRef),
                    $"{txn.Ref} contactRef {txn.ContactRef} does not resolve");
            }
            foreach (var line in txn.Lines)
            {
                Assert.Contains(line.AccountRef, accountRefs);
                if (line.CustomerRef is not null) Assert.Contains(line.CustomerRef, customers);
                if (line.VendorRef is not null) Assert.Contains(line.VendorRef, vendors);
                if (line.ItemRef is not null) Assert.Contains(line.ItemRef, itemRefs);
            }
        }
    }

    [Fact]
    public void ParentsResolveAndMatchType()
    {
        var bundle = Full();
        var accounts = bundle.Accounts.ToDictionary(a => a.Ref);
        foreach (var account in bundle.Accounts.Where(a => a.ParentRef is not null))
        {
            Assert.True(accounts.TryGetValue(account.ParentRef!, out var parent), $"{account.Ref} parent missing");
            Assert.Equal(parent!.Type, account.Type);
        }
        var contacts = bundle.Contacts.ToDictionary(c => $"{c.Kind}:{c.Ref}");
        foreach (var contact in bundle.Contacts.Where(c => c.ParentRef is not null))
        {
            Assert.True(contacts.ContainsKey($"{contact.Kind}:{contact.ParentRef}"), $"{contact.Ref} parent missing");
        }
    }

    [Fact]
    public void MoneyLinesAreOneSidedPositiveStrings()
    {
        var bundle = Full();
        foreach (var txn in bundle.Transactions)
        foreach (var line in txn.Lines)
        {
            Assert.True((line.Debit is null) != (line.Credit is null), $"{txn.Ref} line must have exactly one side");
            var amount = MoneyText.ParseCents(line.Debit ?? line.Credit);
            Assert.NotNull(amount);
            Assert.True(amount!.Value.Sign > 0, $"{txn.Ref} line amount must be positive");
            // Canonical 2dp form.
            Assert.Equal(MoneyText.FormatCents(amount.Value), line.Debit ?? line.Credit);
        }
        Assert.All(bundle.Accounts.Where(a => a.Type is not null),
            a => Assert.Contains(a.Type, AccountTypes.KnownTypes));
    }

    [Fact]
    public void CheckFigureRefsResolveWithMatchingKind()
    {
        var bundle = Full();
        var accounts = bundle.Accounts.Select(a => a.Ref).ToHashSet();
        var customers = bundle.Contacts.Where(c => c.Kind == "customer").Select(c => c.Ref).ToHashSet();
        var vendors = bundle.Contacts.Where(c => c.Kind == "vendor").Select(c => c.Ref).ToHashSet();
        foreach (var figure in bundle.CheckFigures)
        foreach (var row in figure.Rows)
        {
            if (figure.Kind == "trial_balance") Assert.Contains(row.Ref, accounts);
            else if (figure.Kind == "ar_aging") Assert.Contains(row.Ref, customers);
            else if (figure.Kind == "ap_aging") Assert.Contains(row.Ref, vendors);
            else Assert.Fail($"unknown check figure kind {figure.Kind}");
            Assert.NotNull(MoneyText.ParseCents(row.Amount));
        }
    }

    [Fact]
    public void AllDatesAreIsoCalendarDates()
    {
        var bundle = Full();
        foreach (var txn in bundle.Transactions)
        {
            Assert.NotNull(QbDates.ParseQbDate(txn.Date));
            Assert.Equal(txn.Date, QbDates.ParseQbDate(txn.Date));
        }
    }
}
