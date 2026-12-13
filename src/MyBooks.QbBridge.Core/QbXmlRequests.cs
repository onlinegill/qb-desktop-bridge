using System.Security;

namespace MyBooks.QbBridge.Core;

/// <summary>
/// Pure builders for the read-only qbXML requests the bridge sends, and the
/// iterator-paging reader. Requests use the qbXML iterator protocol:
/// first page `Start`, following pages `Continue` + `IteratorID`, until
/// the response's `iteratorRemainingCount` reaches 0. Nothing here can
/// mutate a company file — only `*QueryRq` / `ReportQueryRq` builders exist.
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
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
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

    private static string IteratorFragment(string? iteratorId, int pageSize)
    {
        var sb = new System.Text.StringBuilder();
        if (pageSize > 0)
        {
            sb.Append($"<MaxReturned>{pageSize}</MaxReturned>");
        }
        if (iteratorId is null)
        {
            sb.Append("<Iterator>Start</Iterator>");
        }
        else
        {
            sb.Append("<Iterator>Continue</Iterator>");
            sb.Append($"<IteratorID>{Esc(iteratorId)}</IteratorID>");
        }
        return sb.ToString();
    }

    /// <summary>Build a list query (AccountQueryRq, CustomerQueryRq, …) for one page.</summary>
    public static string ListQuery(string requestElement, int pageSize = 250, string? iteratorId = null)
    {
        var element = SafeElementName(requestElement);
        return Wrap($"<{element}>{IteratorFragment(iteratorId, pageSize)}</{element}>");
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
        sb.Append($"<{element}>");
        if (fromDate is not null || toDate is not null)
        {
            sb.Append("<TxnDateRangeFilter>");
            if (fromDate is not null) sb.Append($"<FromTxnDate>{Esc(fromDate)}</FromTxnDate>");
            if (toDate is not null) sb.Append($"<ToTxnDate>{Esc(toDate)}</ToTxnDate>");
            sb.Append("</TxnDateRangeFilter>");
        }
        sb.Append("<IncludeLineItems>true</IncludeLineItems>");
        sb.Append(IteratorFragment(iteratorId, pageSize));
        sb.Append($"</{element}>");
        return Wrap(sb.ToString());
    }

    /// <summary>Build a report query (reports are not paged).</summary>
    public static string ReportQuery(string reportId, string? fromDate = null, string? toDate = null)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append($"<ReportQueryRq><ReportID>{Esc(reportId)}</ReportID>");
        if (fromDate is not null) sb.Append($"<ReportPeriodFrom>{Esc(fromDate)}</ReportPeriodFrom>");
        if (toDate is not null) sb.Append($"<ReportPeriodTo>{Esc(toDate)}</ReportPeriodTo>");
        sb.Append("</ReportQueryRq>");
        return Wrap(sb.ToString());
    }

    /// <summary>Build the company query used to prove the connection and name the export.</summary>
    public static string CompanyQuery() => Wrap("<CompanyQueryRq/>");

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
