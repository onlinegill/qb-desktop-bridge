using System.Xml;
using System.Xml.Linq;

namespace MyBooks.QbBridge.Core;

/// <summary>
/// Tolerant qbXML reading helpers. Responses arrive as
/// `QBXML/QBOPResponse/*Rs` documents (the mapper also accepts a bare
/// `*Rs` root), elements are matched by local name (qbXML responses carry
/// no namespace in practice), and DTDs are prohibited — responses are
/// data, never markup instructions.
/// </summary>
public static class QbXml
{
    /// <summary>Default ceiling on one response document (characters).</summary>
    public const long DefaultMaxCharactersInDocument = 50_000_000;

    /// <summary>
    /// Parse one qbXML document. Throws <see cref="XmlException"/> on
    /// malformed input — including when the document exceeds
    /// <paramref name="maxCharactersInDocument"/> (SEC-A5: responses are
    /// materialised as a DOM, so an unbounded size cap is a memory-
    /// exhaustion path from a hostile or corrupt company file; 50M chars is
    /// far beyond any paged response or whole-chart report).
    /// </summary>
    public static XDocument Parse(string xml, long maxCharactersInDocument = DefaultMaxCharactersInDocument)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = maxCharactersInDocument,
        };
        using var reader = XmlReader.Create(new StringReader(xml), settings);
        return XDocument.Load(reader);
    }

    /// <summary>First direct child with the given local name, or null.</summary>
    public static XElement? Child(XElement? parent, string localName) =>
        parent?.Elements().FirstOrDefault(e => e.Name.LocalName == localName);

    /// <summary>All direct children with the given local name.</summary>
    public static IEnumerable<XElement> Children(XElement? parent, string localName) =>
        parent is null
            ? Enumerable.Empty<XElement>()
            : parent.Elements().Where(e => e.Name.LocalName == localName);

    /// <summary>Trimmed text of a direct child, or null when absent/empty.</summary>
    public static string? Text(XElement? parent, string localName)
    {
        var value = Child(parent, localName)?.Value.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    /// <summary>First non-empty text among several candidate child names.</summary>
    public static string? FirstText(XElement? parent, params string[] names)
    {
        foreach (var name in names)
        {
            var value = Text(parent, name);
            if (value is not null) return value;
        }
        return null;
    }

    /// <summary>ListID/FullName pair of a `*Ref` child element.</summary>
    public static (string? ListId, string? FullName) Ref(XElement? parent, string refName)
    {
        var el = Child(parent, refName);
        if (el is null) return (null, null);
        return (Text(el, "ListID"), Text(el, "FullName"));
    }

    /// <summary>Attribute value looked up case-insensitively, or null.</summary>
    public static string? Attr(XElement? el, string name)
    {
        if (el is null) return null;
        foreach (var attr in el.Attributes())
        {
            if (string.Equals(attr.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))
            {
                return attr.Value;
            }
        }
        return null;
    }

    /// <summary>Parse a qbXML boolean ("true"/"false"/"1"/"0"), or null.</summary>
    public static bool? ParseBool(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var v = raw.Trim().ToLowerInvariant();
        if (v is "true" or "1" or "y" or "yes") return true;
        if (v is "false" or "0" or "n" or "no") return false;
        return null;
    }

    /// <summary>Every descendant (including roots) whose local name is in the set, in document order.</summary>
    public static IEnumerable<XElement> AllByName(XDocument doc, IReadOnlySet<string> localNames) =>
        doc.Descendants().Where(e => localNames.Contains(e.Name.LocalName));

    /// <summary>True when a `*Rs` element reports success (statusCode 0 or absent).</summary>
    public static bool IsOk(XElement rs)
    {
        var code = Attr(rs, "statusCode");
        return code is null || code == "0";
    }

    /// <summary>Iterator state from a `*QueryRs` response element, if paging attributes are present.</summary>
    public static (int? Remaining, string? IteratorId) IteratorOf(XElement queryRs)
    {
        var remainingRaw = Attr(queryRs, "iteratorRemainingCount");
        int? remaining = int.TryParse(remainingRaw, out var n) ? n : null;
        return (remaining, Attr(queryRs, "iteratorID"));
    }
}
