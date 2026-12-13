using System.Security;

namespace MyBooks.QbBridge.Core;

/// <summary>
/// Pure builders for the read-only qbXML requests the bridge sends, and the
/// iterator-paging reader. Requests use the qbXML iterator protocol:
/// first page `Start`, following pages `Continue` + `IteratorID`, until
/// the response's `iteratorRemainingCount` reaches 0. Nothing here can
/// mutate a company file — only query/report builders exist.
/// </summary>
public static class QbXmlRequests
{
    /// <summary>
    /// Wrap a request body in the QBXML envelope. Shape verified against a
    /// live QuickBooks 24 SDK: an XML declaration, a `&lt;?qbxml version?&gt;`
    /// processing instruction, and the query inside `QBXMLMsgsRq`.
    /// (An earlier build wrapped queries in `&lt;QBOPRq&gt;` with no qbxml
    /// version declaration, which QuickBooks rejects.)
    /// </summary>
    public static string Wrap(string inner, string version = "13.0") =>
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
        $"<?qbxml version=\"{version}\"?>" +
        "<QBXML><QBXMLMsgsRq onError=\"stopOnError\">" + inner + "</QBXMLMsgsRq></QBXML>";

    private static string Esc(string value) => SecurityElement.Escape(value) ?? value;

    /// <summary>
    /// Request element names are interpolated raw into the request XML, so
    /// only a plain ASCII element name may pass (SEC-A5) — a caller-supplied
    /// name carrying `&gt;`, `/` or whitespace would otherwise inject
    /// arbitrary qbXML into the (read-only) request stream.
    /// </summary>
    private static string SafeElementName(string name)
    {
        if (string.IsNullOrEmpty(name)
            || !(name[0] is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z'))
            || name.Any(c => !(c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9'))))
        {
            throw new ArgumentException($"Invalid qbXML request element name \"{name}\".", nameof(name));
        }
        return name;
    }

    /// <summary>
    /// Iterator paging on QuickBooks 24 is expressed as ATTRIBUTES on the
    /// query element (`iterator="Start"`, then `iterator="Continue"` with
    /// `iteratorID` echoing the response cursor) — the older
    /// `&lt;Iterator&gt;` child-element form is a hard parse error
    /// (0x80040400). Element order inside the query is strict too:
    /// MaxReturned first, then filters, then IncludeLineItems.
    /// </summary>
    private static string IteratorAttrs(string? iteratorId) =>
        iteratorId is null
            ? " iterator=\"Start\""
            : $" iterator=\"Continue\" iteratorID=\"{Esc(iteratorId)}\"";

    /// <summary>
    /// Build one iterator page of a list query (CustomerQueryRq, …).
    /// `activeAll` adds ActiveStatus All AFTER MaxReturned (the order QB 24
    /// requires) so inactive records referenced by history are included.
    /// </summary>
    public static string ListQuery(string requestElement, int pageSize = 250, string? iteratorId = null, bool activeAll = false)
    {
        var element = SafeElementName(requestElement);
        var sb = new System.Text.StringBuilder();
        sb.Append($"<{element}{IteratorAttrs(iteratorId)}>");
        if (pageSize > 0) sb.Append($"<MaxReturned>{pageSize}</MaxReturned>");
        if (activeAll) sb.Append("<ActiveStatus>All</ActiveStatus>");
        sb.Append($"</{element}>");
        return Wrap(sb.ToString());
    }

    /// <summary>
    /// Build an unpaged list query. Some list types (Account, Terms, Class
    /// on QB 24) reject the iterator in both element and attribute form;
    /// these are small enough to return in one response.
    /// </summary>
    public static string UnpagedQuery(string requestElement, string requestId)
    {
        var element = SafeElementName(requestElement);
        return Wrap($"<{element} requestID=\"{Esc(requestId)}\"><ActiveStatus>All</ActiveStatus></{element}>");
    }

    /// <summary>
    /// Build a transaction query for one page, with line items and an
    /// optional inclusive transaction-date range.
    /// </summary>
    public static string TransactionQuery(
        string requestElement,
        string? fromDate = null,
        string? toDate = null,
        int pageSize = 250,
        string? iteratorId = null)
    {
        var element = SafeElementName(requestElement);
        var sb = new System.Text.StringBuilder();
        sb.Append($"<{element}{IteratorAttrs(iteratorId)}>");
        if (pageSize > 0) sb.Append($"<MaxReturned>{pageSize}</MaxReturned>");
        if (fromDate is not null || toDate is not null)
        {
            sb.Append("<TxnDateRangeFilter>");
            if (fromDate is not null) sb.Append($"<FromTxnDate>{Esc(fromDate)}</FromTxnDate>");
            if (toDate is not null) sb.Append($"<ToTxnDate>{Esc(toDate)}</ToTxnDate>");
            sb.Append("</TxnDateRangeFilter>");
        }
        // TransferQueryRq has no line items on QB24 - IncludeLineItems is a
        // parse error there (found live; harmless to omit, transfers are
        // single-amount records).
        if (element != "TransferQueryRq") sb.Append("<IncludeLineItems>true</IncludeLineItems>");
        sb.Append($"</{element}>");
        return Wrap(sb.ToString());
    }

    /// <summary>
    /// Optional report period in the shape QB 24 expects (the bare
    /// ReportPeriodFrom/ReportPeriodTo elements an earlier build sent are
    /// a parse error). Omitted entirely when no bounds are set, which
    /// yields the report's default (as-of-today) period.
    /// </summary>
    private static string ReportPeriod(string? fromDate, string? toDate)
    {
        if (fromDate is null && toDate is null) return "";
        var sb = new System.Text.StringBuilder();
        sb.Append("<ReportPeriod>");
        if (fromDate is not null) sb.Append($"<FromReportDate>{Esc(fromDate)}</FromReportDate>");
        if (toDate is not null) sb.Append($"<ToReportDate>{Esc(toDate)}</ToReportDate>");
        sb.Append("</ReportPeriod>");
        return sb.ToString();
    }

    /// <summary>
    /// Trial-balance check figure. There is no ReportQueryRq in qbXML —
    /// the Trial Balance is a General Summary report type.
    /// </summary>
    public static string TrialBalanceQuery(string? fromDate = null, string? toDate = null) =>
        // ReportBasis Accrual is essential: QB's default Trial Balance is
        // CASH basis, which cannot tie to the accrual ledger postings
        // (receivables differ). Element order per qbXML schema:
        // type → period (ReportCoreFilter) → … → ReportBasis (last).
        // With no explicit bounds, ReportDateMacro All gives the
        // full-history TB (QB's default period is current-year-to-date,
        // which can never tie to a full-history import).
        Wrap(fromDate is null && toDate is null
            ? "<GeneralSummaryReportQueryRq><GeneralSummaryReportType>TrialBalance</GeneralSummaryReportType><ReportDateMacro>All</ReportDateMacro><ReportBasis>Accrual</ReportBasis></GeneralSummaryReportQueryRq>"
            : $"<GeneralSummaryReportQueryRq><GeneralSummaryReportType>TrialBalance</GeneralSummaryReportType>{ReportPeriod(fromDate, toDate)}<ReportBasis>Accrual</ReportBasis></GeneralSummaryReportQueryRq>");

    /// <summary>
    /// A/R or A/P aging summary check figure (`ARAgingSummary` /
    /// `APAgingSummary` are the only values this bridge requests). The
    /// aging is as-of the period end, so only ToReportDate is sent.
    /// </summary>
    public static string AgingQuery(string agingType, string? toDate = null)
    {
        if (agingType is not ("ARAgingSummary" or "APAgingSummary"))
        {
            throw new ArgumentException($"Unsupported aging report type \"{agingType}\".", nameof(agingType));
        }
        return Wrap($"<AgingReportQueryRq><AgingReportType>{agingType}</AgingReportType>{ReportPeriod(null, toDate)}</AgingReportQueryRq>");
    }

    /// <summary>Build the company query used to prove the connection and name the export.</summary>
    public static string CompanyQuery() => Wrap("<CompanyQueryRq requestID=\"1\"></CompanyQueryRq>");

    /// <summary>
    /// Read iterator state (remaining count + iterator id) from any
    /// `*QueryRs` element in a response document. (null, null) = no paging.
    /// </summary>
    public static (int? Remaining, string? IteratorId) ReadIterator(string responseXml)
    {
        var doc = QbXml.Parse(responseXml);
        foreach (var el in doc.Descendants())
        {
            if (el.Name.LocalName.EndsWith("QueryRs", StringComparison.Ordinal))
            {
                var (remaining, id) = QbXml.IteratorOf(el);
                if (remaining is not null || id is not null) return (remaining, id);
            }
        }
        return (null, null);
    }
}
