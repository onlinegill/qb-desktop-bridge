using System.Globalization;
using System.Numerics;
using System.Xml.Linq;

namespace MyBooks.QbBridge.Core;

/// <summary>
/// Check-figure mapping (third partial of the mapper): qbXML report
/// tables (`ReportRet`) become trial-balance / A/R / A/P aging check
/// figures, using the same conventions as the CSV report parsers
/// (debit-positive trial balance, per-contact aging totals).
/// </summary>
public static partial class QbXmlMapper
{
    private sealed partial class State
    {
        private sealed class ReportTable
        {
            public string Title = "";
            public string AsOf = "";
            public List<string> Columns = new();
            public List<(string Type, List<string> Cells)> Rows = new();
        }

        private void MapReports(List<XElement> reportEls, List<XDocument> docs)
        {
            foreach (var el in reportEls)
            {
                var table = ReadReportTable(el);
                if (table is null) continue;
                MapReportTable(table);
            }

            // Fallback shape: a named TrialBalanceReport of Account rows.
            if (reportEls.Count == 0)
            {
                foreach (var doc in docs)
                {
                    var tb = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "TrialBalanceReport");
                    if (tb is not null) MapNamedTrialBalance(tb);
                }
            }
        }

        private ReportTable? ReadReportTable(XElement reportRet)
        {
            // Real QuickBooks ReportRet shape (GeneralSummary/Aging report
            // queries): ColDesc columns + ReportData rows with ColData
            // values in ATTRIBUTES. Handled alongside the legacy
            // Rows/Row/Data shape the fixtures use.
            if (QbXml.Child(reportRet, "ReportData") is not null)
            {
                return ReadReportTableReal(reportRet);
            }

            var title = QbXml.Text(reportRet, "ReportTitle") ?? "";
            var columns = new List<string>();
            var colsEl = QbXml.Child(reportRet, "Columns");
            if (colsEl is not null)
            {
                foreach (var colDesc in QbXml.Children(colsEl, "ColDesc"))
                {
                    columns.Add(QbXml.FirstText(colDesc, "ColTitle", "Data") ?? "");
                }
            }

            var rowsEl = QbXml.Child(reportRet, "Rows");
            var rowEls = rowsEl is not null
                ? QbXml.Children(rowsEl, "Row").ToList()
                : reportRet.Descendants().Where(e => e.Name.LocalName == "Row").ToList();
            if (columns.Count == 0 && rowEls.Count == 0) return null;

            var rows = new List<(string, List<string>)>();
            foreach (var row in rowEls)
            {
                var type = QbXml.Text(row, "Type") ?? QbXml.Attr(row, "Type") ?? "Data";
                var cells = new List<string>();
                foreach (var colData in QbXml.Children(row, "ColData"))
                {
                    cells.Add(QbXml.Text(colData, "Data") ?? "");
                }
                rows.Add((type, cells));
            }

            var asOfRaw = QbXml.FirstText(reportRet, "ReportDate", "ReportPeriodTo");
            var asOf = QbDates.ParseQbDate(asOfRaw) ?? _opts.FallbackAsOf ?? "";
            if (asOf.Length == 0)
            {
                _b.Warn("warning", $"No as-of date found in report \"{title}\"; the check figure date is empty.", "ReportRet");
            }

            return new ReportTable { Title = title, AsOf = asOf, Columns = columns, Rows = rows };
        }

        /// <summary>Parse a real QB24 ReportRet (ColDesc + ReportData/DataRow/ColData@value).</summary>
        private ReportTable? ReadReportTableReal(XElement reportRet)
        {
            var dataEl = QbXml.Child(reportRet, "ReportData");
            if (dataEl is null) return null;

            var colDescs = QbXml.Children(reportRet, "ColDesc")
                .OrderBy(c => int.TryParse(QbXml.Attr(c, "colID"), out var n) ? n : int.MaxValue)
                .ToList();
            if (colDescs.Count == 0) return null;

            var columns = new List<string>();
            var colIndexById = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var cd in colDescs)
            {
                // Prefer the last non-empty ColTitle (the main title row).
                var colTitle = "";
                foreach (var t in QbXml.Children(cd, "ColTitle"))
                {
                    var v = QbXml.Attr(t, "value");
                    if (!string.IsNullOrWhiteSpace(v)) colTitle = v!;
                }
                var colId = QbXml.Attr(cd, "colID") ?? (columns.Count + 1).ToString(CultureInfo.InvariantCulture);
                colIndexById[colId] = columns.Count;
                columns.Add(colTitle);
            }

            var rows = new List<(string, List<string>)>();
            foreach (var rowEl in dataEl.Elements())
            {
                var local = rowEl.Name.LocalName;
                if (local == "DataRow")
                {
                    var cells = new List<string>(new string[columns.Count]);
                    foreach (var cd in QbXml.Children(rowEl, "ColData"))
                    {
                        var cid = QbXml.Attr(cd, "colID");
                        if (cid is not null && colIndexById.TryGetValue(cid, out var idx))
                        {
                            cells[idx] = QbXml.Attr(cd, "value") ?? "";
                        }
                    }
                    rows.Add(("Data", cells));
                }
                else if (local is "TextRow" or "SubTotalRow" or "TotalRow")
                {
                    // Section headers and totals never feed check figures.
                    rows.Add(("Text", new List<string> { QbXml.Attr(rowEl, "value") ?? "" }));
                }
            }
            if (rows.Count == 0) return null;

            var title = QbXml.Text(reportRet, "ReportTitle") ?? "";
            var asOf = ParseReportAsOf(QbXml.Text(reportRet, "ReportSubtitle")) ?? QbDates.ParseQbDate(QbXml.Text(reportRet, "ReportSubtitle")) ?? _opts.FallbackAsOf ?? "";
            if (asOf.Length == 0)
            {
                _b.Warn("warning", $"No as-of date found in report \"{title}\"; the check figure date is empty.", "ReportRet");
            }
            return new ReportTable { Title = title, AsOf = asOf, Columns = columns, Rows = rows };
        }

        /// <summary>"As of December 12, 2026" → "2026-12-12" (subtitle date), else null.</summary>
        private static string? ParseReportAsOf(string? subtitle)
        {
            if (string.IsNullOrWhiteSpace(subtitle)) return null;
            var s = subtitle.Trim();
            if (s.StartsWith("As of ", StringComparison.OrdinalIgnoreCase)) s = s["As of ".Length..].Trim();
            return DateTime.TryParseExact(s, "MMMM d, yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : null;
        }

        private static bool IsDataRow(string type) =>
            type.Equals("Data", StringComparison.OrdinalIgnoreCase);

        private static bool IsTotalLabel(string? cell)
        {
            if (string.IsNullOrWhiteSpace(cell)) return false;
            var norm = Slug.NormalizeNameKey(cell);
            return norm == "total" || norm == "totals" || norm.StartsWith("total ", StringComparison.Ordinal)
                   || norm.StartsWith("totalfor", StringComparison.Ordinal) || norm.StartsWith("grand total", StringComparison.Ordinal)
                   || norm == "net income";
        }

        private static int FindColumn(List<string> columns, Func<string, bool> test)
        {
            for (var i = 0; i < columns.Count; i++)
            {
                if (test(columns[i])) return i;
            }
            return -1;
        }

        private static string? Cell(List<string> cells, int index) =>
            index >= 0 && index < cells.Count ? cells[index] : null;

        private void MapReportTable(ReportTable table)
        {
            var titleKey = Slug.NormalizeNameKey(table.Title);
            var isTrialBalance = titleKey.Contains("trial balance");
            var isPayable = titleKey.Contains("payable") || titleKey.Contains("a/p") || titleKey.Contains("accounts payable");
            var isReceivable = titleKey.Contains("receivable") || titleKey.Contains("a/r") || titleKey.Contains("accounts receivable");

            if (isTrialBalance)
            {
                MapTrialBalanceRows(table);
            }
            else if (isPayable || isReceivable)
            {
                MapAgingRows(table, isPayable ? "ap_aging" : "ar_aging");
            }
            else
            {
                _b.Warn("info", $"Report \"{table.Title}\" is not a trial balance or aging report and was not used as a check figure.", "ReportRet");
            }
        }

        private void MapTrialBalanceRows(ReportTable table)
        {
            var accountIdx = FindColumn(table.Columns, c => Slug.NormalizeNameKey(c).Contains("account"));
            // QB24 leaves the account column's title EMPTY (ColType Label only);
            // in a trial balance the first column is always the account.
            if (accountIdx < 0 && table.Columns.Count > 0) accountIdx = 0;
            var debitIdx = FindColumn(table.Columns, c => Slug.NormalizeNameKey(c).Contains("debit"));
            var creditIdx = FindColumn(table.Columns, c => Slug.NormalizeNameKey(c).Contains("credit"));
            var balanceIdx = FindColumn(table.Columns, c => Slug.NormalizeNameKey(c) is "balance" or "amount");
            if (accountIdx < 0 || (debitIdx < 0 && creditIdx < 0 && balanceIdx < 0))
            {
                _b.Warn("warning", $"Trial balance report \"{table.Title}\" has no recognisable account/amount columns and was skipped.", "ReportRet");
                return;
            }

            var totals = new Dictionary<string, BigInteger>(StringComparer.Ordinal);
            var order = new List<string>();
            void Add(string accountRef, BigInteger cents)
            {
                if (!totals.ContainsKey(accountRef)) order.Add(accountRef);
                totals[accountRef] = (totals.TryGetValue(accountRef, out var cur) ? cur : BigInteger.Zero) + cents;
            }

            var seenRefs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (type, cells) in table.Rows)
            {
                if (!IsDataRow(type)) continue;
                var cell = Cell(cells, accountIdx) ?? "";
                if (string.IsNullOrWhiteSpace(cell) || IsTotalLabel(cell)) continue;

                BigInteger amount;
                if (debitIdx >= 0 || creditIdx >= 0)
                {
                    var debit = AmountCentsOrWarn(Cell(cells, debitIdx), "trial balance debit", "ReportRet") ?? BigInteger.Zero;
                    var credit = AmountCentsOrWarn(Cell(cells, creditIdx), "trial balance credit", "ReportRet") ?? BigInteger.Zero;
                    amount = debit - credit;
                }
                else
                {
                    var balance = AmountCentsOrWarn(Cell(cells, balanceIdx), "trial balance balance", "ReportRet");
                    if (balance is null) continue;
                    amount = balance.Value;
                }
                if (amount.IsZero) continue;

                var accountRef = ResolveReportAccount(cell);
                Add(accountRef, amount);
                seenRefs.Add(accountRef);
            }

            if (order.Count == 0)
            {
                _b.Warn("warning", "Trial balance report contained no non-zero account rows.", "ReportRet");
            }
            AddCheckFigure("trial_balance", table.AsOf, order, totals);
        }

        private string ResolveReportAccount(string cell)
        {
            var byPath = FindAccountByPathOrName(cell);
            if (byPath is not null) return byPath.Ref;
            var (number, name) = Slug.SplitAccountNumberName(cell);
            if (number is not null)
            {
                var byNumber = FindAccountByPathOrName(name);
                if (byNumber is not null) return byNumber.Ref;
                var account = EnsureAccountByPath(name, null);
                if (string.IsNullOrEmpty(account.Number)) account.Number = number;
                return account.Ref;
            }
            return EnsureAccountByPath(cell, null).Ref;
        }

        private void MapAgingRows(ReportTable table, string kind)
        {
            var contactKind = kind == "ap_aging" ? "vendor" : "customer";
            var nameIdx = FindColumn(table.Columns, c =>
            {
                var n = Slug.NormalizeNameKey(c);
                return n.Contains("customer") || n.Contains("vendor") || n == "name" || n.Contains("payee");
            });
            // QB24 aging summaries leave the name column's title empty too;
            // the first column is always the contact name.
            if (nameIdx < 0 && table.Columns.Count > 0) nameIdx = 0;
            var totalIdx = FindColumn(table.Columns, c =>
            {
                var n = Slug.NormalizeNameKey(c);
                return n is "total" or "balance" or "amount due" or "total balance" or "amountdue" or "total amount due";
            });
            var bucketIdxs = new List<int>();
            for (var i = 0; i < table.Columns.Count; i++)
            {
                var n = Slug.NormalizeNameKey(table.Columns[i]);
                if (n is "current" or "1-30" or "31-60" or "61-90" or "over 90" or "91+" or "> 90" or ">90" or "1 - 30" or "31 - 60" or "61 - 90")
                {
                    bucketIdxs.Add(i);
                }
            }
            if (nameIdx < 0 || (totalIdx < 0 && bucketIdxs.Count == 0))
            {
                _b.Warn("warning", $"Aging report \"{table.Title}\" has no recognisable contact/total columns and was skipped.", "ReportRet");
                return;
            }

            var isDetail = Slug.NormalizeNameKey(table.Title).Contains("detail");

            BigInteger? RowAmount(List<string> cells)
            {
                if (totalIdx >= 0)
                {
                    return AmountCentsOrWarn(Cell(cells, totalIdx), "aging total", "ReportRet");
                }
                BigInteger? sum = null;
                foreach (var idx in bucketIdxs)
                {
                    var cents = AmountCentsOrWarn(Cell(cells, idx), "aging bucket", "ReportRet");
                    if (cents is not null) sum = (sum ?? BigInteger.Zero) + cents.Value;
                }
                return sum;
            }

            var totals = new Dictionary<string, BigInteger>(StringComparer.Ordinal);
            var order = new List<string>();
            void Add(string contactRef, BigInteger cents)
            {
                if (!totals.ContainsKey(contactRef)) order.Add(contactRef);
                totals[contactRef] = (totals.TryGetValue(contactRef, out var cur) ? cur : BigInteger.Zero) + cents;
            }

            string? currentDetailName = null;
            foreach (var (type, cells) in table.Rows)
            {
                if (!IsDataRow(type)) continue;
                var nameCell = Cell(cells, nameIdx);
                var amount = RowAmount(cells);

                if (IsTotalLabel(nameCell))
                {
                    currentDetailName = null;
                    continue;
                }

                if (isDetail)
                {
                    if (!string.IsNullOrWhiteSpace(nameCell)) currentDetailName = nameCell;
                    if (amount is null) continue;
                    var effective = string.IsNullOrWhiteSpace(nameCell) ? currentDetailName : nameCell;
                    if (string.IsNullOrWhiteSpace(effective) || IsTotalLabel(effective)) continue;
                    Add(EnsureContactByPathOrName(contactKind, effective!.Trim()).Ref, amount.Value);
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(nameCell) || amount is null) continue;
                    Add(EnsureContactByPathOrName(contactKind, nameCell!.Trim()).Ref, amount.Value);
                }
            }

            if (order.Count == 0)
            {
                _b.Warn("warning", $"Aging report \"{table.Title}\" contained no contact rows.", "ReportRet");
            }
            AddCheckFigure(kind, table.AsOf, order, totals);
        }

        private void AddCheckFigure(string kind, string asOf, List<string> order, Dictionary<string, BigInteger> totals)
        {
            var existing = _b.CheckFiguresList.FirstOrDefault(cf => cf.Kind == kind && cf.AsOf == asOf);
            if (existing is null)
            {
                existing = new CheckFigure { Kind = kind, AsOf = asOf };
                _b.CheckFiguresList.Add(existing);
            }
            foreach (var accountRef in order)
            {
                var row = existing.Rows.FirstOrDefault(r => r.Ref == accountRef);
                var cents = totals[accountRef];
                if (row is null)
                {
                    existing.Rows.Add(new CheckFigureRow { Ref = accountRef, Amount = MoneyText.FormatCents(cents) });
                }
                else
                {
                    var merged = (MoneyText.ParseCents(row.Amount) ?? BigInteger.Zero) + cents;
                    row.Amount = MoneyText.FormatCents(merged);
                }
            }
        }

        private void MapNamedTrialBalance(XElement tb)
        {
            var asOf = QbDates.ParseQbDate(QbXml.FirstText(tb, "ReportDate", "ReportPeriodTo"))
                       ?? _opts.FallbackAsOf ?? "";
            var totals = new Dictionary<string, BigInteger>(StringComparer.Ordinal);
            var order = new List<string>();
            foreach (var accountEl in tb.Descendants().Where(e => e.Name.LocalName == "Account"))
            {
                var cell = QbXml.FirstText(accountEl, "FullName", "Name");
                if (string.IsNullOrWhiteSpace(cell) || IsTotalLabel(cell)) continue;
                var debit = AmountCentsOrWarn(QbXml.Text(accountEl, "Debit"), "trial balance debit", "TrialBalanceReport") ?? BigInteger.Zero;
                var credit = AmountCentsOrWarn(QbXml.Text(accountEl, "Credit"), "trial balance credit", "TrialBalanceReport") ?? BigInteger.Zero;
                BigInteger amount;
                if (QbXml.Child(accountEl, "Debit") is not null || QbXml.Child(accountEl, "Credit") is not null)
                {
                    amount = debit - credit;
                }
                else
                {
                    var balance = AmountCentsOrWarn(QbXml.Text(accountEl, "Balance"), "trial balance balance", "TrialBalanceReport");
                    if (balance is null) continue;
                    amount = balance.Value;
                }
                if (amount.IsZero) continue;
                var accountRef = ResolveReportAccount(cell);
                if (!totals.ContainsKey(accountRef)) order.Add(accountRef);
                totals[accountRef] = (totals.TryGetValue(accountRef, out var cur) ? cur : BigInteger.Zero) + amount;
            }
            if (order.Count > 0) AddCheckFigure("trial_balance", asOf, order, totals);
        }
    }
}
