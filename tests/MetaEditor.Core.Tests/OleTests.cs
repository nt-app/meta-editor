using MetaEditor.Core.Formats.Ole;
using OpenMcdf;

namespace MetaEditor.Core.Tests;

public class OleTests
{
    private static string CreateDoc(TempDir dir)
    {
        var path = dir.File("legacy.doc");
        var summary = PropertySetStream.Create(OleHandler.FmtIdSummary, 1252);
        var s = summary.Sections[0];
        s.SetString(2, "Old title");
        s.SetString(4, "Alice");
        s.SetString(18, "Microsoft Office Word");
        s.SetFileTime(12, new DateTime(2019, 5, 6, 7, 8, 9, DateTimeKind.Utc).ToFileTimeUtc());
        s.SetFileTime(10, TimeSpan.FromMinutes(75).Ticks);
        s.SetInt32(14, 5);

        var docSummary = PropertySetStream.Create(OleHandler.FmtIdDocSummary, 1252);
        docSummary.Sections[0].SetString(15, "ACME");

        using (var root = RootStorage.Create(path))
        {
            using (var word = root.CreateStream("WordDocument")) word.Write(new byte[512]);
            using (var si = root.CreateStream("\u0005SummaryInformation")) si.Write(summary.Serialize());
            using (var dsi = root.CreateStream("\u0005DocumentSummaryInformation")) dsi.Write(docSummary.Serialize());
            root.Flush();
        }

        return path;
    }

    [Fact]
    public void Reads_summary_information()
    {
        using var dir = new TempDir();
        var meta = MetadataService.Load(CreateDoc(dir));

        Assert.Equal("ole", meta.Format.Id);
        Assert.Equal("DOC", meta.Format.Badge);
        Assert.Equal("Old title", meta.GetValue(PropertyKeys.Title));
        Assert.Equal("Alice", meta.GetValue(PropertyKeys.Author));
        Assert.Equal("ACME", meta.GetValue(PropertyKeys.Company));
        Assert.Equal(75L, meta.GetValue(PropertyKeys.EditingTime));
        Assert.Equal(new DateTimeOffset(2019, 5, 6, 7, 8, 9, TimeSpan.Zero), ((DateTimeOffset)meta.GetValue(PropertyKeys.Created)!).ToUniversalTime());
        Assert.Contains(meta.Facts, f => f.Key == FactKeys.Pages && f.Value == "5");
    }

    [Fact]
    public void Updates_the_copies_Word_keeps_inside_doc_files()
    {
        using var dir = new TempDir();
        var path = dir.Fixture("word97.doc");
        var meta = MetadataService.Load(path);
        Assert.Equal("DOC", meta.Format.Badge);
        Assert.Equal("Fixture Editor", meta.GetValue(PropertyKeys.LastModifiedBy));

        var created = new DateTimeOffset(new DateTime(2023, 4, 5, 6, 7, 0, DateTimeKind.Local));
        Edit.Save(meta, Edit.Values(
            (PropertyKeys.Title, "Новый заголовок документа Word"),
            (PropertyKeys.LastModifiedBy, null),
            (PropertyKeys.Created, created)));

        using (var root = RootStorage.OpenRead(path))
        {
            var (wordCreated, strings) = WordBinary.ReadInfo(root);
            Assert.Equal(created.LocalDateTime, wordCreated);
            Assert.NotNull(strings);
            Assert.Equal("Новый заголовок документа Word", strings[2]);
            Assert.Equal(string.Empty, strings[7]);
            Assert.Equal("Fixture Author", strings[6]);
        }

        // The removed name must not survive anywhere in the file.
        var bytes = File.ReadAllBytes(path);
        Assert.True(bytes.AsSpan().IndexOf(System.Text.Encoding.Unicode.GetBytes("Fixture Editor")) < 0);
        Assert.True(bytes.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes("Fixture Editor")) < 0);

        var reloaded = MetadataService.Load(path);
        Assert.Equal("Новый заголовок документа Word", reloaded.GetValue(PropertyKeys.Title));
        Assert.Null(reloaded.GetValue(PropertyKeys.LastModifiedBy));
    }

    [Fact]
    public void Writes_unicode_values_by_switching_the_code_page()
    {
        using var dir = new TempDir();
        var path = CreateDoc(dir);
        var meta = MetadataService.Load(path);

        var changes = Edit.Values(
            (PropertyKeys.Title, "Заголовок документа"),
            (PropertyKeys.Author, null),
            (PropertyKeys.Manager, "Менеджер"),
            (PropertyKeys.EditingTime, 0L),
            (PropertyKeys.Modified, new DateTimeOffset(2024, 3, 4, 5, 6, 7, TimeSpan.Zero)));
        changes.CustomProperties =
        [
            CustomProperty.Text("Отдел", "Продажи"),
            new CustomProperty("Total", CustomPropertyType.Number, 12.25),
            new CustomProperty("Final", CustomPropertyType.Boolean, false),
        ];
        var saved = Edit.Save(meta, changes);

        Assert.Equal("Заголовок документа", saved.GetValue(PropertyKeys.Title));
        Assert.Null(saved.GetValue(PropertyKeys.Author));
        Assert.Equal("Microsoft Office Word", saved.GetValue(PropertyKeys.Application));
        Assert.Equal("Менеджер", saved.GetValue(PropertyKeys.Manager));
        Assert.Equal("ACME", saved.GetValue(PropertyKeys.Company));
        Assert.Equal(0L, saved.GetValue(PropertyKeys.EditingTime));
        Assert.Equal(new DateTimeOffset(2024, 3, 4, 5, 6, 7, TimeSpan.Zero), ((DateTimeOffset)saved.GetValue(PropertyKeys.Modified)!).ToUniversalTime());
        Assert.Equal(changes.CustomProperties, saved.CustomProperties);
        Assert.Contains(saved.Facts, f => f.Key == FactKeys.Pages && f.Value == "5");

        using var root = RootStorage.OpenRead(path);
        Assert.True(root.ContainsEntry("WordDocument"));
        using var stream = root.OpenStream("\u0005SummaryInformation");
        var data = new byte[stream.Length];
        stream.ReadExactly(data);
        Assert.Equal(PropertySection.CpUnicode, PropertySetStream.Parse(data).Sections[0].CodePage);
    }
}
