namespace MyBooks.QbBridge;

/// <summary>
/// Entry point. With arguments: console mode (parse flags, export, exit
/// code 0/2/3 — see <see cref="Exporter"/>). Without arguments: the
/// WinForms prompt. The Main thread is STA in both modes (QuickBooks COM
/// expects it, and WinForms requires it).
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0)
        {
            if (!ExportSettingsParser.TryParse(args, out var settings, out var error, out var help))
            {
                Console.Error.WriteLine(error);
                Console.Error.WriteLine();
                Console.Error.WriteLine(ExportSettingsParser.Usage);
                return 64;
            }
            if (help)
            {
                Console.WriteLine(ExportSettingsParser.Usage);
                return 0;
            }

            var result = Exporter.Run(settings, Console.WriteLine);
            if (result.FatalError is not null)
            {
                Console.Error.WriteLine(result.FatalError);
            }
            return result.ExitCode;
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new PromptForm());
        return 0;
    }
}
