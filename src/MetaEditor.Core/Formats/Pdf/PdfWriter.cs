using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MetaEditor.Core.Formats.Pdf;

/// <summary>Writes modified PDF files, either as an incremental update or as a complete, compacted rewrite.</summary>
internal static class PdfWriter
{
    private const int ObjectsPerStream = 200;

    /// <summary>
    /// Appends an incremental update containing <paramref name="objects"/> to the original bytes.
    /// Earlier revisions stay intact, so existing signatures keep validating the content they signed.
    /// </summary>
    public static void WriteIncremental(PdfFile file, Stream output, IReadOnlyDictionary<int, (int Gen, PdfObject Obj)> objects, PdfReference? infoRef)
    {
        output.Write(file.Data);
        if (file.Data.Length > 0 && file.Data[^1] is not ((byte)'\n' or (byte)'\r'))
            PdfSerializer.WriteAscii(output, "\n");

        long Offset() => output.Position - (file.OffsetsRelativeToHeader ? file.HeaderOffset : 0);

        var entries = new SortedDictionary<int, XrefEntry>();
        foreach (var (num, (gen, obj)) in objects.OrderBy(o => o.Key))
        {
            entries[num] = new XrefEntry(XrefEntryType.Normal, Offset(), gen);
            PdfSerializer.WriteIndirect(output, num, gen, obj, file.Security?.ForObject(num, gen));
        }

        var size = Math.Max(file.Size, entries.Count == 0 ? 0 : entries.Keys.Max() + 1);
        var trailer = BuildTrailer(file, infoRef);
        if (file.StartXref >= 0) trailer["Prev"] = new PdfInteger(file.StartXref);

        long xrefOffset;
        if (file.LastSectionIsStream)
        {
            var xrefNum = size++;
            xrefOffset = Offset();
            entries[xrefNum] = new XrefEntry(XrefEntryType.Normal, xrefOffset, 0);
            trailer["Size"] = new PdfInteger(size);
            WriteXrefStream(output, xrefNum, trailer, entries, includeFreeHead: false);
        }
        else
        {
            xrefOffset = Offset();
            trailer["Size"] = new PdfInteger(size);
            WriteXrefTable(output, entries, size, full: false);
            PdfSerializer.WriteAscii(output, "trailer\n");
            PdfSerializer.Write(output, trailer, null);
            PdfSerializer.WriteAscii(output, "\n");
        }

        PdfSerializer.WriteAscii(output, string.Create(CultureInfo.InvariantCulture, $"startxref\n{xrefOffset}\n%%EOF\n"));
    }

    /// <summary>
    /// Writes a new file containing only the objects reachable from the trailer. Previous revisions,
    /// replaced metadata and unused objects are dropped, so old values do not survive inside the file.
    /// </summary>
    public static void WriteRewrite(PdfFile file, Stream output, IReadOnlyDictionary<int, (int Gen, PdfObject Obj)> objects, PdfReference? infoRef)
    {
        var trailer = BuildTrailer(file, infoRef);
        var reachable = CollectReachable(file, objects, trailer);

        var version = file.HeaderVersion.Length > 0 ? file.HeaderVersion : "1.4";
        PdfSerializer.WriteAscii(output, $"%PDF-{version}\n");
        output.Write([(byte)'%', 0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n']);

        var entries = new SortedDictionary<int, XrefEntry>();
        var packed = new List<(int Num, PdfObject Obj)>();
        var useObjectStreams = file.UsesObjectStreams;

        foreach (var num in reachable.Order())
        {
            if (objects.TryGetValue(num, out var replacement))
            {
                entries[num] = new XrefEntry(XrefEntryType.Normal, output.Position, replacement.Gen);
                PdfSerializer.WriteIndirect(output, num, replacement.Gen, replacement.Obj, file.Security?.ForObject(num, replacement.Gen));
                continue;
            }

            var entry = file.Xref[num];
            if (entry.Type == XrefEntryType.Normal)
            {
                var obj = file.GetObject(num);
                var span = file.GetSpan(num);
                entries[num] = new XrefEntry(XrefEntryType.Normal, output.Position, entry.Generation);
                if (span is { Clean: true } s)
                {
                    output.Write(file.Data, s.Start, s.End - s.Start);
                    PdfSerializer.WriteAscii(output, "\n");
                }
                else
                {
                    var encryptor = num == file.EncryptObjectNumber ? null : file.Security?.ForObject(num, entry.Generation);
                    PdfSerializer.WriteIndirect(output, num, entry.Generation, obj ?? PdfNull.Instance, encryptor);
                }
            }
            else
            {
                var obj = file.GetObject(num) ?? PdfNull.Instance;
                if (useObjectStreams)
                {
                    packed.Add((num, obj));
                }
                else
                {
                    entries[num] = new XrefEntry(XrefEntryType.Normal, output.Position, 0);
                    PdfSerializer.WriteIndirect(output, num, 0, obj, file.Security?.ForObject(num, 0));
                }
            }
        }

        var size = Math.Max(reachable.Count == 0 ? 1 : reachable.Max() + 1, 1);
        if (packed.Count > 0)
        {
            foreach (var chunk in packed.Chunk(ObjectsPerStream))
            {
                var stmNum = size++;
                var stream = BuildObjectStream(chunk);
                entries[stmNum] = new XrefEntry(XrefEntryType.Normal, output.Position, 0);
                PdfSerializer.WriteIndirect(output, stmNum, 0, stream, file.Security?.ForObject(stmNum, 0));
                for (var i = 0; i < chunk.Length; i++)
                    entries[chunk[i].Num] = new XrefEntry(XrefEntryType.Compressed, stmNum, i);
            }
        }

        long xrefOffset;
        if (packed.Count > 0)
        {
            var xrefNum = size++;
            xrefOffset = output.Position;
            entries[xrefNum] = new XrefEntry(XrefEntryType.Normal, xrefOffset, 0);
            trailer["Size"] = new PdfInteger(size);
            WriteXrefStream(output, xrefNum, trailer, entries, includeFreeHead: true, size);
        }
        else
        {
            xrefOffset = output.Position;
            trailer["Size"] = new PdfInteger(size);
            WriteXrefTable(output, entries, size, full: true);
            PdfSerializer.WriteAscii(output, "trailer\n");
            PdfSerializer.Write(output, trailer, null);
            PdfSerializer.WriteAscii(output, "\n");
        }

        PdfSerializer.WriteAscii(output, string.Create(CultureInfo.InvariantCulture, $"startxref\n{xrefOffset}\n%%EOF\n"));
    }

    private static PdfDictionary BuildTrailer(PdfFile file, PdfReference? infoRef)
    {
        var trailer = new PdfDictionary();
        trailer["Root"] = file.Trailer["Root"];
        if (infoRef is not null) trailer["Info"] = infoRef;
        if (file.Trailer["Encrypt"] is { } encrypt and not PdfNull) trailer["Encrypt"] = encrypt;

        var id0 = (file.Resolve(file.Trailer["ID"]) as PdfArray)?.Items.FirstOrDefault() as PdfString;
        var id1 = new PdfString(RandomNumberGenerator.GetBytes(16), isHex: true);
        trailer["ID"] = new PdfArray([id0 is null ? new PdfString(id1.Bytes, isHex: true) : new PdfString(id0.Bytes, isHex: true), id1]);
        return trailer;
    }

    private static HashSet<int> CollectReachable(PdfFile file, IReadOnlyDictionary<int, (int Gen, PdfObject Obj)> objects, PdfDictionary trailer)
    {
        var reachable = new HashSet<int>();
        var stack = new Stack<PdfObject>();
        stack.Push(trailer);
        while (stack.Count > 0)
        {
            switch (stack.Pop())
            {
                case PdfReference r:
                    if (reachable.Contains(r.Number)) break;
                    PdfObject? target = objects.TryGetValue(r.Number, out var replacement) ? replacement.Obj : file.GetObject(r.Number);
                    if (target is null) break;
                    reachable.Add(r.Number);
                    stack.Push(target);
                    break;
                case PdfArray a:
                    foreach (var item in a.Items) stack.Push(item);
                    break;
                case PdfDictionary d:
                    foreach (var (_, value) in d.Entries) stack.Push(value);
                    break;
                case PdfStream s:
                    stack.Push(s.Dictionary);
                    break;
            }
        }

        return reachable;
    }

    private static PdfStream BuildObjectStream(IReadOnlyList<(int Num, PdfObject Obj)> chunk)
    {
        var body = new MemoryStream();
        var header = new StringBuilder();
        foreach (var (num, obj) in chunk)
        {
            header.Append(num.ToString(CultureInfo.InvariantCulture)).Append(' ')
                  .Append(body.Position.ToString(CultureInfo.InvariantCulture)).Append(' ');
            PdfSerializer.Write(body, obj, null);
            PdfSerializer.WriteAscii(body, "\n");
        }

        var headerBytes = Encoding.ASCII.GetBytes(header.ToString().TrimEnd() + "\n");
        var plain = new byte[headerBytes.Length + body.Length];
        headerBytes.CopyTo(plain, 0);
        body.ToArray().CopyTo(plain, headerBytes.Length);

        var dict = new PdfDictionary
        {
            ["Type"] = new PdfName("ObjStm"),
            ["N"] = new PdfInteger(chunk.Count),
            ["First"] = new PdfInteger(headerBytes.Length),
            ["Filter"] = new PdfName("FlateDecode"),
        };
        return new PdfStream(dict, PdfFilters.Deflate(plain));
    }

    private static void WriteXrefTable(Stream output, SortedDictionary<int, XrefEntry> entries, int size, bool full)
    {
        PdfSerializer.WriteAscii(output, "xref\n");
        if (full)
        {
            // One subsection covering every object, with a linked list of free entries.
            var free = Enumerable.Range(1, Math.Max(0, size - 1)).Where(n => !entries.ContainsKey(n)).ToList();
            PdfSerializer.WriteAscii(output, string.Create(CultureInfo.InvariantCulture, $"0 {size}\n"));
            var sb = new StringBuilder(size * 20);
            sb.Append(CultureInfo.InvariantCulture, $"{(free.Count > 0 ? free[0] : 0):D10} 65535 f\r\n");
            var freeIndex = 0;
            for (var n = 1; n < size; n++)
            {
                if (entries.TryGetValue(n, out var e))
                {
                    sb.Append(CultureInfo.InvariantCulture, $"{e.Offset:D10} {e.Generation:D5} n\r\n");
                }
                else
                {
                    freeIndex++;
                    var next = freeIndex < free.Count ? free[freeIndex] : 0;
                    sb.Append(CultureInfo.InvariantCulture, $"{next:D10} 00001 f\r\n");
                }
            }

            PdfSerializer.WriteAscii(output, sb.ToString());
            return;
        }

        // Like Acrobat, start every update section with the head of the free list (object 0).
        // Some readers expect each table to be zero-indexed.
        if (!entries.ContainsKey(0))
            PdfSerializer.WriteAscii(output, "0 1\n0000000000 65535 f\r\n");

        foreach (var run in Runs(entries.Keys))
        {
            var sb = new StringBuilder();
            sb.Append(CultureInfo.InvariantCulture, $"{run.Start} {run.Count}\n");
            for (var n = run.Start; n < run.Start + run.Count; n++)
            {
                var e = entries[n];
                sb.Append(CultureInfo.InvariantCulture, $"{e.Offset:D10} {e.Generation:D5} n\r\n");
            }

            PdfSerializer.WriteAscii(output, sb.ToString());
        }
    }

    private static void WriteXrefStream(Stream output, int number, PdfDictionary trailer, SortedDictionary<int, XrefEntry> entries,
        bool includeFreeHead, int size = 0)
    {
        var maxOffset = entries.Values.Select(e => e.Offset).DefaultIfEmpty(0).Max();
        var w2 = maxOffset <= 0xFFFFFF ? 3 : maxOffset <= 0xFFFFFFFFL ? 4 : 8;
        var maxThird = entries.Values.Select(e => e.Generation).DefaultIfEmpty(0).Max();
        var w3 = maxThird <= 0xFF ? 1 : 2;
        int[] w = [1, w2, w3];

        var rows = new List<(int Num, int Type, long F2, int F3)>();
        IEnumerable<(int Start, int Count)> runs;
        if (includeFreeHead)
        {
            w[2] = 2;
            for (var n = 0; n < size; n++)
            {
                if (entries.TryGetValue(n, out var e))
                    rows.Add((n, e.Type == XrefEntryType.Compressed ? 2 : 1, e.Offset, e.Generation));
                else
                    rows.Add((n, 0, 0, n == 0 ? 0xFFFF : 0));
            }

            runs = [(0, size)];
        }
        else
        {
            foreach (var (n, e) in entries)
                rows.Add((n, e.Type == XrefEntryType.Compressed ? 2 : 1, e.Offset, e.Generation));
            runs = Runs(entries.Keys).ToList();
        }

        var data = new byte[rows.Count * (w[0] + w[1] + w[2])];
        var p = 0;
        foreach (var (_, type, f2, f3) in rows)
        {
            WriteBig(data, ref p, type, w[0]);
            WriteBig(data, ref p, f2, w[1]);
            WriteBig(data, ref p, f3, w[2]);
        }

        var dict = trailer.Clone();
        dict["Type"] = new PdfName("XRef");
        dict["W"] = new PdfArray(w.Select(x => (PdfObject)new PdfInteger(x)));
        dict["Index"] = new PdfArray(runs.SelectMany(r => new PdfObject[] { new PdfInteger(r.Start), new PdfInteger(r.Count) }));
        dict["Filter"] = new PdfName("FlateDecode");
        var stream = new PdfStream(dict, PdfFilters.Deflate(data));
        PdfSerializer.WriteIndirect(output, number, 0, stream, null);
    }

    private static void WriteBig(byte[] data, ref int p, long value, int width)
    {
        for (var i = width - 1; i >= 0; i--)
            data[p++] = (byte)(value >> (8 * i));
    }

    private static IEnumerable<(int Start, int Count)> Runs(IEnumerable<int> sortedNumbers)
    {
        int? start = null;
        var previous = 0;
        var count = 0;
        foreach (var n in sortedNumbers)
        {
            if (start is null)
            {
                start = n;
                count = 1;
            }
            else if (n == previous + 1)
            {
                count++;
            }
            else
            {
                yield return (start.Value, count);
                start = n;
                count = 1;
            }

            previous = n;
        }

        if (start is not null) yield return (start.Value, count);
    }
}
