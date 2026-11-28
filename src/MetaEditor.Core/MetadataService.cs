using System.Text;
using MetaEditor.Core.FileSystem;
using MetaEditor.Core.Formats;
using MetaEditor.Core.Formats.Ole;
using MetaEditor.Core.Formats.OpenDocument;
using MetaEditor.Core.Formats.OpenXml;
using MetaEditor.Core.Formats.Pdf;
using MetaEditor.Core.Formats.Rtf;
using MetaEditor.Core.Formats.Text;

namespace MetaEditor.Core;

/// <summary>Reasons a save can fail that the user can act on.</summary>
public enum SaveErrorKind
{
    Unknown,
    /// <summary>The file was changed by another program after it was loaded.</summary>
    ChangedOnDisk,
    /// <summary>The file has the read-only attribute.</summary>
    ReadOnly,
    /// <summary>Another program has the file open.</summary>
    Locked,
    AccessDenied,
    NotFound,
    /// <summary>The format (or this particular file) does not allow editing the document properties.</summary>
    ContentNotWritable,
}

public sealed class MetadataSaveException(SaveErrorKind kind, string message, Exception? inner = null) : Exception(message, inner)
{
    public SaveErrorKind Kind { get; } = kind;
}

/// <summary>Entry point for reading and writing document metadata.</summary>
public static class MetadataService
{
    private static readonly IFormatHandler[] Handlers =
    [
        new PdfHandler(),
        new OoxmlHandler(),
        new OdfHandler(),
        new OleHandler(),
        new RtfHandler(),
    ];

    private static readonly TextHandler Fallback = new();

    static MetadataService() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>File extensions with embedded metadata support, for file dialogs.</summary>
    public static IReadOnlyList<string> DocumentExtensions { get; } =
    [
        "pdf", "docx", "docm", "dotx", "dotm", "xlsx", "xlsm", "xltx", "xltm", "xlsb", "pptx", "pptm", "potx", "ppsx", "vsdx",
        "odt", "ods", "odp", "odg", "ott", "ots", "otp", "rtf", "doc", "dot", "xls", "xlt", "ppt", "pot", "pps", "vsd", "pub",
    ];

    public static DocumentMetadata Load(string path)
    {
        path = Path.GetFullPath(path);
        var probe = FileProbe.Create(path);
        IFormatHandler handler = Fallback;
        MetadataBuilder builder;
        try
        {
            handler = Handlers.FirstOrDefault(h => h.CanHandle(probe)) ?? Fallback;
            builder = handler.Read(probe);
        }
        catch (Exception e) when (e is not OutOfMemoryException and not UnauthorizedAccessException and not FileNotFoundException)
        {
            builder = new MetadataBuilder(FallbackFormat(probe)) { CanWriteContent = false };
            builder.Notices.Add(new DocumentNotice(NoticeCodes.ReadError, NoticeSeverity.Error, e.Message));
            handler = Fallback;
        }

        FileSystemMetadata.Read(path, builder);
        return new DocumentMetadata
        {
            Path = path,
            Format = builder.Format,
            Length = probe.Length,
            Properties = builder.Properties,
            Values = builder.Values,
            SupportsCustomProperties = builder.SupportsCustomProperties && builder.CanWriteContent,
            CustomPropertyTypes = builder.CustomPropertyTypes,
            CustomProperties = builder.CustomProperties,
            ReservedCustomNames = builder.ReservedCustomNames,
            Facts = builder.Facts,
            Notices = builder.Notices,
            CanWriteContent = builder.CanWriteContent && handler != Fallback,
            HandlerState = builder.State,
            Handler = handler,
        };

        static FormatInfo FallbackFormat(FileProbe probe)
        {
            var badge = probe.Extension is { Length: > 0 and <= 5 } ? probe.Extension.ToUpperInvariant() : "FILE";
            return new FormatInfo("file", badge, FormatFamily.Other);
        }
    }

    public static SaveResult Save(DocumentMetadata original, MetadataChanges changes, SaveOptions? options = null)
    {
        options ??= SaveOptions.Default;
        var path = original.Path;
        var notices = new List<DocumentNotice>();
        var info = new FileInfo(path);
        if (!info.Exists) throw new MetadataSaveException(SaveErrorKind.NotFound, $"File not found: {path}");

        var loadedWrite = original.GetValue(PropertyKeys.FsModified) as DateTimeOffset?;
        if (info.Length != original.Length ||
            loadedWrite is { } lw && Math.Abs((info.LastWriteTimeUtc - lw.UtcDateTime).TotalSeconds) > 2)
            throw new MetadataSaveException(SaveErrorKind.ChangedOnDisk, "The file was modified by another program.");

        var wantReadOnly = changes.TryGet(PropertyKeys.FsReadOnly, out var ro) ? ro as bool? ?? false : original.GetValue(PropertyKeys.FsReadOnly) as bool? ?? false;
        var wantHidden = changes.TryGet(PropertyKeys.FsHidden, out var hid) ? hid as bool? ?? false : original.GetValue(PropertyKeys.FsHidden) as bool? ?? false;

        try
        {
            if (changes.HasContentChanges)
            {
                if (!original.CanWriteContent || original.Handler is null)
                    throw new MetadataSaveException(SaveErrorKind.ContentNotWritable, "Document properties of this file cannot be changed.");
                if (info.IsReadOnly)
                {
                    if (wantReadOnly)
                        throw new MetadataSaveException(SaveErrorKind.ReadOnly, "The file is read-only.");
                    info.IsReadOnly = false;
                }

                var contentChanges = new MetadataChanges { CustomProperties = changes.CustomProperties };
                foreach (var (key, value) in changes.Values)
                    if (!PropertyKeys.IsFileSystem(key)) contentChanges.Values[key] = value;

                var temp = Path.Combine(info.DirectoryName!, $".{info.Name}.{Guid.NewGuid():N}.tmp");
                try
                {
                    original.Handler.Write(path, temp, original, contentChanges, options, notices);
                    var tempInfo = new FileInfo(temp);
                    if (tempInfo.IsReadOnly) tempInfo.IsReadOnly = false;
                    File.Replace(temp, path, null, ignoreMetadataErrors: true);
                }
                finally
                {
                    if (File.Exists(temp))
                    {
                        try { File.Delete(temp); } catch (IOException) { }
                    }
                }
            }

            ApplyFileSystemChanges(path, original, changes, options, wantReadOnly, wantHidden);
        }
        catch (MetadataSaveException)
        {
            throw;
        }
        catch (UnauthorizedAccessException e)
        {
            throw new MetadataSaveException(SaveErrorKind.AccessDenied, e.Message, e);
        }
        catch (IOException e) when (e.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021) or unchecked((int)0x800704C8))
        {
            throw new MetadataSaveException(SaveErrorKind.Locked, e.Message, e);
        }
        catch (IOException e) when (e.HResult == unchecked((int)0x80070005))
        {
            throw new MetadataSaveException(SaveErrorKind.AccessDenied, e.Message, e);
        }

        return new SaveResult(Load(path), notices);
    }

    private static void ApplyFileSystemChanges(string path, DocumentMetadata original, MetadataChanges changes, SaveOptions options,
        bool wantReadOnly, bool wantHidden)
    {
        if (changes.TryGet(PropertyKeys.FsZone, out var zone) && zone is null)
            FileSystemMetadata.RemoveZoneIdentifier(path);

        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);

        DateTime? Original(string key) => (original.GetValue(key) as DateTimeOffset?)?.LocalDateTime;

        if (changes.TryGet(PropertyKeys.FsCreated, out var created) && created is DateTimeOffset c)
            File.SetCreationTime(path, c.LocalDateTime);

        if (changes.TryGet(PropertyKeys.FsModified, out var modified) && modified is DateTimeOffset m)
            File.SetLastWriteTime(path, m.LocalDateTime);
        else if (options.PreserveFileTimes && changes.HasContentChanges && Original(PropertyKeys.FsModified) is { } om)
            File.SetLastWriteTime(path, om);

        if (changes.TryGet(PropertyKeys.FsAccessed, out var accessed) && accessed is DateTimeOffset a)
            File.SetLastAccessTime(path, a.LocalDateTime);
        else if (options.PreserveFileTimes && changes.HasContentChanges && Original(PropertyKeys.FsAccessed) is { } oa)
            File.SetLastAccessTime(path, oa);

        attributes = File.GetAttributes(path);
        attributes = wantHidden ? attributes | FileAttributes.Hidden : attributes & ~FileAttributes.Hidden;
        attributes = wantReadOnly ? attributes | FileAttributes.ReadOnly : attributes & ~FileAttributes.ReadOnly;
        if (attributes == 0) attributes = FileAttributes.Normal;
        File.SetAttributes(path, attributes);
    }
}
