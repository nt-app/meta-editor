using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using MetaEditor.Core.Util;

namespace MetaEditor.Core.Formats.OpenXml;

/// <summary>
/// Office Open XML documents (Word, Excel, PowerPoint, Visio): core, extended (app) and custom properties.
/// </summary>
internal sealed class OoxmlHandler : IFormatHandler
{
    private const string RelCore = "http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties";
    private const string RelCoreLegacy = "http://schemas.openxmlformats.org/officedocument/2006/relationships/metadata/core-properties";
    private const string RelApp = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/extended-properties";
    private const string RelAppStrict = "http://purl.oclc.org/ooxml/officeDocument/relationships/extendedProperties";
    private const string RelCustom = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/custom-properties";
    private const string RelCustomStrict = "http://purl.oclc.org/ooxml/officeDocument/relationships/customProperties";
    private const string RelOfficeDocument = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument";
    private const string RelOfficeDocumentStrict = "http://purl.oclc.org/ooxml/officeDocument/relationships/officeDocument";
    private const string RelSignatureOrigin = "http://schemas.openxmlformats.org/package/2006/relationships/digital-signature/origin";

    private const string CtCore = "application/vnd.openxmlformats-package.core-properties+xml";
    private const string CtApp = "application/vnd.openxmlformats-officedocument.extended-properties+xml";
    private const string CtCustom = "application/vnd.openxmlformats-officedocument.custom-properties+xml";

    private const string CustomFmtId = "{D5CDD505-2E9C-101B-9397-08002B2CF9AE}";

    private static readonly XNamespace Cp = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace DcTerms = "http://purl.org/dc/terms/";
    private static readonly XNamespace DcmiType = "http://purl.org/dc/dcmitype/";
    private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";
    private static readonly XNamespace ExtNs = "http://schemas.openxmlformats.org/officeDocument/2006/extended-properties";
    private static readonly XNamespace ExtNsStrict = "http://purl.oclc.org/ooxml/officeDocument/extendedProperties";
    private static readonly XNamespace CustomNs = "http://schemas.openxmlformats.org/officeDocument/2006/custom-properties";
    private static readonly XNamespace CustomNsStrict = "http://purl.oclc.org/ooxml/officeDocument/customProperties";
    private static readonly XNamespace VtNs = "http://schemas.openxmlformats.org/officeDocument/2006/docPropsVTypes";
    private static readonly XNamespace VtNsStrict = "http://purl.oclc.org/ooxml/officeDocument/docPropsVTypes";

    /// <summary>Canonical key → element name in core.xml.</summary>
    private static readonly (string Key, XName Name, PropertyType Type, string Group)[] CoreMap =
    [
        (PropertyKeys.Title, Dc + "title", PropertyType.Text, PropertyGroups.Description),
        (PropertyKeys.Subject, Dc + "subject", PropertyType.Text, PropertyGroups.Description),
        (PropertyKeys.Keywords, Cp + "keywords", PropertyType.Text, PropertyGroups.Description),
        (PropertyKeys.Comments, Dc + "description", PropertyType.MultilineText, PropertyGroups.Description),
        (PropertyKeys.Category, Cp + "category", PropertyType.Text, PropertyGroups.Description),
        (PropertyKeys.ContentStatus, Cp + "contentStatus", PropertyType.Text, PropertyGroups.Description),
        (PropertyKeys.Author, Dc + "creator", PropertyType.Text, PropertyGroups.People),
        (PropertyKeys.LastModifiedBy, Cp + "lastModifiedBy", PropertyType.Text, PropertyGroups.People),
        (PropertyKeys.Created, DcTerms + "created", PropertyType.DateTime, PropertyGroups.Dates),
        (PropertyKeys.Modified, DcTerms + "modified", PropertyType.DateTime, PropertyGroups.Dates),
        (PropertyKeys.Printed, Cp + "lastPrinted", PropertyType.DateTime, PropertyGroups.Dates),
        (PropertyKeys.Revision, Cp + "revision", PropertyType.Text, PropertyGroups.Origin),
    ];

    /// <summary>Canonical key → local element name in app.xml.</summary>
    private static readonly (string Key, string Name, PropertyType Type, string Group)[] AppMap =
    [
        (PropertyKeys.Manager, "Manager", PropertyType.Text, PropertyGroups.People),
        (PropertyKeys.Company, "Company", PropertyType.Text, PropertyGroups.People),
        (PropertyKeys.Application, "Application", PropertyType.Text, PropertyGroups.Origin),
        (PropertyKeys.AppVersion, "AppVersion", PropertyType.Text, PropertyGroups.Origin),
        (PropertyKeys.Template, "Template", PropertyType.Text, PropertyGroups.Origin),
        (PropertyKeys.EditingTime, "TotalTime", PropertyType.Integer, PropertyGroups.Origin),
        (PropertyKeys.HyperlinkBase, "HyperlinkBase", PropertyType.Text, PropertyGroups.Origin),
    ];

    /// <summary>Display order of the properties.</summary>
    private static readonly string[] Order =
    [
        PropertyKeys.Title, PropertyKeys.Subject, PropertyKeys.Keywords, PropertyKeys.Comments, PropertyKeys.Category, PropertyKeys.ContentStatus,
        PropertyKeys.Author, PropertyKeys.LastModifiedBy, PropertyKeys.Manager, PropertyKeys.Company,
        PropertyKeys.Created, PropertyKeys.Modified, PropertyKeys.Printed,
        PropertyKeys.Application, PropertyKeys.AppVersion, PropertyKeys.Template, PropertyKeys.Revision, PropertyKeys.EditingTime, PropertyKeys.HyperlinkBase,
    ];

    public bool CanHandle(FileProbe probe)
    {
        if (!probe.IsZip) return false;
        try
        {
            using var zip = ZipFile.OpenRead(probe.Path);
            return OpcPackage.IsOpcPackage(zip);
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    public MetadataBuilder Read(FileProbe probe)
    {
        using var zip = ZipFile.OpenRead(probe.Path);
        var pkg = new OpcPackage(zip);

        var mainType = pkg.MainContentType(RelOfficeDocument, RelOfficeDocumentStrict) ?? string.Empty;
        var builder = new MetadataBuilder(DescribeFormat(probe.Extension, mainType));

        var corePart = pkg.FindPackageRelationshipTarget(RelCore, RelCoreLegacy);
        var core = corePart is null ? null : pkg.LoadXml(corePart);
        var appPart = pkg.FindPackageRelationshipTarget(RelApp, RelAppStrict);
        var app = appPart is null ? null : pkg.LoadXml(appPart);
        var customPart = pkg.FindPackageRelationshipTarget(RelCustom, RelCustomStrict);
        var custom = customPart is null ? null : pkg.LoadXml(customPart);

        var values = new Dictionary<string, object?>();
        if (core?.Root is { } coreRoot)
        {
            foreach (var (key, name, type, _) in CoreMap)
            {
                var text = XmlUtil.ChildValue(coreRoot, name);
                values[key] = type == PropertyType.DateTime ? XmlUtil.ParseW3CDate(text) : text;
            }
        }

        if (app?.Root is { } appRoot)
        {
            var ns = appRoot.Name.Namespace;
            foreach (var (key, name, type, _) in AppMap)
            {
                var text = XmlUtil.ChildValue(appRoot, ns + name);
                values[key] = type == PropertyType.Integer
                    ? long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null
                    : text;
            }

            builder.Fact(FactKeys.Pages, AppNumber(appRoot, "Pages"));
            builder.Fact(FactKeys.Slides, AppNumber(appRoot, "Slides"));
            builder.Fact(FactKeys.Words, AppNumber(appRoot, "Words"));
            builder.Fact(FactKeys.Characters, AppNumber(appRoot, "CharactersWithSpaces") ?? AppNumber(appRoot, "Characters"));
            builder.Fact(FactKeys.Paragraphs, AppNumber(appRoot, "Paragraphs"));
            builder.Fact(FactKeys.Lines, AppNumber(appRoot, "Lines"));
        }

        foreach (var key in Order)
        {
            var (type, group) = Describe(key);
            builder.Add(key, type, group, values.GetValueOrDefault(key));
        }

        builder.SupportsCustomProperties = true;
        if (custom?.Root is { } customRoot)
            builder.CustomProperties.AddRange(ReadCustom(customRoot));

        if (pkg.HasPackageRelationship(RelSignatureOrigin))
            builder.Notices.Add(new DocumentNotice(NoticeCodes.Signed, NoticeSeverity.Warning));

        return builder;
    }

    private static (PropertyType, string) Describe(string key)
    {
        foreach (var m in CoreMap) if (m.Key == key) return (m.Type, m.Group);
        foreach (var m in AppMap) if (m.Key == key) return (m.Type, m.Group);
        throw new ArgumentOutOfRangeException(nameof(key));
    }

    private static long? AppNumber(XElement root, string name) =>
        long.TryParse(XmlUtil.ChildValue(root, root.Name.Namespace + name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0
            ? n
            : null;

    private static FormatInfo DescribeFormat(string extension, string mainContentType)
    {
        var ct = mainContentType.ToLowerInvariant();
        var family = ct switch
        {
            _ when ct.Contains("wordprocessingml") || ct.Contains("ms-word") => FormatFamily.WordProcessing,
            _ when ct.Contains("spreadsheetml") || ct.Contains("ms-excel") => FormatFamily.Spreadsheet,
            _ when ct.Contains("presentationml") || ct.Contains("ms-powerpoint") => FormatFamily.Presentation,
            _ when ct.Contains("visio") => FormatFamily.Drawing,
            _ => extension switch
            {
                "docx" or "docm" or "dotx" or "dotm" => FormatFamily.WordProcessing,
                "xlsx" or "xlsm" or "xltx" or "xltm" or "xlsb" => FormatFamily.Spreadsheet,
                "pptx" or "pptm" or "potx" or "potm" or "ppsx" or "ppsm" => FormatFamily.Presentation,
                "vsdx" or "vsdm" or "vstx" => FormatFamily.Drawing,
                _ => FormatFamily.Other,
            },
        };

        var badge = extension is { Length: > 0 and <= 5 } ? extension.ToUpperInvariant() : "OOXML";
        return new FormatInfo("ooxml", badge, family);
    }

    private static IEnumerable<CustomProperty> ReadCustom(XElement root)
    {
        foreach (var prop in root.Elements(root.Name.Namespace + "property"))
        {
            var name = (string?)prop.Attribute("name");
            var valueElement = prop.Elements().FirstOrDefault();
            if (string.IsNullOrEmpty(name) || valueElement is null) continue;
            var text = valueElement.Value;
            var local = valueElement.Name.LocalName;
            CustomProperty? result = local switch
            {
                "lpwstr" or "lpstr" or "bstr" => CustomProperty.Text(name, text),
                "i1" or "i2" or "i4" or "i8" or "int" or "ui1" or "ui2" or "ui4" or "ui8" or "uint" or "r4" or "r8" or "decimal"
                    when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                    => new CustomProperty(name, CustomPropertyType.Number, d),
                "bool" => new CustomProperty(name, CustomPropertyType.Boolean, text.Trim() is "true" or "1"),
                "filetime" or "date" when XmlUtil.ParseW3CDate(text) is { } date
                    => new CustomProperty(name, CustomPropertyType.Date, date),
                _ => null,
            };

            yield return result ?? new CustomProperty(name, CustomPropertyType.Other, text) { Raw = new XElement(valueElement) };
        }
    }

    public void Write(string sourcePath, string targetPath, DocumentMetadata original, MetadataChanges changes,
        SaveOptions options, List<DocumentNotice> notices)
    {
        File.Copy(sourcePath, targetPath, overwrite: true);
        using var zip = ZipFile.Open(targetPath, ZipArchiveMode.Update);
        var pkg = new OpcPackage(zip);
        var strict = pkg.HasPackageRelationship(RelOfficeDocumentStrict);

        WriteCore(pkg, changes);
        WriteApp(pkg, changes, strict);
        if (changes.CustomProperties is { } customProps)
            WriteCustom(pkg, customProps, strict);

        pkg.Flush();
    }

    private static void WriteCore(OpcPackage pkg, MetadataChanges changes)
    {
        if (!CoreMap.Any(m => changes.Contains(m.Key))) return;

        var part = pkg.FindPackageRelationshipTarget(RelCore, RelCoreLegacy);
        XDocument? doc = part is null ? null : pkg.LoadXml(part);
        if (part is null || doc?.Root is null)
        {
            part ??= "docProps/core.xml";
            doc = new XDocument(
                new XDeclaration("1.0", "UTF-8", "yes"),
                new XElement(Cp + "coreProperties",
                    new XAttribute(XNamespace.Xmlns + "cp", Cp),
                    new XAttribute(XNamespace.Xmlns + "dc", Dc),
                    new XAttribute(XNamespace.Xmlns + "dcterms", DcTerms),
                    new XAttribute(XNamespace.Xmlns + "dcmitype", DcmiType),
                    new XAttribute(XNamespace.Xmlns + "xsi", Xsi)));
            if (!pkg.HasPackageRelationship(RelCore, RelCoreLegacy))
                pkg.AddPackageRelationship(RelCore, part);
            pkg.EnsureContentTypeOverride(part, CtCore);
        }

        var root = doc.Root!;
        foreach (var (key, name, type, _) in CoreMap)
        {
            if (!changes.TryGet(key, out var value)) continue;
            if (type == PropertyType.DateTime)
            {
                EnsureNamespace(root, "dcterms", DcTerms);
                EnsureNamespace(root, "xsi", Xsi);
                var element = XmlUtil.SetChild(root, name, value is DateTimeOffset dto ? XmlUtil.FormatW3CDateUtc(dto) : null);
                if (element is not null && name.Namespace == DcTerms)
                    element.SetAttributeValue(Xsi + "type", "dcterms:W3CDTF");
            }
            else
            {
                if (name.Namespace == Dc) EnsureNamespace(root, "dc", Dc);
                XmlUtil.SetChild(root, name, AsText(value));
            }
        }

        pkg.SaveXml(part, doc);
    }

    private static void WriteApp(OpcPackage pkg, MetadataChanges changes, bool strict)
    {
        if (!AppMap.Any(m => changes.Contains(m.Key))) return;

        var part = pkg.FindPackageRelationshipTarget(RelApp, RelAppStrict);
        XDocument? doc = part is null ? null : pkg.LoadXml(part);
        if (part is null || doc?.Root is null)
        {
            part ??= "docProps/app.xml";
            var ns = strict ? ExtNsStrict : ExtNs;
            doc = new XDocument(
                new XDeclaration("1.0", "UTF-8", "yes"),
                new XElement(ns + "Properties",
                    new XAttribute("xmlns", ns.NamespaceName),
                    new XAttribute(XNamespace.Xmlns + "vt", strict ? VtNsStrict : VtNs)));
            if (!pkg.HasPackageRelationship(RelApp, RelAppStrict))
                pkg.AddPackageRelationship(strict ? RelAppStrict : RelApp, part);
            pkg.EnsureContentTypeOverride(part, CtApp);
        }

        var root = doc.Root!;
        foreach (var (key, name, _, _) in AppMap)
        {
            if (!changes.TryGet(key, out var value)) continue;
            XmlUtil.SetChild(root, root.Name.Namespace + name, AsText(value));
        }

        pkg.SaveXml(part, doc);
    }

    private static void WriteCustom(OpcPackage pkg, IReadOnlyList<CustomProperty> properties, bool strict)
    {
        var part = pkg.FindPackageRelationshipTarget(RelCustom, RelCustomStrict);
        if (properties.Count == 0)
        {
            if (part is not null) pkg.DeletePart(part);
            pkg.RemovePackageRelationships(RelCustom, RelCustomStrict);
            return;
        }

        var existing = part is null ? null : pkg.LoadXml(part);
        var ns = existing?.Root?.Name.Namespace ?? (strict ? CustomNsStrict : CustomNs);
        var vt = existing?.Root?.GetNamespaceOfPrefix("vt") ?? (strict ? VtNsStrict : VtNs);

        var root = new XElement(ns + "Properties",
            new XAttribute("xmlns", ns.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "vt", vt.NamespaceName));
        var pid = 2;
        foreach (var p in properties)
        {
            var value = p.Type switch
            {
                CustomPropertyType.Text => new XElement(vt + "lpwstr", p.Value?.ToString() ?? string.Empty),
                CustomPropertyType.Number => NumberElement(vt, Convert.ToDouble(p.Value, CultureInfo.InvariantCulture)),
                CustomPropertyType.Boolean => new XElement(vt + "bool", p.Value is true ? "true" : "false"),
                CustomPropertyType.Date => new XElement(vt + "filetime", XmlUtil.FormatW3CDateUtc(p.Value is DateTimeOffset dto ? dto : DateTimeOffset.Now)),
                _ => p.Raw is XElement raw ? new XElement(raw) : new XElement(vt + "lpwstr", p.Value?.ToString() ?? string.Empty),
            };
            root.Add(new XElement(ns + "property",
                new XAttribute("fmtid", CustomFmtId),
                new XAttribute("pid", pid++),
                new XAttribute("name", p.Name),
                value));
        }

        part ??= "docProps/custom.xml";
        pkg.SaveXml(part, new XDocument(new XDeclaration("1.0", "UTF-8", "yes"), root));
        if (!pkg.HasPackageRelationship(RelCustom, RelCustomStrict))
            pkg.AddPackageRelationship(strict ? RelCustomStrict : RelCustom, part);
        pkg.EnsureContentTypeOverride(part, CtCustom);
    }

    private static XElement NumberElement(XNamespace vt, double value) =>
        Math.Abs(value % 1) < double.Epsilon && value is >= int.MinValue and <= int.MaxValue
            ? new XElement(vt + "i4", ((int)value).ToString(CultureInfo.InvariantCulture))
            : new XElement(vt + "r8", value.ToString("R", CultureInfo.InvariantCulture));

    private static string? AsText(object? value) => value switch
    {
        null => null,
        long l => l.ToString(CultureInfo.InvariantCulture),
        string s => s,
        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
    };

    private static void EnsureNamespace(XElement root, string prefix, XNamespace ns)
    {
        if (root.GetPrefixOfNamespace(ns) is null)
            root.SetAttributeValue(XNamespace.Xmlns + prefix, ns.NamespaceName);
    }
}
