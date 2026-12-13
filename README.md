# QB Bridge

A Windows tool that exports **QuickBooks Desktop / Enterprise** data to a
single JSON bundle suitable for importing into another accounting system.

It talks to QuickBooks through the QuickBooks SDK's
`QBXMLRP2.RequestProcessor` COM object and sends **only read-only qbXML
queries** — accounts, customers, vendors, items, terms, classes, every
transaction type, plus trial balance and A/R · A/P aging reports to use as
check figures. It never sends Add/Mod/Delete requests, so it cannot change
the company file.

Output is one zip containing:

- `bundle.json` — the normalised import bundle (see "Bundle shape" below)
- `manifest.json` — provenance, counts, check-figure totals, hashes
- `raw/*.xml` — every raw qbXML response, verbatim

## Requirements

On the Windows machine doing the export:

- Windows with QuickBooks Desktop (Pro/Premier/Enterprise) **running, with
  the company file open**
- The QuickBooks Desktop SDK installed on the same machine (provides
  `QBXMLRP2.RequestProcessor`)
- .NET 8 runtime — or use a self-contained publish (below) so it isn't
  needed

No Intuit account or API key is involved. The first run triggers
QuickBooks' application-authorisation dialog: click through it in
QuickBooks (the link in the dialog body enables the Yes button), and
optionally tick "Whenever this company file is open".

## Quick start

1. Open QuickBooks Desktop with the company file to export.
2. Run `MyBooks.QbBridge.exe` — with no arguments a small prompt form opens
   (output folder, optional date range / years, page size).
3. Click **Start export** and approve the QuickBooks dialog if prompted.
4. Take the resulting zip to the importing system.

## Console mode

```
MyBooks.QbBridge.exe --output "C:\Exports" --years 0
```

| Option | Meaning |
|---|---|
| `--output <dir>` | Folder for the export zip (default: current folder) |
| `--from <YYYY-MM-DD>` | Transaction start date (inclusive) |
| `--to <YYYY-MM-DD>` | Transaction end date (inclusive) |
| `--years <n>` | Last n years of transactions (0 = all history) |
| `--page-size <n>` | Records per qbXML page (default 250) |
| `--lists-only` | Skip transactions (reports still run) |
| `--include-opening-balances` | Emit QuickBooks balances as opening balances (lists-only) |
| `--company-file <path>` | Company file to open (default: the one open in QuickBooks) |
| `--app-name <name>` | Application name shown in QuickBooks' authorisation dialog |
| `--qbxml-version <v>` | qbXML version string (default: SDK default with fallbacks) |
| `--help` | Show usage |

Exit codes: `0` exported · `2` could not connect to QuickBooks ·
`3` connected but no usable data · `64` bad arguments.

Default export is the **full transaction history** (no opening balances
emitted — the history carries them). Use `--from`/`--to` or `--years` for a
window, or `--lists-only` (combine with `--include-opening-balances`) for
chart + lists only.

## Bundle shape

Money is exact decimal text end-to-end — amounts are handled as integer
cents, never floating point. Dates are `YYYY-MM-DD`. Transactions are
rebuilt as balanced debit/credit lines; if constructed lines do not sum to
the header total, the residual goes to an "unclassified" account stub with
a warning naming the amount, so an entry is never silently dropped or left
unbalanced. Journal entries are the exception: they are taken exactly as
posted.

Accounts, contacts and items are emitted parents-before-children and
otherwise ordered by normalised full name; transactions sort by
(date, type, number, TxnID). Re-exporting the same company file without
QuickBooks-side changes produces the same `bundle.json` bytes, aside from
the manifest timestamp and hashes.

Inactive list records **are** included: historical transactions reference
them.

## Check figures

Alongside the transactions the bundle carries a trial balance and A/R · A/P
aging snapshot. Compare these against the same reports inside QuickBooks
before trusting an import — they are the difference between "the data
loaded" and "the books are right".

## Build & test

```
dotnet test QB-BRIDGE.sln
dotnet publish src/MyBooks.QbBridge/MyBooks.QbBridge.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

The Windows target sets `EnableWindowsTargeting`, so it also builds on
Linux/macOS for cross-compiling the `win-x64` binary.

Note: publishing produces the `.exe` plus a few native `.dll` files
(WPF/vcruntime). Those do not bundle into a single file — keep them
alongside the exe.

## Layout

| Project | What |
|---|---|
| `src/MyBooks.QbBridge.Core` | Pure, platform-free core (`net8.0`): qbXML → bundle mapping, request builders, bundle JSON + zip writers. No COM, no I/O beyond the zip. |
| `src/MyBooks.QbBridge.Tests` | xUnit suite over self-written fictional sample qbXML (`Fixtures/`). |
| `src/MyBooks.QbBridge` | Windows app (`net8.0-windows`, WinForms): COM session, exporter, prompt form, CLI. |

COM is late-bound against `QBXMLRP2.RequestProcessor`, so building does not
need the QuickBooks SDK type library installed.
