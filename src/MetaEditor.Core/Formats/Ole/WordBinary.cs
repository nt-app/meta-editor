using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using OpenMcdf;

namespace MetaEditor.Core.Formats.Ole;

/// <summary>
/// Word 97–2003 keeps its own copies of some document properties next to the OLE property sets:
/// dates, revision number and editing time in the DOP, and title, author, "last saved by" etc. in the
/// SttbfAssoc string table. Word shows those copies, so they are updated together with the property sets
/// (and old values do not linger in the file).
/// </summary>
internal static class WordBinary
{
    private const ushort WordIdent = 0xA5EC;
    private const ushort MinimumFib = 0x00C1; // Word 97
    private const ushort FlagEncrypted = 0x0100;
    private const ushort FlagWhichTable = 0x0200;
    private const ushort FlagObfuscated = 0x8000;

    private const int IndexDop = 31;
    private const int IndexSttbfAssoc = 32;

    private const int DopCreated = 0x14, DopRevised = 0x18, DopPrinted = 0x1C, DopRevision = 0x20, DopEditTime = 0x22;

    private static readonly (string Key, int Index)[] AssocMap =
    [
        (PropertyKeys.Template, 1),
        (PropertyKeys.Title, 2),
        (PropertyKeys.Subject, 3),
        (PropertyKeys.Keywords, 4),
        (PropertyKeys.Comments, 5),
        (PropertyKeys.Author, 6),
        (PropertyKeys.LastModifiedBy, 7),
    ];

    private static readonly string[] DopKeys =
        [PropertyKeys.Created, PropertyKeys.Modified, PropertyKeys.Printed, PropertyKeys.Revision, PropertyKeys.EditingTime];

    public static bool IsRelevant(MetadataChanges changes) =>
        AssocMap.Any(m => changes.Contains(m.Key)) || DopKeys.Any(changes.Contains);

    /// <summary>Updates the DOP and SttbfAssoc. Does nothing for encrypted or unusual files.</summary>
    public static void Update(RootStorage root, MetadataChanges changes)
    {
        if (!root.TryOpenStream("WordDocument", out var wordStream)) return;
        byte[] fib;
        using (wordStream)
        {
            var length = (int)Math.Min(wordStream.Length, 4096);
            fib = new byte[length];
            wordStream.ReadExactly(fib);
        }

        if (fib.Length < 0x9A || BinaryPrimitives.ReadUInt16LittleEndian(fib) != WordIdent) return;
        if (BinaryPrimitives.ReadUInt16LittleEndian(fib.AsSpan(2)) < MinimumFib) return;
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(fib.AsSpan(0x0A));
        if ((flags & (FlagEncrypted | FlagObfuscated)) != 0) return;

        var csw = BinaryPrimitives.ReadUInt16LittleEndian(fib.AsSpan(0x20));
        var cslwAt = 0x22 + csw * 2;
        if (cslwAt + 2 > fib.Length) return;
        var cslw = BinaryPrimitives.ReadUInt16LittleEndian(fib.AsSpan(cslwAt));
        var countAt = cslwAt + 2 + cslw * 4;
        if (countAt + 2 > fib.Length) return;
        var pairs = BinaryPrimitives.ReadUInt16LittleEndian(fib.AsSpan(countAt));
        var pairsAt = countAt + 2;
        if (pairs <= IndexSttbfAssoc || pairsAt + (IndexSttbfAssoc + 1) * 8 > fib.Length) return;

        var tableName = (flags & FlagWhichTable) != 0 ? "1Table" : "0Table";
        if (!root.TryOpenStream(tableName, out var tableStream)) return;
        byte[] table;
        using (tableStream)
        {
            table = new byte[tableStream.Length];
            tableStream.ReadExactly(table);
        }

        var tableChanged = false;
        var fibChanged = false;

        // DOP: fixed offsets, updated in place.
        var (fcDop, lcbDop) = Pair(fib, pairsAt, IndexDop);
        if (lcbDop >= DopEditTime + 4 && fcDop + lcbDop <= table.Length)
        {
            var dop = table.AsSpan((int)fcDop, (int)lcbDop);
            tableChanged |= SetDttm(dop, DopCreated, changes, PropertyKeys.Created);
            tableChanged |= SetDttm(dop, DopRevised, changes, PropertyKeys.Modified);
            tableChanged |= SetDttm(dop, DopPrinted, changes, PropertyKeys.Printed);
            if (changes.TryGet(PropertyKeys.Revision, out var revision))
            {
                var n = revision is string s && ushort.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var r) ? r : (ushort)0;
                BinaryPrimitives.WriteUInt16LittleEndian(dop[DopRevision..], n);
                tableChanged = true;
            }

            if (changes.TryGet(PropertyKeys.EditingTime, out var minutes))
            {
                BinaryPrimitives.WriteInt32LittleEndian(dop[DopEditTime..], minutes is long m ? (int)Math.Clamp(m, 0, int.MaxValue) : 0);
                tableChanged = true;
            }
        }

        // SttbfAssoc: rebuilt; written in place when it fits, otherwise appended to the table stream.
        var (fcAssoc, lcbAssoc) = Pair(fib, pairsAt, IndexSttbfAssoc);
        if (AssocMap.Any(m => changes.Contains(m.Key)) && lcbAssoc > 6 && fcAssoc + lcbAssoc <= table.Length &&
            ReadSttb(table.AsSpan((int)fcAssoc, (int)lcbAssoc)) is { } strings)
        {
            foreach (var (key, index) in AssocMap)
            {
                if (index >= strings.Count || !changes.TryGet(key, out var value)) continue;
                strings[index] = (value as string ?? value?.ToString() ?? string.Empty).ReplaceLineEndings("\r");
            }

            var encoded = WriteSttb(strings);
            if (encoded.Length <= lcbAssoc)
            {
                table.AsSpan((int)fcAssoc, (int)lcbAssoc).Clear();
                encoded.CopyTo(table, (int)fcAssoc);
            }
            else
            {
                table.AsSpan((int)fcAssoc, (int)lcbAssoc).Clear();
                var start = (table.Length + 3) & ~3;
                Array.Resize(ref table, start + encoded.Length);
                encoded.CopyTo(table, start);
                fcAssoc = (uint)start;
            }

            BinaryPrimitives.WriteUInt32LittleEndian(fib.AsSpan(pairsAt + IndexSttbfAssoc * 8), fcAssoc);
            BinaryPrimitives.WriteUInt32LittleEndian(fib.AsSpan(pairsAt + IndexSttbfAssoc * 8 + 4), (uint)encoded.Length);
            tableChanged = fibChanged = true;
        }

        if (tableChanged)
        {
            using var s = root.OpenStream(tableName);
            if (s.Length > table.Length) s.SetLength(table.Length);
            s.Position = 0;
            s.Write(table);
        }

        if (fibChanged)
        {
            using var s = root.OpenStream("WordDocument");
            s.Position = 0;
            s.Write(fib);
        }
    }

    /// <summary>Reads Word's own creation date and associated strings (used by tests and diagnostics).</summary>
    internal static (DateTime? Created, IReadOnlyList<string>? Strings) ReadInfo(RootStorage root)
    {
        if (!root.TryOpenStream("WordDocument", out var wordStream)) return (null, null);
        byte[] fib;
        using (wordStream)
        {
            fib = new byte[(int)Math.Min(wordStream.Length, 4096)];
            wordStream.ReadExactly(fib);
        }

        var flags = BinaryPrimitives.ReadUInt16LittleEndian(fib.AsSpan(0x0A));
        var csw = BinaryPrimitives.ReadUInt16LittleEndian(fib.AsSpan(0x20));
        var cslwAt = 0x22 + csw * 2;
        var cslw = BinaryPrimitives.ReadUInt16LittleEndian(fib.AsSpan(cslwAt));
        var pairsAt = cslwAt + 2 + cslw * 4 + 2;
        if (!root.TryOpenStream((flags & FlagWhichTable) != 0 ? "1Table" : "0Table", out var tableStream)) return (null, null);
        byte[] table;
        using (tableStream)
        {
            table = new byte[tableStream.Length];
            tableStream.ReadExactly(table);
        }

        var (fcDop, _) = Pair(fib, pairsAt, IndexDop);
        var v = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan((int)fcDop + DopCreated));
        DateTime? created = v == 0
            ? null
            : new DateTime(1900 + (int)((v >> 20) & 0x1FF), (int)((v >> 16) & 0xF), (int)((v >> 11) & 0x1F),
                (int)((v >> 6) & 0x1F), (int)(v & 0x3F), 0, DateTimeKind.Local);
        var (fcAssoc, lcbAssoc) = Pair(fib, pairsAt, IndexSttbfAssoc);
        return (created, ReadSttb(table.AsSpan((int)fcAssoc, (int)lcbAssoc)));
    }

    private static (uint Fc, uint Lcb) Pair(byte[] fib, int pairsAt, int index) =>
        (BinaryPrimitives.ReadUInt32LittleEndian(fib.AsSpan(pairsAt + index * 8)),
         BinaryPrimitives.ReadUInt32LittleEndian(fib.AsSpan(pairsAt + index * 8 + 4)));

    private static bool SetDttm(Span<byte> dop, int offset, MetadataChanges changes, string key)
    {
        if (!changes.TryGet(key, out var value)) return false;
        uint dttm = 0;
        if (value is DateTimeOffset dto)
        {
            var t = dto.LocalDateTime;
            if (t.Year is >= 1900 and <= 2411)
                dttm = (uint)(t.Minute | t.Hour << 6 | t.Day << 11 | t.Month << 16 | (t.Year - 1900) << 20 | (int)t.DayOfWeek << 29);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(dop[offset..], dttm);
        return true;
    }

    /// <summary>Reads an extended (UTF-16) string table without extra data. Returns null for other layouts.</summary>
    private static List<string>? ReadSttb(ReadOnlySpan<byte> data)
    {
        if (data.Length < 6 || BinaryPrimitives.ReadUInt16LittleEndian(data) != 0xFFFF) return null;
        var count = BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
        var extra = BinaryPrimitives.ReadUInt16LittleEndian(data[4..]);
        if (extra != 0 || count > 64) return null;
        var result = new List<string>(count);
        var p = 6;
        for (var i = 0; i < count; i++)
        {
            if (p + 2 > data.Length) return null;
            var cch = BinaryPrimitives.ReadUInt16LittleEndian(data[p..]);
            p += 2;
            if (p + cch * 2 > data.Length) return null;
            result.Add(Encoding.Unicode.GetString(data.Slice(p, cch * 2)));
            p += cch * 2;
        }

        return result;
    }

    private static byte[] WriteSttb(List<string> strings)
    {
        var output = new List<byte>(6 + strings.Sum(s => 2 + s.Length * 2));
        output.AddRange([0xFF, 0xFF]);
        output.AddRange(BitConverter.GetBytes((ushort)strings.Count));
        output.AddRange([0, 0]);
        foreach (var s in strings)
        {
            var text = s.Length > ushort.MaxValue ? s[..ushort.MaxValue] : s;
            output.AddRange(BitConverter.GetBytes((ushort)text.Length));
            output.AddRange(Encoding.Unicode.GetBytes(text));
        }

        return output.ToArray();
    }
}
