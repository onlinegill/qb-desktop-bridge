using System.Numerics;
using MyBooks.QbBridge.Core;
using Xunit;

namespace MyBooks.QbBridge.Tests;

internal static class TestSupport
{
    public static string Fixture(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", name);
        return File.ReadAllText(path);
    }

    public static ImportBundle Map(params string[] fixtureNames) =>
        QbXmlMapper.Map(fixtureNames.Select(Fixture));

    public static ImportBundle MapWithOptions(QbXmlMapperOptions options, params string[] fixtureNames) =>
        QbXmlMapper.Map(fixtureNames.Select(Fixture), options);

    public static ImportTransaction Txn(ImportBundle bundle, string type) =>
        bundle.Transactions.Single(t => t.Type == type);

    public static ImportTransaction TxnByRef(ImportBundle bundle, string txnRef) =>
        bundle.Transactions.Single(t => t.Ref == txnRef);

    public static ImportAccount Account(ImportBundle bundle, string accountRef) =>
        bundle.Accounts.Single(a => a.Ref == accountRef);

    public static ImportContact Contact(ImportBundle bundle, string contactRef) =>
        bundle.Contacts.Single(c => c.Ref == contactRef);

    public static void AssertAllBalanced(ImportBundle bundle, bool allowUnbalancedJournal = false)
    {
        foreach (var txn in bundle.Transactions)
        {
            if (allowUnbalancedJournal && txn.Type == "journal_entry") continue;
            var debits = txn.Lines.Aggregate(BigInteger.Zero, (acc, l) => acc + (MoneyText.ParseCents(l.Debit) ?? BigInteger.Zero));
            var credits = txn.Lines.Aggregate(BigInteger.Zero, (acc, l) => acc + (MoneyText.ParseCents(l.Credit) ?? BigInteger.Zero));
            Assert.True(debits == credits, $"{txn.Ref} ({txn.Type}) debits {debits} credits {credits}");
            Assert.All(txn.Lines, l => Assert.Contains(bundle.Accounts, a => a.Ref == l.AccountRef));
        }
    }
}
