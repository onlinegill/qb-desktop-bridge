using MyBooks.QbBridge.Core;

namespace MyBooks.QbBridge;

/// <summary>All knobs the exporter needs, from CLI flags or the prompt form.</summary>
public sealed class ExportSettings
{
    public string OutputDir { get; set; } = Directory.GetCurrentDirectory();
    public string? FromDate { get; set; }   // YYYY-MM-DD inclusive
    public string? ToDate { get; set; }     // YYYY-MM-DD inclusive
    public int Years { get; set; }          // >0 and FromDate unset → today minus N years
    public int PageSize { get; set; } = 250;
    public bool ListsOnly { get; set; }
    public bool IncludeOpeningBalances { get; set; }
    public string AppName { get; set; } = "MyBooks QB Bridge";
    public string AppId { get; set; } = "8F4C2A10-6B3D-4E5F-9A01-2C3D4E5F6071";
    public string QbXmlVersion { get; set; } = ""; // empty = SDK default, with fallbacks
    public string CompanyFile { get; set; } = "";  // empty = the company file QuickBooks has open

    /// <summary>Resolve the --years shortcut into a from-date. Returns warnings.</summary>
    public List<string> ResolveYears()
    {
        var warnings = new List<string>();
        if (Years > 0 && FromDate is null)
        {
            FromDate = DateTime.Today.AddYears(-Years).ToString("yyyy-MM-dd");
            warnings.Add($"--years {Years}: exporting transactions from {FromDate} onward.");
        }
        else if (Years > 0 && FromDate is not null)
        {
            warnings.Add("--years ignored because --from was also given.");
        }
        return warnings;
    }
}

/// <summary>Minimal, strict CLI parsing for the console mode.</summary>
public static class ExportSettingsParser
{
    public static bool TryParse(string[] args, out ExportSettings settings, out string? error, out bool help)
    {
        settings = new ExportSettings();
        error = null;
        help = false;

        string? localError = null;
        string NeedValue(string flag, ref int i)
        {
            if (i + 1 >= args.Length)
            {
                localError = $"Flag {flag} needs a value.";
                return "";
            }
            return args[++i];
        }

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "--help" or "-h" or "help":
                    help = true;
                    return true;
                case "--output" or "--output-dir":
                    settings.OutputDir = NeedValue(arg, ref i);
                    break;
                case "--from":
                    settings.FromDate = NeedValue(arg, ref i);
                    break;
                case "--to":
                    settings.ToDate = NeedValue(arg, ref i);
                    break;
                case "--years":
                    if (!int.TryParse(NeedValue(arg, ref i), out var years) || years < 0 || years > 50)
                    {
                        error = "--years needs an integer between 0 and 50 (0 = all history).";
                        return false;
                    }
                    settings.Years = years;
                    break;
                case "--page-size":
                    if (!int.TryParse(NeedValue(arg, ref i), out var page) || page < 1 || page > 5000)
                    {
                        error = "--page-size needs an integer between 1 and 5000.";
                        return false;
                    }
                    settings.PageSize = page;
                    break;
                case "--lists-only":
                    settings.ListsOnly = true;
                    break;
                case "--include-opening-balances":
                    settings.IncludeOpeningBalances = true;
                    break;
                case "--app-name":
                    settings.AppName = NeedValue(arg, ref i);
                    break;
                case "--app-id":
                    settings.AppId = NeedValue(arg, ref i);
                    break;
                case "--qbxml-version":
                    settings.QbXmlVersion = NeedValue(arg, ref i);
                    break;
                case "--company-file":
                    settings.CompanyFile = NeedValue(arg, ref i);
                    break;
                default:
                    error = $"Unknown argument \"{arg}\".";
                    return false;
            }
            if (localError is not null) { error = localError; return false; }
            if (error is not null) return false;
        }

        if (settings.FromDate is not null)
        {
            var parsed = QbDates.ParseQbDate(settings.FromDate);
            if (parsed is null) { error = $"--from \"{settings.FromDate}\" is not a valid date (YYYY-MM-DD)."; return false; }
            settings.FromDate = parsed;
        }
        if (settings.ToDate is not null)
        {
            var parsed = QbDates.ParseQbDate(settings.ToDate);
            if (parsed is null) { error = $"--to \"{settings.ToDate}\" is not a valid date (YYYY-MM-DD)."; return false; }
            settings.ToDate = parsed;
        }
        if (settings.FromDate is not null && settings.ToDate is not null &&
            string.CompareOrdinal(settings.FromDate, settings.ToDate) > 0)
        {
            error = "--from must be on or before --to.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(settings.OutputDir))
        {
            error = "--output needs a folder path.";
            return false;
        }
        return true;
    }

    public static string Usage => """
        MyBooks QB Bridge — export QuickBooks Desktop data to an ImportBundle zip.

        Usage:
          MyBooks.QbBridge.exe [options]     (no options: opens the prompt form)

        Options:
          --output <dir>              Folder for the export zip (default: current folder)
          --from <YYYY-MM-DD>         Transaction start date (inclusive)
          --to <YYYY-MM-DD>           Transaction end date (inclusive)
          --years <n>                 Last n years of transactions (0 = all history)
          --page-size <n>             Records per qbXML page (default 250)
          --lists-only                Skip transactions (reports still run)
          --include-opening-balances  Emit QB balances as opening balances (lists-only exports)
          --company-file <path>       Company file to open (default: the one open in QuickBooks)
          --app-name <name>           Application name shown in QuickBooks' authorisation dialog
          --qbxml-version <v>         qbXML version string (default: SDK default with fallbacks)
          --help                      Show this text

        QuickBooks must be open with the company file loaded; approve this
        application in QuickBooks' authorisation dialog when it appears.
        The tool is read-only: it sends only query requests.
        """;
}
