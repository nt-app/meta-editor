using System.Buffers.Binary;
using System.Text;

namespace MetaEditor.Core.Formats.Ole;

/// <summary>Variant types used in OLE property sets (MS-OLEPS).</summary>
internal static class Vt
{
    public const ushort Empty = 0x0000;
    public const ushort I2 = 0x0002;
    public const ushort I4 = 0x0003;
    public const ushort R4 = 0x0004;
    public const ushort R8 = 0x0005;
    public const ushort Bool = 0x000B;
    public const ushort Variant = 0x000C;
    public const ushort I1 = 0x0010;
    public const ushort UI1 = 0x0011;
    public const ushort UI2 = 0x0012;
    public const ushort UI4 = 0x0013;
    public const ushort I8 = 0x0014;
    public const ushort UI8 = 0x0015;
    public const ushort Int = 0x0016;
    public const ushort UInt = 0x0017;
    public const ushort LpStr = 0x001E;
    public const ushort LpWStr = 0x001F;
    public const ushort FileTime = 0x0040;
    public const ushort Vector = 0x1000;
}

/// <summary>A property set stream such as "\x05SummaryInformation".</summary>
internal sealed class PropertySetStream
{
    public ushort Version { get; set; }
    public uint SystemIdentifier { get; set; } = 0x00020006;
    public Guid Clsid { get; set; }
    public List<PropertySection> Sections { get; } = [];

    public static PropertySetStream Create(Guid fmtid, int codePage)
    {
        var stream = new PropertySetStream();
        stream.Sections.Add(PropertySection.Create(fmtid, codePage));
        return stream;
    }

    public static PropertySetStream Parse(byte[] data)
    {
        if (data.Length < 28 || BinaryPrimitives.ReadUInt16LittleEndian(data) != 0xFFFE)
            throw new InvalidDataException("Not a property set stream.");

        var result = new PropertySetStream
        {
            Version = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(2)),
            SystemIdentifier = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4)),
            Clsid = new Guid(data.AsSpan(8, 16)),
        };

        var count = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(24));
        if (count > 16) throw new InvalidDataException("Too many property sections.");
        for (var i = 0; i < count; i++)
        {
            var at = 28 + i * 20;
            if (at + 20 > data.Length) break;
            var fmtid = new Guid(data.AsSpan(at, 16));
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at + 16));
            if (offset >= data.Length) continue;
            result.Sections.Add(PropertySection.Parse(data, (int)offset, fmtid));
        }

        return result;
    }

    public PropertySection? Find(Guid fmtid) => Sections.FirstOrDefault(s => s.FmtId == fmtid);

    public byte[] Serialize()
    {
        var bodies = Sections.Select(s => s.Serialize()).ToList();
        var headerSize = 28 + 20 * Sections.Count;
        var total = headerSize + bodies.Sum(b => b.Length);
        var data = new byte[total];
        BinaryPrimitives.WriteUInt16LittleEndian(data, 0xFFFE);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2), Version);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), SystemIdentifier);
        Clsid.TryWriteBytes(data.AsSpan(8, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(24), (uint)Sections.Count);

        var offset = headerSize;
        for (var i = 0; i < Sections.Count; i++)
        {
            Sections[i].FmtId.TryWriteBytes(data.AsSpan(28 + i * 20, 16));
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(44 + i * 20), (uint)offset);
            bodies[i].CopyTo(data, offset);
            offset += bodies[i].Length;
        }

        return data;
    }
}

/// <summary>
/// One section of a property set. Property values are kept as raw bytes so that values the editor does not
/// understand are written back unchanged.
/// </summary>
internal sealed class PropertySection
{
    public const uint PidDictionary = 0;
    public const uint PidCodePage = 1;
    public const int CpUnicode = 1200;

    private readonly List<(uint Pid, byte[] Raw)> _properties = [];

    private PropertySection(Guid fmtid) => FmtId = fmtid;

    public Guid FmtId { get; }

    public IEnumerable<uint> Pids => _properties.Select(p => p.Pid);

    public static PropertySection Create(Guid fmtid, int codePage)
    {
        var section = new PropertySection(fmtid);
        section.SetRaw(PidCodePage, EncodeCodePage(codePage));
        return section;
    }

    public static PropertySection Parse(byte[] data, int offset, Guid fmtid)
    {
        var section = new PropertySection(fmtid);
        if (offset + 8 > data.Length) return section;
        var size = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset)), (uint)(data.Length - offset));
        var count = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 4));
        if (count > 10_000 || 8 + count * 8 > size) throw new InvalidDataException("Corrupt property section.");

        var entries = new List<(uint Pid, int Offset)>();
        for (var i = 0; i < count; i++)
        {
            var pid = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 8 + i * 8));
            var off = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 12 + i * 8));
            if (off < 8 || off >= size) continue;
            entries.Add((pid, off));
        }

        var sortedOffsets = entries.Select(e => e.Offset).Distinct().Order().ToList();
        foreach (var (pid, off) in entries)
        {
            var idx = sortedOffsets.IndexOf(off);
            var end = idx + 1 < sortedOffsets.Count ? sortedOffsets[idx + 1] : size;
            var raw = data.AsSpan(offset + off, end - off).ToArray();
            // Drop slack between properties when the value length is known.
            if (pid != PidDictionary && ValueLength(raw, 0, out var exact) && exact <= raw.Length)
                raw = raw[..Pad4Clamped(exact, raw.Length)];
            section._properties.Add((pid, raw));
        }

        return section;
    }

    private static int Pad4(int n) => (n + 3) & ~3;

    private static int Pad4Clamped(int n, int max) => Math.Min(Pad4(n), max);

    public int CodePage
    {
        get
        {
            var raw = GetRaw(PidCodePage);
            if (raw is null || raw.Length < 6) return 1252;
            var type = BinaryPrimitives.ReadUInt16LittleEndian(raw);
            return type == Vt.I2 ? BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(4)) : 1252;
        }
    }

    public byte[]? GetRaw(uint pid)
    {
        foreach (var (p, raw) in _properties)
            if (p == pid) return raw;
        return null;
    }

    public void SetRaw(uint pid, byte[] raw)
    {
        for (var i = 0; i < _properties.Count; i++)
        {
            if (_properties[i].Pid != pid) continue;
            _properties[i] = (pid, raw);
            return;
        }

        _properties.Add((pid, raw));
    }

    public void Remove(uint pid) => _properties.RemoveAll(p => p.Pid == pid);

    public bool Contains(uint pid) => _properties.Any(p => p.Pid == pid);

    // ---- Typed access ----------------------------------------------------------------------

    public object? GetValue(uint pid)
    {
        var raw = GetRaw(pid);
        return raw is null || pid == PidDictionary ? null : DecodeValue(raw, CodePage);
    }

    public string? GetString(uint pid) => GetValue(pid) as string;

    public static object? DecodeValue(byte[] raw, int codePage)
    {
        if (raw.Length < 4) return null;
        var type = BinaryPrimitives.ReadUInt16LittleEndian(raw);
        var v = raw.AsSpan(4);
        try
        {
            return type switch
            {
                Vt.LpStr => DecodeCodePageString(v, codePage, out _),
                Vt.LpWStr => DecodeUnicodeString(v, out _),
                Vt.I2 when v.Length >= 2 => (long)BinaryPrimitives.ReadInt16LittleEndian(v),
                Vt.UI2 when v.Length >= 2 => (long)BinaryPrimitives.ReadUInt16LittleEndian(v),
                Vt.I4 or Vt.Int when v.Length >= 4 => (long)BinaryPrimitives.ReadInt32LittleEndian(v),
                Vt.UI4 or Vt.UInt when v.Length >= 4 => (long)BinaryPrimitives.ReadUInt32LittleEndian(v),
                Vt.I8 when v.Length >= 8 => BinaryPrimitives.ReadInt64LittleEndian(v),
                Vt.UI8 when v.Length >= 8 => (long)BinaryPrimitives.ReadUInt64LittleEndian(v),
                Vt.I1 when v.Length >= 1 => (long)(sbyte)v[0],
                Vt.UI1 when v.Length >= 1 => (long)v[0],
                Vt.R4 when v.Length >= 4 => (double)BinaryPrimitives.ReadSingleLittleEndian(v),
                Vt.R8 when v.Length >= 8 => BinaryPrimitives.ReadDoubleLittleEndian(v),
                Vt.Bool when v.Length >= 2 => BinaryPrimitives.ReadUInt16LittleEndian(v) != 0,
                Vt.FileTime when v.Length >= 8 => new FileTimeValue(BinaryPrimitives.ReadInt64LittleEndian(v)),
                _ => null,
            };
        }
        catch (Exception e) when (e is ArgumentException or DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>A raw FILETIME. Used both for points in time and for durations (total editing time).</summary>
    public readonly record struct FileTimeValue(long Ticks)
    {
        // Values within the first year after 1601 are "not set" placeholders rather than real dates.
        public DateTimeOffset? AsDate =>
            Ticks < TimeSpan.TicksPerDay * 366 || Ticks > DateTime.MaxValue.ToFileTimeUtc()
                ? null
                : DateTimeOffset.FromFileTime(Ticks);

        public TimeSpan AsDuration => TimeSpan.FromTicks(Math.Max(0, Ticks));
    }

    public void SetString(uint pid, string? value)
    {
        if (value is null)
        {
            Remove(pid);
            return;
        }

        if (CodePage != CpUnicode && !CanEncode(value, CodePage))
            ConvertToUnicode();
        SetRaw(pid, EncodeLpStr(value, CodePage));
    }

    public void SetFileTime(uint pid, long? ticks)
    {
        if (ticks is null)
        {
            Remove(pid);
            return;
        }

        var raw = new byte[12];
        BinaryPrimitives.WriteUInt16LittleEndian(raw, Vt.FileTime);
        BinaryPrimitives.WriteInt64LittleEndian(raw.AsSpan(4), ticks.Value);
        SetRaw(pid, raw);
    }

    public void SetInt32(uint pid, int? value)
    {
        if (value is null)
        {
            Remove(pid);
            return;
        }

        var raw = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(raw, Vt.I4);
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(4), value.Value);
        SetRaw(pid, raw);
    }

    public static byte[] EncodeTyped(ushort type, Action<List<byte>> write)
    {
        var bytes = new List<byte>(16);
        bytes.AddRange(BitConverter.GetBytes(type));
        bytes.Add(0);
        bytes.Add(0);
        write(bytes);
        while (bytes.Count % 4 != 0) bytes.Add(0);
        return bytes.ToArray();
    }

    public static byte[] EncodeCodePage(int codePage) =>
        EncodeTyped(Vt.I2, b => b.AddRange(BitConverter.GetBytes((ushort)codePage)));

    public static byte[] EncodeLpStr(string value, int codePage) =>
        EncodeTyped(Vt.LpStr, b =>
        {
            var chars = EncodeChars(value, codePage);
            b.AddRange(BitConverter.GetBytes((uint)chars.Length));
            b.AddRange(chars);
        });

    public static byte[] EncodeLpWStr(string value) =>
        EncodeTyped(Vt.LpWStr, b =>
        {
            b.AddRange(BitConverter.GetBytes((uint)(value.Length + 1)));
            b.AddRange(Encoding.Unicode.GetBytes(value + "\0"));
        });

    public static byte[] EncodeDouble(double value) =>
        EncodeTyped(Vt.R8, b => b.AddRange(BitConverter.GetBytes(value)));

    public static byte[] EncodeInt32(int value) =>
        EncodeTyped(Vt.I4, b => b.AddRange(BitConverter.GetBytes(value)));

    public static byte[] EncodeBool(bool value) =>
        EncodeTyped(Vt.Bool, b => b.AddRange(BitConverter.GetBytes(value ? (ushort)0xFFFF : (ushort)0)));

    public static byte[] EncodeFileTime(long ticks) =>
        EncodeTyped(Vt.FileTime, b => b.AddRange(BitConverter.GetBytes(ticks)));

    /// <summary>Null-terminated characters of a CodePageString in the given code page.</summary>
    private static byte[] EncodeChars(string value, int codePage) =>
        codePage == CpUnicode
            ? Encoding.Unicode.GetBytes(value + "\0")
            : GetEncoding(codePage).GetBytes(value + "\0");

    public static Encoding GetEncoding(int codePage)
    {
        try
        {
            return Encoding.GetEncoding(codePage == 0 ? 1252 : codePage);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException)
        {
            return Encoding.GetEncoding(1252);
        }
    }

    public static bool CanEncode(string value, int codePage)
    {
        if (codePage == CpUnicode || codePage == 65001) return true;
        try
        {
            var strict = Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            strict.GetBytes(value);
            return true;
        }
        catch (Exception e) when (e is EncoderFallbackException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static string DecodeCodePageString(ReadOnlySpan<byte> v, int codePage, out int consumed)
    {
        var size = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(v), (uint)(v.Length - 4));
        consumed = 4 + Pad4(size);
        var chars = v.Slice(4, size);
        var text = codePage == CpUnicode ? Encoding.Unicode.GetString(chars) : GetEncoding(codePage).GetString(chars);
        return text.TrimEnd('\0');
    }

    private static string DecodeUnicodeString(ReadOnlySpan<byte> v, out int consumed)
    {
        var length = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(v), (uint)((v.Length - 4) / 2));
        consumed = 4 + Pad4(length * 2);
        return Encoding.Unicode.GetString(v.Slice(4, length * 2)).TrimEnd('\0');
    }

    /// <summary>Computes the unpadded length of a typed value starting at <paramref name="at"/>, when the type is known.</summary>
    private static bool ValueLength(byte[] raw, int at, out int length)
    {
        length = 0;
        if (at + 4 > raw.Length) return false;
        var type = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(at));
        var v = raw.AsSpan(at + 4);
        switch (type)
        {
            case Vt.I2 or Vt.UI2 or Vt.Bool or Vt.I1 or Vt.UI1:
                length = 8;
                return true;
            case Vt.I4 or Vt.UI4 or Vt.Int or Vt.UInt or Vt.R4 or 0x000A /* ERROR */:
                length = 8;
                return true;
            case Vt.I8 or Vt.UI8 or Vt.R8 or Vt.FileTime or 0x0006 /* CY */ or 0x0007 /* DATE */:
                length = 12;
                return true;
            case Vt.LpStr or 0x0008 /* BSTR */ or 0x0041 /* BLOB */:
                if (v.Length < 4) return false;
                length = 8 + (int)BinaryPrimitives.ReadUInt32LittleEndian(v);
                return length <= raw.Length - at;
            case Vt.LpWStr:
                if (v.Length < 4) return false;
                length = 8 + 2 * (int)BinaryPrimitives.ReadUInt32LittleEndian(v);
                return length <= raw.Length - at;
            default:
                return false;
        }
    }

    // ---- Code page conversion ----------------------------------------------------------------

    /// <summary>
    /// Re-encodes every 8-bit string of the section as UTF-16 and switches the section to code page 1200.
    /// Needed when a new value contains characters the original code page cannot represent.
    /// </summary>
    public void ConvertToUnicode()
    {
        var from = CodePage;
        if (from == CpUnicode) return;
        for (var i = 0; i < _properties.Count; i++)
        {
            var (pid, raw) = _properties[i];
            if (pid == PidCodePage) continue;
            if (pid == PidDictionary)
            {
                var dict = DecodeDictionary(raw, from);
                if (dict is not null) _properties[i] = (pid, EncodeDictionary(dict, CpUnicode));
                continue;
            }

            if (raw.Length < 4) continue;
            var type = BinaryPrimitives.ReadUInt16LittleEndian(raw);
            if (type == Vt.LpStr)
            {
                if (DecodeValue(raw, from) is string s) _properties[i] = (pid, EncodeLpStr(s, CpUnicode));
            }
            else if (type == (Vt.Vector | Vt.LpStr) || type == (Vt.Vector | Vt.Variant))
            {
                if (ReencodeVector(raw, from) is { } converted) _properties[i] = (pid, converted);
            }
        }

        SetRaw(PidCodePage, EncodeCodePage(CpUnicode));
    }

    private static byte[]? ReencodeVector(byte[] raw, int from)
    {
        var type = BinaryPrimitives.ReadUInt16LittleEndian(raw);
        var count = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(4));
        if (count > 100_000) return null;
        var output = new List<byte>(raw.Length * 2);
        output.AddRange(raw.AsSpan(0, 8).ToArray());
        var pos = 8;
        for (var i = 0; i < count; i++)
        {
            if (type == (Vt.Vector | Vt.LpStr))
            {
                if (pos + 4 > raw.Length) return null;
                var s = DecodeCodePageString(raw.AsSpan(pos), from, out var consumed);
                var chars = EncodeChars(s, CpUnicode);
                output.AddRange(BitConverter.GetBytes((uint)chars.Length));
                output.AddRange(chars);
                while (output.Count % 4 != 0) output.Add(0);
                pos += consumed;
            }
            else
            {
                if (pos + 4 > raw.Length) return null;
                var elementType = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(pos));
                if (elementType == Vt.LpStr)
                {
                    var s = DecodeCodePageString(raw.AsSpan(pos + 4), from, out var consumed);
                    output.AddRange(EncodeLpStr(s, CpUnicode));
                    pos += 4 + consumed;
                }
                else if (ValueLength(raw, pos, out var len))
                {
                    output.AddRange(raw.AsSpan(pos, Math.Min(Pad4(len), raw.Length - pos)).ToArray());
                    pos += Pad4(len);
                }
                else return null;
            }
        }

        while (output.Count % 4 != 0) output.Add(0);
        return output.ToArray();
    }

    // ---- Dictionary ---------------------------------------------------------------------------

    public Dictionary<uint, string> ReadDictionary()
    {
        var raw = GetRaw(PidDictionary);
        return raw is null ? [] : DecodeDictionary(raw, CodePage) ?? [];
    }

    public void WriteDictionary(Dictionary<uint, string> names)
    {
        if (CodePage != CpUnicode && names.Values.Any(n => !CanEncode(n, CodePage)))
            ConvertToUnicode();
        SetRaw(PidDictionary, EncodeDictionary(names, CodePage));
    }

    private static Dictionary<uint, string>? DecodeDictionary(byte[] raw, int codePage)
    {
        if (raw.Length < 4) return null;
        var count = BinaryPrimitives.ReadUInt32LittleEndian(raw);
        if (count > 10_000) return null;
        var result = new Dictionary<uint, string>();
        var pos = 4;
        for (var i = 0; i < count; i++)
        {
            if (pos + 8 > raw.Length) break;
            var pid = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(pos));
            var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(pos + 4));
            pos += 8;
            if (codePage == CpUnicode)
            {
                var bytes = Math.Min(length * 2, raw.Length - pos);
                result[pid] = Encoding.Unicode.GetString(raw, pos, bytes).TrimEnd('\0');
                pos += Pad4(bytes);
            }
            else
            {
                var bytes = Math.Min(length, raw.Length - pos);
                result[pid] = GetEncoding(codePage).GetString(raw, pos, bytes).TrimEnd('\0');
                pos += bytes;
            }
        }

        return result;
    }

    private static byte[] EncodeDictionary(Dictionary<uint, string> names, int codePage)
    {
        var output = new List<byte>();
        output.AddRange(BitConverter.GetBytes((uint)names.Count));
        foreach (var (pid, name) in names.OrderBy(n => n.Key))
        {
            output.AddRange(BitConverter.GetBytes(pid));
            if (codePage == CpUnicode)
            {
                output.AddRange(BitConverter.GetBytes((uint)(name.Length + 1)));
                output.AddRange(Encoding.Unicode.GetBytes(name + "\0"));
                while (output.Count % 4 != 0) output.Add(0);
            }
            else
            {
                var bytes = GetEncoding(codePage).GetBytes(name + "\0");
                output.AddRange(BitConverter.GetBytes((uint)bytes.Length));
                output.AddRange(bytes);
            }
        }

        while (output.Count % 4 != 0) output.Add(0);
        return output.ToArray();
    }

    // ---- Serialisation --------------------------------------------------------------------------

    public byte[] Serialize()
    {
        var count = _properties.Count;
        var headerSize = 8 + count * 8;
        var bodies = _properties.Select(p => Pad(p.Raw)).ToList();
        var size = headerSize + bodies.Sum(b => b.Length);
        var data = new byte[size];
        BinaryPrimitives.WriteUInt32LittleEndian(data, (uint)size);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), (uint)count);
        var offset = headerSize;
        for (var i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8 + i * 8), _properties[i].Pid);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12 + i * 8), (uint)offset);
            bodies[i].CopyTo(data, offset);
            offset += bodies[i].Length;
        }

        return data;
    }

    private static byte[] Pad(byte[] raw)
    {
        if (raw.Length % 4 == 0) return raw;
        var padded = new byte[Pad4(raw.Length)];
        raw.CopyTo(padded, 0);
        return padded;
    }
}
