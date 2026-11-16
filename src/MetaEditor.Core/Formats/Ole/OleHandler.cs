using OpenMcdf;

namespace MetaEditor.Core.Formats.Ole;

/// <summary>
/// Legacy Office binary documents (Word 97–2003, Excel 97–2003, PowerPoint 97–2003, Visio, Publisher):
/// the SummaryInformation and DocumentSummaryInformation property sets of the compound file.
/// </summary>
internal sealed class OleHandler : IFormatHandler
{
    private const string SummaryStreamName = "\u0005SummaryInformation";
    private const string DocSummaryStreamName = "\u0005DocumentSummaryInformation";

    internal static readonly Guid FmtIdSummary = new("F29F85E0-4FF9-1068-AB91-08002B27B3D9");
    internal static readonly Guid FmtIdDocSummary = new("D5CDD502-2E9C-101B-9397-08002B2CF9AE");
    internal static readonly Guid FmtIdUserDefined = new("D5CDD505-2E9C-101B-9397-08002B2CF9AE");

    private static readonly string[] KnownExtensions = ["doc", "dot", "xls", "xlt", "xla", "ppt", "pot", "pps", "vsd", "vss", "vst", "pub", "mpp"];

    // SummaryInformation property ids
    private const uint PidTitle = 2, PidSubject = 3, PidAuthor = 4, PidKeywords = 5, PidComments = 6, PidTemplate = 7,
        PidLastAuthor = 8, PidRevNumber = 9, PidEditTime = 10, PidLastPrinted = 11, PidCreated = 12, PidLastSaved = 13,
        PidPageCount = 14, PidWordCount = 15, PidCharCount = 16, PidAppName = 18;

    // DocumentSummaryInformation property ids
    private const uint PidCategory = 2, PidLines = 5, PidParagraphs = 6, PidSlides = 7, PidManager = 14, PidCompany = 15;

    private static readonly (string Key, bool Summary, uint Pid, PropertyType Type, string Group)[] Map =
    [
        (PropertyKeys.Title, true, PidTitle, PropertyType.Text, PropertyGroups.Description),
        (PropertyKeys.Subject, true, PidSubject, PropertyType.Text, PropertyGroups.Description),
        (PropertyKeys.Keywords, true, PidKeywords, PropertyType.Text, PropertyGroups.Description),
        (PropertyKeys.Comments, true, PidComments, PropertyType.MultilineText, PropertyGroups.Description),
        (PropertyKeys.Category, false, PidCategory, PropertyType.Text, PropertyGroups.Description),
        (PropertyKeys.Author, true, PidAuthor, PropertyType.Text, PropertyGroups.People),
        (PropertyKeys.LastModifiedBy, true, PidLastAuthor, PropertyType.Text, PropertyGroups.People),
        (PropertyKeys.Manager, false, PidManager, PropertyType.Text, PropertyGroups.People),
        (PropertyKeys.Company, false, PidCompany, PropertyType.Text, PropertyGroups.People),
        (PropertyKeys.Created, true, PidCreated, PropertyType.DateTime, PropertyGroups.Dates),
        (PropertyKeys.Modified, true, PidLastSaved, PropertyType.DateTime, PropertyGroups.Dates),
        (PropertyKeys.Printed, true, PidLastPrinted, PropertyType.DateTime, PropertyGroups.Dates),
        (PropertyKeys.Application, true, PidAppName, PropertyType.Text, PropertyGroups.Origin),
        (PropertyKeys.Template, true, PidTemplate, PropertyType.Text, PropertyGroups.Origin),
        (PropertyKeys.Revision, true, PidRevNumber, PropertyType.Text, PropertyGroups.Origin),
        (PropertyKeys.EditingTime, true, PidEditTime, PropertyType.Integer, PropertyGroups.Origin),
    ];

    /// <summary>State kept between reading and writing: user-defined entries that are hidden from the editor.</summary>
    private sealed record OleState(
        IReadOnlyList<(string Name, byte[] Raw)> HiddenCustom,
        IReadOnlyList<(uint Pid, byte[] Raw)> SpecialProperties,
        int? UserDefinedCodePage);

    public bool CanHandle(FileProbe probe)
    {
        if (!probe.IsOleCompound) return false;
        if (KnownExtensions.Contains(probe.Extension)) return true;
        try
        {
            using var root = RootStorage.OpenRead(probe.Path);
            return DetectKind(root) is not null;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or FormatException)
        {
            return false;
        }
    }

    private static (string Badge, FormatFamily Family)? DetectKind(RootStorage root)
    {
        if (root.ContainsEntry("WordDocument")) return ("DOC", FormatFamily.WordProcessing);
        if (root.ContainsEntry("Workbook") || root.ContainsEntry("Book")) return ("XLS", FormatFamily.Spreadsheet);
        if (root.ContainsEntry("PowerPoint Document")) return ("PPT", FormatFamily.Presentation);
        if (root.ContainsEntry("VisioDocument")) return ("VSD", FormatFamily.Drawing);
        if (root.ContainsEntry("Quill")) return ("PUB", FormatFamily.Other);
        if (root.ContainsEntry("EncryptedPackage")) return (null!, FormatFamily.Other);
        return null;
    }

    public MetadataBuilder Read(FileProbe probe)
    {
        using var root = RootStorage.OpenRead(probe.Path);
        var kind = DetectKind(root);
        var encrypted = root.ContainsEntry("EncryptedPackage");
        var badge = encrypted
            ? (probe.Extension is { Length: > 0 and <= 5 } ? probe.Extension.ToUpperInvariant() : "OLE")
            : kind?.Badge ?? (probe.Extension is { Length: > 0 and <= 5 } ? probe.Extension.ToUpperInvariant() : "OLE");
        var family = encrypted ? FamilyFromExtension(probe.Extension) : kind?.Family ?? FamilyFromExtension(probe.Extension);
        var builder = new MetadataBuilder(new FormatInfo("ole", badge, family));

        if (encrypted)
        {
            builder.Notices.Add(new DocumentNotice(NoticeCodes.EncryptedOffice, NoticeSeverity.Warning));
            builder.CanWriteContent = false;
            return builder;
        }

        var summary = ReadSet(root, SummaryStreamName)?.Find(FmtIdSummary);
        var docSet = ReadSet(root, DocSummaryStreamName);
        var docSummary = docSet?.Find(FmtIdDocSummary);
        var userDefined = docSet?.Find(FmtIdUserDefined);

        foreach (var (key, isSummary, pid, type, group) in Map)
        {
            var section = isSummary ? summary : docSummary;
            object? value = section?.GetValue(pid);
            value = type switch
            {
                PropertyType.DateTime => value is PropertySection.FileTimeValue ft ? ft.AsDate : null,
                PropertyType.Integer => value is PropertySection.FileTimeValue d ? (long)Math.Round(d.AsDuration.TotalMinutes) : value as long?,
                _ => value is string s ? s : value?.ToString(),
            };
            builder.Add(key, type, group, value);
        }

        builder.Fact(FactKeys.Pages, Positive(summary?.GetValue(PidPageCount)));
        builder.Fact(FactKeys.Slides, Positive(docSummary?.GetValue(PidSlides)));
        builder.Fact(FactKeys.Words, Positive(summary?.GetValue(PidWordCount)));
        builder.Fact(FactKeys.Characters, Positive(summary?.GetValue(PidCharCount)));
        builder.Fact(FactKeys.Paragraphs, Positive(docSummary?.GetValue(PidParagraphs)));
        builder.Fact(FactKeys.Lines, Positive(docSummary?.GetValue(PidLines)));

        builder.SupportsCustomProperties = true;
        var hidden = new List<(string, byte[])>();
        var special = new List<(uint, byte[])>();
        if (userDefined is not null)
        {
            var names = userDefined.ReadDictionary();
            var codePage = userDefined.CodePage;
            foreach (var pid in userDefined.Pids.ToList())
            {
                if (pid <= 1 || userDefined.GetRaw(pid) is not { } raw) continue;
                if (pid >= 0x80000000)
                {
                    special.Add((pid, raw));
                    continue;
                }

                if (!names.TryGetValue(pid, out var name)) continue;
                if (name.StartsWith("_PID_", StringComparison.Ordinal) || name.StartsWith('_') && name.EndsWith('_'))
                {
                    hidden.Add((name, raw));
                    continue;
                }

                builder.CustomProperties.Add(ToCustom(name, raw, codePage));
            }
        }

        builder.State = new OleState(hidden, special, userDefined?.CodePage);
        return builder;
    }

    private static long? Positive(object? value) => value is long n && n > 0 ? n : null;

    private static FormatFamily FamilyFromExtension(string ext) => ext switch
    {
        "doc" or "dot" or "docx" or "docm" => FormatFamily.WordProcessing,
        "xls" or "xlt" or "xlsx" or "xlsm" or "xlsb" => FormatFamily.Spreadsheet,
        "ppt" or "pot" or "pps" or "pptx" or "pptm" => FormatFamily.Presentation,
        "vsd" or "vsdx" => FormatFamily.Drawing,
        _ => FormatFamily.Other,
    };

    private static CustomProperty ToCustom(string name, byte[] raw, int codePage)
    {
        var value = PropertySection.DecodeValue(raw, codePage);
        return value switch
        {
            string s => CustomProperty.Text(name, s),
            long l => new CustomProperty(name, CustomPropertyType.Number, (double)l),
            double d => new CustomProperty(name, CustomPropertyType.Number, d),
            bool b => new CustomProperty(name, CustomPropertyType.Boolean, b),
            PropertySection.FileTimeValue ft when ft.AsDate is { } date => new CustomProperty(name, CustomPropertyType.Date, date),
            _ => new CustomProperty(name, CustomPropertyType.Other, "…") { Raw = raw },
        };
    }

    private static PropertySetStream? ReadSet(RootStorage root, string name)
    {
        if (!root.TryOpenStream(name, out var stream)) return null;
        using (stream)
        {
            var data = new byte[stream.Length];
            stream.ReadExactly(data);
            try
            {
                return PropertySetStream.Parse(data);
            }
            catch (InvalidDataException)
            {
                return null;
            }
        }
    }

    public void Write(string sourcePath, string targetPath, DocumentMetadata original, MetadataChanges changes,
        SaveOptions options, List<DocumentNotice> notices)
    {
        File.Copy(sourcePath, targetPath, overwrite: true);
        using var root = RootStorage.Open(targetPath, FileMode.Open, FileAccess.ReadWrite, StorageModeFlags.None);
        var defaultCodePage = System.Globalization.CultureInfo.CurrentCulture.TextInfo.ANSICodePage;

        if (Map.Any(m => m.Summary && changes.Contains(m.Key)))
        {
            var set = ReadSet(root, SummaryStreamName) ?? PropertySetStream.Create(FmtIdSummary, defaultCodePage);
            var section = set.Find(FmtIdSummary);
            if (section is null)
            {
                section = PropertySection.Create(FmtIdSummary, defaultCodePage);
                set.Sections.Insert(0, section);
            }

            Apply(section, changes, summary: true);
            WriteStream(root, SummaryStreamName, set.Serialize());
        }

        if (Map.Any(m => !m.Summary && changes.Contains(m.Key)) || changes.CustomProperties is not null)
        {
            var set = ReadSet(root, DocSummaryStreamName) ?? PropertySetStream.Create(FmtIdDocSummary, defaultCodePage);
            var section = set.Find(FmtIdDocSummary);
            if (section is null)
            {
                section = PropertySection.Create(FmtIdDocSummary, defaultCodePage);
                set.Sections.Insert(0, section);
            }

            Apply(section, changes, summary: false);

            if (changes.CustomProperties is { } custom)
            {
                var state = original.HandlerState as OleState;
                set.Sections.RemoveAll(s => s.FmtId == FmtIdUserDefined);
                if (custom.Count > 0 || state?.HiddenCustom.Count > 0)
                    set.Sections.Add(BuildUserDefined(custom, state, section.CodePage));
            }

            WriteStream(root, DocSummaryStreamName, set.Serialize());
        }

        if (WordBinary.IsRelevant(changes))
            WordBinary.Update(root, changes);

        root.Flush();
    }

    private static void Apply(PropertySection section, MetadataChanges changes, bool summary)
    {
        foreach (var (key, isSummary, pid, type, _) in Map)
        {
            if (isSummary != summary || !changes.TryGet(key, out var value)) continue;
            switch (type)
            {
                case PropertyType.DateTime:
                    section.SetFileTime(pid, value is DateTimeOffset dto ? dto.UtcDateTime.ToFileTimeUtc() : null);
                    break;
                case PropertyType.Integer:
                    section.SetFileTime(pid, value is long minutes ? TimeSpan.FromMinutes(minutes).Ticks : null);
                    break;
                default:
                    section.SetString(pid, value as string ?? value?.ToString());
                    break;
            }
        }
    }

    private static PropertySection BuildUserDefined(IReadOnlyList<CustomProperty> custom, OleState? state, int fallbackCodePage)
    {
        // Values copied verbatim are encoded in the code page of the original section, so start from it.
        var codePage = state?.UserDefinedCodePage ?? fallbackCodePage;
        var section = PropertySection.Create(FmtIdUserDefined, codePage);
        var names = new Dictionary<uint, string>();
        var pending = new List<(uint Pid, CustomProperty Property)>();
        uint pid = 2;

        foreach (var (name, raw) in state?.HiddenCustom ?? [])
        {
            names[pid] = name;
            section.SetRaw(pid++, raw);
        }

        foreach (var p in custom)
        {
            names[pid] = p.Name;
            if (p.Type == CustomPropertyType.Other && p.Raw is byte[] raw) section.SetRaw(pid, raw);
            else pending.Add((pid, p));
            pid++;
        }

        foreach (var (specialPid, raw) in state?.SpecialProperties ?? [])
            section.SetRaw(specialPid, raw);

        var needsUnicode = names.Values.Any(n => !PropertySection.CanEncode(n, codePage)) ||
                           pending.Any(x => x.Property.Type == CustomPropertyType.Text &&
                                            !PropertySection.CanEncode(x.Property.Value?.ToString() ?? string.Empty, codePage));
        if (needsUnicode) section.ConvertToUnicode();
        var cp = section.CodePage;

        foreach (var (id, p) in pending)
        {
            var raw = p.Type switch
            {
                CustomPropertyType.Number => EncodeNumber(Convert.ToDouble(p.Value, System.Globalization.CultureInfo.InvariantCulture)),
                CustomPropertyType.Boolean => PropertySection.EncodeBool((bool)p.Value),
                CustomPropertyType.Date => PropertySection.EncodeFileTime(((DateTimeOffset)p.Value).UtcDateTime.ToFileTimeUtc()),
                _ => PropertySection.EncodeLpStr(p.Value?.ToString() ?? string.Empty, cp),
            };
            section.SetRaw(id, raw);
        }

        section.WriteDictionary(names);
        return section;
    }

    private static byte[] EncodeNumber(double d) =>
        Math.Abs(d % 1) < double.Epsilon && d is >= int.MinValue and <= int.MaxValue
            ? PropertySection.EncodeInt32((int)d)
            : PropertySection.EncodeDouble(d);

    private static void WriteStream(RootStorage root, string name, byte[] data)
    {
        if (!root.TryOpenStream(name, out var stream))
            stream = root.CreateStream(name);

        using (stream)
        {
            // Overwrite the previous contents first so that old values do not linger in freed sectors.
            var oldLength = stream.Length;
            if (oldLength > 0)
            {
                stream.Position = 0;
                stream.Write(new byte[oldLength]);
            }

            stream.SetLength(data.Length);
            stream.Position = 0;
            stream.Write(data);
            stream.Flush();
        }
    }
}
