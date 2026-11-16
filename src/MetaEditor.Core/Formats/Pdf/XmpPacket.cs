using System.Text;
using System.Xml;
using System.Xml.Linq;
using MetaEditor.Core.Util;

namespace MetaEditor.Core.Formats.Pdf;

/// <summary>An XMP metadata packet with helpers for the properties mirrored from the PDF Info dictionary.</summary>
internal sealed class XmpPacket
{
    public static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    public static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    public static readonly XNamespace PdfNs = "http://ns.adobe.com/pdf/1.3/";
    public static readonly XNamespace XmpNs = "http://ns.adobe.com/xap/1.0/";
    public static readonly XNamespace PdfAId = "http://www.aiim.org/pdfa/ns/id/";

    private static readonly Dictionary<XNamespace, string> Prefixes = new()
    {
        [Dc] = "dc",
        [PdfNs] = "pdf",
        [XmpNs] = "xmp",
    };

    private readonly XDocument _doc;
    private readonly XElement _rdf;
    private readonly bool _hadDeclaration;

    private XmpPacket(XDocument doc, XElement rdf, bool hadDeclaration)
    {
        _doc = doc;
        _rdf = rdf;
        _hadDeclaration = hadDeclaration;
    }

    public static XmpPacket? TryParse(byte[] data)
    {
        try
        {
            var end = Array.LastIndexOf(data, (byte)'>');
            if (end < 0) return null;
            var doc = XmlUtil.Load(data.AsSpan(0, end + 1).ToArray());
            var rdf = doc.Descendants(Rdf + "RDF").FirstOrDefault();
            if (rdf is null) return null;
            return new XmpPacket(doc, rdf, doc.Declaration is not null);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private IEnumerable<XElement> Descriptions => _rdf.Elements(Rdf + "Description");

    // ---- Reading -----------------------------------------------------------------------------------

    public string? GetSimple(XNamespace ns, string name)
    {
        foreach (var d in Descriptions)
        {
            if (d.Attribute(ns + name) is { } a) return a.Value;
            if (d.Element(ns + name) is { } e && !e.HasElements) return e.Value;
        }

        return null;
    }

    public string? GetLangAlt(XNamespace ns, string name)
    {
        var element = FindElement(ns, name);
        if (element is null) return null;
        if (!element.HasElements) return element.Value;
        var items = element.Descendants(Rdf + "li").ToList();
        var preferred = items.FirstOrDefault(li => (string?)li.Attribute(XNamespace.Xml + "lang") == "x-default") ?? items.FirstOrDefault();
        return preferred?.Value;
    }

    public IReadOnlyList<string> GetList(XNamespace ns, string name)
    {
        var element = FindElement(ns, name);
        if (element is null) return [];
        if (!element.HasElements) return [element.Value];
        return element.Descendants(Rdf + "li").Select(li => li.Value).ToList();
    }

    private XElement? FindElement(XNamespace ns, string name) =>
        Descriptions.Select(d => d.Element(ns + name)).FirstOrDefault(e => e is not null);

    /// <summary>"PDF/A-2b" style identification, or null.</summary>
    public string? PdfAConformance
    {
        get
        {
            var part = GetSimple(PdfAId, "part");
            if (part is null) return null;
            var conformance = GetSimple(PdfAId, "conformance");
            return $"PDF/A-{part}{conformance?.ToLowerInvariant()}";
        }
    }

    // ---- Writing -------------------------------------------------------------------------------------

    private XElement DescriptionFor(XNamespace ns)
    {
        var existing = Descriptions.FirstOrDefault(d => d.Attributes().Any(a => a.IsNamespaceDeclaration && a.Value == ns.NamespaceName))
                       ?? Descriptions.FirstOrDefault();
        if (existing is null)
        {
            existing = new XElement(Rdf + "Description", new XAttribute(Rdf + "about", string.Empty));
            _rdf.Add(existing);
        }

        if (existing.GetPrefixOfNamespace(ns) is null && Prefixes.TryGetValue(ns, out var prefix))
            existing.SetAttributeValue(XNamespace.Xmlns + prefix, ns.NamespaceName);
        return existing;
    }

    private void RemoveEverywhere(XNamespace ns, string name)
    {
        foreach (var d in Descriptions.ToList())
        {
            d.Attribute(ns + name)?.Remove();
            foreach (var e in d.Elements(ns + name).ToList()) e.Remove();
        }
    }

    public void SetSimple(XNamespace ns, string name, string? value)
    {
        if (value is null)
        {
            RemoveEverywhere(ns, name);
            return;
        }

        foreach (var d in Descriptions)
        {
            if (d.Attribute(ns + name) is { } a)
            {
                a.Value = value;
                return;
            }

            if (d.Element(ns + name) is { } e)
            {
                e.RemoveNodes();
                e.RemoveAttributes();
                e.Value = value;
                return;
            }
        }

        DescriptionFor(ns).Add(new XElement(ns + name, value));
    }

    public void SetLangAlt(XNamespace ns, string name, string? value)
    {
        RemoveEverywhere(ns, name);
        if (value is null) return;
        DescriptionFor(ns).Add(new XElement(ns + name,
            new XElement(Rdf + "Alt",
                new XElement(Rdf + "li", new XAttribute(XNamespace.Xml + "lang", "x-default"), value))));
    }

    public void SetList(XNamespace ns, string name, string container, IReadOnlyCollection<string>? values)
    {
        RemoveEverywhere(ns, name);
        if (values is null || values.Count == 0) return;
        DescriptionFor(ns).Add(new XElement(ns + name,
            new XElement(Rdf + container, values.Select(v => new XElement(Rdf + "li", v)))));
    }

    public bool Has(XNamespace ns, string name) =>
        Descriptions.Any(d => d.Attribute(ns + name) is not null || d.Element(ns + name) is not null);

    public byte[] Serialize()
    {
        var ms = new MemoryStream();
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            OmitXmlDeclaration = !_hadDeclaration,
            Indent = false,
            NewLineHandling = NewLineHandling.None,
        };
        using (var writer = XmlWriter.Create(ms, settings))
            _doc.Save(writer);
        return ms.ToArray();
    }
}
