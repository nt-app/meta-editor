using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace MetaEditor.Core.Tests;

/// <summary>Builds small but structurally realistic PDF files for tests, independently of the code under test.</summary>
internal static class PdfFactory
{
    private const string Content = "0 0 m 100 100 l S";

    public static byte[] Classic(string info, string? xmp = null, string version = "1.4", bool junkPrefix = false)
    {
        var ms = new MemoryStream();
        if (junkPrefix) Ascii(ms, "JUNK BEFORE HEADER\n");
        var headerOffset = (int)ms.Position;
        Ascii(ms, $"%PDF-{version}\n%âãÏÓ\n");

        var offsets = new SortedDictionary<int, long>();
        void Obj(int num, string body)
        {
            offsets[num] = ms.Position;
            Ascii(ms, $"{num} 0 obj\n{body}\nendobj\n");
        }

        Obj(1, "<< /Type /Catalog /Pages 2 0 R" + (xmp is null ? "" : " /Metadata 6 0 R") + " >>");
        Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R >>");
        Obj(4, $"<< /Length {Content.Length} >>\nstream\n{Content}\nendstream");
        Obj(5, info);
        if (xmp is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(xmp);
            offsets[6] = ms.Position;
            Ascii(ms, $"6 0 obj\n<< /Type /Metadata /Subtype /XML /Length {bytes.Length} >>\nstream\n");
            ms.Write(bytes);
            Ascii(ms, "\nendstream\nendobj\n");
        }

        var size = offsets.Keys.Max() + 1;
        var xref = ms.Position;
        var sb = new StringBuilder();
        sb.Append($"xref\n0 {size}\n0000000000 65535 f\r\n");
        for (var n = 1; n < size; n++)
            sb.Append(offsets.TryGetValue(n, out var o) ? $"{o:D10} 00000 n\r\n" : "0000000000 00001 f\r\n");
        sb.Append($"trailer\n<< /Size {size} /Root 1 0 R /Info 5 0 R /ID [<00112233445566778899AABBCCDDEEFF> <00112233445566778899AABBCCDDEEFF>] >>\n");
        sb.Append($"startxref\n{xref}\n%%EOF\n");
        Ascii(ms, sb.ToString());
        _ = headerOffset;
        return ms.ToArray();
    }

    /// <summary>PDF 1.5 with a cross-reference stream (PNG predictor) and the catalog and Info dictionary inside an object stream.</summary>
    public static byte[] Compressed(string info)
    {
        var ms = new MemoryStream();
        Ascii(ms, "%PDF-1.5\n%âãÏÓ\n");
        var offsets = new SortedDictionary<int, long>();

        offsets[4] = ms.Position;
        Ascii(ms, $"4 0 obj\n<< /Length {Content.Length} >>\nstream\n{Content}\nendstream\nendobj\n");

        string[] packed =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R >>",
            info,
        ];
        int[] numbers = [1, 2, 3, 5];
        var body = new StringBuilder();
        var header = new StringBuilder();
        for (var i = 0; i < packed.Length; i++)
        {
            header.Append($"{numbers[i]} {body.Length} ");
            body.Append(packed[i]).Append('\n');
        }

        var headerText = header.ToString();
        var plain = Encoding.Latin1.GetBytes(headerText + body);
        var compressed = Deflate(plain);
        offsets[6] = ms.Position;
        Ascii(ms, $"6 0 obj\n<< /Type /ObjStm /N {packed.Length} /First {headerText.Length} /Filter /FlateDecode /Length {compressed.Length} >>\nstream\n");
        ms.Write(compressed);
        Ascii(ms, "\nendstream\nendobj\n");

        // Cross-reference stream, W [1 2 2], PNG Up predictor.
        var xrefOffset = ms.Position;
        var rows = new List<byte[]>
        {
            Row(0, 0, 65535),
            Row(2, 6, 0),
            Row(2, 6, 1),
            Row(2, 6, 2),
            Row(1, offsets[4], 0),
            Row(2, 6, 3),
            Row(1, offsets[6], 0),
            Row(1, xrefOffset, 0),
        };
        var predicted = new List<byte>();
        var previous = new byte[5];
        foreach (var row in rows)
        {
            predicted.Add(2);
            for (var i = 0; i < 5; i++) predicted.Add((byte)(row[i] - previous[i]));
            previous = row;
        }

        var xrefData = Deflate(predicted.ToArray());
        Ascii(ms, $"7 0 obj\n<< /Type /XRef /Size 8 /W [1 2 2] /Root 1 0 R /Info 5 0 R /ID [<A1A2A3A4A5A6A7A8A9AAABACADAEAFB0> <A1A2A3A4A5A6A7A8A9AAABACADAEAFB0>] " +
                  $"/Filter /FlateDecode /DecodeParms << /Predictor 12 /Columns 5 >> /Length {xrefData.Length} >>\nstream\n");
        ms.Write(xrefData);
        Ascii(ms, $"\nendstream\nendobj\nstartxref\n{xrefOffset}\n%%EOF\n");
        return ms.ToArray();

        static byte[] Row(int type, long f2, int f3) => [(byte)type, (byte)(f2 >> 8), (byte)f2, (byte)(f3 >> 8), (byte)f3];
    }

    public static string Xmp(string title, string creatorTool = "Test Writer") =>
        "<?xpacket begin=\"﻿\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>\n" +
        "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
        "<rdf:Description rdf:about=\"\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\" " +
        $"xmlns:pdf=\"http://ns.adobe.com/pdf/1.3/\" xmp:CreatorTool=\"{creatorTool}\" xmp:MetadataDate=\"2020-01-01T00:00:00Z\">" +
        $"<dc:title><rdf:Alt><rdf:li xml:lang=\"x-default\">{title}</rdf:li></rdf:Alt></dc:title>" +
        "<dc:creator><rdf:Seq><rdf:li>Alice Original</rdf:li></rdf:Seq></dc:creator>" +
        "<pdf:Producer>Test Producer</pdf:Producer>" +
        "</rdf:Description></rdf:RDF></x:xmpmeta>\n<?xpacket end=\"w\"?>";

    private static byte[] Deflate(byte[] data)
    {
        var output = new MemoryStream();
        using (var z = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true)) z.Write(data);
        return output.ToArray();
    }

    private static void Ascii(Stream s, string text) => s.Write(Encoding.Latin1.GetBytes(text));

    public static string D(DateTimeOffset value) =>
        value.ToString("'D:'yyyyMMddHHmmss", CultureInfo.InvariantCulture) + (value.Offset == TimeSpan.Zero ? "Z" : value.ToString("zzz", CultureInfo.InvariantCulture).Replace(":", "'") + "'");
}
