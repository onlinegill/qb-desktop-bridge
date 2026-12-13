# Instructions for an agent working in this repository

This repo is the **QB Bridge** tool: a read-only QuickBooks Desktop
exporter. Your job is to run it on a Windows machine against a QuickBooks
company file and hand back the resulting export.

## Hard rules

1. **Read-only.** The tool sends only qbXML *query* requests. Never add
   code that sends Add/Mod/Delete, never open the company file in a way
   that writes to it, and never attempt a "fix" inside QuickBooks.
2. **Never commit or push client data.** `bundle.json`, `manifest.json`,
   `raw/`, `*.zip` and `*_export_*` are gitignored for a reason. Financial
   records of a real business must not enter git history — not even in a
   private repo, because history is permanent. If you find yourself about
   to `git add` any of those, stop.
3. **No credentials in the repo.** No passwords, tokens, connection
   strings, server addresses or customer names in code, comments, commit
   messages or issues. QuickBooks authorisation is granted through its own
   dialog; never store it.
4. **Don't invent data.** If a query fails or a chunk errors, report it.
   Do not synthesise records to fill a gap.

## What "done" looks like

A single zip on the Windows machine, containing `bundle.json`,
`manifest.json` and `raw/*.xml`, with the check figures noted in
`manifest.json`.

## Steps

1. Confirm QuickBooks Desktop is open with the **correct company file**
   loaded. If more than one file is open, pass `--company-file <path>`
   explicitly. State which file you are exporting before you start.
2. Confirm the QuickBooks SDK is installed (it provides
   `QBXMLRP2.RequestProcessor`). If the tool exits `2`, the SDK is missing
   or QuickBooks is not running.
3. Run:

   ```
   MyBooks.QbBridge.exe --output "C:\Exports"
   ```

   Use `--years 0` explicitly for full history. For a date window use
   `--from` / `--to`.
4. Approve QuickBooks' authorisation dialog if it appears. If **Yes** is
   greyed out, click the link in the body of the dialog first.
5. Check the exit code: `0` exported, `2` could not connect, `3` connected
   but no usable data, `64` bad arguments.

## Build (only if the binary is not already present)

Requires the .NET 8 SDK.

```
dotnet test QB-BRIDGE.sln
dotnet publish src/MyBooks.QbBridge/MyBooks.QbBridge.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o dist
```

`dotnet test` must be green (133 tests) before you trust an export. Publish
yields `MyBooks.QbBridge.exe` plus a few native `.dll` files — they do not
bundle into one file, so keep them in the same folder as the exe.

## Report back

- Absolute path of the zip and its SHA-256.
- Exit code and any console output.
- Counts from `manifest.json` (accounts, customers, vendors, items,
  transactions).
- The check-figure totals (trial balance, AR aging, AP aging).
- Anything that failed: missing SDK, an unauthorised company file, a chunk
  that errored, an empty collection that should not be empty.

Do **not** paste the contents of `bundle.json` into chat, an issue or a
commit message. Paths, counts and totals only.
