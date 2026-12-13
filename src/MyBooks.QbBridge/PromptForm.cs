using MyBooks.QbBridge.Core;

namespace MyBooks.QbBridge;

/// <summary>
/// The simple WinForms prompt shown when the tool is run with no arguments:
/// output folder, optional date range / years, page size, two options,
/// and a scrolling log. All work runs on this (STA) thread so the COM
/// session is created on an STA thread, like the SDK samples assume;
/// the log pumps messages with DoEvents so the window stays responsive.
/// </summary>
public sealed class PromptForm : Form
{
    private readonly TextBox _outputDir = new();
    private readonly TextBox _fromDate = new();
    private readonly TextBox _toDate = new();
    private readonly TextBox _years = new();
    private readonly TextBox _pageSize = new();
    private readonly TextBox _appName = new();
    private readonly CheckBox _listsOnly = new() { Text = "Lists only (skip transactions)" };
    private readonly CheckBox _opening = new() { Text = "Include QB balances as opening balances (lists-only exports)" };
    private readonly Button _browse = new() { Text = "Browse…" };
    private readonly Button _start = new() { Text = "Start export" };
    private readonly TextBox _log = new()
    {
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Vertical,
    };
    private bool _running;

    public PromptForm()
    {
        Text = "MyBooks QB Bridge — export QuickBooks Desktop data";
        Width = 680;
        Height = 520;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;

        _outputDir.Text = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "MyBooks QB exports");
        _pageSize.Text = "250";
        _appName.Text = "MyBooks QB Bridge";
        _fromDate.PlaceholderText = "YYYY-MM-DD (optional)";
        _toDate.PlaceholderText = "YYYY-MM-DD (optional)";
        _years.PlaceholderText = "e.g. 3 (optional)";
        _appName.PlaceholderText = "Shown in QuickBooks' authorisation dialog";

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 9,
            Padding = new Padding(12),
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 130));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90));

        void AddRow(int row, string label, Control control, Control? extra = null)
        {
            layout.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
            control.Dock = DockStyle.Fill;
            layout.Controls.Add(control, 1, row);
            if (extra is not null) layout.Controls.Add(extra, 2, row);
        }

        AddRow(0, "Output folder", _outputDir, _browse);
        AddRow(1, "From date", _fromDate);
        AddRow(2, "To date", _toDate);
        AddRow(3, "Years back", _years);
        AddRow(4, "Page size", _pageSize);
        AddRow(5, "App name", _appName);
        layout.Controls.Add(_listsOnly, 1, 6);
        layout.Controls.Add(_opening, 1, 7);

        _start.Dock = DockStyle.Fill;
        layout.Controls.Add(_start, 2, 6);
        layout.SetRowSpan(_start, 2);

        _log.Dock = DockStyle.Fill;
        layout.SetColumnSpan(_log, 3);
        layout.Controls.Add(_log, 0, 8);
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        _browse.Click += (_, _) =>
        {
            using var dialog = new FolderBrowserDialog
            {
                Description = "Folder for the export zip",
                SelectedPath = _outputDir.Text,
                UseDescriptionForTitle = true,
            };
            if (dialog.ShowDialog(this) == DialogResult.OK) _outputDir.Text = dialog.SelectedPath;
        };
        _start.Click += (_, _) => RunExport();
        FormClosing += (_, e) =>
        {
            if (_running) e.Cancel = true;
        };

        Controls.Add(layout);
    }

    private void Log(string message)
    {
        _log.AppendText(message + Environment.NewLine);
        _log.SelectionStart = _log.TextLength;
        _log.ScrollToCaret();
        Application.DoEvents();
    }

    private void RunExport()
    {
        if (!TryBuildSettings(out var settings))
        {
            return;
        }

        _running = true;
        _start.Enabled = false;
        _log.Clear();
        Log("QuickBooks must be open with the company file loaded. If QuickBooks shows an authorisation dialog, approve this application there.");
        try
        {
            var result = Exporter.Run(settings!, Log);
            if (result.ExitCode == 0)
            {
                Log($"Done: {result.ZipPath}");
                MessageBox.Show(this,
                    $"Export complete.\n\n{result.ZipPath}\n\nUnzip it and upload bundle.json to the import wizard.",
                    "QB Bridge", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else
            {
                Log($"Export stopped: {result.FatalError}");
                MessageBox.Show(this,
                    $"The export did not complete.\n\n{result.FatalError}",
                    "QB Bridge", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        catch (Exception ex)
        {
            Log($"Unexpected error: {ex}");
            MessageBox.Show(this, $"Unexpected error:\n\n{ex.Message}", "QB Bridge", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _running = false;
            _start.Enabled = true;
        }
    }

    private bool TryBuildSettings(out ExportSettings? settings)
    {
        settings = null;
        string? OptionalDate(TextBox box, string label)
        {
            var text = box.Text.Trim();
            if (text.Length == 0) return null;
            var parsed = QbDates.ParseQbDate(text);
            if (parsed is null)
            {
                MessageBox.Show(this, $"{label} \"{text}\" is not a valid date (YYYY-MM-DD).", "QB Bridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            return parsed;
        }

        var from = OptionalDate(_fromDate, "From date");
        if (_fromDate.Text.Trim().Length > 0 && from is null) return false;
        var to = OptionalDate(_toDate, "To date");
        if (_toDate.Text.Trim().Length > 0 && to is null) return false;
        if (from is not null && to is not null && string.CompareOrdinal(from, to) > 0)
        {
            MessageBox.Show(this, "From date must be on or before To date.", "QB Bridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        var years = 0;
        if (_years.Text.Trim().Length > 0 &&
            (!int.TryParse(_years.Text.Trim(), out years) || years < 0 || years > 50))
        {
            MessageBox.Show(this, "Years back needs a whole number between 0 and 50 (blank = all history).", "QB Bridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        if (!int.TryParse(_pageSize.Text.Trim(), out var pageSize) || pageSize < 1 || pageSize > 5000)
        {
            MessageBox.Show(this, "Page size needs a whole number between 1 and 5000.", "QB Bridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        if (string.IsNullOrWhiteSpace(_outputDir.Text))
        {
            MessageBox.Show(this, "Choose an output folder.", "QB Bridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        settings = new ExportSettings
        {
            OutputDir = _outputDir.Text.Trim(),
            FromDate = from,
            ToDate = to,
            Years = years,
            PageSize = pageSize,
            ListsOnly = _listsOnly.Checked,
            IncludeOpeningBalances = _opening.Checked,
            AppName = string.IsNullOrWhiteSpace(_appName.Text) ? "MyBooks QB Bridge" : _appName.Text.Trim(),
        };
        return true;
    }
}
