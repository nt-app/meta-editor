using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace MetaEditor.Core.Util;

internal static class XmlUtil
{
    private static readonly XmlReaderSettings ReaderSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreWhitespace = false,
    };

    public static XDocument Load(Stream stream)
    {
        using var reader = XmlReader.Create(stream, ReaderSettings);
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
    }

    public static XDocument Load(byte[] data) => Load(new MemoryStream(data, writable: false));

    public static byte[] Save(XDocument doc, bool omitDeclaration = false)
    {
        var ms = new MemoryStream();
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            OmitXmlDeclaration = omitDeclaration,
            Indent = false,
            NewLineHandling = NewLineHandling.None,
        };
        using (var writer = XmlWriter.Create(ms, settings))
            doc.Save(writer);
        return ms.ToArray();
    }

    /// <summary>Text content of the first child element with the given name, or <c>null</c>.</summary>
    public static string? ChildValue(XElement parent, XName name) => parent.Element(name)?.Value;

    /// <summary>Sets the text of a child element, creating it when necessary, or removes it when <paramref name="value"/> is null.</summary>
    public static XElement? SetChild(XElement parent, XName name, string? value)
    {
        var existing = parent.Elements(name).ToList();
        if (value is null)
        {
            foreach (var e in existing) e.Remove();
            return null;
        }

        if (existing.Count == 0)
        {
            var created = new XElement(name, value);
            parent.Add(created);
            return created;
        }

        for (var i = 1; i < existing.Count; i++) existing[i].Remove();
        existing[0].RemoveNodes();
        existing[0].Value = value;
        return existing[0];
    }

    public static DateTimeOffset? ParseW3CDate(string? text, bool assumeUtc = true)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var style = DateTimeStyles.AllowWhiteSpaces | (assumeUtc ? DateTimeStyles.AssumeUniversal : DateTimeStyles.AssumeLocal);
        if (DateTimeOffset.TryParse(text.Trim(), CultureInfo.InvariantCulture, style, out var result))
            return result;
        return null;
    }

    public static string FormatW3CDateUtc(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
