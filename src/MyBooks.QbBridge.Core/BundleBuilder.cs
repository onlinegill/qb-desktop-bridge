namespace MyBooks.QbBridge.Core;

/// <summary>
/// Assembles an <see cref="ImportBundle"/>: deterministic refs (same slug
/// rules as the TypeScript parsers, numeric suffix on collision), the
/// warnings log, and check figures. Record identity resolution (ListID
/// maps, stubs) lives in the mapper; this class owns bundle invariants.
/// </summary>
public sealed class BundleBuilder
{
    public string Source { get; }
    public List<ImportAccount> AccountsList { get; } = new();
    public List<ImportContact> ContactsList { get; } = new();
    public List<ImportItem> ItemsList { get; } = new();
    public List<ImportTransaction> Transactions { get; } = new();
    public List<CheckFigure> CheckFiguresList { get; } = new();
    public List<ImportWarning> Warnings { get; } = new();

    private readonly Dictionary<string, string> _refOwners = new(StringComparer.Ordinal);
    private readonly HashSet<string> _transactionRefs = new(StringComparer.Ordinal);
    // SEC-FINAL E-04 (TS mirror): per-base probe counters so thousands of
    // same-slug names cannot turn ref allocation quadratic.
    private readonly Dictionary<string, int> _refCounters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _refByOwner = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _txnRefCounters = new(StringComparer.Ordinal);
    private int _suppressedWarnings;
    private bool _summaryWarningAdded;

    public BundleBuilder(string source) => Source = source;

    public void Warn(string severity, string message, string? source = null)
    {
        // SEC-FINAL E-04 (TS mirror, builder.ts): bound the stored warning
        // log — messages echo raw file values, and a hostile file can
        // otherwise mint one huge warning per row.
        if (Warnings.Count >= 1000)
        {
            _suppressedWarnings++;
            return;
        }
        var trimmed = message.Length > 500 ? message[..497] + "..." : message;
        Warnings.Add(new ImportWarning
        {
            Severity = severity,
            Message = trimmed,
            Source = source,
        });
    }

    /// <summary>Deterministic ref for an owner key, e.g. prefix "account" + FullName slug.</summary>
    public string UniqueRef(string prefix, string slugSource, string ownerKey)
    {
        var baseRef = $"{prefix}-{Slug.SlugifyRef(slugSource)}";
        // Stable per owner: a repeat call for the same owner returns the
        // ref it was assigned (the pre-counter scan-from-base semantics).
        var ownerMemoKey = baseRef + "\u001f" + ownerKey;
        if (_refByOwner.TryGetValue(ownerMemoKey, out var memo)) return memo;
        var n = _refCounters.TryGetValue(baseRef, out var c) ? c : 1;
        var candidate = n <= 1 ? baseRef : $"{baseRef}-{n}";
        while (_refOwners.TryGetValue(candidate, out var owner) && owner != ownerKey)
        {
            n++;
            candidate = $"{baseRef}-{n}";
        }
        _refOwners[candidate] = ownerKey;
        _refByOwner[ownerMemoKey] = candidate;
        _refCounters[baseRef] = n + 1;
        return candidate;
    }

    /// <summary>Next unused transaction ref for a base (deduplicated within the bundle).</summary>
    public string TransactionRef(string baseRef)
    {
        var n = _txnRefCounters.TryGetValue(baseRef, out var c) ? c : 1;
        var candidate = n <= 1 ? baseRef : $"{baseRef}-{n}";
        while (_transactionRefs.Contains(candidate))
        {
            n++;
            candidate = $"{baseRef}-{n}";
        }
        _transactionRefs.Add(candidate);
        _txnRefCounters[baseRef] = n + 1;
        return candidate;
    }

    public ImportBundle Build()
    {
        if (_suppressedWarnings > 0 && !_summaryWarningAdded)
        {
            _summaryWarningAdded = true;
            Warnings.Add(new ImportWarning
            {
                Severity = "warning",
                Message = $"...and {_suppressedWarnings} further warning(s) were suppressed.",
            });
        }
        return BuildBundle();
    }

    private ImportBundle BuildBundle() => new()
    {
        Source = Source,
        Accounts = AccountsList,
        Contacts = ContactsList,
        Items = ItemsList,
        Transactions = Transactions,
        CheckFigures = CheckFiguresList,
        Warnings = Warnings,
    };
}
