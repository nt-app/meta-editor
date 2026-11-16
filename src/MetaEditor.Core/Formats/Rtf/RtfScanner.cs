using System.Globalization;
using System.Text;

namespace MetaEditor.Core.Formats.Rtf;

/// <summary>
/// Low level helpers to walk RTF source. The source is held as a Latin-1 string so that every byte maps to
/// exactly one char and the file can be written back byte-for-byte.
/// </summary>
internal static class RtfScanner
{
    public static readonly Encoding Latin1 = Encoding.Latin1;

    /// <summary>A brace-delimited group. <see cref="End"/> is the index just after the closing brace.</summary>
    public readonly record struct Group(int Start, int End, string? Destination, bool Starred);

    /// <summary>Reads a control word starting at <paramref name="i"/> (which must point at a backslash).</summary>
    /// <returns>Index after the control word including its optional delimiting space.</returns>
    public static int ReadControl(string s, int i, out string word, out int? param)
    {
        word = string.Empty;
        param = null;
        var p = i + 1;
        if (p >= s.Length) return p;
        if (!char.IsAsciiLetter(s[p]))
        {
            // Control symbol: \{ \} \\ \' (with two hex digits) \~ \- \_ \* etc.
            word = s[p].ToString();
            if (s[p] == '\'' ) return Math.Min(p + 3, s.Length);
            return p + 1;
        }

        var start = p;
        while (p < s.Length && char.IsAsciiLetter(s[p])) p++;
        word = s[start..p];
        if (p < s.Length && (s[p] == '-' || char.IsAsciiDigit(s[p])))
        {
            var numStart = p;
            p++;
            while (p < s.Length && char.IsAsciiDigit(s[p])) p++;
            if (int.TryParse(s.AsSpan(numStart, p - numStart), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n))
                param = n;
        }

        if (p < s.Length && s[p] == ' ') p++;
        return p;
    }

    /// <summary>Index just after the brace that closes the group opened at <paramref name="start"/>.</summary>
    public static int FindGroupEnd(string s, int start)
    {
        var depth = 0;
        var i = start;
        while (i < s.Length)
        {
            var c = s[i];
            if (c == '\\')
            {
                var next = ReadControl(s, i, out var word, out var param);
                if (word == "bin" && param is > 0)
                    next = Math.Min(s.Length, next + param.Value);
                i = next;
                continue;
            }

            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0) return i + 1;
            }

            i++;
        }

        return s.Length;
    }

    /// <summary>Describes the group opened at <paramref name="start"/>: its end and its destination control word.</summary>
    public static Group ReadGroup(string s, int start)
    {
        var end = FindGroupEnd(s, start);
        var i = start + 1;
        while (i < end && (s[i] == '\r' || s[i] == '\n')) i++;
        var starred = false;
        string? destination = null;
        if (i < end && s[i] == '\\')
        {
            var next = ReadControl(s, i, out var word, out _);
            if (word == "*")
            {
                starred = true;
                i = next;
                while (i < end && (s[i] == '\r' || s[i] == '\n' || s[i] == ' ')) i++;
                if (i < end && s[i] == '\\')
                {
                    ReadControl(s, i, out word, out _);
                    destination = word;
                }
            }
            else
            {
                destination = word;
            }
        }

        return new Group(start, end, destination, starred);
    }

    /// <summary>Enumerates the direct child groups between <paramref name="from"/> and <paramref name="to"/>.</summary>
    public static IEnumerable<Group> ChildGroups(string s, int from, int to)
    {
        var i = from;
        while (i < to)
        {
            var c = s[i];
            if (c == '\\')
            {
                var next = ReadControl(s, i, out var word, out var param);
                if (word == "bin" && param is > 0) next += param.Value;
                i = next;
            }
            else if (c == '{')
            {
                var g = ReadGroup(s, i);
                yield return g;
                i = g.End;
            }
            else if (c == '}')
            {
                yield break;
            }
            else
            {
                i++;
            }
        }
    }

    /// <summary>Decodes the plain text of a destination group, skipping its leading destination control word.</summary>
    public static string DecodeText(string s, Group group, Encoding encoding)
    {
        var sb = new StringBuilder();
        var bytes = new List<byte>();
        var uc = 1;
        var ucStack = new Stack<int>();
        var skip = 0;
        var i = group.Start + 1;
        var end = group.End - 1;

        // Skip the destination (and the optional \* marker).
        var skippedDestination = false;
        while (i < end && !skippedDestination)
        {
            if (s[i] == '\\')
            {
                i = ReadControl(s, i, out var word, out _);
                if (word != "*") skippedDestination = true;
            }
            else if (s[i] is '\r' or '\n' or ' ')
            {
                i++;
            }
            else break;
        }

        void Flush()
        {
            if (bytes.Count == 0) return;
            sb.Append(encoding.GetString(bytes.ToArray()));
            bytes.Clear();
        }

        while (i < end)
        {
            var c = s[i];
            if (c == '\\')
            {
                var next = ReadControl(s, i, out var word, out var param);
                switch (word)
                {
                    case "'":
                        if (skip > 0) skip--;
                        else if (i + 4 <= s.Length && byte.TryParse(s.AsSpan(i + 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
                            bytes.Add(b);
                        break;
                    case "\\" or "{" or "}":
                        if (skip > 0) skip--;
                        else bytes.Add((byte)word[0]);
                        break;
                    case "u" when param.HasValue:
                        Flush();
                        sb.Append((char)(param.Value < 0 ? param.Value + 65536 : param.Value));
                        skip = uc;
                        break;
                    case "uc" when param.HasValue:
                        uc = Math.Max(0, param.Value);
                        break;
                    case "par" or "line" or "\r" or "\n":
                        Flush();
                        sb.Append('\n');
                        break;
                    case "tab":
                        Flush();
                        sb.Append('\t');
                        break;
                    case "~":
                        Flush();
                        sb.Append(' ');
                        break;
                    case "_":
                        Flush();
                        sb.Append('‑');
                        break;
                    case "bin" when param is > 0:
                        next += param.Value;
                        break;
                }

                i = next;
                continue;
            }

            if (c == '{')
            {
                var nested = ReadGroup(s, i);
                if (nested.Starred)
                {
                    i = nested.End;
                    continue;
                }

                ucStack.Push(uc);
                i++;
                continue;
            }

            if (c == '}')
            {
                if (ucStack.Count > 0) uc = ucStack.Pop();
                i++;
                continue;
            }

            if (c is '\r' or '\n')
            {
                i++;
                continue;
            }

            if (skip > 0) skip--;
            else bytes.Add((byte)c);
            i++;
        }

        Flush();
        return sb.ToString();
    }

    /// <summary>Encodes text for use inside an RTF destination. Non-ASCII characters are written as \uN escapes.</summary>
    public static string EncodeText(string text)
    {
        var sb = new StringBuilder(text.Length + 8);
        var needsUc = text.Any(ch => ch > 0x7F);
        if (needsUc) sb.Append("\\uc1 ");
        foreach (var ch in text.ReplaceLineEndings("\n"))
        {
            switch (ch)
            {
                case '\\' or '{' or '}':
                    sb.Append('\\').Append(ch);
                    break;
                case '\n':
                    sb.Append("\\par ");
                    break;
                case '\t':
                    sb.Append("\\tab ");
                    break;
                case < ' ':
                    break;
                case < (char)0x80:
                    sb.Append(ch);
                    break;
                default:
                    sb.Append("\\u").Append(((short)ch).ToString(CultureInfo.InvariantCulture)).Append('?');
                    break;
            }
        }

        return sb.ToString();
    }

    /// <summary>Reads numeric parameters of control words such as \yr2024 inside a group.</summary>
    public static Dictionary<string, int> ReadNumericControls(string s, Group group)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        var i = group.Start + 1;
        while (i < group.End - 1)
        {
            if (s[i] == '\\')
            {
                i = ReadControl(s, i, out var word, out var param);
                if (param.HasValue) result.TryAdd(word, param.Value);
            }
            else i++;
        }

        return result;
    }

    /// <summary>Determines the ANSI code page declared in the RTF header.</summary>
    public static Encoding DetectEncoding(string s)
    {
        var limit = Math.Min(s.Length, 4096);
        var i = 0;
        var codePage = 1252;
        while (i < limit)
        {
            if (s[i] == '\\')
            {
                i = ReadControl(s, i, out var word, out var param);
                switch (word)
                {
                    case "ansicpg" when param is > 0:
                        codePage = param.Value;
                        goto done;
                    case "mac":
                        codePage = 10000;
                        break;
                    case "pc":
                        codePage = 437;
                        break;
                    case "pca":
                        codePage = 850;
                        break;
                    case "fonttbl":
                        goto done;
                }
            }
            else i++;
        }

        done:
        try
        {
            return Encoding.GetEncoding(codePage);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException)
        {
            return Encoding.GetEncoding(1252);
        }
    }
}
