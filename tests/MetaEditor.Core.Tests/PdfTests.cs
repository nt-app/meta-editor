using System.Text;
using MetaEditor.Core.Formats.Pdf;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace MetaEditor.Core.Tests;

public class PdfTests
{
    private const string Info = "<< /Title (Quarterly report) /Author (Alice Original) /Subject (Finance) /Keywords (q1, report) " +
                                "/Creator (Writer 1.0) /Producer (Producer 2.0) /CreationDate (D:20200102030405+03'00') /Department (Sales) >>";

    private static PdfDocument OpenStrict(string path, string? password = null) =>
        PdfDocument.Open(path, new ParsingOptions { UseLenientParsing = false, Password = password ?? string.Empty });

    [Fact]
    public void Reads_info_dictionary()
    {
        using var dir = new TempDir();
        var path = dir.File("a.pdf");
        File.WriteAllBytes(path, PdfFactory.Classic(Info));

        var meta = MetadataService.Load(path);

        Assert.Equal("pdf", meta.Format.Id);
        Assert.Equal("Quarterly report", meta.GetValue(PropertyKeys.Title));
        Assert.Equal("Alice Original", meta.GetValue(PropertyKeys.Author));
        Assert.Equal("Writer 1.0", meta.GetValue(PropertyKeys.Application));
        Assert.Equal("Producer 2.0", meta.GetValue(PropertyKeys.Producer));
        Assert.Equal(new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.FromHours(3)), meta.GetValue(PropertyKeys.Created));
        Assert.Contains(meta.CustomProperties, p => p.Name == "Department" && (string)p.Value == "Sales");
        Assert.Contains(meta.Facts, f => f.Key == FactKeys.Pages && f.Value == "1");
        Assert.True(meta.CanWriteContent);
    }

    [Theory]
    [InlineData(PdfSaveMode.Rewrite)]
    [InlineData(PdfSaveMode.Incremental)]
    public void Writes_info_and_is_readable_by_PdfPig(PdfSaveMode mode)
    {
        using var dir = new TempDir();
        var path = dir.File("a.pdf");
        var original = PdfFactory.Classic(Info);
        File.WriteAllBytes(path, original);
        var meta = MetadataService.Load(path);

        var changes = Edit.Values(
            (PropertyKeys.Title, "Отчёт за квартал — Q1"),
            (PropertyKeys.Author, null),
            (PropertyKeys.Keywords, "финансы; отчёт"),
            (PropertyKeys.Modified, new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.FromHours(-5))));
        changes.CustomProperties = [CustomProperty.Text("Department", "Маркетинг"), CustomProperty.Text("Reviewer", "Bob")];
        var saved = Edit.Save(meta, changes, mode);

        Assert.Equal("Отчёт за квартал — Q1", saved.GetValue(PropertyKeys.Title));
        Assert.Null(saved.GetValue(PropertyKeys.Author));
        Assert.Equal("Finance", saved.GetValue(PropertyKeys.Subject));
        Assert.Equal(new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.FromHours(-5)), saved.GetValue(PropertyKeys.Modified));
        Assert.Equal(2, saved.CustomProperties.Count);
        Assert.Contains(saved.CustomProperties, p => p.Name == "Department" && (string)p.Value == "Маркетинг");

        using (var pdf = OpenStrict(path))
        {
            Assert.Equal(1, pdf.NumberOfPages);
            Assert.Equal("Отчёт за квартал — Q1", pdf.Information.Title);
            Assert.Null(pdf.Information.Author);
            Assert.Equal("финансы; отчёт", pdf.Information.Keywords);
            Assert.Equal("Producer 2.0", pdf.Information.Producer);
        }

        var bytes = File.ReadAllBytes(path);
        if (mode == PdfSaveMode.Incremental)
        {
            Assert.True(bytes.AsSpan().StartsWith(original), "An incremental update must keep the original bytes.");
        }
        else
        {
            Assert.False(Edit.Contains(bytes, "Alice Original"), "A rewrite must not keep the removed author.");
            Assert.False(Edit.Contains(bytes, "Quarterly report"), "A rewrite must not keep the old title.");
        }
    }

    [Theory]
    [InlineData(PdfSaveMode.Rewrite)]
    [InlineData(PdfSaveMode.Incremental)]
    public void Handles_xref_streams_and_object_streams(PdfSaveMode mode)
    {
        using var dir = new TempDir();
        var path = dir.File("c.pdf");
        File.WriteAllBytes(path, PdfFactory.Compressed(Info));

        var meta = MetadataService.Load(path);
        Assert.Equal("Quarterly report", meta.GetValue(PropertyKeys.Title));
        Assert.Equal("Alice Original", meta.GetValue(PropertyKeys.Author));

        var saved = Edit.Save(meta, Edit.Values((PropertyKeys.Title, "New title"), (PropertyKeys.Author, "Bob")), mode);
        Assert.Equal("New title", saved.GetValue(PropertyKeys.Title));
        Assert.Equal("Bob", saved.GetValue(PropertyKeys.Author));
        Assert.Equal("Finance", saved.GetValue(PropertyKeys.Subject));

        using var pdf = OpenStrict(path);
        Assert.Equal(1, pdf.NumberOfPages);
        Assert.Equal("New title", pdf.Information.Title);
        Assert.Equal("Bob", pdf.Information.Author);

        var file = PdfFile.Load(File.ReadAllBytes(path));
        if (mode == PdfSaveMode.Rewrite)
        {
            Assert.True(file.UsesObjectStreams, "Object streams should be preserved when rewriting.");
            Assert.False(Edit.Contains(File.ReadAllBytes(path), "Alice Original"));
        }
    }

    [Fact]
    public void Keeps_xmp_in_sync()
    {
        using var dir = new TempDir();
        var path = dir.File("x.pdf");
        File.WriteAllBytes(path, PdfFactory.Classic(Info, PdfFactory.Xmp("Quarterly report")));

        var meta = MetadataService.Load(path);
        Edit.Save(meta, Edit.Values(
            (PropertyKeys.Title, "Годовой отчёт"),
            (PropertyKeys.Author, null),
            (PropertyKeys.Application, "Meta Editor")));

        var file = PdfFile.Load(File.ReadAllBytes(path));
        var stream = (PdfStream)file.Resolve(file.Catalog!["Metadata"])!;
        var xml = Encoding.UTF8.GetString(file.DecodeStream(stream)!);
        Assert.Contains("Годовой отчёт", xml);
        Assert.DoesNotContain("Alice Original", xml);
        Assert.DoesNotContain("<dc:creator", xml);
        Assert.Contains("Meta Editor", xml);
        Assert.Contains("Test Producer", xml);
        Assert.DoesNotContain("2020-01-01T00:00:00Z", xml); // MetadataDate was refreshed
        Assert.StartsWith("<?xpacket begin=", xml);
        Assert.EndsWith("<?xpacket end=\"w\"?>", xml);
        Assert.Equal("Годовой отчёт", MetadataService.Load(path).GetValue(PropertyKeys.Title));
    }

    [Fact]
    public void Repairs_files_with_broken_cross_reference_offsets()
    {
        using var dir = new TempDir();
        var path = dir.File("broken.pdf");
        var bytes = PdfFactory.Classic(Info);
        var text = Encoding.Latin1.GetString(bytes);
        // Corrupt the startxref value.
        var at = text.LastIndexOf("startxref\n", StringComparison.Ordinal) + "startxref\n".Length;
        var end = text.IndexOf('\n', at);
        text = text[..at] + "999999" + text[end..];
        File.WriteAllBytes(path, Encoding.Latin1.GetBytes(text));

        var meta = MetadataService.Load(path);
        Assert.Equal("Quarterly report", meta.GetValue(PropertyKeys.Title));
        Assert.Contains(meta.Notices, n => n.Code == NoticeCodes.PdfRepaired);

        Edit.Save(meta, Edit.Values((PropertyKeys.Title, "Fixed")));
        using var pdf = OpenStrict(path);
        Assert.Equal("Fixed", pdf.Information.Title);
    }

    [Fact]
    public void Creates_info_dictionary_when_missing()
    {
        using var dir = new TempDir();
        var path = dir.File("noinfo.pdf");
        var text = Encoding.Latin1.GetString(PdfFactory.Classic("<< >>")).Replace(" /Info 5 0 R", string.Empty);
        File.WriteAllBytes(path, Encoding.Latin1.GetBytes(text));

        var meta = MetadataService.Load(path);
        Assert.Null(meta.GetValue(PropertyKeys.Title));
        var saved = Edit.Save(meta, Edit.Values((PropertyKeys.Title, "Brand new")));
        Assert.Equal("Brand new", saved.GetValue(PropertyKeys.Title));
        using var pdf = OpenStrict(path);
        Assert.Equal("Brand new", pdf.Information.Title);
    }

    [Theory]
    [InlineData("rc4-40.pdf", "RC4 40-bit")]
    [InlineData("rc4-128.pdf", "RC4 128-bit")]
    [InlineData("aes-128.pdf", "AES-128")]
    [InlineData("aes-256.pdf", "AES-256")]
    public void Edits_encrypted_documents_with_empty_user_password(string fixture, string cipher)
    {
        using var dir = new TempDir();
        var path = dir.Fixture(fixture);

        var meta = MetadataService.Load(path);
        Assert.True(meta.CanWriteContent);
        Assert.Contains(meta.Facts, f => f.Key == FactKeys.Encryption && f.Value == cipher);
        Assert.Equal("Encrypted title", meta.GetValue(PropertyKeys.Title));
        Assert.Equal("Alice", meta.GetValue(PropertyKeys.Author));

        foreach (var mode in new[] { PdfSaveMode.Incremental, PdfSaveMode.Rewrite })
        {
            meta = MetadataService.Load(path);
            var title = $"Зашифрованный {mode}";
            var saved = Edit.Save(meta, Edit.Values((PropertyKeys.Title, title), (PropertyKeys.Author, null)), mode);
            Assert.Equal(title, saved.GetValue(PropertyKeys.Title));
            Assert.Null(saved.GetValue(PropertyKeys.Author));
            Assert.Contains(saved.Facts, f => f.Key == FactKeys.Encryption && f.Value == cipher);
            Assert.Contains(saved.Facts, f => f.Key == FactKeys.Pages && f.Value == "1");
        }
    }

    [Fact]
    public void Reports_documents_that_need_a_password()
    {
        using var dir = new TempDir();
        var meta = MetadataService.Load(dir.Fixture("user-password.pdf"));
        Assert.False(meta.CanWriteContent);
        Assert.Contains(meta.Notices, n => n.Code == NoticeCodes.PdfPasswordProtected);
        // File system properties stay editable.
        Assert.NotNull(meta.FindProperty(PropertyKeys.FsModified));
    }
}
