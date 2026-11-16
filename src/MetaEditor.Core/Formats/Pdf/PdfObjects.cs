using System.Globalization;
using System.Text;

namespace MetaEditor.Core.Formats.Pdf;

internal abstract class PdfObject;

internal sealed class PdfNull : PdfObject
{
    public static readonly PdfNull Instance = new();
    private PdfNull() { }
}

internal sealed class PdfBoolean : PdfObject
{
    public static readonly PdfBoolean True = new(true);
    public static readonly PdfBoolean False = new(false);
    private PdfBoolean(bool value) => Value = value;
    public bool Value { get; }
    public static PdfBoolean Of(bool value) => value ? True : False;
}

internal sealed class PdfInteger(long value) : PdfObject
{
    public long Value { get; } = value;
}

internal sealed class PdfReal(double value) : PdfObject
{
    public double Value { get; } = value;
}

internal sealed class PdfString(byte[] bytes, bool isHex = false) : PdfObject
{
    public byte[] Bytes { get; set; } = bytes;
    public bool IsHex { get; } = isHex;
}

internal sealed class PdfName(string value) : PdfObject
{
    /// <summary>Decoded name without the leading slash. Each char holds one byte (Latin-1).</summary>
    public string Value { get; } = value;
    public override string ToString() => "/" + Value;
}

internal sealed class PdfArray : PdfObject
{
    public PdfArray() { }
    public PdfArray(IEnumerable<PdfObject> items) => Items.AddRange(items);
    public List<PdfObject> Items { get; } = [];
    public int Count => Items.Count;
    public PdfObject this[int index] => Items[index];
}

internal sealed class PdfDictionary : PdfObject
{
    private readonly List<KeyValuePair<string, PdfObject>> _entries = [];

    public IReadOnlyList<KeyValuePair<string, PdfObject>> Entries => _entries;

    public int Count => _entries.Count;

    public PdfObject? this[string key]
    {
        get
        {
            foreach (var e in _entries)
                if (e.Key == key) return e.Value;
            return null;
        }
        set
        {
            for (var i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].Key != key) continue;
                if (value is null) _entries.RemoveAt(i);
                else _entries[i] = new(key, value);
                return;
            }

            if (value is not null) _entries.Add(new(key, value));
        }
    }

    public bool ContainsKey(string key) => this[key] is not null;

    public void Remove(string key) => this[key] = null;

    public PdfDictionary Clone()
    {
        var copy = new PdfDictionary();
        copy._entries.AddRange(_entries);
        return copy;
    }

    public string? GetName(string key) => (this[key] as PdfName)?.Value;
}

internal sealed class PdfStream(PdfDictionary dictionary, byte[] data) : PdfObject
{
    public PdfDictionary Dictionary { get; } = dictionary;

    /// <summary>Stream bytes as stored in the file (still filtered, and encrypted when <see cref="IsEncrypted"/>).</summary>
    public byte[] Data { get; set; } = data;

    /// <summary>True when <see cref="Data"/> is encrypted with the key of the object it was read from.</summary>
    public bool IsEncrypted { get; set; }

    /// <summary>Number and generation of the indirect object the stream was read from (needed for decryption).</summary>
    public int ObjectNumber { get; set; }
    public int Generation { get; set; }
}

internal sealed class PdfReference(int number, int generation) : PdfObject
{
    public int Number { get; } = number;
    public int Generation { get; } = generation;
    public override string ToString() => $"{Number} {Generation} R";
}

/// <summary>A keyword such as "endobj" encountered where an object was expected.</summary>
internal sealed class PdfKeyword(string value) : PdfObject
{
    public string Value { get; } = value;
}

/// <summary>Encrypts strings and stream data while serialising one indirect object.</summary>
internal interface IObjectEncryptor
{
    byte[] EncryptString(byte[] plain);
    byte[]? EncryptStream(PdfStream stream);
}

internal static class PdfSerializer
{
    public static byte[] ToBytes(PdfObject obj, IObjectEncryptor? encryptor = null)
    {
        var ms = new MemoryStream();
        Write(ms, obj, encryptor);
        return ms.ToArray();
    }

    public static void WriteIndirect(Stream output, int number, int generation, PdfObject obj, IObjectEncryptor? encryptor)
    {
        WriteAscii(output, string.Create(CultureInfo.InvariantCulture, $"{number} {generation} obj\n"));
        Write(output, obj, encryptor);
        WriteAscii(output, "\nendobj\n");
    }

    public static void Write(Stream output, PdfObject obj, IObjectEncryptor? encryptor)
    {
        switch (obj)
        {
            case PdfNull:
                WriteAscii(output, "null");
                break;
            case PdfBoolean b:
                WriteAscii(output, b.Value ? "true" : "false");
                break;
            case PdfInteger i:
                WriteAscii(output, i.Value.ToString(CultureInfo.InvariantCulture));
                break;
            case PdfReal r:
                WriteAscii(output, FormatReal(r.Value));
                break;
            case PdfName n:
                WriteName(output, n.Value);
                break;
            case PdfString s:
                WriteString(output, encryptor is null ? s.Bytes : encryptor.EncryptString(s.Bytes), s.IsHex || encryptor is not null);
                break;
            case PdfReference r:
                WriteAscii(output, string.Create(CultureInfo.InvariantCulture, $"{r.Number} {r.Generation} R"));
                break;
            case PdfArray a:
                output.WriteByte((byte)'[');
                for (var k = 0; k < a.Items.Count; k++)
                {
                    if (k > 0) output.WriteByte((byte)' ');
                    Write(output, a.Items[k], encryptor);
                }

                output.WriteByte((byte)']');
                break;
            case PdfDictionary d:
                WriteDictionary(output, d, encryptor);
                break;
            case PdfStream st:
                var data = encryptor?.EncryptStream(st) ?? st.Data;
                var dict = st.Dictionary.Clone();
                dict["Length"] = new PdfInteger(data.Length);
                WriteDictionary(output, dict, encryptor);
                WriteAscii(output, "\nstream\n");
                output.Write(data);
                WriteAscii(output, "\nendstream");
                break;
            case PdfKeyword k:
                WriteAscii(output, k.Value);
                break;
            default:
                throw new NotSupportedException(obj.GetType().Name);
        }
    }

    private static void WriteDictionary(Stream output, PdfDictionary d, IObjectEncryptor? encryptor)
    {
        WriteAscii(output, "<<");
        foreach (var (key, value) in d.Entries)
        {
            WriteName(output, key);
            output.WriteByte((byte)' ');
            Write(output, value, encryptor);
        }

        WriteAscii(output, ">>");
    }

    public static string FormatReal(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return "0";
        var text = value.ToString("0.##########", CultureInfo.InvariantCulture);
        return text == "-0" ? "0" : text;
    }

    public static void WriteName(Stream output, string name)
    {
        output.WriteByte((byte)'/');
        foreach (var ch in name)
        {
            var b = (byte)ch;
            if (b is < 0x21 or > 0x7E or (byte)'#' or (byte)'/' or (byte)'%' or (byte)'(' or (byte)')' or (byte)'<' or (byte)'>'
                or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}')
            {
                WriteAscii(output, "#" + b.ToString("X2", CultureInfo.InvariantCulture));
            }
            else
            {
                output.WriteByte(b);
            }
        }
    }

    private static void WriteString(Stream output, byte[] bytes, bool hex)
    {
        if (hex)
        {
            output.WriteByte((byte)'<');
            WriteAscii(output, Convert.ToHexString(bytes));
            output.WriteByte((byte)'>');
            return;
        }

        output.WriteByte((byte)'(');
        foreach (var b in bytes)
        {
            switch (b)
            {
                case (byte)'(' or (byte)')' or (byte)'\\':
                    output.WriteByte((byte)'\\');
                    output.WriteByte(b);
                    break;
                case (byte)'\n':
                    WriteAscii(output, "\\n");
                    break;
                case (byte)'\r':
                    WriteAscii(output, "\\r");
                    break;
                case < 0x20 or >= 0x7F:
                    WriteAscii(output, "\\" + Convert.ToString(b, 8).PadLeft(3, '0'));
                    break;
                default:
                    output.WriteByte(b);
                    break;
            }
        }

        output.WriteByte((byte)')');
    }

    public static void WriteAscii(Stream output, string text)
    {
        Span<byte> buffer = text.Length <= 256 ? stackalloc byte[text.Length] : new byte[text.Length];
        Encoding.Latin1.GetBytes(text, buffer);
        output.Write(buffer);
    }
}
