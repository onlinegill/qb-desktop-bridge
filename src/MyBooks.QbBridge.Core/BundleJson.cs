using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace MyBooks.QbBridge.Core;

/// <summary>
/// Bundle JSON writing: UTF-8, indented, camelCase property names exactly
/// as `bundle.ts`, nulls omitted, Unicode written literally (only the
/// characters JSON requires to be escaped are escaped).
/// </summary>
public static class BundleJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Serialize(ImportBundle bundle) => JsonSerializer.Serialize(bundle, Options);

    public static byte[] SerializeToUtf8Bytes(ImportBundle bundle) =>
        Encoding.UTF8.GetBytes(Serialize(bundle));

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
}
