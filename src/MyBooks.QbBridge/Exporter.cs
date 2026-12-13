using System.Text;
using MyBooks.QbBridge.Core;

namespace MyBooks.QbBridge;

/// <summary>
/// Orchestrates one export: connect → paged queries (lists, transactions,
/// reports) → pure mapping → zip. Read-only by construction (the Core
/// request builders only produce query requests). A failed page is
/// recorded in the manifest and the export continues with the next query.
/// Exit codes: 0 exported, 2 could not connect to QuickBooks, 3 connected
/// but nothing was exported (every query failed).
/// </summary>
public static class Exporter
{
    public const string ToolName = "MyBooks QB Bridge";
    public const string ToolVersion = "1.0.0";

    public sealed record Result(int ExitCode, string? ZipPath, ImportBundle? Bundle, string? FatalError);

    public static Result Run(ExportSettings settings, Action<string> log)
    {
        foreach (var warning in settings.ResolveYears()) log(warning);

        Directory.CreateDirectory(settings.OutputDir);
        var rawFiles = new List<RawResponseFile>();
        var errors = new List<string>();
        var sequence = 0;

        void Save(string slug, int page, string responseXml)
        {
            sequence++;
            var name = $"{sequence:000}-{slug}-{page}.xml";
            rawFiles.Add(new RawResponseFile(name, responseXml));
        }

        using var session = new QbComSession(settings.AppName, settings.AppId, settings.QbXmlVersion);
        try
        {
            log("Connecting to QuickBooks Desktop (approve this application in QuickBooks if it asks)…");
            session.Connect(settings.CompanyFile);
        }
        catch (QbComException ex)
        {
            return new Result(2, null, null, ex.Message);
        }

        string? companyName = null;
        try
        {
            // Company first: proves the session and names the zip.
            _ = SafeSingle(session, "company", () => QbXmlRequests.CompanyQuery(), Save, errors, log);
            companyName = QbXmlMapper.ReadCompanyName(rawFiles.Select(r => r.Content));

            // Per-type shapes verified against live QuickBooks 24: Account,
            // Terms and Class reject the iterator entirely (unpaged, small
            // lists), Customer/Vendor page by iterator attribute with
            // ActiveStatus All, and items are queried per type — there is
            // no ItemQueryRq in qbXML.
            SafeSingle(session, "account",
                () => QbXmlRequests.UnpagedQuery("AccountQueryRq", "100"),
                Save, errors, log);
            foreach (var (slug, element) in new[]
                     {
                         ("customer", "CustomerQueryRq"),
                         ("vendor", "VendorQueryRq"),
                     })
            {
                var el = element;
                RunPaged(session, slug,
                    iteratorId => QbXmlRequests.ListQuery(el, settings.PageSize, iteratorId, activeAll: true),
                    Save, errors, log);
            }
            foreach (var (slug, element) in new[]
                     {
                         ("item-inventory", "ItemInventoryQueryRq"),
                         ("item-noninventory", "ItemNonInventoryQueryRq"),
                         ("item-service", "ItemServiceQueryRq"),
                         ("item-othercharge", "ItemOtherChargeQueryRq"),
                         ("item-discount", "ItemDiscountQueryRq"),
                     })
            {
                var el = element;
                // ActiveStatus All: historical transactions reference items
                // since made inactive (e.g. one-off asset purchases); without
                // it those lines stub out and lose their account coding.
                RunPaged(session, slug,
                    iteratorId => QbXmlRequests.ListQuery(el, settings.PageSize, iteratorId, activeAll: true),
                    Save, errors, log);
            }
            SafeSingle(session, "terms",
                () => QbXmlRequests.UnpagedQuery("TermsQueryRq", "9"),
                Save, errors, log);
            SafeSingle(session, "class",
                () => QbXmlRequests.UnpagedQuery("ClassQueryRq", "1"),
                Save, errors, log);
            SafeSingle(session, "item-sales-tax",
                () => QbXmlRequests.UnpagedQuery("ItemSalesTaxQueryRq", "201"),
                Save, errors, log);

            if (!settings.ListsOnly)
            {
                var transactions = new (string Slug, string Element)[]
                {
                    ("invoice", "InvoiceQueryRq"),
                    ("sales-receipt", "SalesReceiptQueryRq"),
                    ("credit-memo", "CreditMemoQueryRq"),
                    ("receive-payment", "ReceivePaymentQueryRq"),
                    ("bill", "BillQueryRq"),
                    ("bill-payment", "BillPaymentCheckQueryRq"),
                    ("check", "CheckQueryRq"),
                    ("credit-card-charge", "CreditCardChargeQueryRq"),
                    ("credit-card-credit", "CreditCardCreditQueryRq"),
                    ("deposit", "DepositQueryRq"),
                    ("transfer", "TransferQueryRq"),
                    ("journal-entry", "JournalEntryQueryRq"),
                    ("estimate", "EstimateQueryRq"),
                    ("purchase-order", "PurchaseOrderQueryRq"),
                    ("vendor-credit", "VendorCreditQueryRq"),
                    ("item-receipt", "ItemReceiptQueryRq"),
                };
                foreach (var (slug, element) in transactions)
                {
                    RunPaged(session, slug,
                        iteratorId => QbXmlRequests.TransactionQuery(
                            element, settings.FromDate, settings.ToDate, settings.PageSize, iteratorId),
                        Save, errors, log);
                }
            }

            // Check figures (also for lists-only exports). qbXML has no
            // ReportQueryRq: Trial Balance is a General Summary report,
            // aging is its own AgingReportQueryRq (verified shapes).
            SafeSingle(session, "trial-balance",
                () => QbXmlRequests.TrialBalanceQuery(settings.FromDate, settings.ToDate),
                Save, errors, log);
            SafeSingle(session, "ar-aging",
                () => QbXmlRequests.AgingQuery("ARAgingSummary", settings.ToDate),
                Save, errors, log);
            SafeSingle(session, "ap-aging",
                () => QbXmlRequests.AgingQuery("APAgingSummary", settings.ToDate),
                Save, errors, log);
        }
        finally
        {
            // Dispose (EndSession/CloseConnection) runs via the using block.
        }

        log("Mapping qbXML responses to the import bundle…");
        var bundle = QbXmlMapper.Map(rawFiles.Select(r => r.Content), new QbXmlMapperOptions
        {
            IncludeOpeningBalances = settings.IncludeOpeningBalances,
            FallbackAsOf = settings.ToDate,
            TransactionsFiltered = settings.FromDate is not null && !settings.ListsOnly,
        });

        if (rawFiles.Count == 0 ||
            (bundle.Accounts.Count == 0 && bundle.Contacts.Count == 0 && bundle.Items.Count == 0 &&
             bundle.Transactions.Count == 0 && bundle.CheckFigures.All(cf => cf.Rows.Count == 0)))
        {
            return new Result(3, null, bundle, "Connected to QuickBooks but no usable data came back (see the errors above).");
        }

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var zipPath = Path.Combine(settings.OutputDir, $"{SafeFilePart(companyName ?? "quickbooks")}-qb-{stamp}.zip");
        BundleZip.WriteZip(
            zipPath,
            bundle,
            rawFiles,
            DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ToolName,
            ToolVersion,
            companyName,
            errors);
        // Loose convenience copy next to the zip (the zip is canonical).
        File.WriteAllText(
            Path.Combine(settings.OutputDir, "bundle.json"),
            BundleJson.Serialize(bundle),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        log($"Wrote {zipPath}");
        log($"Accounts {bundle.Accounts.Count}, contacts {bundle.Contacts.Count} " +
            $"(customers {bundle.Contacts.Count(c => c.Kind == "customer")}, vendors {bundle.Contacts.Count(c => c.Kind == "vendor")}), " +
            $"items {bundle.Items.Count}, transactions {bundle.Transactions.Count}, " +
            $"check figures {bundle.CheckFigures.Count}.");
        foreach (var cf in bundle.CheckFigures)
        {
            var total = cf.Rows.Aggregate(System.Numerics.BigInteger.Zero,
                (acc, r) => acc + (MoneyText.ParseCents(r.Amount) ?? System.Numerics.BigInteger.Zero));
            log($"Check figure {cf.Kind} as of {cf.AsOf}: {cf.Rows.Count} rows, total {MoneyText.FormatCents(total)}.");
        }
        var errorWarnings = bundle.Warnings.Count(w => w.Severity == "error");
        log($"Warnings: {bundle.Warnings.Count} ({errorWarnings} errors). Raw qbXML responses: {rawFiles.Count} file(s) in the zip.");
        if (errors.Count > 0)
        {
            log($"Completed with {errors.Count} failed query step(s) — see manifest.json in the zip.");
        }
        return new Result(0, zipPath, bundle, null);
    }

    private static string? SafeSingle(
        QbComSession session,
        string slug,
        Func<string> buildRequest,
        Action<string, int, string> save,
        List<string> errors,
        Action<string> log)
    {
        try
        {
            log($"Querying {slug}…");
            var response = session.Execute(buildRequest(), slug);
            save(slug, 1, response);
            return response;
        }
        catch (QbComException ex)
        {
            var message = $"{slug}: {ex.Message}";
            errors.Add(message);
            log($"FAILED {message}");
            return null;
        }
    }

    private static void RunPaged(
        QbComSession session,
        string slug,
        Func<string?, string> buildRequest,
        Action<string, int, string> save,
        List<string> errors,
        Action<string> log)
    {
        const int maxPages = 10_000;
        string? iteratorId = null;
        for (var page = 1; page <= maxPages; page++)
        {
            string response;
            try
            {
                if (page == 1) log($"Querying {slug}…");
                response = session.Execute(buildRequest(iteratorId), slug);
            }
            catch (QbComException ex)
            {
                var message = $"{slug} page {page}: {ex.Message}";
                errors.Add(message);
                log($"FAILED {message}");
                return;
            }
            save(slug, page, response);

            (int? Remaining, string? NextId) iterator;
            try
            {
                iterator = QbXmlRequests.ReadIterator(response);
            }
            catch (Exception ex)
            {
                errors.Add($"{slug} page {page}: unparseable response ({ex.Message})");
                return;
            }
            if (iterator.Remaining is null or 0) return;
            if (string.IsNullOrEmpty(iterator.NextId))
            {
                errors.Add($"{slug}: response reports {iterator.Remaining} more record(s) but no iterator id; paging stopped.");
                log($"WARNING {slug}: paging stopped early (no iterator id).");
                return;
            }
            iteratorId = iterator.NextId;
        }
        errors.Add($"{slug}: stopped after {maxPages} pages (safety cap).");
        log($"WARNING {slug}: stopped after {maxPages} pages.");
    }

    private static string SafeFilePart(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '-');
        }
        var cleaned = sb.ToString().Trim('-');
        if (cleaned.Length > 40) cleaned = cleaned[..40].TrimEnd('-');
        return cleaned.Length == 0 ? "quickbooks" : cleaned;
    }
}
