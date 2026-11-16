using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using MetaEditor.Core.Formats.OpenXml;
using MetaEditor.Core.Util;

namespace MetaEditor.Core.Formats.OpenDocument;

/// <summary>OpenDocument files (LibreOffice / OpenOffice): the meta.xml part.</summary>
internal sealed class OdfHandler : IFormatHandler
{
    private const string MetaPath = "meta.xml";
    private const string ManifestPath = "META-INF/manifest.xml";

    private static readonly XNamespace Office = "urn:oasis:names:tc:opendocument:xmlns:office:1.0";
    private static readonly XNamespace Meta = "urn:oasis:names:tc:opendocument:xmlns:meta:1.0";
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace Xlink = "http://www.w3.org/1999/xlink";
    private static readonly XNamespace Manifest = "urn:oasis:names:tc:opendocument:xmlns:manifest:1.0";

    private static readonly (string Key, XName Name, PropertyType Type, string Group)[] Map =
    [
        (PropertyKeys.Title, Dc + "title", PropertyType.Text, PropertyGroups.Description),
        (PropertyKeys.Subject, Dc + "subject", PropertyType.Text, PropertyGroups.Description),
        (PropertyKeys.Keywords, Meta + "keyword", PropertyType.Text, PropertyGroups.Description),
        (PropertyKeys.Comments, Dc + "description", PropertyType.MultilineText, PropertyGroups.Description),
        (PropertyKeys.Author, Meta + "initial-creator", PropertyType.Text, PropertyGroups.People),
        (PropertyKeys.LastModifiedBy, Dc + "creator", PropertyType.Text, PropertyGroups.People),
        (PropertyKeys.Created, Meta + "creation-date", PropertyType.DateTime, PropertyGroups.Dates),
        (PropertyKeys.Modified, Dc + "date", PropertyType.DateTime, PropertyGroups.Dates),
        (PropertyKeys.Printed, Meta + "print-date", PropertyType.DateTime, PropertyGroups.Dates),
        (PropertyKeys.Application, Meta + "generator", PropertyType.Text, PropertyGroups.Origin),
        (PropertyKeys.Revision, Meta + "editing-cycles", PropertyType.Integer, PropertyGroups.Origin),
        (PropertyKeys.EditingTime, Meta + "editing-duration", PropertyType.Integer, PropertyGroups.Origin),
    ];

    public bool CanHandle(FileProbe probe)
    {
        if (!probe.IsZip) return false;
        try
        {
            using var zip = ZipFile.OpenRead(probe.Path);
            return ReadMimeType(zip)?.StartsWith("application/vnd.oasis.opendocument.", StringComparison.Ordinal) == true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static string? ReadMimeType(ZipArchive zip)
    {
        var entry = zip.GetEntry("mimetype");
        if (entry is null || entry.Length > 256) return null;
        using var reader = new StreamReader(entry.Open(), Encoding.ASCII);
        return reader.ReadToEnd().Trim();
    }

    public MetadataBuilder Read(FileProbe probe)
    {
        using var zip = ZipFile.OpenRead(probe.Path);
        var mime = ReadMimeType(zip) ?? string.Empty;
        var builder = new MetadataBuilder(DescribeFormat(probe.Extension, mime));

        var doc = LoadMeta(zip);
        var meta = doc?.Root?.Element(Office + "meta");

        foreach (var (key, name, type, group) in Map)
            builder.Add(key, type, group, meta is null ? null : ReadValue(meta, key, name));

        builder.SupportsCustomProperties = true;
        if (meta is not null)
        {
            builder.CustomProperties.AddRange(ReadCustom(meta));
            if (meta.Element(Meta + "document-statistic") is { } stats)
            {
                builder.Fact(FactKeys.Pages, StatNumber(stats, "page-count"));
                builder.Fact(FactKeys.Words, StatNumber(stats, "word-count"));
                builder.Fact(FactKeys.Characters, StatNumber(stats, "character-count"));
                builder.Fact(FactKeys.Paragraphs, StatNumber(stats, "paragraph-count"));
            }
        }

        if (zip.GetEntry("META-INF/documentsignatures.xml") is not null)
            builder.Notices.Add(new DocumentNotice(NoticeCodes.Signed, NoticeSeverity.Warning));

        return builder;
    }

    private static XDocument? LoadMeta(ZipArchive zip)
    {
        var entry = OpcPackage.FindEntry(zip, MetaPath);
        if (entry is null) return null;
        using var s = entry.Open();
        return XmlUtil.Load(s);
    }

    private static object? ReadValue(XElement meta, string key, XName name)
    {
        if (key == PropertyKeys.Keywords)
        {
            var keywords = meta.Elements(name).Select(e => e.Value.Trim()).Where(v => v.Length > 0).ToList();
            return keywords.Count == 0 ? null : string.Join(", ", keywords);
        }

        var text = XmlUtil.ChildValue(meta, name);
        if (text is null) return null;
        return key switch
        {
            PropertyKeys.Created or PropertyKeys.Modified or PropertyKeys.Printed => XmlUtil.ParseW3CDate(text, assumeUtc: false),
            PropertyKeys.Revision => long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null,
            PropertyKeys.EditingTime => TryParseDuration(text) is { } d ? (long)Math.Round(d.TotalMinutes) : null,
            _ => text,
        };
    }

    private static TimeSpan? TryParseDuration(string text)
    {
        try
        {
            return XmlConvert.ToTimeSpan(text.Trim());
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static long? StatNumber(XElement stats, string attribute) =>
        long.TryParse((string?)stats.Attribute(Meta + attribute), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;

    private static IEnumerable<CustomProperty> ReadCustom(XElement meta)
    {
        foreach (var e in meta.Elements(Meta + "user-defined"))
        {
            var name = (string?)e.Attribute(Meta + "name");
            if (string.IsNullOrEmpty(name)) continue;
            var type = (string?)e.Attribute(Meta + "value-type") ?? "string";
            var text = e.Value;
            CustomProperty? result = type switch
            {
                "string" => CustomProperty.Text(name, text),
                "float" when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                    => new CustomProperty(name, CustomPropertyType.Number, d),
                "boolean" => new CustomProperty(name, CustomPropertyType.Boolean, text.Trim() is "true" or "1"),
                "date" when XmlUtil.ParseW3CDate(text, assumeUtc: false) is { } date
                    => new CustomProperty(name, CustomPropertyType.Date, date),
                _ => null,
            };
            yield return result ?? new CustomProperty(name, CustomPropertyType.Other, text) { Raw = new XElement(e) };
        }
    }

    private static FormatInfo DescribeFormat(string extension, string mime)
    {
        var kind = mime.Replace("application/vnd.oasis.opendocument.", string.Empty, StringComparison.Ordinal);
        var family = kind switch
        {
            _ when kind.StartsWith("text", StringComparison.Ordinal) => FormatFamily.WordProcessing,
            _ when kind.StartsWith("spreadsheet", StringComparison.Ordinal) => FormatFamily.Spreadsheet,
            _ when kind.StartsWith("presentation", StringComparison.Ordinal) => FormatFamily.Presentation,
            _ when kind.StartsWith("graphics", StringComparison.Ordinal) => FormatFamily.Drawing,
            _ => FormatFamily.Other,
        };
        var badge = extension is { Length: > 0 and <= 5 } ? extension.ToUpperInvariant() : "ODF";
        return new FormatInfo("odf", badge, family);
    }

    public void Write(string sourcePath, string targetPath, DocumentMetadata original, MetadataChanges changes,
        SaveOptions options, List<DocumentNotice> notices)
    {
        File.Copy(sourcePath, targetPath, overwrite: true);
        using var zip = ZipFile.Open(targetPath, ZipArchiveMode.Update);

        var doc = LoadMeta(zip);
        var created = false;
        if (doc?.Root is null)
        {
            doc = new XDocument(
                new XDeclaration("1.0", "UTF-8", null),
                new XElement(Office + "document-meta",
                    new XAttribute(XNamespace.Xmlns + "office", Office),
                    new XAttribute(XNamespace.Xmlns + "meta", Meta),
                    new XAttribute(XNamespace.Xmlns + "dc", Dc),
                    new XAttribute(XNamespace.Xmlns + "xlink", Xlink),
                    new XAttribute(Office + "version", "1.2"),
                    new XElement(Office + "meta")));
            created = true;
        }

        var root = doc.Root!;
        var meta = root.Element(Office + "meta");
        if (meta is null)
        {
            meta = new XElement(Office + "meta");
            root.Add(meta);
        }

        EnsureNamespace(root, "meta", Meta);
        EnsureNamespace(root, "dc", Dc);

        foreach (var (key, name, _, _) in Map)
        {
            if (!changes.TryGet(key, out var value)) continue;
            WriteValue(meta, key, name, value);
        }

        if (changes.CustomProperties is { } custom)
            WriteCustom(meta, custom);

        var bytes = XmlUtil.Save(doc);
        var entry = OpcPackage.FindEntry(zip, MetaPath) ?? zip.CreateEntry(MetaPath, CompressionLevel.Optimal);
        using (var s = entry.Open())
        {
            s.SetLength(0);
            s.Write(bytes);
        }

        if (created)
            AddToManifest(zip);
    }

    private static void WriteValue(XElement meta, string key, XName name, object? value)
    {
        switch (key)
        {
            case PropertyKeys.Keywords:
            {
                var anchor = meta.Elements(name).FirstOrDefault();
                var keywords = SplitKeywords(value as string).Select(k => new XElement(name, k)).ToList();
                if (anchor is not null)
                {
                    anchor.AddBeforeSelf(keywords);
                    foreach (var e in meta.Elements(name).Skip(keywords.Count).ToList()) e.Remove();
                }
                else
                {
                    meta.Add(keywords);
                }
                break;
            }
            case PropertyKeys.Created or PropertyKeys.Modified or PropertyKeys.Printed:
                XmlUtil.SetChild(meta, name, value is DateTimeOffset dto
                    ? XmlUtil.FormatW3CDateUtc(dto)
                    : null);
                break;
            case PropertyKeys.Revision:
                XmlUtil.SetChild(meta, name, value is long n ? n.ToString(CultureInfo.InvariantCulture) : null);
                break;
            case PropertyKeys.EditingTime:
                XmlUtil.SetChild(meta, name, value is long minutes ? XmlConvert.ToString(TimeSpan.FromMinutes(minutes)) : null);
                break;
            default:
                XmlUtil.SetChild(meta, name, value as string);
                break;
        }
    }

    internal static IEnumerable<string> SplitKeywords(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? []
            : text.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static void WriteCustom(XElement meta, IReadOnlyList<CustomProperty> properties)
    {
        var existing = meta.Elements(Meta + "user-defined").ToList();
        var anchor = existing.FirstOrDefault();
        var elements = properties.Select(p => p.Type switch
        {
            CustomPropertyType.Other when p.Raw is XElement raw => new XElement(raw) { Name = Meta + "user-defined" },
            CustomPropertyType.Number => UserDefined(p.Name, "float", Convert.ToDouble(p.Value, CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture)),
            CustomPropertyType.Boolean => UserDefined(p.Name, "boolean", (bool)p.Value ? "true" : "false"),
            CustomPropertyType.Date => UserDefined(p.Name, "date", XmlUtil.FormatW3CDateUtc(p.Value is DateTimeOffset d ? d : DateTimeOffset.Now)),
            _ => UserDefined(p.Name, "string", p.Value?.ToString() ?? string.Empty),
        }).ToList();

        if (anchor is not null) anchor.AddBeforeSelf(elements);
        else meta.Add(elements);
        existing.ForEach(e => e.Remove());
    }

    private static XElement UserDefined(string name, string type, string value) =>
        new(Meta + "user-defined", new XAttribute(Meta + "name", name), new XAttribute(Meta + "value-type", type), value);

    private static void AddToManifest(ZipArchive zip)
    {
        var entry = OpcPackage.FindEntry(zip, ManifestPath);
        if (entry is null) return;
        XDocument manifest;
        using (var s = entry.Open()) manifest = XmlUtil.Load(s);
        var root = manifest.Root;
        if (root is null) return;
        var exists = root.Elements(Manifest + "file-entry").Any(e => (string?)e.Attribute(Manifest + "full-path") == MetaPath);
        if (exists) return;
        root.Add(new XElement(Manifest + "file-entry",
            new XAttribute(Manifest + "full-path", MetaPath),
            new XAttribute(Manifest + "media-type", "text/xml")));
        var bytes = XmlUtil.Save(manifest);
        using var w = entry.Open();
        w.SetLength(0);
        w.Write(bytes);
    }

    private static void EnsureNamespace(XElement root, string prefix, XNamespace ns)
    {
        if (root.GetPrefixOfNamespace(ns) is null)
            root.SetAttributeValue(XNamespace.Xmlns + prefix, ns.NamespaceName);
    }
}
