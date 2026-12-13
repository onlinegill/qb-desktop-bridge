using System.IO.Compression;
using System.Text.Json;
using MyBooks.QbBridge.Core;
using Xunit;

namespace MyBooks.QbBridge.Tests;

public sealed class ReportsMapperTests
{
    [Fact]
    public void TrialBalance_BecomesDebitPositiveCheckFigure()
    {
        var bundle = TestSupport.Map("lists.xml", "reports.xml");
        var tb = Assert.Single(bundle.CheckFigures, cf => cf.Kind == "trial_balance");
        Assert.Equal("2026-12-31", tb.AsOf);
        // Zero row dropped, summary/total row ignored.
        Assert.Equal(2, tb.Rows.Count);
        Assert.Contains(tb.Rows, r => r.Ref == "account-checking" && r.Amount == "5000.00");
        Assert.Contains(tb.Rows, r => r.Ref == "account-consulting-income" && r.Amount == "-5000.00");
    }

    [Fact]
    public void Agings_BecomePerContactCheckFigures()
    {
        var bundle = TestSupport.Map("lists.xml", "reports.xml");

        var ar = Assert.Single(bundle.CheckFigures, cf => cf.Kind == "ar_aging");
        Assert.Contains(ar.Rows, r => r.Ref == "customer-acme-widgets" && r.Amount == "1250.00");
        Assert.Contains(ar.Rows, r => r.Ref == "customer-cafe-zoe" && r.Amount == "75.00");

        var ap = Assert.Single(bundle.CheckFigures, cf => cf.Kind == "ap_aging");
        Assert.Contains(ap.Rows, r => r.Ref == "vendor-millwork-ltd" && r.Amount == "3150.00");
    }

    [Fact]
    public void RealShapeReports_BecomeCheckFigures()
    {
        // Real QB24 ReportRet shape: ColDesc columns + ReportData rows with
        // values in ColData attributes (reports-real.xml fixture).
        var bundle = TestSupport.Map("lists.xml", "reports-real.xml");

        var tb = Assert.Single(bundle.CheckFigures, cf => cf.Kind == "trial_balance");
        Assert.Equal("2026-12-31", tb.AsOf);
        Assert.Equal(2, tb.Rows.Count);
        Assert.Contains(tb.Rows, r => r.Ref == "account-checking" && r.Amount == "5000.00");
        Assert.Contains(tb.Rows, r => r.Ref == "account-consulting-income" && r.Amount == "-5000.00");

        var ar = Assert.Single(bundle.CheckFigures, cf => cf.Kind == "ar_aging");
        Assert.Contains(ar.Rows, r => r.Ref == "customer-acme-widgets" && r.Amount == "1250.00");
        Assert.Contains(ar.Rows, r => r.Ref == "customer-cafe-zoe" && r.Amount == "75.00");

        var ap = Assert.Single(bundle.CheckFigures, cf => cf.Kind == "ap_aging");
        Assert.Contains(ap.Rows, r => r.Ref == "vendor-millwork-ltd" && r.Amount == "3150.00");
    }

    [Fact]
    public void Aging_WithoutLists_CreatesStubContacts()
    {
        var bundle = TestSupport.Map("reports.xml");
        var ar = Assert.Single(bundle.CheckFigures, cf => cf.Kind == "ar_aging");
        Assert.Contains(ar.Rows, r => r.Ref == "customer-acme-widgets");
        Assert.Contains(bundle.Contacts, c => c.Ref == "customer-acme-widgets" && c.IsStub);
    }
}

public sealed class RequestsTests
{
    [Fact]
    public void ListQuery_FirstPageUsesIteratorStart()
    {
        var xml = QbXmlRequests.ListQuery("AccountQueryRq", 250);
        Assert.Contains("<AccountQueryRq iterator=\"Start\">", xml);
        Assert.Contains("<MaxReturned>250</MaxReturned>", xml);
        Assert.DoesNotContain("<Iterator>", xml);
    }

    [Fact]
    public void Wrap_UsesVersionedQbxmlMsgsEnvelope()
    {
        // Live-QB24-verified shape: qbxml version declaration + QBXMLMsgsRq
        // (an earlier QBOPRq/no-declaration envelope was rejected by QB).
        var xml = QbXmlRequests.Wrap("<AccountQueryRq/>");
        Assert.Contains("<?qbxml version=\"13.0\"?>", xml);
        Assert.Contains("<QBXML><QBXMLMsgsRq onError=\"stopOnError\">", xml);
        Assert.Contains("<AccountQueryRq/>", xml);
        Assert.Contains("</QBXMLMsgsRq></QBXML>", xml);
        Assert.DoesNotContain("QBOPRq", xml);
        // No newline between the two declarations (QB 24 parse-errors on it).
        Assert.DoesNotContain("?>\n<?qbxml", xml);
    }

    [Fact]
    public void ListQuery_ContinuePageCarriesIteratorId()
    {
        var xml = QbXmlRequests.ListQuery("AccountQueryRq", 250, "{ABC-123}");
        Assert.Contains("iterator=\"Continue\"", xml);
        Assert.Contains("iteratorID=\"{ABC-123}\"", xml);
        Assert.DoesNotContain("iterator=\"Start\"", xml);
    }

    [Fact]
    public void TransactionQuery_IncludesLinesAndDateRange()
    {
        var xml = QbXmlRequests.TransactionQuery("InvoiceQueryRq", "2026-01-01", "2026-12-31", 100);
        Assert.Contains("iterator=\"Start\"", xml);
        Assert.Contains("<FromTxnDate>2026-01-01</FromTxnDate>", xml);
        Assert.Contains("<ToTxnDate>2026-12-31</ToTxnDate>", xml);
        Assert.Contains("<IncludeLineItems>true</IncludeLineItems>", xml);
        // QB 24 element order is strict: MaxReturned first, then the date
        // filter, then IncludeLineItems.
        Assert.True(xml.IndexOf("<MaxReturned>", StringComparison.Ordinal) < xml.IndexOf("<TxnDateRangeFilter>", StringComparison.Ordinal));
        Assert.True(xml.IndexOf("<TxnDateRangeFilter>", StringComparison.Ordinal) < xml.IndexOf("<IncludeLineItems>", StringComparison.Ordinal));
    }

    [Fact]
    public void ListQuery_ActiveAllComesAfterMaxReturned()
    {
        var xml = QbXmlRequests.ListQuery("ItemInventoryQueryRq", 250, null, activeAll: true);
        Assert.Contains("<ActiveStatus>All</ActiveStatus>", xml);
        Assert.True(xml.IndexOf("<MaxReturned>", StringComparison.Ordinal)
            < xml.IndexOf("<ActiveStatus>", StringComparison.Ordinal));
    }

    [Fact]
    public void TransactionQuery_TransferOmitsIncludeLineItems()
    {
        // QB24 rejects IncludeLineItems on TransferQueryRq (parse error);
        // transfers are single-amount records with no lines to include.
        var xml = QbXmlRequests.TransactionQuery("TransferQueryRq", null, null, 250);
        Assert.Contains("<TransferQueryRq iterator=\"Start\">", xml);
        Assert.DoesNotContain("IncludeLineItems", xml);
    }

    [Fact]
    public void TrialBalanceQuery_UsesGeneralSummaryShape()
    {
        // No ReportQueryRq exists in qbXML: Trial Balance is a General
        // Summary report type, period via ReportPeriod/From|ToReportDate.
        var xml = QbXmlRequests.TrialBalanceQuery("2026-01-01", "2026-12-31");
        Assert.Contains("<GeneralSummaryReportQueryRq>", xml);
        Assert.Contains("<GeneralSummaryReportType>TrialBalance</GeneralSummaryReportType>", xml);
        Assert.Contains("<ReportPeriod><FromReportDate>2026-01-01</FromReportDate><ToReportDate>2026-12-31</ToReportDate></ReportPeriod>", xml);
        // Accrual basis requested explicitly (QB default Trial Balance is Cash,
        // which cannot tie to accrual postings), after the period block.
        Assert.Contains("<ReportBasis>Accrual</ReportBasis>", xml);
        // No explicit bounds → full-history macro (QB default period is
        // current-year-to-date, which can never tie to a full-history import).
        Assert.Contains("<ReportDateMacro>All</ReportDateMacro>", QbXmlRequests.TrialBalanceQuery());
        Assert.True(xml.IndexOf("</ReportPeriod>", StringComparison.Ordinal) < xml.IndexOf("<ReportBasis>", StringComparison.Ordinal));
        Assert.DoesNotContain("<ReportQueryRq>", xml);
    }

    [Fact]
    public void AgingQuery_UsesAgingReportShape()
    {
        var xml = QbXmlRequests.AgingQuery("ARAgingSummary", "2026-12-31");
        Assert.Contains("<AgingReportQueryRq>", xml);
        Assert.Contains("<AgingReportType>ARAgingSummary</AgingReportType>", xml);
        Assert.Contains("<ReportPeriod><ToReportDate>2026-12-31</ToReportDate></ReportPeriod>", xml);
        Assert.Throws<ArgumentException>(() => QbXmlRequests.AgingQuery("TrialBalance"));
    }

    [Fact]
    public void ReadIterator_ParsesPagingAttributes()
    {
        var xml = """
            <QBXML><QBOPResponse>
              <InvoiceQueryRs iteratorRemainingCount="42" iteratorID="{ITER-1}"></InvoiceQueryRs>
            </QBOPResponse></QBXML>
            """;
        var (remaining, id) = QbXmlRequests.ReadIterator(xml);
        Assert.Equal(42, remaining);
        Assert.Equal("{ITER-1}", id);
    }

    [Fact]
    public void ReadIterator_NoPagingIsNulls()
    {
        var (remaining, id) = QbXmlRequests.ReadIterator(TestSupport.Fixture("lists.xml"));
        Assert.Null(remaining);
        Assert.Null(id);
    }

    // SEC-A5: request element names are interpolated into the request XML,
    // so anything beyond a plain element name is rejected outright.
    [Fact]
    public void ListQuery_RejectsElementNameInjection()
    {
        Assert.Throws<ArgumentException>(() => QbXmlRequests.ListQuery("AccountQueryRq><Injected", 250));
        Assert.Throws<ArgumentException>(() => QbXmlRequests.TransactionQuery("InvoiceQueryRq/>", null, null, 250));
        Assert.Throws<ArgumentException>(() => QbXmlRequests.ListQuery("", 250));
    }

    // SEC-A5: an oversized response is refused, not materialised in memory.
    [Fact]
    public void Parse_EnforcesDocumentSizeCap()
    {
        var big = "<QBXML>" + new string('a', 5000) + "</QBXML>";
        Assert.Throws<System.Xml.XmlException>(() => QbXml.Parse(big, maxCharactersInDocument: 1000));
        var doc = QbXml.Parse("<QBXML><QBOPResponse/></QBXML>", maxCharactersInDocument: 1000);
        Assert.NotNull(doc);
    }
}

public sealed class BundleJsonAndZipTests
{
    [Fact]
    public void BundleJson_UsesBundleTsNamesOmitsNullsKeepsUnicode()
    {
        var bundle = TestSupport.Map("lists.xml", "invoices.xml");
        var json = BundleJson.Serialize(bundle);

        Assert.Contains("\"source\": \"quickbooks_desktop\"", json);
        Assert.Contains("\"displayName\": \"Café Zoé\"", json); // literal Unicode, not \u-escaped
        Assert.Contains("\"debit\": \"291.60\"", json);        // money stays a string
        Assert.Contains("\"checkFigures\": []", json);
        Assert.DoesNotContain("\"openingBalance\"", json);    // omitted when null
        Assert.DoesNotContain("\"number\": null", json);

        // Round-trips as JSON with the expected top-level shape.
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("quickbooks_desktop", root.GetProperty("source").GetString());
        Assert.True(root.GetProperty("accounts").GetArrayLength() > 0);
        var firstAccount = root.GetProperty("accounts")[0];
        Assert.True(firstAccount.TryGetProperty("ref", out _));
        Assert.True(firstAccount.TryGetProperty("name", out _));
        Assert.True(firstAccount.TryGetProperty("type", out _));
    }

    [Fact]
    public void BundleZip_ContainsBundleManifestAndRaw()
    {
        var bundle = TestSupport.Map("lists.xml", "invoices.xml");
        var raw = new List<RawResponseFile>
        {
            new("001-account-1.xml", TestSupport.Fixture("lists.xml")),
            new("002-invoice-1.xml", TestSupport.Fixture("invoices.xml")),
        };
        var dir = Path.Combine(Path.GetTempPath(), "qbbridge-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var zipPath = Path.Combine(dir, "export.zip");
            BundleZip.WriteZip(zipPath, bundle, raw, "2026-12-10T00:00:00Z", "MyBooks QB Bridge", "1.0.0", "Acme Widgets Inc.");

            using var archive = ZipFile.OpenRead(zipPath);
            var names = archive.Entries.Select(e => e.FullName).OrderBy(n => n, StringComparer.Ordinal).ToList();
            Assert.Contains("bundle.json", names);
            Assert.Contains("manifest.json", names);
            Assert.Contains("raw/001-account-1.xml", names);
            Assert.Contains("raw/002-invoice-1.xml", names);

            string Read(string entryName)
            {
                using var reader = new StreamReader(archive.GetEntry(entryName)!.Open());
                return reader.ReadToEnd();
            }

            using var bundleDoc = JsonDocument.Parse(Read("bundle.json"));
            Assert.Equal("quickbooks_desktop", bundleDoc.RootElement.GetProperty("source").GetString());

            var manifest = Read("manifest.json");
            Assert.Contains("\"tool\": \"MyBooks QB Bridge\"", manifest);
            Assert.Contains("\"companyName\": \"Acme Widgets Inc.\"", manifest);
            Assert.Contains("\"accounts\":", manifest);

            // Raw responses are verbatim.
            Assert.Equal(TestSupport.Fixture("lists.xml"), Read("raw/001-account-1.xml"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SafeName_StripsTraversalAndOddChars()
    {
        Assert.Equal("001-account-1.xml", BundleZip.SafeName("001-account-1.xml"));
        Assert.Equal("a-b.xml", BundleZip.SafeName("../a b.xml"));
    }

    // SEC-A5: Windows reserved device names must not become zip entries.
    [Theory]
    [InlineData("CON", "_CON")]
    [InlineData("aux.xml", "_aux.xml")]
    [InlineData("nul", "_nul")]
    [InlineData("001-account-1.xml", "001-account-1.xml")]
    public void SafeName_DefusesReservedDeviceNames(string raw, string expected) =>
        Assert.Equal(expected, BundleZip.SafeName(raw));

    // SEC-A5: two raw names that sanitise to the same entry must not collide
    // (the second would silently overwrite the first on extraction), and the
    // manifest must name exactly the entries that were written.
    [Fact]
    public void WriteZip_DeduplicatesSanitisedEntryNames()
    {
        var bundle = TestSupport.Map("lists.xml");
        var raw = new List<RawResponseFile>
        {
            new("a/b.xml", "<x>one</x>"),
            new("a-b.xml", "<x>two</x>"),
            new("CON", "<x>three</x>"),
        };
        var dir = Path.Combine(Path.GetTempPath(), "qbbridge-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var zipPath = Path.Combine(dir, "export.zip");
            BundleZip.WriteZip(zipPath, bundle, raw, "2026-12-10T00:00:00Z", "MyBooks QB Bridge", "1.0.0", null);

            using var archive = ZipFile.OpenRead(zipPath);
            var entryNames = archive.Entries.Select(e => e.FullName).ToList();
            var rawEntries = entryNames.Where(n => n.StartsWith("raw/", StringComparison.Ordinal)).ToList();
            Assert.Equal(3, rawEntries.Count);
            Assert.Equal(3, rawEntries.Distinct(StringComparer.Ordinal).Count());
            Assert.Contains("raw/_CON", rawEntries);

            string manifest;
            using (var reader = new StreamReader(archive.GetEntry("manifest.json")!.Open()))
                manifest = reader.ReadToEnd();
            using var manifestDoc = JsonDocument.Parse(manifest);
            var manifestNames = manifestDoc.RootElement.GetProperty("rawFiles")
                .EnumerateArray().Select(f => f.GetProperty("name").GetString()).ToList();
            Assert.Equal(rawEntries.OrderBy(n => n, StringComparer.Ordinal),
                manifestNames.OrderBy(n => n, StringComparer.Ordinal));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
