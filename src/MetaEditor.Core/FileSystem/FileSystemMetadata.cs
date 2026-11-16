using MetaEditor.Core.Formats;

namespace MetaEditor.Core.FileSystem;

/// <summary>File system level metadata available for every file: times, attributes and the internet zone mark.</summary>
internal static class FileSystemMetadata
{
    private const string ZoneStream = ":Zone.Identifier";

    public static void Read(string path, MetadataBuilder builder)
    {
        var info = new FileInfo(path);
        builder.Add(PropertyKeys.FsCreated, PropertyType.DateTime, PropertyGroups.FileSystem, new DateTimeOffset(info.CreationTime));
        builder.Add(PropertyKeys.FsModified, PropertyType.DateTime, PropertyGroups.FileSystem, new DateTimeOffset(info.LastWriteTime));
        builder.Add(PropertyKeys.FsAccessed, PropertyType.DateTime, PropertyGroups.FileSystem, new DateTimeOffset(info.LastAccessTime));
        builder.Add(PropertyKeys.FsReadOnly, PropertyType.Boolean, PropertyGroups.FileSystem, info.IsReadOnly);
        builder.Add(PropertyKeys.FsHidden, PropertyType.Boolean, PropertyGroups.FileSystem, (info.Attributes & FileAttributes.Hidden) != 0);

        var zone = ReadZoneIdentifier(path);
        if (zone is not null)
            builder.Add(PropertyKeys.FsZone, PropertyType.MultilineText, PropertyGroups.FileSystem, zone,
                PropertyFlags.ReadOnly | PropertyFlags.Removable);
    }

    public static string? ReadZoneIdentifier(string path)
    {
        try
        {
            using var fs = new FileStream(path + ZoneStream, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length > 64 * 1024) return null;
            using var reader = new StreamReader(fs);
            var text = reader.ReadToEnd().Trim('\0', ' ', '\r', '\n');
            return text.Length == 0 ? "[ZoneTransfer]" : text;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    public static void RemoveZoneIdentifier(string path)
    {
        try
        {
            File.Delete(path + ZoneStream);
        }
        catch (FileNotFoundException)
        {
        }
    }
}

/// <summary>Parsed contents of a Zone.Identifier stream ("Mark of the Web").</summary>
public sealed record ZoneIdentifier(int? ZoneId, string? HostUrl, string? ReferrerUrl)
{
    public static ZoneIdentifier Parse(string? text)
    {
        int? zone = null;
        string? host = null, referrer = null;
        foreach (var raw in (text ?? string.Empty).Split('\n'))
        {
            var line = raw.Trim();
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();
            if (key.Equals("ZoneId", StringComparison.OrdinalIgnoreCase) && int.TryParse(value, out var z)) zone = z;
            else if (key.Equals("HostUrl", StringComparison.OrdinalIgnoreCase)) host = value;
            else if (key.Equals("ReferrerUrl", StringComparison.OrdinalIgnoreCase)) referrer = value;
        }

        return new ZoneIdentifier(zone, host, referrer);
    }
}
