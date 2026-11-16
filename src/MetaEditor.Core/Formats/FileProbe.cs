namespace MetaEditor.Core.Formats;

/// <summary>Cheap information about a file used to pick a format handler.</summary>
internal sealed class FileProbe
{
    private FileProbe(string path, string extension, byte[] head, long length)
    {
        Path = path;
        Extension = extension;
        Head = head;
        Length = length;
    }

    public string Path { get; }

    /// <summary>Lower-case extension without the dot.</summary>
    public string Extension { get; }

    /// <summary>The first bytes of the file (up to 8 KB).</summary>
    public byte[] Head { get; }

    public long Length { get; }

    public static FileProbe Create(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = fs.Length;
        var head = new byte[(int)Math.Min(8192, length)];
        fs.ReadExactly(head);
        var ext = System.IO.Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        return new FileProbe(path, ext, head, length);
    }

    public bool StartsWith(ReadOnlySpan<byte> signature) => Head.AsSpan().StartsWith(signature);

    public bool IsZip => StartsWith("PK\x03\x04"u8);

    public bool IsOleCompound => StartsWith([0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]);

    /// <summary>Position of "%PDF-" within the first kilobyte, or -1.</summary>
    public int PdfHeaderOffset => Head.AsSpan(0, Math.Min(Head.Length, 1024)).IndexOf("%PDF-"u8);
}
