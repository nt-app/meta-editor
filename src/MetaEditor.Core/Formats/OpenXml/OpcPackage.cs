using System.IO.Compression;
using System.Xml.Linq;
using MetaEditor.Core.Util;

namespace MetaEditor.Core.Formats.OpenXml;

/// <summary>Minimal Open Packaging Conventions helper on top of <see cref="ZipArchive"/>.</summary>
internal sealed class OpcPackage
{
    public static readonly XNamespace RelNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    public static readonly XNamespace CtNs = "http://schemas.openxmlformats.org/package/2006/content-types";

    private const string RelsPath = "_rels/.rels";
    private const string ContentTypesPath = "[Content_Types].xml";

    private readonly ZipArchive _zip;
    private XDocument? _rels;
    private XDocument? _contentTypes;
    private bool _relsDirty;
    private bool _contentTypesDirty;

    public OpcPackage(ZipArchive zip) => _zip = zip;

    public ZipArchive Zip => _zip;

    public static bool IsOpcPackage(ZipArchive zip) => FindEntry(zip, ContentTypesPath) is not null;

    public static ZipArchiveEntry? FindEntry(ZipArchive zip, string name)
    {
        name = name.TrimStart('/');
        var entry = zip.GetEntry(name);
        if (entry is not null) return entry;
        foreach (var e in zip.Entries)
            if (string.Equals(e.FullName, name, StringComparison.OrdinalIgnoreCase))
                return e;
        return null;
    }

    public ZipArchiveEntry? FindEntry(string name) => FindEntry(_zip, name);

    private XDocument Rels => _rels ??= LoadOrCreate(RelsPath, () => new XDocument(new XElement(RelNs + "Relationships")));

    private XDocument ContentTypes => _contentTypes ??= LoadOrCreate(ContentTypesPath, () => new XDocument(new XElement(CtNs + "Types")));

    private XDocument LoadOrCreate(string path, Func<XDocument> factory)
    {
        var entry = FindEntry(path);
        if (entry is null) return factory();
        using var s = entry.Open();
        return XmlUtil.Load(s);
    }

    public XDocument? LoadXml(string partName)
    {
        var entry = FindEntry(partName);
        if (entry is null) return null;
        using var s = entry.Open();
        return XmlUtil.Load(s);
    }

    public void SaveXml(string partName, XDocument doc)
    {
        var bytes = XmlUtil.Save(doc);
        var entry = FindEntry(partName);
        if (entry is null)
        {
            entry = _zip.CreateEntry(partName.TrimStart('/'), CompressionLevel.Optimal);
        }

        using var s = entry.Open();
        s.SetLength(0);
        s.Write(bytes);
    }

    public void DeletePart(string partName)
    {
        FindEntry(partName)?.Delete();
        var overrides = ContentTypes.Root!.Elements(CtNs + "Override")
            .Where(o => string.Equals(((string?)o.Attribute("PartName"))?.TrimStart('/'), partName.TrimStart('/'), StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (overrides.Count > 0)
        {
            overrides.ForEach(o => o.Remove());
            _contentTypesDirty = true;
        }
    }

    /// <summary>Returns the part name targeted by the first package relationship of any of the given types.</summary>
    public string? FindPackageRelationshipTarget(params string[] types)
    {
        var rel = FindRelationship(types);
        if (rel is null) return null;
        var target = (string?)rel.Attribute("Target");
        if (string.IsNullOrEmpty(target)) return null;
        target = Uri.UnescapeDataString(target);
        return target.TrimStart('/');
    }

    public bool HasPackageRelationship(params string[] types) => FindRelationship(types) is not null;

    private XElement? FindRelationship(string[] types) =>
        Rels.Root!.Elements(RelNs + "Relationship")
            .FirstOrDefault(r => types.Contains((string?)r.Attribute("Type"), StringComparer.OrdinalIgnoreCase));

    public void AddPackageRelationship(string type, string partName)
    {
        var root = Rels.Root!;
        var ids = root.Elements(RelNs + "Relationship").Select(r => (string?)r.Attribute("Id")).ToHashSet();
        var n = 1;
        while (ids.Contains("rId" + n)) n++;
        root.Add(new XElement(RelNs + "Relationship",
            new XAttribute("Id", "rId" + n),
            new XAttribute("Type", type),
            new XAttribute("Target", partName.TrimStart('/'))));
        _relsDirty = true;
    }

    public void RemovePackageRelationships(params string[] types)
    {
        var rels = Rels.Root!.Elements(RelNs + "Relationship")
            .Where(r => types.Contains((string?)r.Attribute("Type"), StringComparer.OrdinalIgnoreCase))
            .ToList();
        if (rels.Count == 0) return;
        rels.ForEach(r => r.Remove());
        _relsDirty = true;
    }

    public void EnsureContentTypeOverride(string partName, string contentType)
    {
        var root = ContentTypes.Root!;
        var name = "/" + partName.TrimStart('/');
        var existing = root.Elements(CtNs + "Override")
            .FirstOrDefault(o => string.Equals((string?)o.Attribute("PartName"), name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if ((string?)existing.Attribute("ContentType") != contentType)
            {
                existing.SetAttributeValue("ContentType", contentType);
                _contentTypesDirty = true;
            }
            return;
        }

        root.Add(new XElement(CtNs + "Override", new XAttribute("PartName", name), new XAttribute("ContentType", contentType)));
        _contentTypesDirty = true;
    }

    /// <summary>Content type of the main document part, used to tell Word, Excel and PowerPoint files apart.</summary>
    public string? MainContentType(params string[] officeDocumentRelTypes)
    {
        var target = FindPackageRelationshipTarget(officeDocumentRelTypes);
        if (target is null) return null;
        var name = "/" + target;
        var root = ContentTypes.Root!;
        var ov = root.Elements(CtNs + "Override")
            .FirstOrDefault(o => string.Equals((string?)o.Attribute("PartName"), name, StringComparison.OrdinalIgnoreCase));
        if (ov is not null) return (string?)ov.Attribute("ContentType");
        var ext = Path.GetExtension(target).TrimStart('.');
        var def = root.Elements(CtNs + "Default")
            .FirstOrDefault(d => string.Equals((string?)d.Attribute("Extension"), ext, StringComparison.OrdinalIgnoreCase));
        return (string?)def?.Attribute("ContentType");
    }

    public void Flush()
    {
        if (_relsDirty && _rels is not null) SaveXml(RelsPath, _rels);
        if (_contentTypesDirty && _contentTypes is not null) SaveXml(ContentTypesPath, _contentTypes);
        _relsDirty = _contentTypesDirty = false;
    }
}
