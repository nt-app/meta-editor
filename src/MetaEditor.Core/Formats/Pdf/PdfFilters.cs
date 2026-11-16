using System.IO.Compression;

namespace MetaEditor.Core.Formats.Pdf;

/// <summary>Decoders for the stream filters that can appear on metadata, object and cross-reference streams.</summary>
internal static class PdfFilters
{
    /// <summary>Applies the stream's filters. Returns <c>null</c> when a filter is not supported.</summary>
    public static byte[]? Decode(byte[] data, PdfDictionary dict, Func<PdfObject?, PdfObject?> resolve)
    {
        var filterObj = resolve(dict["Filter"] ?? dict["F"]);
        var parmsObj = resolve(dict["DecodeParms"] ?? dict["DP"]);

        var filters = filterObj switch
        {
            PdfName n => [n.Value],
            PdfArray a => a.Items.Select(i => (resolve(i) as PdfName)?.Value ?? string.Empty).ToList(),
            _ => new List<string>(),
        };

        for (var i = 0; i < filters.Count; i++)
        {
            var parms = parmsObj switch
            {
                PdfDictionary d => d,
                PdfArray a when i < a.Count => resolve(a[i]) as PdfDictionary,
                _ => null,
            };

            data = filters[i] switch
            {
                "FlateDecode" or "Fl" => ApplyPredictor(Inflate(data), parms, resolve),
                "LZWDecode" or "LZW" => ApplyPredictor(Lzw(data, EarlyChange(parms, resolve)), parms, resolve),
                "ASCIIHexDecode" or "AHx" => AsciiHex(data),
                "ASCII85Decode" or "A85" => Ascii85(data),
                "RunLengthDecode" or "RL" => RunLength(data),
                "Crypt" => data,
                _ => null!,
            };

            if (data is null) return null;
        }

        return data;
    }

    private static int EarlyChange(PdfDictionary? parms, Func<PdfObject?, PdfObject?> resolve) =>
        resolve(parms?["EarlyChange"]) is PdfInteger i ? (int)i.Value : 1;

    public static byte[] Inflate(byte[] data)
    {
        if (data.Length == 0) return data;
        var result = TryInflate(new ZLibStream(new MemoryStream(data), CompressionMode.Decompress), out var complete);
        if (complete || result.Length > 0) return result;
        // Some writers omit the zlib header; fall back to raw deflate.
        if (data.Length > 2)
        {
            var raw = TryInflate(new DeflateStream(new MemoryStream(data, 2, data.Length - 2), CompressionMode.Decompress), out _);
            if (raw.Length > 0) return raw;
        }

        return TryInflate(new DeflateStream(new MemoryStream(data), CompressionMode.Decompress), out _);
    }

    private static byte[] TryInflate(Stream decompressor, out bool complete)
    {
        var output = new MemoryStream();
        var buffer = new byte[16384];
        complete = false;
        try
        {
            using (decompressor)
            {
                int n;
                while ((n = decompressor.Read(buffer, 0, buffer.Length)) > 0)
                    output.Write(buffer, 0, n);
            }

            complete = true;
        }
        catch (InvalidDataException)
        {
            // Keep whatever was decoded before the damage.
        }

        return output.ToArray();
    }

    public static byte[] Deflate(ReadOnlySpan<byte> data)
    {
        var output = new MemoryStream();
        using (var z = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
            z.Write(data);
        return output.ToArray();
    }

    private static byte[] ApplyPredictor(byte[] data, PdfDictionary? parms, Func<PdfObject?, PdfObject?> resolve)
    {
        if (parms is null) return data;
        int Get(string key, int fallback) => resolve(parms[key]) is PdfInteger i ? (int)i.Value : fallback;
        var predictor = Get("Predictor", 1);
        if (predictor <= 1) return data;
        var colors = Math.Max(1, Get("Colors", 1));
        var bpc = Math.Max(1, Get("BitsPerComponent", 8));
        var columns = Math.Max(1, Get("Columns", 1));
        var rowBytes = (colors * bpc * columns + 7) / 8;
        var bpp = Math.Max(1, colors * bpc / 8);

        if (predictor == 2)
        {
            if (bpc != 8) return data;
            var result = (byte[])data.Clone();
            for (var row = 0; row + rowBytes <= result.Length; row += rowBytes)
                for (var i = bpp; i < rowBytes; i++)
                    result[row + i] = (byte)(result[row + i] + result[row + i - bpp]);
            return result;
        }

        // PNG predictors: every row starts with a filter type byte.
        var output = new MemoryStream(data.Length);
        var previous = new byte[rowBytes];
        var current = new byte[rowBytes];
        var pos = 0;
        while (pos < data.Length)
        {
            var filter = data[pos++];
            var count = Math.Min(rowBytes, data.Length - pos);
            Array.Clear(current);
            Array.Copy(data, pos, current, 0, count);
            pos += count;
            for (var i = 0; i < rowBytes; i++)
            {
                var left = i >= bpp ? current[i - bpp] : 0;
                var up = previous[i];
                var upLeft = i >= bpp ? previous[i - bpp] : 0;
                current[i] = filter switch
                {
                    1 => (byte)(current[i] + left),
                    2 => (byte)(current[i] + up),
                    3 => (byte)(current[i] + (left + up) / 2),
                    4 => (byte)(current[i] + Paeth(left, up, upLeft)),
                    _ => current[i],
                };
            }

            output.Write(current, 0, count);
            (previous, current) = (current, previous);
        }

        return output.ToArray();
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        var pa = Math.Abs(p - a);
        var pb = Math.Abs(p - b);
        var pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static byte[] Lzw(byte[] data, int earlyChange)
    {
        var output = new MemoryStream();
        var table = new List<byte[]>(4096);
        void Reset()
        {
            table.Clear();
            for (var i = 0; i < 256; i++) table.Add([(byte)i]);
            table.Add([]); // 256 clear
            table.Add([]); // 257 end of data
        }

        Reset();
        var codeLength = 9;
        var bitBuffer = 0;
        var bitCount = 0;
        byte[]? previous = null;
        foreach (var b in data)
        {
            bitBuffer = (bitBuffer << 8) | b;
            bitCount += 8;
            while (bitCount >= codeLength)
            {
                var code = (bitBuffer >> (bitCount - codeLength)) & ((1 << codeLength) - 1);
                bitCount -= codeLength;
                if (code == 256)
                {
                    Reset();
                    codeLength = 9;
                    previous = null;
                    continue;
                }

                if (code == 257) return output.ToArray();

                byte[] entry;
                if (code < table.Count) entry = table[code];
                else if (previous is not null) entry = [.. previous, previous[0]];
                else return output.ToArray();

                output.Write(entry);
                if (previous is not null && table.Count < 4096) table.Add([.. previous, entry[0]]);
                previous = entry;

                var next = table.Count + earlyChange;
                codeLength = next >= 2048 ? 12 : next >= 1024 ? 11 : next >= 512 ? 10 : 9;
            }
        }

        return output.ToArray();
    }

    private static byte[] AsciiHex(byte[] data)
    {
        var output = new List<byte>(data.Length / 2);
        var high = -1;
        foreach (var b in data)
        {
            if (b == (byte)'>') break;
            int v = b switch
            {
                >= (byte)'0' and <= (byte)'9' => b - '0',
                >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
                >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
                _ => -1,
            };
            if (v < 0) continue;
            if (high < 0) high = v;
            else
            {
                output.Add((byte)(high * 16 + v));
                high = -1;
            }
        }

        if (high >= 0) output.Add((byte)(high * 16));
        return output.ToArray();
    }

    private static byte[] Ascii85(byte[] data)
    {
        var output = new List<byte>(data.Length);
        var group = new int[5];
        var n = 0;
        var start = 0;
        if (data.Length >= 2 && data[0] == (byte)'<' && data[1] == (byte)'~') start = 2;
        for (var i = start; i < data.Length; i++)
        {
            var b = data[i];
            if (b == (byte)'~') break;
            if (PdfParser.IsWhitespace(b)) continue;
            if (b == (byte)'z' && n == 0)
            {
                output.AddRange([0, 0, 0, 0]);
                continue;
            }

            if (b is < (byte)'!' or > (byte)'u') continue;
            group[n++] = b - '!';
            if (n == 5)
            {
                Emit(group, 4);
                n = 0;
            }
        }

        if (n > 1)
        {
            for (var i = n; i < 5; i++) group[i] = 84;
            Emit(group, n - 1);
        }

        return output.ToArray();

        void Emit(int[] g, int count)
        {
            long value = 0;
            for (var i = 0; i < 5; i++) value = value * 85 + g[i];
            for (var i = 0; i < count; i++) output.Add((byte)(value >> (24 - 8 * i)));
        }
    }

    private static byte[] RunLength(byte[] data)
    {
        var output = new List<byte>(data.Length * 2);
        var i = 0;
        while (i < data.Length)
        {
            var length = data[i++];
            if (length == 128) break;
            if (length < 128)
            {
                var count = Math.Min(length + 1, data.Length - i);
                output.AddRange(data.AsSpan(i, count).ToArray());
                i += count;
            }
            else if (i < data.Length)
            {
                var b = data[i++];
                for (var k = 0; k < 257 - length; k++) output.Add(b);
            }
        }

        return output.ToArray();
    }
}
