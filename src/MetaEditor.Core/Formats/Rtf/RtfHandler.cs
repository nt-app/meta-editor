using System.Globalization;
using System.Text;

namespace MetaEditor.Core.Formats.Rtf;

/// <summary>Rich Text Format: the {\info} group, {\*\userprops} and {\*\generator}.</summary>
internal sealed class RtfHandler : IFormatHandler
{
    private static readonly (string Key, string Destination, PropertyType Type, string Group)[] TextMap =
    [
        (PropertyKeys.Title, "title", PropertyType.Text, PropertyGroups.Description),
        (PropertyKeys.Subject, "subject", PropertyType.Text, PropertyGroups.Description),
        (PropertyKeys.Keywords, "keywords", PropertyType.Text, PropertyGroups.Description),
        (PropertyKeys.Comments, "doccomm", PropertyType.MultilineText, PropertyGroups.Description),
        (PropertyKeys.Category, "category", PropertyType.Text, PropertyGroups.Description),
        (PropertyKeys.Author, "author", PropertyType.Text, PropertyGroups.People),
        (PropertyKeys.LastModifiedBy, "operator", PropertyType.Text, PropertyGroups.People),
        (PropertyKeys.Manager, "manager", PropertyType.Text, PropertyGroups.People),
        (PropertyKeys.Company, "company", PropertyType.Text, PropertyGroups.People),
        (PropertyKeys.HyperlinkBase, "hlinkbase", PropertyType.Text, PropertyGroups.Origin),
    ];

    private static readonly (string Key, string Destination)[] DateMap =
    [
        (PropertyKeys.Created, "creatim"),
        (PropertyKeys.Modified, "revtim"),
        (PropertyKeys.Printed, "printim"),
    ];

    private static readonly (string Key, string Destination)[] NumberMap =
    [
        (PropertyKeys.Revision, "version"),
        (PropertyKeys.EditingTime, "edmins"),
    ];

    private static readonly HashSet<string> HeaderDestinations = new(StringComparer.Ordinal)
    {
        "fonttbl", "filetbl", "colortbl", "stylesheet", "stylerestrictions", "listtable", "listoverridetable",
        "revtbl", "rsidtbl", "mmathPr", "generator", "latentstyles", "themedata", "colorschememapping",
        "defchp", "defpap", "pgdsctbl", "xmlnstbl",
    };

    public bool CanHandle(FileProbe probe) =>
        probe.StartsWith("{\\rtf"u8) || (probe.Extension == "rtf" && probe.Head.AsSpan().TrimStart(" \r\n\t"u8).StartsWith("{\\rtf"u8));

    public MetadataBuilder Read(FileProbe probe)
    {
        var s = RtfScanner.Latin1.GetString(File.ReadAllBytes(probe.Path));
        var doc = RtfDocument.Parse(s);
        var builder = new MetadataBuilder(new FormatInfo("rtf", "RTF", FormatFamily.WordProcessing));

        var text = new Dictionary<string, string>();
        var dates = new Dictionary<string, DateTimeOffset>();
        var numbers = new Dictionary<string, int>();
        if (doc.Info is { } info)
        {
            foreach (var child in RtfScanner.ChildGroups(s, info.Start + 1, info.End - 1))
            {
                // Word stores some values twice inside {\upr ANSI {\*\ud Unicode}}.
                var g = child.Destination == "upr" ? UnwrapUpr(s, child) ?? child : child;
                if (g.Destination is null) continue;
                if (TextMap.Any(m => m.Destination == g.Destination))
                {
                    text[g.Destination] = RtfScanner.DecodeText(s, g, doc.Encoding);
                }
                else if (DateMap.Any(m => m.Destination == g.Destination))
                {
                    if (ParseDate(RtfScanner.ReadNumericControls(s, g)) is { } date) dates[g.Destination] = date;
                }
                else
                {
                    var controls = RtfScanner.ReadNumericControls(s, g);
                    if (controls.TryGetValue(g.Destination, out var n)) numbers[g.Destination] = n;
                }
            }
        }

        void AddText(string key)
        {
            var m = TextMap.First(t => t.Key == key);
            builder.Add(m.Key, m.Type, m.Group, text.GetValueOrDefault(m.Destination));
        }

        AddText(PropertyKeys.Title);
        AddText(PropertyKeys.Subject);
        AddText(PropertyKeys.Keywords);
        AddText(PropertyKeys.Comments);
        AddText(PropertyKeys.Category);
        AddText(PropertyKeys.Author);
        AddText(PropertyKeys.LastModifiedBy);
        AddText(PropertyKeys.Manager);
        AddText(PropertyKeys.Company);
        foreach (var (key, dest) in DateMap)
            builder.Add(key, PropertyType.DateTime, PropertyGroups.Dates, dates.TryGetValue(dest, out var d) ? d : null);

        var generator = doc.Generator is { } gen ? RtfScanner.DecodeText(s, gen, doc.Encoding).Trim().TrimEnd(';').Trim() : null;
        builder.Add(PropertyKeys.Application, PropertyType.Text, PropertyGroups.Origin, generator);
        foreach (var (key, dest) in NumberMap)
            builder.Add(key, PropertyType.Integer, PropertyGroups.Origin, numbers.TryGetValue(dest, out var n) ? n : null);
        AddText(PropertyKeys.HyperlinkBase);

        builder.Fact(FactKeys.Pages, numbers.TryGetValue("nofpages", out var pages) && pages > 0 ? pages : null);
        builder.Fact(FactKeys.Words, numbers.TryGetValue("nofwords", out var words) && words > 0 ? words : null);
        builder.Fact(FactKeys.Characters, numbers.TryGetValue("nofcharsws", out var chars) && chars > 0 ? chars : null);

        builder.SupportsCustomProperties = true;
        if (doc.UserProps is { } props)
            builder.CustomProperties.AddRange(ReadUserProps(s, props, doc.Encoding));

        return builder;
    }

    /// <summary>For {\upr{\dest ANSI}{\*\ud{\dest Unicode}}} returns the Unicode group, or the ANSI one.</summary>
    private static RtfScanner.Group? UnwrapUpr(string s, RtfScanner.Group upr)
    {
        RtfScanner.Group? ansi = null;
        foreach (var child in RtfScanner.ChildGroups(s, upr.Start + 1, upr.End - 1))
        {
            if (child.Destination == "ud")
            {
                foreach (var inner in RtfScanner.ChildGroups(s, child.Start + 1, child.End - 1))
                    if (inner.Destination is not null) return inner;
            }
            else if (ansi is null && child.Destination is not null)
            {
                ansi = child;
            }
        }

        return ansi;
    }

    private static DateTimeOffset? ParseDate(Dictionary<string, int> c)
    {
        if (!c.TryGetValue("yr", out var yr) || yr is < 1 or > 9999) return null;
        try
        {
            var dt = new DateTime(yr,
                Math.Clamp(c.GetValueOrDefault("mo", 1), 1, 12),
                1,
                Math.Clamp(c.GetValueOrDefault("hr"), 0, 23),
                Math.Clamp(c.GetValueOrDefault("min"), 0, 59),
                Math.Clamp(c.GetValueOrDefault("sec"), 0, 59),
                DateTimeKind.Local);
            var day = Math.Clamp(c.GetValueOrDefault("dy", 1), 1, DateTime.DaysInMonth(dt.Year, dt.Month));
            return new DateTimeOffset(dt.AddDays(day - 1));
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static IEnumerable<CustomProperty> ReadUserProps(string s, RtfScanner.Group props, Encoding encoding)
    {
        // {\*\userprops {\propname Name}\proptype30{\staticval Value} ...}
        string? name = null;
        var type = 30;
        var i = props.Start + 1;
        var end = props.End - 1;
        while (i < end)
        {
            var c = s[i];
            if (c == '\\')
            {
                i = RtfScanner.ReadControl(s, i, out var word, out var param);
                if (word == "proptype" && param.HasValue) type = param.Value;
                continue;
            }

            if (c != '{')
            {
                i++;
                continue;
            }

            var g = RtfScanner.ReadGroup(s, i);
            i = g.End;
            if (g.Destination == "propname")
            {
                name = RtfScanner.DecodeText(s, g, encoding);
                type = 30;
            }
            else if (g.Destination is "staticval" or "linkval" && name is not null)
            {
                var value = RtfScanner.DecodeText(s, g, encoding);
                yield return ToCustom(name, type, value, g.Destination == "linkval");
                name = null;
            }
        }
    }

    private static CustomProperty ToCustom(string name, int type, string value, bool linked)
    {
        if (!linked)
        {
            switch (type)
            {
                case 3 or 5 when double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d):
                    return new CustomProperty(name, CustomPropertyType.Number, d);
                case 11:
                    return new CustomProperty(name, CustomPropertyType.Boolean, value.Trim() is "1" or "true" or "True");
                case 30:
                    return CustomProperty.Text(name, value);
                case 64 when TryParseRtfDate(value) is { } date:
                    return new CustomProperty(name, CustomPropertyType.Date, date);
            }
        }

        return new CustomProperty(name, CustomPropertyType.Other, value) { Raw = (type, value, linked) };
    }

    private static DateTimeOffset? TryParseRtfDate(string value)
    {
        string[] formats = ["yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd", "yyyy'/'MM'/'dd", "dd.MM.yyyy", "M'/'d'/'yyyy"];
        if (DateTime.TryParseExact(value.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt))
            return new DateTimeOffset(dt);
        return DateTimeOffset.TryParse(value, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out var dto) ? dto : null;
    }

    public void Write(string sourcePath, string targetPath, DocumentMetadata original, MetadataChanges changes,
        SaveOptions options, List<DocumentNotice> notices)
    {
        var s = RtfScanner.Latin1.GetString(File.ReadAllBytes(sourcePath));
        var doc = RtfDocument.Parse(s);
        var edits = new List<(int Start, int End, string Text)>();

        var infoChanged = TextMap.Any(m => changes.Contains(m.Key)) || DateMap.Any(m => changes.Contains(m.Key)) ||
                          NumberMap.Any(m => changes.Contains(m.Key));
        var newInfo = infoChanged ? BuildInfo(s, doc.Info, changes) : null;
        var newProps = changes.CustomProperties is { } custom ? BuildUserProps(custom) : null;

        if (doc.Info is { } info)
        {
            if (newInfo is not null) edits.Add((info.Start, info.End, newInfo));
            if (newProps is not null)
            {
                if (doc.UserProps is { } up) edits.Add((up.Start, up.End, newProps));
                else edits.Add((info.End, info.End, newProps));
            }
        }
        else
        {
            var insertion = new StringBuilder();
            if (newInfo is not null && newInfo != "{\\info}") insertion.Append(newInfo);
            if (newProps is not null)
            {
                if (doc.UserProps is { } up) edits.Add((up.Start, up.End, newProps));
                else insertion.Append(newProps);
            }

            if (insertion.Length > 0) edits.Add((doc.InsertPosition, doc.InsertPosition, insertion.ToString()));
        }

        if (changes.TryGet(PropertyKeys.Application, out var app))
        {
            var text = app is string a && a.Length > 0 ? "{\\*\\generator " + RtfScanner.EncodeText(a) + ";}" : string.Empty;
            if (doc.Generator is { } gen) edits.Add((gen.Start, gen.End, text));
            else if (text.Length > 0) edits.Add((doc.InsertPosition, doc.InsertPosition, text));
        }

        var sb = new StringBuilder(s);
        foreach (var (start, end, text) in edits.OrderByDescending(e => e.Start).ThenByDescending(e => e.End))
        {
            sb.Remove(start, end - start);
            sb.Insert(start, text);
        }

        File.WriteAllBytes(targetPath, RtfScanner.Latin1.GetBytes(sb.ToString()));
    }

    private static string BuildInfo(string s, RtfScanner.Group? existing, MetadataChanges changes)
    {
        var sb = new StringBuilder("{\\info");
        var written = new HashSet<string>();

        if (existing is { } info)
        {
            foreach (var g in RtfScanner.ChildGroups(s, info.Start + 1, info.End - 1))
            {
                var effective = g.Destination == "upr" ? UnwrapUpr(s, g) ?? g : g;
                var key = KeyFor(effective.Destination);
                if (key is null || !changes.TryGet(key, out var value))
                {
                    sb.Append(s, g.Start, g.End - g.Start);
                    continue;
                }

                if (written.Add(key)) sb.Append(Render(key, effective.Destination!, value));
            }
        }

        foreach (var (key, value) in changes.Values)
        {
            if (written.Contains(key) || DestinationFor(key) is not { } dest) continue;
            sb.Append(Render(key, dest, value));
            written.Add(key);
        }

        sb.Append('}');
        return sb.ToString();
    }

    private static string? KeyFor(string? destination)
    {
        if (destination is null) return null;
        foreach (var m in TextMap) if (m.Destination == destination) return m.Key;
        foreach (var m in DateMap) if (m.Destination == destination) return m.Key;
        foreach (var m in NumberMap) if (m.Destination == destination) return m.Key;
        return null;
    }

    private static string? DestinationFor(string key)
    {
        foreach (var m in TextMap) if (m.Key == key) return m.Destination;
        foreach (var m in DateMap) if (m.Key == key) return m.Destination;
        foreach (var m in NumberMap) if (m.Key == key) return m.Destination;
        return null;
    }

    private static string Render(string key, string destination, object? value)
    {
        switch (value)
        {
            case null:
                return string.Empty;
            case DateTimeOffset dto:
                var local = dto.ToLocalTime();
                return string.Create(CultureInfo.InvariantCulture,
                    $"{{\\{destination}\\yr{local.Year}\\mo{local.Month}\\dy{local.Day}\\hr{local.Hour}\\min{local.Minute}\\sec{local.Second}}}");
            case long n:
                return string.Create(CultureInfo.InvariantCulture, $"{{\\{destination}{n}}}");
            default:
                var text = value.ToString() ?? string.Empty;
                return text.Length == 0 ? string.Empty : "{\\" + destination + " " + RtfScanner.EncodeText(text) + "}";
        }
    }

    private static string BuildUserProps(IReadOnlyList<CustomProperty> properties)
    {
        if (properties.Count == 0) return string.Empty;
        var sb = new StringBuilder("{\\*\\userprops ");
        foreach (var p in properties)
        {
            int type;
            string value;
            var valueDestination = "staticval";
            switch (p.Type)
            {
                case CustomPropertyType.Number:
                    var d = Convert.ToDouble(p.Value, CultureInfo.InvariantCulture);
                    type = Math.Abs(d % 1) < double.Epsilon && d is >= int.MinValue and <= int.MaxValue ? 3 : 5;
                    value = d.ToString(type == 3 ? "F0" : "R", CultureInfo.InvariantCulture);
                    break;
                case CustomPropertyType.Boolean:
                    type = 11;
                    value = p.Value is true ? "1" : "0";
                    break;
                case CustomPropertyType.Date:
                    type = 64;
                    value = (p.Value is DateTimeOffset dto ? dto : DateTimeOffset.Now).ToLocalTime().ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
                    break;
                case CustomPropertyType.Other when p.Raw is ValueTuple<int, string, bool> raw:
                    type = raw.Item1;
                    value = raw.Item2;
                    if (raw.Item3) valueDestination = "linkval";
                    break;
                default:
                    type = 30;
                    value = p.Value?.ToString() ?? string.Empty;
                    break;
            }

            sb.Append("{\\propname ").Append(RtfScanner.EncodeText(p.Name)).Append('}')
              .Append("\\proptype").Append(type.ToString(CultureInfo.InvariantCulture))
              .Append("{\\").Append(valueDestination).Append(' ').Append(RtfScanner.EncodeText(value)).Append('}');
        }

        sb.Append('}');
        return sb.ToString();
    }

    /// <summary>Locations of the interesting top-level groups of an RTF document.</summary>
    private sealed record RtfDocument(RtfScanner.Group? Info, RtfScanner.Group? UserProps, RtfScanner.Group? Generator, int InsertPosition, Encoding Encoding)
    {
        public static RtfDocument Parse(string s)
        {
            var rootStart = s.IndexOf("{\\rtf", StringComparison.Ordinal);
            if (rootStart < 0) throw new InvalidDataException("Not an RTF document.");
            var rootEnd = RtfScanner.FindGroupEnd(s, rootStart);
            var encoding = RtfScanner.DetectEncoding(s);

            // Position right after the \rtfN control word.
            var insert = RtfScanner.ReadControl(s, rootStart + 1, out _, out _);
            var headerOpen = true;
            RtfScanner.Group? info = null, userProps = null, generator = null;

            var i = insert;
            var end = Math.Max(insert, rootEnd - 1);
            while (i < end)
            {
                var c = s[i];
                if (c == '\\')
                {
                    var next = RtfScanner.ReadControl(s, i, out var word, out var param);
                    if (word == "bin" && param is > 0) next += param.Value;
                    i = next;
                    continue;
                }

                if (c == '{')
                {
                    var g = RtfScanner.ReadGroup(s, i);
                    switch (g.Destination)
                    {
                        case "info":
                            info ??= g;
                            headerOpen = false;
                            break;
                        case "userprops":
                            userProps ??= g;
                            break;
                        case "generator":
                            generator ??= g;
                            break;
                    }

                    if (headerOpen)
                    {
                        if (g.Destination is not null && HeaderDestinations.Contains(g.Destination)) insert = g.End;
                        else headerOpen = false;
                    }

                    i = g.End;
                    continue;
                }

                if (c is not ('\r' or '\n' or ' ' or '\t'))
                    headerOpen = false;
                i++;
            }

            return new RtfDocument(info, userProps, generator, insert, encoding);
        }
    }
}
