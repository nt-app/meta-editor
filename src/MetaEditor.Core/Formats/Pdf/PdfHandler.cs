using System.Globalization;
using System.Text;

namespace MetaEditor.Core.Formats.Pdf;

/// <summary>PDF documents: the Info dictionary, kept in sync with the XMP metadata stream.</summary>
internal sealed class PdfHandler : IFormatHandler
{
    private static readonly (string Key, string InfoKey, PropertyType Type, string Group)[] Map =
    [
        (PropertyKeys.Title, "Title", PropertyType.Text, PropertyGroups.Description),
        (PropertyKeys.Subject, "Subject", PropertyType.Text, PropertyGroups.Description),
        (PropertyKeys.Keywords, "Keywords", PropertyType.Text, PropertyGroups.Description),
        (PropertyKeys.Author, "Author", PropertyType.Text, PropertyGroups.People),
        (PropertyKeys.Created, "CreationDate", PropertyType.DateTime, PropertyGroups.Dates),
        (PropertyKeys.Modified, "ModDate", PropertyType.DateTime, PropertyGroups.Dates),
        (PropertyKeys.Application, "Creator", PropertyType.Text, PropertyGroups.Origin),
        (PropertyKeys.Producer, "Producer", PropertyType.Text, PropertyGroups.Origin),
    ];

    private static readonly HashSet<string> StandardInfoKeys =
        ["Title", "Subject", "Keywords", "Author", "CreationDate", "ModDate", "Creator", "Producer", "Trapped"];

    public bool CanHandle(FileProbe probe) => probe.PdfHeaderOffset >= 0;

    public MetadataBuilder Read(FileProbe probe)
    {
        var data = File.ReadAllBytes(probe.Path);
        var builder = new MetadataBuilder(new FormatInfo("pdf", "PDF", FormatFamily.Pdf));
        PdfFile file;
        try
        {
            file = PdfFile.Load(data);
        }
        catch (PdfPasswordException)
        {
            builder.Notices.Add(new DocumentNotice(NoticeCodes.PdfPasswordProtected, NoticeSeverity.Warning));
            builder.CanWriteContent = false;
            return builder;
        }
        catch (PdfUnsupportedEncryptionException e)
        {
            builder.Notices.Add(new DocumentNotice(NoticeCodes.PdfUnsupportedEncryption, NoticeSeverity.Warning, e.Message));
            builder.CanWriteContent = false;
            return builder;
        }

        var info = file.Resolve(file.Trailer["Info"]) as PdfDictionary;
        var catalog = file.Catalog;
        var xmp = ReadXmp(file, catalog, out _);

        string? InfoText(string key) => file.Resolve(info?[key]) is PdfString s ? Clean(PdfText.Decode(s.Bytes)) : null;
        DateTimeOffset? InfoDate(string key) => PdfText.ParseDate(InfoText(key));
        DateTimeOffset? XmpDate(string name) => xmp?.GetSimple(XmpPacket.XmpNs, name) is { } t ? Util.XmlUtil.ParseW3CDate(t, assumeUtc: false) : null;

        var values = new Dictionary<string, object?>
        {
            [PropertyKeys.Title] = InfoText("Title") ?? Clean(xmp?.GetLangAlt(XmpPacket.Dc, "title")),
            [PropertyKeys.Subject] = InfoText("Subject") ?? Clean(xmp?.GetLangAlt(XmpPacket.Dc, "description")),
            [PropertyKeys.Keywords] = InfoText("Keywords") ?? Clean(xmp?.GetSimple(XmpPacket.PdfNs, "Keywords"))
                                      ?? Clean(xmp is null ? null : string.Join(", ", xmp.GetList(XmpPacket.Dc, "subject"))),
            [PropertyKeys.Author] = InfoText("Author") ?? Clean(xmp is null ? null : string.Join("; ", xmp.GetList(XmpPacket.Dc, "creator"))),
            [PropertyKeys.Created] = InfoDate("CreationDate") ?? XmpDate("CreateDate"),
            [PropertyKeys.Modified] = InfoDate("ModDate") ?? XmpDate("ModifyDate"),
            [PropertyKeys.Application] = InfoText("Creator") ?? Clean(xmp?.GetSimple(XmpPacket.XmpNs, "CreatorTool")),
            [PropertyKeys.Producer] = InfoText("Producer") ?? Clean(xmp?.GetSimple(XmpPacket.PdfNs, "Producer")),
        };

        foreach (var (key, _, type, group) in Map)
            builder.Add(key, type, group, values[key]);

        builder.SupportsCustomProperties = true;
        builder.CustomPropertyTypes = [CustomPropertyType.Text];
        builder.ReservedCustomNames = StandardInfoKeys;
        if (info is not null)
        {
            foreach (var (key, value) in info.Entries)
            {
                if (StandardInfoKeys.Contains(key)) continue;
                var resolved = file.Resolve(value);
                var name = DecodeName(key);
                builder.CustomProperties.Add(resolved is PdfString s
                    ? CustomProperty.Text(name, PdfText.Decode(s.Bytes))
                    : new CustomProperty(name, CustomPropertyType.Other, Describe(resolved)) { Raw = value });
            }
        }

        // Facts
        var version = file.HeaderVersion;
        if (file.Resolve(catalog?["Version"]) is PdfName catalogVersion &&
            double.TryParse(catalogVersion.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var cv) &&
            double.TryParse(version, NumberStyles.Float, CultureInfo.InvariantCulture, out var hv) && cv > hv)
            version = catalogVersion.Value;
        builder.Format = builder.Format with { Version = version };
        builder.Fact(FactKeys.Format, "PDF " + version);
        if (file.Resolve(catalog?["Pages"]) is PdfDictionary pages && file.Resolve(pages["Count"]) is PdfInteger count)
            builder.Fact(FactKeys.Pages, count.Value);
        builder.Fact(FactKeys.Encryption, file.Security?.Description ?? "@none");
        builder.Fact(FactKeys.PdfA, xmp?.PdfAConformance);
        var linearized = file.Xref.Keys.Order().Take(4).Any(n => file.GetObject(n) is PdfDictionary d && d.ContainsKey("Linearized"));
        var revisions = file.XrefSectionCount - (linearized ? 1 : 0);
        if (revisions > 1) builder.Fact(FactKeys.Revisions, revisions);
        if (file.WasReconstructed) builder.Notices.Add(new DocumentNotice(NoticeCodes.PdfRepaired, NoticeSeverity.Info));
        if (IsSigned(file, catalog)) builder.Notices.Add(new DocumentNotice(NoticeCodes.Signed, NoticeSeverity.Warning));

        return builder;
    }

    /// <summary>PDF names are byte strings; non-ASCII names are conventionally UTF-8.</summary>
    private static string DecodeName(string raw)
    {
        if (raw.All(c => c < 0x80)) return raw;
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(Encoding.Latin1.GetBytes(raw));
        }
        catch (DecoderFallbackException)
        {
            return raw;
        }
    }

    private static string EncodeName(string name) =>
        name.All(c => c < 0x80) ? name : Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(name));

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.TrimEnd('\0');

    private static string Describe(PdfObject? value) => value switch
    {
        PdfName n => n.Value,
        PdfInteger i => i.Value.ToString(CultureInfo.InvariantCulture),
        PdfReal r => PdfSerializer.FormatReal(r.Value),
        PdfBoolean b => b.Value ? "true" : "false",
        _ => "…",
    };

    private static bool IsSigned(PdfFile file, PdfDictionary? catalog)
    {
        if (catalog is null) return false;
        if (file.Resolve(catalog["Perms"]) is PdfDictionary) return true;
        return file.Resolve(catalog["AcroForm"]) is PdfDictionary form &&
               file.Resolve(form["SigFlags"]) is PdfInteger flags && (flags.Value & 1) != 0;
    }

    private static XmpPacket? ReadXmp(PdfFile file, PdfDictionary? catalog, out PdfReference? reference)
    {
        reference = catalog?["Metadata"] as PdfReference;
        if (file.Resolve(catalog?["Metadata"]) is not PdfStream stream) return null;
        var data = file.DecodeStream(stream);
        return data is null ? null : XmpPacket.TryParse(data);
    }

    public void Write(string sourcePath, string targetPath, DocumentMetadata original, MetadataChanges changes,
        SaveOptions options, List<DocumentNotice> notices)
    {
        var data = File.ReadAllBytes(sourcePath);
        var file = PdfFile.Load(data);
        var catalog = file.Catalog ?? throw new InvalidDataException("The PDF has no document catalog.");

        // Info dictionary.
        var infoRef = file.Trailer["Info"] as PdfReference;
        var info = (file.Resolve(file.Trailer["Info"]) as PdfDictionary)?.Clone() ?? new PdfDictionary();
        foreach (var (key, infoKey, type, _) in Map)
        {
            if (!changes.TryGet(key, out var value)) continue;
            info[infoKey] = value switch
            {
                null => null,
                DateTimeOffset dto => new PdfString(Encoding.ASCII.GetBytes(PdfText.FormatDate(dto))),
                string s when s.Length == 0 => null,
                _ => new PdfString(PdfText.Encode(value.ToString()!)),
            };
        }

        if (changes.CustomProperties is { } custom)
        {
            foreach (var key in info.Entries.Select(e => e.Key).Where(k => !StandardInfoKeys.Contains(k)).ToList())
                info.Remove(key);
            foreach (var p in custom)
            {
                if (StandardInfoKeys.Contains(p.Name) || p.Name.Length == 0) continue;
                info[EncodeName(p.Name)] = p.Type switch
                {
                    CustomPropertyType.Other when p.Raw is PdfObject raw => raw,
                    CustomPropertyType.Date => new PdfString(Encoding.ASCII.GetBytes(PdfText.FormatDate((DateTimeOffset)p.Value))),
                    _ => new PdfString(PdfText.Encode(Convert.ToString(p.Value, CultureInfo.InvariantCulture) ?? string.Empty)),
                };
            }
        }

        var size = file.Size;
        var objects = new Dictionary<int, (int Gen, PdfObject Obj)>();
        if (infoRef is null || file.GetObject(infoRef.Number) is not PdfDictionary)
            infoRef = new PdfReference(size++, 0);
        objects[infoRef.Number] = (infoRef.Generation, info);

        // XMP metadata stream.
        var xmp = ReadXmp(file, catalog, out var xmpRef);
        if (xmp is not null && xmpRef is not null && file.Resolve(xmpRef) is PdfStream oldStream)
        {
            if (UpdateXmp(xmp, changes))
            {
                var dict = oldStream.Dictionary.Clone();
                foreach (var key in new[] { "Filter", "DecodeParms", "Length", "DL", "F", "FFilter", "FDecodeParms" }) dict.Remove(key);
                dict["Type"] = new PdfName("Metadata");
                dict["Subtype"] = new PdfName("XML");
                objects[xmpRef.Number] = (xmpRef.Generation, new PdfStream(dict, xmp.Serialize()));
            }
        }
        else if (file.Resolve(catalog["Metadata"]) is PdfStream && xmp is null)
        {
            notices.Add(new DocumentNotice(NoticeCodes.PdfXmpUnreadable, NoticeSeverity.Info));
        }

        var expected = new Dictionary<string, string?>();
        foreach (var (key, infoKey, _, _) in Map)
            if (changes.TryGet(key, out _))
                expected[infoKey] = (info[infoKey] as PdfString) is { } s ? PdfText.Decode(s.Bytes) : null;

        var signed = IsSigned(file, catalog);
        var mode = signed ? PdfSaveMode.Incremental : options.PdfMode;
        if (mode == PdfSaveMode.Rewrite)
        {
            try
            {
                using (var output = new FileStream(targetPath, FileMode.Create, FileAccess.Write))
                    PdfWriter.WriteRewrite(file, output, objects, infoRef);
                Verify(targetPath, file, expected);
                return;
            }
            catch (Exception e) when (e is InvalidDataException or NotSupportedException or IndexOutOfRangeException or ArgumentException)
            {
                notices.Add(new DocumentNotice("pdf.rewriteFailed", NoticeSeverity.Info, e.Message));
            }
        }

        using (var output = new FileStream(targetPath, FileMode.Create, FileAccess.Write))
            PdfWriter.WriteIncremental(file, output, objects, infoRef);
        Verify(targetPath, file, expected);
    }

    private static bool UpdateXmp(XmpPacket xmp, MetadataChanges changes)
    {
        var changed = false;
        foreach (var (key, value) in changes.Values)
        {
            var text = value switch
            {
                null => null,
                DateTimeOffset dto => PdfText.FormatXmpDate(dto),
                string s when s.Length == 0 => null,
                _ => value.ToString(),
            };
            switch (key)
            {
                case PropertyKeys.Title:
                    xmp.SetLangAlt(XmpPacket.Dc, "title", text);
                    break;
                case PropertyKeys.Subject:
                    xmp.SetLangAlt(XmpPacket.Dc, "description", text);
                    break;
                case PropertyKeys.Author:
                    xmp.SetList(XmpPacket.Dc, "creator", "Seq", text is null ? null : [text]);
                    break;
                case PropertyKeys.Keywords:
                    xmp.SetSimple(XmpPacket.PdfNs, "Keywords", text);
                    xmp.SetList(XmpPacket.Dc, "subject", "Bag",
                        text?.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    break;
                case PropertyKeys.Application:
                    xmp.SetSimple(XmpPacket.XmpNs, "CreatorTool", text);
                    break;
                case PropertyKeys.Producer:
                    xmp.SetSimple(XmpPacket.PdfNs, "Producer", text);
                    break;
                case PropertyKeys.Created:
                    xmp.SetSimple(XmpPacket.XmpNs, "CreateDate", text);
                    break;
                case PropertyKeys.Modified:
                    xmp.SetSimple(XmpPacket.XmpNs, "ModifyDate", text);
                    break;
                default:
                    continue;
            }

            changed = true;
        }

        if (changed && xmp.Has(XmpPacket.XmpNs, "MetadataDate"))
            xmp.SetSimple(XmpPacket.XmpNs, "MetadataDate", PdfText.FormatXmpDate(DateTimeOffset.Now));
        return changed;
    }

    /// <summary>Re-reads the written file and checks the document structure and the new values.</summary>
    private static void Verify(string path, PdfFile original, Dictionary<string, string?> expected)
    {
        var written = PdfFile.Load(File.ReadAllBytes(path));
        var catalog = written.Catalog ?? throw new InvalidDataException("Verification failed: catalog missing.");
        long? PageCount(PdfFile f, PdfDictionary? c) =>
            f.Resolve(c?["Pages"]) is PdfDictionary p && f.Resolve(p["Count"]) is PdfInteger n ? n.Value : null;
        if (PageCount(written, catalog) != PageCount(original, original.Catalog))
            throw new InvalidDataException("Verification failed: page count differs.");
        var info = written.Resolve(written.Trailer["Info"]) as PdfDictionary;
        foreach (var (key, value) in expected)
        {
            var actual = written.Resolve(info?[key]) is PdfString s ? PdfText.Decode(s.Bytes) : null;
            if (actual != value) throw new InvalidDataException($"Verification failed: /{key} was not written.");
        }
    }
}
