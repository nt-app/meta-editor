using System.Text;

namespace MetaEditor.Core.Formats.Text;

/// <summary>
/// Plain text and any other file without embedded metadata. Only facts are reported; editing happens on the
/// file system level.
/// </summary>
internal sealed class TextHandler : IFormatHandler
{
    private static readonly HashSet<string> TextExtensions =
    [
        "txt", "text", "md", "markdown", "csv", "tsv", "log", "ini", "cfg", "conf", "json", "xml", "yaml", "yml",
        "html", "htm", "css", "js", "ts", "cs", "py", "sql", "srt", "vtt", "tex", "nfo", "rst", "toml", "bat", "ps1", "sh",
    ];

    private const long FullScanLimit = 64 * 1024 * 1024;

    public bool CanHandle(FileProbe probe) => true;

    public MetadataBuilder Read(FileProbe probe)
    {
        var isText = TextExtensions.Contains(probe.Extension) || LooksLikeText(probe.Head);
        var badge = probe.Extension is { Length: > 0 and <= 5 } ? probe.Extension.ToUpperInvariant() : isText ? "TXT" : "FILE";
        var builder = new MetadataBuilder(new FormatInfo(isText ? "text" : "file", badge, isText ? FormatFamily.Text : FormatFamily.Other));
        builder.Notices.Add(new DocumentNotice(NoticeCodes.NoDocumentMetadata, NoticeSeverity.Info));
        if (!isText) return builder;

        var (encoding, bomLength) = DetectEncoding(probe.Head);
        builder.Fact(FactKeys.Encoding, encoding);

        if (probe.Length <= FullScanLimit)
        {
            long crlf = 0, lf = 0, cr = 0, lines = 0;
            var last = -1;
            using var fs = new FileStream(probe.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[64 * 1024];
            var previousCr = false;
            int n;
            var utf16 = encoding.StartsWith("UTF-16", StringComparison.Ordinal);
            var step = utf16 ? 2 : 1;
            var bigEndian = encoding == "UTF-16 BE";
            var skip = bomLength;
            while ((n = fs.Read(buffer, 0, buffer.Length)) > 0)
            {
                for (var i = skip; i + step - 1 < n; i += step)
                {
                    int c = utf16 ? (bigEndian ? buffer[i] << 8 | buffer[i + 1] : buffer[i + 1] << 8 | buffer[i]) : buffer[i];
                    if (c == '\n')
                    {
                        if (previousCr)
                        {
                            crlf++;
                            cr--;
                        }
                        else
                        {
                            lf++;
                            lines++;
                        }

                        previousCr = false;
                    }
                    else if (c == '\r')
                    {
                        cr++;
                        lines++;
                        previousCr = true;
                    }
                    else previousCr = false;

                    last = c;
                }

                skip = 0;
            }

            // A final line without a trailing line break still counts as a line.
            if (last >= 0 && last is not ('\n' or '\r')) lines++;

            var endings = new List<string>();
            if (crlf > 0) endings.Add("CRLF");
            if (lf > 0) endings.Add("LF");
            if (cr > 0) endings.Add("CR");
            builder.Fact(FactKeys.LineEndings, endings.Count == 0 ? null : string.Join(" + ", endings));
            builder.Fact(FactKeys.Lines, lines);
        }

        return builder;
    }

    private static bool LooksLikeText(byte[] head)
    {
        if (head.Length == 0) return true;
        if (head.Length >= 2 && (head[0] == 0xFF && head[1] == 0xFE || head[0] == 0xFE && head[1] == 0xFF)) return true;
        var control = 0;
        foreach (var b in head)
        {
            if (b == 0) return false;
            if (b < 0x09 || b is > 0x0D and < 0x20) control++;
        }

        return control * 100 < head.Length;
    }

    private static (string Name, int BomLength) DetectEncoding(byte[] head)
    {
        if (head.Length >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF) return ("UTF-8 BOM", 3);
        if (head.Length >= 2 && head[0] == 0xFF && head[1] == 0xFE) return ("UTF-16 LE", 2);
        if (head.Length >= 2 && head[0] == 0xFE && head[1] == 0xFF) return ("UTF-16 BE", 2);
        if (head.All(b => b < 0x80)) return ("ASCII", 0);
        try
        {
            // The head may end in the middle of a multi-byte sequence; ignore the last few bytes.
            var strict = new UTF8Encoding(false, throwOnInvalidBytes: true);
            strict.GetCharCount(head, 0, Math.Max(0, head.Length - 4));
            return ("UTF-8", 0);
        }
        catch (DecoderFallbackException)
        {
            return ("ANSI", 0);
        }
    }

    public void Write(string sourcePath, string targetPath, DocumentMetadata original, MetadataChanges changes,
        SaveOptions options, List<DocumentNotice> notices) =>
        throw new NotSupportedException("This file type has no embedded metadata.");
}
