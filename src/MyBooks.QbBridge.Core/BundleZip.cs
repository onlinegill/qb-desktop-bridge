using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace MyBooks.QbBridge.Core;

/// <summary>One raw qbXML response file for the zip (`raw/<name>`).</summary>
public sealed record RawResponseFile(string Name, string Content);

public sealed class ManifestFile
{
    [JsonPropertyName("tool")] public string Tool { get; set; } = "";
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("exportedAtUtc")] public string ExportedAtUtc { get; set; } = "";
    [JsonPropertyName("companyName"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? CompanyName { get; set; }
    [JsonPropertyName("counts")] public ManifestCounts Counts { get; set; } = new();
    [JsonPropertyName("checkFigures")] public List<ManifestCheckFigure> CheckFigures { get; set; } = new();
    [JsonPropertyName("bundleSha256")] public string BundleSha256 { get; set; } = "";
    [JsonPropertyName("rawFiles")] public List<ManifestRawFile> RawFiles { get; set; } = new();
    [JsonPropertyName("errors")] public List<string> Errors { get; set; } = new();
}

public sealed class ManifestCounts
{
    [JsonPropertyName("accounts")] public int Accounts { get; set; }
    [JsonPropertyName("contacts")] public int Contacts { get; set; }
    [JsonPropertyName("customers")] public int Customers { get; set; }
    [JsonPropertyName("vendors")] public int Vendors { get; set; }
    [JsonPropertyName("items")] public int Items { get; set; }
    [JsonPropertyName("transactions")] public int Transactions { get; set; }
    [JsonPropertyName("checkFigures")] public int CheckFigures { get; set; }
    [JsonPropertyName("warnings")] public int Warnings { get; set; }
    [JsonPropertyName("errors")] public int Errors { get; set; }
}

public sealed class ManifestCheckFigure
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("asOf")] public string AsOf { get; set; } = "";
    [JsonPropertyName("rows")] public int Rows { get; set; }
    [JsonPropertyName("total")] public string Total { get; set; } = "";
}

public sealed class ManifestRawFile
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
}

/// <summary>
/// Writes the export zip: `bundle.json`, `manifest.json`, and every raw
/// qbXML response under `raw/`. See docs/contracts/qb-bundle.md.
/// </summary>
public static class BundleZip
{
    public static string Sha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static ManifestFile BuildManifest(
        ImportBundle bundle,
        IReadOnlyList<RawResponseFile> rawFiles,
        string exportedAtUtc,
        string toolName,
        string toolVersion,
        string? companyName,
        IReadOnlyList<string> errors)
    {
        var bundleBytes = BundleJson.SerializeToUtf8Bytes(bundle);
        return new ManifestFile
        {
            Tool = toolName,
            Version = toolVersion,
            Source = bundle.Source,
            ExportedAtUtc = exportedAtUtc,
            CompanyName = companyName,
            Counts = new ManifestCounts
            {
                Accounts = bundle.Accounts.Count,
                Contacts = bundle.Contacts.Count,
                Customers = bundle.Contacts.Count(c => c.Kind == "customer"),
                Vendors = bundle.Contacts.Count(c => c.Kind == "vendor"),
                Items = bundle.Items.Count,
                Transactions = bundle.Transactions.Count,
                CheckFigures = bundle.CheckFigures.Count,
                Warnings = bundle.Warnings.Count(w => w.Severity != "error"),
                Errors = bundle.Warnings.Count(w => w.Severity == "error"),
            },
            CheckFigures = bundle.CheckFigures.Select(cf => new ManifestCheckFigure
            {
                Kind = cf.Kind,
                AsOf = cf.AsOf,
                Rows = cf.Rows.Count,
                Total = MoneyText.FormatCents(
                    cf.Rows.Aggregate(BigInteger.Zero, (acc, r) => acc + (MoneyText.ParseCents(r.Amount) ?? BigInteger.Zero))),
            }).ToList(),
            BundleSha256 = Sha256Hex(bundleBytes),
            RawFiles = ResolveEntryNames(rawFiles)
                .Select((name, i) => new ManifestRawFile
                {
                    Name = name,
                    Sha256 = Sha256Hex(Encoding.UTF8.GetBytes(rawFiles[i].Content)),
                }).ToList(),
            Errors = errors.ToList(),
        };
    }

    public static void WriteZip(
        string path,
        ImportBundle bundle,
        IReadOnlyList<RawResponseFile> rawFiles,
        string exportedAtUtc,
        string toolName,
        string toolVersion,
        string? companyName,
        IReadOnlyList<string>? errors = null)
    {
        var manifest = BuildManifest(bundle, rawFiles, exportedAtUtc, toolName, toolVersion, companyName, errors ?? Array.Empty<string>());
        var bundleBytes = BundleJson.SerializeToUtf8Bytes(bundle);
        var manifestBytes = Encoding.UTF8.GetBytes(BundleJson.Serialize(manifest));

        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        using var stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false);
        WriteEntry(archive, "bundle.json", bundleBytes);
        WriteEntry(archive, "manifest.json", manifestBytes);
        var entryNames = ResolveEntryNames(rawFiles);
        for (var i = 0; i < rawFiles.Count; i++)
        {
            WriteEntry(archive, entryNames[i], Encoding.UTF8.GetBytes(rawFiles[i].Content));
        }
    }

    private static void WriteEntry(ZipArchive archive, string name, byte[] bytes)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using var s = entry.Open();
        s.Write(bytes, 0, bytes.Length);
    }

    // Windows reserved device stems; an entry named e.g. raw/CON.xml cannot
    // be extracted to a file on Windows.
    private static readonly HashSet<string> ReservedStems = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Zip entry names stay flat and boring: no directory traversal, no odd characters.</summary>
    public static string SafeName(string name)
    {
        var cleaned = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            cleaned.Append(char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_' ? ch : '-');
        }
        var result = cleaned.ToString().Trim('-', '.');
        if (result.Length == 0) return "response.xml";
        var stem = result.Split('.')[0];
        return ReservedStems.Contains(stem) ? "_" + result : result;
    }

    /// <summary>
    /// The `raw/…` entry name for every raw file, in order (SEC-A5). Two
    /// different source names can sanitise to the same entry (`a/b.xml` and
    /// `a-b.xml`); without dedupe the zip would carry duplicate entries and
    /// extraction would silently overwrite the first audit file with the
    /// second. Collisions get `-2`, `-3`… before the extension. Manifest and
    /// writer both go through here so the manifest always names the entries
    /// that were actually written.
    /// </summary>
    private static List<string> ResolveEntryNames(IReadOnlyList<RawResponseFile> rawFiles)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>(rawFiles.Count);
        foreach (var raw in rawFiles)
        {
            var safe = SafeName(raw.Name);
            var candidate = "raw/" + safe;
            if (used.Contains(candidate))
            {
                var dot = safe.LastIndexOf('.');
                var stem = dot > 0 ? safe[..dot] : safe;
                var ext = dot > 0 ? safe[dot..] : "";
                var n = 2;
                do
                {
                    candidate = $"raw/{stem}-{n}{ext}";
                    n++;
                } while (used.Contains(candidate));
            }
            used.Add(candidate);
            names.Add(candidate);
        }
        return names;
    }
}
