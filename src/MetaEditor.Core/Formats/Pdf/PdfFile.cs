using System.Text;

namespace MetaEditor.Core.Formats.Pdf;

internal enum XrefEntryType : byte
{
    Free,
    Normal,
    Compressed,
}

/// <param name="Offset">Byte offset for normal objects, object stream number for compressed ones.</param>
/// <param name="Generation">Generation for normal objects, index within the object stream for compressed ones.</param>
internal readonly record struct XrefEntry(XrefEntryType Type, long Offset, int Generation);

/// <summary>Byte range of a top-level indirect object, used to copy it verbatim when rewriting.</summary>
internal readonly record struct ObjectSpan(int Start, int End, bool Clean);

/// <summary>A parsed PDF file: cross-reference data, trailer and lazily loaded objects.</summary>
internal sealed class PdfFile
{
    private readonly Dictionary<int, PdfObject> _cache = [];
    private readonly Dictionary<int, ObjectSpan> _spans = [];
    private readonly Dictionary<int, ObjectStreamData?> _objectStreams = [];
    private readonly HashSet<int> _loading = [];
    private Dictionary<int, int>? _scanIndex;

    private sealed record ObjectStreamData(byte[] Data, int First, List<(int Number, int Offset)> Index);

    private PdfFile(byte[] data) => Data = data;

    public byte[] Data { get; }

    /// <summary>Position of "%PDF-" in the file (non-zero when the file has leading junk).</summary>
    public int HeaderOffset { get; private set; }

    public string HeaderVersion { get; private set; } = "1.4";

    public Dictionary<int, XrefEntry> Xref { get; } = [];

    public PdfDictionary Trailer { get; private set; } = new();

    /// <summary>The offset written after "startxref" (to be used as /Prev of an incremental update).</summary>
    public long StartXref { get; private set; }

    /// <summary>True when xref offsets in this file are relative to the %PDF header rather than the start of the file.</summary>
    public bool OffsetsRelativeToHeader { get; private set; }

    public bool LastSectionIsStream { get; private set; }

    public int XrefSectionCount { get; private set; }

    public bool UsesObjectStreams { get; private set; }

    public bool WasReconstructed { get; private set; }

    public PdfSecurity? Security { get; private set; }

    public int? EncryptObjectNumber { get; private set; }

    /// <summary>Highest object number in use plus one.</summary>
    public int Size { get; private set; }

    public static PdfFile Load(byte[] data, string password = "")
    {
        var file = new PdfFile(data);
        var header = PdfParser.IndexOf(data, "%PDF-"u8, 0, Math.Min(data.Length, 1024));
        if (header < 0) throw new InvalidDataException("Not a PDF file.");
        file.HeaderOffset = header;
        var versionEnd = header + 5;
        while (versionEnd < data.Length && versionEnd < header + 12 && (char.IsAsciiDigit((char)data[versionEnd]) || data[versionEnd] == '.')) versionEnd++;
        file.HeaderVersion = Encoding.ASCII.GetString(data, header + 5, versionEnd - header - 5);

        try
        {
            file.ReadXrefChain();
            file.InitSecurity(password);
            if (file.Catalog is not { } catalog || catalog["Pages"] is null)
                throw new InvalidDataException("Catalog not found.");
        }
        catch (Exception e) when (e is InvalidDataException or IndexOutOfRangeException or ArgumentException or OverflowException)
        {
            file.Reconstruct(password);
        }

        file.Size = Math.Max(
            file.Trailer["Size"] is PdfInteger s ? (int)Math.Min(s.Value, int.MaxValue) : 0,
            file.Xref.Count == 0 ? 1 : file.Xref.Keys.Max() + 1);
        file.UsesObjectStreams = file.Xref.Values.Any(e => e.Type == XrefEntryType.Compressed);
        return file;
    }

    private void InitSecurity(string password)
    {
        Security = null;
        EncryptObjectNumber = null;
        var encryptRef = Trailer["Encrypt"];
        if (encryptRef is null || encryptRef is PdfNull) return;
        if (encryptRef is PdfReference r) EncryptObjectNumber = r.Number;
        var encrypt = Resolve(encryptRef) as PdfDictionary ?? throw new InvalidDataException("Invalid encryption dictionary.");
        var id0 = (Resolve(Trailer["ID"]) as PdfArray)?.Items.FirstOrDefault() is PdfString idString ? idString.Bytes : [];
        Security = PdfSecurity.Open(encrypt, id0, password, Resolve);

        // Objects loaded before security was known (the catalog check) must be decrypted again.
        _cache.Clear();
        _objectStreams.Clear();
    }

    // ---- Cross-reference loading ---------------------------------------------------------------

    private void ReadXrefChain()
    {
        var startxref = PdfParser.LastIndexOf(Data, "startxref"u8, Math.Max(0, Data.Length - 4096), Data.Length);
        if (startxref < 0) startxref = PdfParser.LastIndexOf(Data, "startxref"u8, 0, Data.Length);
        if (startxref < 0) throw new InvalidDataException("startxref not found.");
        var parser = new PdfParser(Data, startxref + 9);
        var token = parser.Next();
        if (token.Kind != TokenKind.Integer) throw new InvalidDataException("Invalid startxref.");
        StartXref = token.Integer;

        var visited = new HashSet<long>();
        long? offset = StartXref;
        var first = true;
        while (offset is { } off && visited.Add(off))
        {
            var pos = LocateXrefSection(off);
            if (pos < 0)
            {
                if (first) throw new InvalidDataException("Cross-reference section not found.");
                break;
            }

            var section = new Dictionary<int, XrefEntry>();
            PdfDictionary trailer;
            bool isStream;
            var tableEntries = 0;
            parser.Position = pos;
            if (parser.Peek().IsKeyword("xref"))
            {
                parser.Next();
                trailer = ReadXrefTable(parser, section);
                tableEntries = section.Count;
                isStream = false;
                if (Resolve(trailer["XRefStm"]) is PdfInteger xrefStm && visited.Add(xrefStm.Value))
                {
                    var streamPos = LocateXrefSection(xrefStm.Value);
                    if (streamPos >= 0)
                    {
                        var streamEntries = new Dictionary<int, XrefEntry>();
                        ReadXrefStream(streamPos, streamEntries);
                        foreach (var (num, entry) in streamEntries)
                            if (!section.TryGetValue(num, out var existing) || existing.Type == XrefEntryType.Free)
                                section[num] = entry;
                    }
                }
            }
            else
            {
                trailer = ReadXrefStream(pos, section);
                isStream = true;
            }

            if (first)
            {
                Trailer = trailer.Clone();
                LastSectionIsStream = isStream;
                if (OffsetsRelativeToHeader is false && pos != off) OffsetsRelativeToHeader = pos == off + HeaderOffset && HeaderOffset > 0;
                first = false;
            }
            else
            {
                foreach (var key in new[] { "Root", "Info", "Encrypt", "ID" })
                    if (Trailer[key] is null && trailer[key] is { } value) Trailer[key] = value;
            }

            foreach (var (num, entry) in section)
                Xref.TryAdd(num, entry);

            // Word writes an empty "xref 0 0" section in front of a hybrid table; it is not a revision.
            if (isStream || tableEntries > 0) XrefSectionCount++;
            offset = Resolve(trailer["Prev"]) is PdfInteger prev ? prev.Value : null;
        }

        foreach (var key in new[] { "Prev", "XRefStm", "Type", "W", "Index", "Filter", "DecodeParms", "Length", "DL" })
            Trailer.Remove(key);
    }

    private int LocateXrefSection(long offset)
    {
        foreach (var candidate in new[] { offset, offset + HeaderOffset })
        {
            if (candidate < 0 || candidate >= Data.Length) continue;
            var parser = new PdfParser(Data, (int)candidate);
            var t = parser.Next();
            if (t.IsKeyword("xref")) return (int)candidate;
            if (t.Kind == TokenKind.Integer && parser.Next().Kind == TokenKind.Integer && parser.Next().IsKeyword("obj"))
                return (int)candidate;
        }

        // Search a small window: some writers are off by a few bytes.
        var from = (int)Math.Clamp(offset - 64, 0, Data.Length);
        var to = (int)Math.Clamp(offset + 64, 0, Data.Length);
        var idx = PdfParser.IndexOf(Data, "xref"u8, from, to);
        return idx;
    }

    private PdfDictionary ReadXrefTable(PdfParser parser, Dictionary<int, XrefEntry> section)
    {
        while (true)
        {
            var t = parser.Next();
            if (t.IsKeyword("trailer"))
            {
                return parser.ParseObject() as PdfDictionary ?? throw new InvalidDataException("Invalid trailer.");
            }

            if (t.Kind != TokenKind.Integer) throw new InvalidDataException("Invalid cross-reference table.");
            var countToken = parser.Next();
            if (countToken.Kind != TokenKind.Integer) throw new InvalidDataException("Invalid cross-reference subsection.");
            var start = (int)t.Integer;
            var count = (int)countToken.Integer;
            for (var i = 0; i < count; i++)
            {
                var offsetToken = parser.Next();
                var genToken = parser.Next();
                var typeToken = parser.Next();
                if (offsetToken.Kind != TokenKind.Integer || genToken.Kind != TokenKind.Integer || typeToken.Kind != TokenKind.Keyword)
                    throw new InvalidDataException("Invalid cross-reference entry.");
                var num = start + i;
                var type = typeToken.Text == "n" ? XrefEntryType.Normal : XrefEntryType.Free;
                if (type == XrefEntryType.Normal && offsetToken.Integer == 0) type = XrefEntryType.Free;
                section.TryAdd(num, new XrefEntry(type, offsetToken.Integer, (int)genToken.Integer));
            }
        }
    }

    private PdfDictionary ReadXrefStream(int pos, Dictionary<int, XrefEntry> section)
    {
        var (obj, _) = ParseIndirectAt(pos, null);
        if (obj is not PdfStream stream) throw new InvalidDataException("Invalid cross-reference stream.");
        var dict = stream.Dictionary;
        var w = (Resolve(dict["W"]) as PdfArray)?.Items.Select(i => Resolve(i) is PdfInteger n ? (int)n.Value : 0).ToArray();
        if (w is null || w.Length < 3 || w.Any(x => x is < 0 or > 8)) throw new InvalidDataException("Invalid /W in cross-reference stream.");
        var size = Resolve(dict["Size"]) is PdfInteger s ? (int)s.Value : 0;
        var index = (Resolve(dict["Index"]) as PdfArray)?.Items.Select(i => Resolve(i) is PdfInteger n ? (int)n.Value : 0).ToList()
                    ?? [0, size];
        var data = PdfFilters.Decode(stream.Data, dict, Resolve) ?? throw new InvalidDataException("Cannot decode cross-reference stream.");

        var rowLength = w[0] + w[1] + w[2];
        var p = 0;
        for (var k = 0; k + 1 < index.Count; k += 2)
        {
            var start = index[k];
            var count = index[k + 1];
            for (var i = 0; i < count && p + rowLength <= data.Length; i++)
            {
                var type = w[0] == 0 ? 1 : (int)ReadBig(data, p, w[0]);
                var f2 = ReadBig(data, p + w[0], w[1]);
                var f3 = (int)ReadBig(data, p + w[0] + w[1], w[2]);
                p += rowLength;
                var entry = type switch
                {
                    0 => new XrefEntry(XrefEntryType.Free, f2, f3),
                    1 => new XrefEntry(XrefEntryType.Normal, f2, f3),
                    2 => new XrefEntry(XrefEntryType.Compressed, f2, f3),
                    _ => new XrefEntry(XrefEntryType.Free, 0, 0),
                };
                section.TryAdd(start + i, entry);
            }
        }

        return dict;
    }

    private static long ReadBig(byte[] data, int pos, int width)
    {
        long value = 0;
        for (var i = 0; i < width; i++) value = (value << 8) | data[pos + i];
        return value;
    }

    // ---- Reconstruction of damaged files ------------------------------------------------------

    /// <summary>Rebuilds the cross-reference table by scanning the whole file for "N G obj" headers.</summary>
    private void Reconstruct(string password)
    {
        WasReconstructed = true;
        Security = null;
        EncryptObjectNumber = null;
        Xref.Clear();
        _cache.Clear();
        _spans.Clear();
        _objectStreams.Clear();
        var index = ScanObjects();
        foreach (var (num, offset) in index)
        {
            var parser = new PdfParser(Data, offset);
            parser.Next();
            var gen = parser.Next();
            Xref[num] = new XrefEntry(XrefEntryType.Normal, offset, (int)gen.Integer);
        }

        // Trailer: prefer the last classic trailer, then the last cross-reference stream.
        PdfDictionary? trailer = null;
        var pos = Data.Length;
        while (trailer is null)
        {
            var t = PdfParser.LastIndexOf(Data, "trailer"u8, 0, pos);
            if (t < 0) break;
            var parser = new PdfParser(Data, t + 7);
            if (parser.ParseObject() is PdfDictionary d && d["Root"] is PdfReference) trailer = d;
            pos = t;
        }

        if (trailer is null)
        {
            foreach (var (num, _) in index.OrderByDescending(i => i.Value))
            {
                if (GetObject(num) is PdfStream { Dictionary: var d } && d.GetName("Type") == "XRef" && d["Root"] is PdfReference)
                {
                    trailer = d.Clone();
                    break;
                }
            }
        }

        trailer ??= new PdfDictionary();
        Trailer = trailer;
        InitSecurity(password);

        // Objects stored in object streams (readable only once decryption is set up).
        foreach (var (num, _) in index.ToList())
        {
            if (GetObject(num) is not PdfStream { Dictionary: var d } || d.GetName("Type") != "ObjStm") continue;
            var os = LoadObjectStream(num);
            if (os is null) continue;
            for (var i = 0; i < os.Index.Count; i++)
                Xref.TryAdd(os.Index[i].Number, new XrefEntry(XrefEntryType.Compressed, num, i));
        }

        if (trailer["Root"] is not PdfReference rootRef || GetObject(rootRef.Number) is not PdfDictionary)
        {
            var catalog = Xref.Keys.FirstOrDefault(n => GetObject(n) is PdfDictionary d && d.GetName("Type") == "Catalog" && d["Pages"] is not null);
            if (catalog == 0) throw new InvalidDataException("The PDF is damaged beyond repair: no document catalog was found.");
            trailer["Root"] = new PdfReference(catalog, Xref[catalog].Generation);
        }

        foreach (var key in new[] { "Prev", "XRefStm", "Type", "W", "Index", "Filter", "DecodeParms", "Length", "DL" })
            trailer.Remove(key);
        Trailer = trailer;
        StartXref = -1;
        XrefSectionCount = 1;
    }

    /// <summary>Finds every "N G obj" header in the file. Later definitions win.</summary>
    private Dictionary<int, int> ScanObjects()
    {
        if (_scanIndex is not null) return _scanIndex;
        var result = new Dictionary<int, int>();
        var data = Data;
        var i = 0;
        while ((i = PdfParser.IndexOf(data, "obj"u8, i)) >= 0)
        {
            var after = i + 3;
            if (after < data.Length && !PdfParser.IsWhitespace(data[after]) && !PdfParser.IsDelimiter(data[after]))
            {
                i = after;
                continue;
            }

            // Walk back over "num gen ".
            var p = i - 1;
            while (p >= 0 && PdfParser.IsWhitespace(data[p])) p--;
            var genEnd = p;
            while (p >= 0 && data[p] is >= (byte)'0' and <= (byte)'9') p--;
            var genStart = p + 1;
            if (genStart > genEnd || p < 0 || !PdfParser.IsWhitespace(data[p]))
            {
                i = after;
                continue;
            }

            while (p >= 0 && PdfParser.IsWhitespace(data[p])) p--;
            var numEnd = p;
            while (p >= 0 && data[p] is >= (byte)'0' and <= (byte)'9') p--;
            var numStart = p + 1;
            if (numStart > numEnd || (p >= 0 && !PdfParser.IsWhitespace(data[p]) && !PdfParser.IsDelimiter(data[p])) || numEnd - numStart > 9)
            {
                i = after;
                continue;
            }

            var num = int.Parse(Encoding.ASCII.GetString(data, numStart, numEnd - numStart + 1));
            result[num] = numStart;
            i = after;
        }

        _scanIndex = result;
        return result;
    }

    // ---- Object access ----------------------------------------------------------------------------

    public PdfObject? Resolve(PdfObject? obj)
    {
        var guard = 0;
        while (obj is PdfReference r && guard++ < 32)
            obj = GetObject(r.Number) ?? PdfNull.Instance;
        return obj;
    }

    public PdfObject? GetObject(int number)
    {
        if (_cache.TryGetValue(number, out var cached)) return cached;
        if (!Xref.TryGetValue(number, out var entry) || entry.Type == XrefEntryType.Free) return null;
        if (!_loading.Add(number)) return null;
        try
        {
            PdfObject? obj = entry.Type switch
            {
                XrefEntryType.Normal => LoadTopLevel(number, entry),
                XrefEntryType.Compressed => LoadCompressed(number, (int)entry.Offset, entry.Generation),
                _ => null,
            };
            if (obj is not null) _cache[number] = obj;
            return obj;
        }
        finally
        {
            _loading.Remove(number);
        }
    }

    /// <summary>Byte range of a top-level object (available after it has been loaded).</summary>
    public ObjectSpan? GetSpan(int number)
    {
        GetObject(number);
        return _spans.TryGetValue(number, out var span) ? span : null;
    }

    private PdfObject? LoadTopLevel(int number, XrefEntry entry)
    {
        var pos = LocateObject(entry.Offset, number);
        if (pos < 0) return null;
        var (obj, span) = ParseIndirectAt(pos, number);
        _spans[number] = span;

        if (Security is not null && number != EncryptObjectNumber)
        {
            DecryptStrings(obj, number, entry.Generation);
            if (obj is PdfStream stream && Security.IsStreamEncrypted(stream.Dictionary)) stream.IsEncrypted = true;
        }

        if (obj is PdfStream st)
        {
            st.ObjectNumber = number;
            st.Generation = entry.Generation;
        }

        return obj;
    }

    private void DecryptStrings(PdfObject obj, int number, int generation)
    {
        switch (obj)
        {
            case PdfString s:
                s.Bytes = Security!.DecryptString(number, generation, s.Bytes);
                break;
            case PdfArray a:
                foreach (var item in a.Items) DecryptStrings(item, number, generation);
                break;
            case PdfDictionary d:
                foreach (var (_, value) in d.Entries) DecryptStrings(value, number, generation);
                break;
            case PdfStream st:
                DecryptStrings(st.Dictionary, number, generation);
                break;
        }
    }

    private int LocateObject(long offset, int number)
    {
        foreach (var candidate in new[] { offset, offset + HeaderOffset })
        {
            if (candidate < 0 || candidate >= Data.Length) continue;
            if (IsObjectHeader((int)candidate, number)) return (int)candidate;
        }

        return ScanObjects().TryGetValue(number, out var found) ? found : -1;
    }

    private bool IsObjectHeader(int pos, int number)
    {
        var parser = new PdfParser(Data, pos);
        var t1 = parser.Next();
        if (t1.Kind != TokenKind.Integer || t1.Integer != number) return false;
        return parser.Next().Kind == TokenKind.Integer && parser.Next().IsKeyword("obj");
    }

    /// <summary>Parses "N G obj ... endobj" at <paramref name="pos"/>.</summary>
    private (PdfObject Obj, ObjectSpan Span) ParseIndirectAt(int pos, int? expectedNumber)
    {
        var parser = new PdfParser(Data, pos);
        parser.SkipWhitespace();
        var start = parser.Position;
        var numToken = parser.Next();
        var genToken = parser.Next();
        var objToken = parser.Next();
        if (numToken.Kind != TokenKind.Integer || genToken.Kind != TokenKind.Integer || !objToken.IsKeyword("obj") ||
            (expectedNumber is { } n && numToken.Integer != n))
            throw new InvalidDataException("Object header not found.");

        var obj = parser.ParseObject();
        var clean = true;
        var afterObject = parser.Position;
        var next = parser.Next();
        if (next.IsKeyword("stream") && obj is PdfDictionary dict)
        {
            var dataStart = next.End;
            if (dataStart < Data.Length && Data[dataStart] == '\r') dataStart++;
            if (dataStart < Data.Length && Data[dataStart] == '\n') dataStart++;

            var declared = Resolve(dict["Length"]) is PdfInteger len ? len.Value : -1;
            int dataEnd;
            if (declared >= 0 && dataStart + declared <= Data.Length && FollowedByEndstream((int)(dataStart + declared)))
            {
                dataEnd = (int)(dataStart + declared);
            }
            else
            {
                clean = false;
                var es = PdfParser.IndexOf(Data, "endstream"u8, dataStart);
                if (es < 0) es = Data.Length;
                dataEnd = es;
                if (dataEnd > dataStart && Data[dataEnd - 1] == '\n') dataEnd--;
                if (dataEnd > dataStart && Data[dataEnd - 1] == '\r') dataEnd--;
            }

            obj = new PdfStream(dict, Data.AsSpan(dataStart, dataEnd - dataStart).ToArray());
            parser.Position = dataEnd;
            var endstream = parser.Next();
            if (!endstream.IsKeyword("endstream")) clean = false;
            afterObject = parser.Position;
            next = parser.Next();
        }

        int end;
        if (next.IsKeyword("endobj"))
        {
            end = next.End;
        }
        else
        {
            clean = false;
            end = afterObject;
        }

        return (obj, new ObjectSpan(start, end, clean));
    }

    private bool FollowedByEndstream(int pos)
    {
        var p = pos;
        while (p < Data.Length && PdfParser.IsWhitespace(Data[p])) p++;
        return p + 9 <= Data.Length && Data.AsSpan(p, 9).SequenceEqual("endstream"u8);
    }

    private PdfObject? LoadCompressed(int number, int streamNumber, int index)
    {
        var os = LoadObjectStream(streamNumber);
        if (os is null) return null;
        var offset = -1;
        if (index >= 0 && index < os.Index.Count && os.Index[index].Number == number) offset = os.Index[index].Offset;
        else
        {
            foreach (var (num, off) in os.Index)
                if (num == number)
                {
                    offset = off;
                    break;
                }
        }

        if (offset < 0) return null;
        var parser = new PdfParser(os.Data, os.First + offset);
        var obj = parser.ParseObject();
        return obj is PdfKeyword ? PdfNull.Instance : obj;
    }

    private ObjectStreamData? LoadObjectStream(int number)
    {
        if (_objectStreams.TryGetValue(number, out var cached)) return cached;
        _objectStreams[number] = null;
        if (GetObject(number) is not PdfStream stream) return null;
        var data = DecodeStream(stream);
        if (data is null) return null;
        var n = Resolve(stream.Dictionary["N"]) is PdfInteger ni ? (int)ni.Value : 0;
        var first = Resolve(stream.Dictionary["First"]) is PdfInteger fi ? (int)fi.Value : 0;
        var parser = new PdfParser(data, 0, Math.Min(first, data.Length));
        var index = new List<(int, int)>(n);
        for (var i = 0; i < n; i++)
        {
            var a = parser.Next();
            var b = parser.Next();
            if (a.Kind != TokenKind.Integer || b.Kind != TokenKind.Integer) break;
            index.Add(((int)a.Integer, (int)b.Integer));
        }

        var result = new ObjectStreamData(data, first, index);
        _objectStreams[number] = result;
        return result;
    }

    /// <summary>Decrypts (if needed) and decodes stream data. Returns <c>null</c> for unsupported filters.</summary>
    public byte[]? DecodeStream(PdfStream stream)
    {
        var data = stream.Data;
        if (stream.IsEncrypted && Security is not null)
            data = Security.DecryptStream(stream.ObjectNumber, stream.Generation, data);
        return PdfFilters.Decode(data, stream.Dictionary, Resolve);
    }

    /// <summary>Numbers of the objects stored inside object streams, grouped by stream.</summary>
    public IEnumerable<int> CompressedObjects => Xref.Where(e => e.Value.Type == XrefEntryType.Compressed).Select(e => e.Key);

    public PdfDictionary? Catalog => Resolve(Trailer["Root"]) as PdfDictionary;
}
