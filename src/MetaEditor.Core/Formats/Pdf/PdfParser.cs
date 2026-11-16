using System.Globalization;
using System.Text;

namespace MetaEditor.Core.Formats.Pdf;

internal enum TokenKind
{
    Eof,
    Integer,
    Real,
    Name,
    String,
    HexString,
    ArrayStart,
    ArrayEnd,
    DictStart,
    DictEnd,
    Keyword,
}

internal readonly record struct Token(TokenKind Kind, int Start, int End, long Integer = 0, double Real = 0, string? Text = null, byte[]? Bytes = null)
{
    public bool IsKeyword(string keyword) => Kind == TokenKind.Keyword && Text == keyword;
}

/// <summary>A lenient tokenizer and object parser for PDF syntax.</summary>
internal sealed class PdfParser
{
    private readonly byte[] _data;
    private readonly int _limit;

    public PdfParser(byte[] data, int position = 0, int? limit = null)
    {
        _data = data;
        Position = position;
        _limit = limit ?? data.Length;
    }

    public int Position { get; set; }

    public byte[] Data => _data;

    public static bool IsWhitespace(byte b) => b is 0 or 9 or 10 or 12 or 13 or 32;

    public static bool IsDelimiter(byte b) =>
        b is (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%';

    public void SkipWhitespace()
    {
        while (Position < _limit)
        {
            var b = _data[Position];
            if (IsWhitespace(b))
            {
                Position++;
            }
            else if (b == (byte)'%')
            {
                while (Position < _limit && _data[Position] is not ((byte)'\r' or (byte)'\n')) Position++;
            }
            else break;
        }
    }

    public Token Peek()
    {
        var save = Position;
        var t = Next();
        Position = save;
        return t;
    }

    public Token Next()
    {
        SkipWhitespace();
        if (Position >= _limit) return new Token(TokenKind.Eof, Position, Position);
        var start = Position;
        var b = _data[Position];
        switch (b)
        {
            case (byte)'[':
                Position++;
                return new Token(TokenKind.ArrayStart, start, Position);
            case (byte)']':
                Position++;
                return new Token(TokenKind.ArrayEnd, start, Position);
            case (byte)'{' or (byte)'}':
                Position++;
                return new Token(TokenKind.Keyword, start, Position, Text: ((char)b).ToString());
            case (byte)'<':
                if (Position + 1 < _limit && _data[Position + 1] == (byte)'<')
                {
                    Position += 2;
                    return new Token(TokenKind.DictStart, start, Position);
                }

                return ReadHexString(start);
            case (byte)'>':
                if (Position + 1 < _limit && _data[Position + 1] == (byte)'>')
                {
                    Position += 2;
                    return new Token(TokenKind.DictEnd, start, Position);
                }

                Position++;
                return new Token(TokenKind.Keyword, start, Position, Text: ">");
            case (byte)'(':
                return ReadLiteralString(start);
            case (byte)'/':
                return ReadName(start);
            case (byte)')':
                Position++;
                return new Token(TokenKind.Keyword, start, Position, Text: ")");
        }

        if (b is (byte)'+' or (byte)'-' or (byte)'.' || b is >= (byte)'0' and <= (byte)'9')
            return ReadNumber(start);

        while (Position < _limit && !IsWhitespace(_data[Position]) && !IsDelimiter(_data[Position])) Position++;
        if (Position == start) Position++;
        return new Token(TokenKind.Keyword, start, Position, Text: Encoding.Latin1.GetString(_data, start, Position - start));
    }

    private Token ReadNumber(int start)
    {
        var p = Position;
        var negative = false;
        while (p < _limit && _data[p] is (byte)'+' or (byte)'-')
        {
            if (_data[p] == (byte)'-') negative = !negative;
            p++;
        }

        var digitsStart = p;
        var isReal = false;
        while (p < _limit && (_data[p] is >= (byte)'0' and <= (byte)'9' || _data[p] == (byte)'.'))
        {
            if (_data[p] == (byte)'.') isReal = true;
            p++;
        }

        // Some writers produce "1.5e-4" style numbers; accept them.
        if (p < _limit && _data[p] is (byte)'e' or (byte)'E' && p + 1 < _limit && (_data[p + 1] is (byte)'-' or (byte)'+' || _data[p + 1] is >= (byte)'0' and <= (byte)'9'))
        {
            isReal = true;
            p += 2;
            while (p < _limit && _data[p] is >= (byte)'0' and <= (byte)'9') p++;
        }

        Position = p;
        var text = Encoding.Latin1.GetString(_data, digitsStart, p - digitsStart);
        if (text.Length == 0 || text == ".")
            return new Token(TokenKind.Integer, start, p, Integer: 0);

        if (!isReal && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var l))
            return new Token(TokenKind.Integer, start, p, Integer: negative ? -l : l);

        var d = double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
        return new Token(TokenKind.Real, start, p, Real: negative ? -d : d);
    }

    private Token ReadName(int start)
    {
        Position++;
        var sb = new StringBuilder();
        while (Position < _limit)
        {
            var b = _data[Position];
            if (IsWhitespace(b) || IsDelimiter(b)) break;
            if (b == (byte)'#' && Position + 2 < _limit && IsHex(_data[Position + 1]) && IsHex(_data[Position + 2]))
            {
                sb.Append((char)(HexValue(_data[Position + 1]) * 16 + HexValue(_data[Position + 2])));
                Position += 3;
                continue;
            }

            sb.Append((char)b);
            Position++;
        }

        return new Token(TokenKind.Name, start, Position, Text: sb.ToString());
    }

    private Token ReadLiteralString(int start)
    {
        Position++;
        var output = new List<byte>();
        var depth = 1;
        while (Position < _limit)
        {
            var b = _data[Position++];
            switch (b)
            {
                case (byte)'(':
                    depth++;
                    output.Add(b);
                    break;
                case (byte)')':
                    depth--;
                    if (depth == 0) return new Token(TokenKind.String, start, Position, Bytes: output.ToArray());
                    output.Add(b);
                    break;
                case (byte)'\\':
                    if (Position >= _limit) break;
                    var e = _data[Position++];
                    switch (e)
                    {
                        case (byte)'n': output.Add((byte)'\n'); break;
                        case (byte)'r': output.Add((byte)'\r'); break;
                        case (byte)'t': output.Add((byte)'\t'); break;
                        case (byte)'b': output.Add((byte)'\b'); break;
                        case (byte)'f': output.Add((byte)'\f'); break;
                        case (byte)'\r':
                            if (Position < _limit && _data[Position] == (byte)'\n') Position++;
                            break;
                        case (byte)'\n':
                            break;
                        case >= (byte)'0' and <= (byte)'7':
                            var value = e - '0';
                            for (var k = 0; k < 2 && Position < _limit && _data[Position] is >= (byte)'0' and <= (byte)'7'; k++)
                                value = value * 8 + (_data[Position++] - '0');
                            output.Add((byte)value);
                            break;
                        default:
                            output.Add(e);
                            break;
                    }

                    break;
                case (byte)'\r':
                    // An unescaped end-of-line is read as a single line feed.
                    if (Position < _limit && _data[Position] == (byte)'\n') Position++;
                    output.Add((byte)'\n');
                    break;
                default:
                    output.Add(b);
                    break;
            }
        }

        return new Token(TokenKind.String, start, Position, Bytes: output.ToArray());
    }

    private Token ReadHexString(int start)
    {
        Position++;
        var output = new List<byte>();
        var high = -1;
        while (Position < _limit)
        {
            var b = _data[Position++];
            if (b == (byte)'>') break;
            if (!IsHex(b)) continue;
            if (high < 0) high = HexValue(b);
            else
            {
                output.Add((byte)(high * 16 + HexValue(b)));
                high = -1;
            }
        }

        if (high >= 0) output.Add((byte)(high * 16));
        return new Token(TokenKind.HexString, start, Position, Bytes: output.ToArray());
    }

    private static bool IsHex(byte b) => b is >= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'f' or >= (byte)'A' and <= (byte)'F';

    private static int HexValue(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - '0',
        >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
        _ => b - 'A' + 10,
    };

    /// <summary>Parses the next object. References ("1 0 R") are recognised. Unexpected tokens yield a <see cref="PdfKeyword"/>.</summary>
    public PdfObject ParseObject(int depth = 0)
    {
        if (depth > 256) throw new InvalidDataException("PDF object nesting is too deep.");
        var t = Next();
        return ParseFrom(t, depth);
    }

    private PdfObject ParseFrom(Token t, int depth)
    {
        switch (t.Kind)
        {
            case TokenKind.Integer:
            {
                var save = Position;
                var t2 = Next();
                if (t2.Kind == TokenKind.Integer && t.Integer is >= 0 and <= int.MaxValue && t2.Integer is >= 0 and <= 65535)
                {
                    var t3 = Next();
                    if (t3.IsKeyword("R")) return new PdfReference((int)t.Integer, (int)t2.Integer);
                }

                Position = save;
                return new PdfInteger(t.Integer);
            }
            case TokenKind.Real:
                return new PdfReal(t.Real);
            case TokenKind.Name:
                return new PdfName(t.Text!);
            case TokenKind.String:
                return new PdfString(t.Bytes!);
            case TokenKind.HexString:
                return new PdfString(t.Bytes!, isHex: true);
            case TokenKind.ArrayStart:
            {
                var array = new PdfArray();
                while (true)
                {
                    var next = Next();
                    if (next.Kind is TokenKind.ArrayEnd or TokenKind.Eof) break;
                    if (next.Kind == TokenKind.DictEnd || next.IsKeyword("endobj") || next.IsKeyword("stream"))
                    {
                        Position = next.Start;
                        break;
                    }

                    array.Items.Add(ParseFrom(next, depth + 1));
                }

                return array;
            }
            case TokenKind.DictStart:
            {
                var dict = new PdfDictionary();
                while (true)
                {
                    var key = Next();
                    if (key.Kind is TokenKind.DictEnd or TokenKind.Eof) break;
                    if (key.Kind != TokenKind.Name)
                    {
                        if (key.IsKeyword("endobj") || key.IsKeyword("stream"))
                        {
                            Position = key.Start;
                            break;
                        }

                        continue; // skip junk
                    }

                    var valueToken = Next();
                    if (valueToken.Kind == TokenKind.DictEnd)
                    {
                        dict[key.Text!] = PdfNull.Instance;
                        break;
                    }

                    var value = ParseFrom(valueToken, depth + 1);
                    if (value is PdfKeyword { Value: "endobj" or "stream" })
                    {
                        Position = valueToken.Start;
                        break;
                    }

                    dict[key.Text!] = value;
                }

                return dict;
            }
            case TokenKind.Keyword:
                return t.Text switch
                {
                    "true" => PdfBoolean.True,
                    "false" => PdfBoolean.False,
                    "null" => PdfNull.Instance,
                    _ => new PdfKeyword(t.Text!),
                };
            default:
                return new PdfKeyword(t.Kind == TokenKind.Eof ? "<eof>" : t.Kind.ToString());
        }
    }

    /// <summary>Finds <paramref name="pattern"/> in the data starting at <paramref name="from"/>.</summary>
    public static int IndexOf(byte[] data, ReadOnlySpan<byte> pattern, int from, int to = -1)
    {
        if (to < 0) to = data.Length;
        if (from >= to) return -1;
        var idx = data.AsSpan(from, to - from).IndexOf(pattern);
        return idx < 0 ? -1 : from + idx;
    }

    public static int LastIndexOf(byte[] data, ReadOnlySpan<byte> pattern, int from, int to)
    {
        if (from >= to) return -1;
        var idx = data.AsSpan(from, to - from).LastIndexOf(pattern);
        return idx < 0 ? -1 : from + idx;
    }
}
