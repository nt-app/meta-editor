using MetaEditor.Core.FileSystem;

namespace MetaEditor.Core.Tests;

public class FileSystemTests
{
    [Fact]
    public void Plain_text_has_facts_and_file_properties()
    {
        using var dir = new TempDir();
        var path = dir.File("notes.txt");
        File.WriteAllText(path, "first\r\nsecond\r\nthird");

        var meta = MetadataService.Load(path);
        Assert.Equal("text", meta.Format.Id);
        Assert.Equal("TXT", meta.Format.Badge);
        Assert.False(meta.CanWriteContent);
        Assert.Contains(meta.Facts, f => f.Key == FactKeys.LineEndings && f.Value == "CRLF");
        Assert.Contains(meta.Facts, f => f.Key == FactKeys.Lines && f.Value == "3");
        Assert.Contains(meta.Facts, f => f.Key == FactKeys.Encoding && f.Value == "ASCII");
        Assert.NotNull(meta.FindProperty(PropertyKeys.FsCreated));
    }

    [Fact]
    public void Edits_timestamps_and_attributes()
    {
        using var dir = new TempDir();
        var path = dir.File("notes.txt");
        File.WriteAllText(path, "hello");
        var meta = MetadataService.Load(path);

        var created = new DateTimeOffset(new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Local));
        var modified = new DateTimeOffset(new DateTime(2002, 3, 4, 5, 6, 7, DateTimeKind.Local));
        var saved = Edit.Save(meta, Edit.Values(
            (PropertyKeys.FsCreated, created),
            (PropertyKeys.FsModified, modified),
            (PropertyKeys.FsReadOnly, true),
            (PropertyKeys.FsHidden, true)));

        Assert.Equal(created.LocalDateTime, File.GetCreationTime(path));
        Assert.Equal(modified.LocalDateTime, File.GetLastWriteTime(path));
        var attributes = File.GetAttributes(path);
        Assert.True(attributes.HasFlag(FileAttributes.ReadOnly));
        Assert.True(attributes.HasFlag(FileAttributes.Hidden));
        Assert.Equal(true, saved.GetValue(PropertyKeys.FsReadOnly));

        // Clearing read-only in the same save as a content edit is allowed.
        saved = Edit.Save(saved, Edit.Values((PropertyKeys.FsReadOnly, false), (PropertyKeys.FsHidden, false)));
        Assert.False(File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly));
        Assert.Equal(false, saved.GetValue(PropertyKeys.FsHidden));
    }

    [Fact]
    public void Reads_and_removes_the_mark_of_the_web()
    {
        using var dir = new TempDir();
        var path = dir.File("download.pdf");
        File.WriteAllBytes(path, PdfFactory.Classic("<< /Title (T) >>"));
        File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\nReferrerUrl=https://example.com/\r\nHostUrl=https://example.com/file.pdf\r\n");

        var meta = MetadataService.Load(path);
        var zone = ZoneIdentifier.Parse(meta.GetValue(PropertyKeys.FsZone) as string);
        Assert.Equal(3, zone.ZoneId);
        Assert.Equal("https://example.com/file.pdf", zone.HostUrl);

        // Saving content keeps the mark (ReplaceFile preserves alternate streams)...
        meta = Edit.Save(meta, Edit.Values((PropertyKeys.Title, "Changed")));
        Assert.NotNull(meta.GetValue(PropertyKeys.FsZone));

        // ...and it can be removed explicitly.
        meta = Edit.Save(meta, Edit.Values((PropertyKeys.FsZone, null)));
        Assert.Null(meta.GetValue(PropertyKeys.FsZone));
        Assert.Equal("Changed", meta.GetValue(PropertyKeys.Title));
    }

    [Fact]
    public void Preserves_file_times_when_requested()
    {
        using var dir = new TempDir();
        var path = dir.File("keep.pdf");
        File.WriteAllBytes(path, PdfFactory.Classic("<< /Title (T) >>"));
        var stamp = new DateTime(2010, 10, 10, 10, 10, 10, DateTimeKind.Local);
        File.SetLastWriteTime(path, stamp);
        File.SetCreationTime(path, stamp);

        var meta = MetadataService.Load(path);
        MetadataService.Save(meta, Edit.Values((PropertyKeys.Title, "New")), new SaveOptions { PreserveFileTimes = true });
        Assert.Equal(stamp, File.GetLastWriteTime(path));
        Assert.Equal(stamp, File.GetCreationTime(path));
    }

    [Fact]
    public void Refuses_to_overwrite_a_file_changed_on_disk()
    {
        using var dir = new TempDir();
        var path = dir.File("race.pdf");
        File.WriteAllBytes(path, PdfFactory.Classic("<< /Title (T) >>"));
        var meta = MetadataService.Load(path);
        File.AppendAllText(path, "\n% appended by another program\n");

        var e = Assert.Throws<MetadataSaveException>(() => Edit.Save(meta, Edit.Values((PropertyKeys.Title, "X"))));
        Assert.Equal(SaveErrorKind.ChangedOnDisk, e.Kind);
    }

    [Fact]
    public void Refuses_to_write_read_only_files_unless_the_flag_is_cleared()
    {
        using var dir = new TempDir();
        var path = dir.File("ro.pdf");
        File.WriteAllBytes(path, PdfFactory.Classic("<< /Title (T) >>"));
        File.SetAttributes(path, FileAttributes.ReadOnly);
        var meta = MetadataService.Load(path);

        var e = Assert.Throws<MetadataSaveException>(() => Edit.Save(meta, Edit.Values((PropertyKeys.Title, "X"))));
        Assert.Equal(SaveErrorKind.ReadOnly, e.Kind);

        var saved = Edit.Save(meta, Edit.Values((PropertyKeys.Title, "X"), (PropertyKeys.FsReadOnly, false)));
        Assert.Equal("X", saved.GetValue(PropertyKeys.Title));
    }
}
