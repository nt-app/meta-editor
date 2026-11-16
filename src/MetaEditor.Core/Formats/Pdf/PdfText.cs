using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MetaEditor.Core.Formats.Pdf;

/// <summary>PDF text strings (PDFDocEncoding, UTF-16BE, UTF-8) and dates.</summary>
internal static partial class PdfText
{
    // PDFDocEncoding differs from Latin-1 in 0x18–0x1F and 0x80–0xAD.
    private static readonly char[] DocEncoding = BuildDocEncoding();

    private static char[] BuildDocEncoding()
    {
        var map = new char[256];
        for (var i = 0; i < 256; i++) map[i] = (char)i;
        char[] low = ['˘', 'ˇ', 'ˆ', '˙', '˝', '˛', '˚', '˜'];
        for (var i = 0; i < low.Length; i++) map[0x18 + i] = low[i];
        char[] high =
        [
            '•', '†', '‡', '…', '—', '–', 'ƒ', '⁄', '‹', '›', '−', '‰',
            '„', '“', '”', '‘', '’', '‚', '™', 'ﬁ', 'ﬂ', 'Ł', 'Œ', 'Š',
            'Ÿ', 'Ž', 'ı', 'ł', 'œ', 'š', 'ž', '�', '€',
        ];
        for (var i = 0; i < high.Length; i++) map[0x80 + i] = high[i];
        map[0x7F] = '�';
        map[0xAD] = '�';
        return map;
    }

    public static string Decode(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return StripLanguageEscapes(Encoding.BigEndianUnicode.GetString(bytes, 2, (bytes.Length - 2) & ~1));
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, (bytes.Length - 2) & ~1);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);

        var chars = new char[bytes.Length];
        for (var i = 0; i < bytes.Length; i++) chars[i] = DocEncoding[bytes[i]];
        return new string(chars);
    }

    /// <summary>Removes language tag escape sequences (U+001B ... U+001B) used in UTF-16 text strings.</summary>
    private static string StripLanguageEscapes(string text)
    {
        var start = text.IndexOf('\u001B');
        if (start < 0) return text;
        var sb = new StringBuilder(text.Length);
        var inEscape = false;
        foreach (var ch in text)
        {
            if (ch == '\u001B')
            {
                inEscape = !inEscape;
                continue;
            }

            if (!inEscape) sb.Append(ch);
        }

        return sb.ToString();
    }

    /// <summary>Encodes text as PDFDocEncoding when possible, otherwise as UTF-16BE with a byte order mark.</summary>
    public static byte[] Encode(string text)
    {
        var bytes = new byte[text.Length];
        for (var i = 0; i < text.Length; i++)
        {
            var index = Array.IndexOf(DocEncoding, text[i]);
            if (index < 0 || text[i] == '�')
                return [0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes(text)];
            bytes[i] = (byte)index;
        }

        return bytes;
    }

    [GeneratedRegex(@"^\s*(?:D\s*:)?\s*(?<y>\d{4})(?<mo>\d{2})?(?<d>\d{2})?(?<h>\d{2})?(?<mi>\d{2})?(?<s>\d{2})?(?:\.\d+)?\s*(?<tz>[Zz+\-])?\s*(?<th>\d{1,2})?'?\s*(?<tm>\d{2})?'?")]
    private static partial Regex DatePattern();

    public static DateTimeOffset? ParseDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = DatePattern().Match(text);
        if (!m.Success) return TryLooseDate(text);

        static int Part(Group g, int fallback) => g.Success ? int.Parse(g.Value, CultureInfo.InvariantCulture) : fallback;

        try
        {
            var year = Part(m.Groups["y"], 1);
            var month = Math.Clamp(Part(m.Groups["mo"], 1), 1, 12);
            var day = Math.Clamp(Part(m.Groups["d"], 1), 1, DateTime.DaysInMonth(year, month));
            var hour = Math.Clamp(Part(m.Groups["h"], 0), 0, 23);
            var minute = Math.Clamp(Part(m.Groups["mi"], 0), 0, 59);
            var second = Math.Clamp(Part(m.Groups["s"], 0), 0, 59);
            var offset = TimeSpan.Zero;
            var tz = m.Groups["tz"];
            if (tz.Success && tz.Value is "+" or "-")
            {
                var oh = Math.Clamp(Part(m.Groups["th"], 0), 0, 14);
                var om = Math.Clamp(Part(m.Groups["tm"], 0), 0, 59);
                offset = new TimeSpan(oh, om, 0);
                if (tz.Value == "-") offset = -offset;
            }
            else if (!tz.Success)
            {
                // No time zone: interpret as local time.
                var local = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Local);
                return new DateTimeOffset(local);
            }

            return new DateTimeOffset(year, month, day, hour, minute, second, offset);
        }
        catch (ArgumentException)
        {
            return TryLooseDate(text);
        }
    }

    private static DateTimeOffset? TryLooseDate(string text) =>
        DateTimeOffset.TryParse(text.Replace("D:", string.Empty, StringComparison.Ordinal), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeLocal, out var dto)
            ? dto
            : null;

    public static string FormatDate(DateTimeOffset value)
    {
        var offset = value.Offset;
        var sign = offset < TimeSpan.Zero ? '-' : '+';
        var abs = offset.Duration();
        return string.Create(CultureInfo.InvariantCulture,
            $"D:{value:yyyyMMddHHmmss}{(offset == TimeSpan.Zero ? "Z" : $"{sign}{abs.Hours:00}'{abs.Minutes:00}'")}");
    }

    /// <summary>ISO 8601 form used in XMP.</summary>
    public static string FormatXmpDate(DateTimeOffset value) =>
        value.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) +
        (value.Offset == TimeSpan.Zero ? "Z" : value.ToString("zzz", CultureInfo.InvariantCulture));
}
