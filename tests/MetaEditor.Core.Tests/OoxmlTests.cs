using System.IO.Compression;
using DocumentFormat.OpenXml.CustomProperties;
using DocumentFormat.OpenXml.Packaging;
using Workbook = DocumentFormat.OpenXml.Spreadsheet.Workbook;
using Sheets = DocumentFormat.OpenXml.Spreadsheet.Sheets;
using DocumentFormat.OpenXml.VariantTypes;
using DocumentFormat.OpenXml.Wordprocessing;
using Ext = DocumentFormat.OpenXml.ExtendedProperties;

namespace MetaEditor.Core.Tests;

public class OoxmlTests
{
    internal static string CreateDocx(TempDir dir)
    {
        var path = dir.File("report.docx");
        using (var doc = WordprocessingDocument.Create(path, DocumentFormat.OpenXml.WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            main.Document = new Document(new Body(new Paragraph(new Run(new Text("Hello")))));
            doc.PackageProperties.Title = "Original title";
            doc.PackageProperties.Creator = "Alice";
            doc.PackageProperties.LastModifiedBy = "Alice";
            doc.PackageProperties.Keywords = "alpha; beta";
            doc.PackageProperties.Created = new DateTime(2021, 3, 4, 5, 6, 7, DateTimeKind.Utc);
            var ext = doc.AddExtendedFilePropertiesPart();
            ext.Properties = new Ext.Properties(
                new Ext.Application("Microsoft Office Word"),
                new Ext.Company("ACME"),
                new Ext.Pages("3"),
                new Ext.Words("120"),
                new Ext.TotalTime("42"));
        }

        return path;
    }

    [Fact]
    public void Reads_core_and_extended_properties()
    {
        using var dir = new TempDir();
        var meta = MetadataService.Load(CreateDocx(dir));

        Assert.Equal("ooxml", meta.Format.Id);
        Assert.Equal("DOCX", meta.Format.Badge);
        Assert.Equal(FormatFamily.WordProcessing, meta.Format.Family);
        Assert.Equal("Original title", meta.GetValue(PropertyKeys.Title));
        Assert.Equal("Alice", meta.GetValue(PropertyKeys.Author));
        Assert.Equal("ACME", meta.GetValue(PropertyKeys.Company));
        Assert.Equal(42L, meta.GetValue(PropertyKeys.EditingTime));
        Assert.Equal(new DateTimeOffset(2021, 3, 4, 5, 6, 7, TimeSpan.Zero), meta.GetValue(PropertyKeys.Created));
        Assert.Contains(meta.Facts, f => f.Key == FactKeys.Pages && f.Value == "3");
    }

    [Fact]
    public void Writes_properties_readable_by_the_Open_XML_SDK()
    {
        using var dir = new TempDir();
        var path = CreateDocx(dir);
        var meta = MetadataService.Load(path);

        var changes = Edit.Values(
            (PropertyKeys.Title, "Отчёт <2024> & итоги"),
            (PropertyKeys.Author, null),
            (PropertyKeys.LastModifiedBy, "Борис"),
            (PropertyKeys.Company, "Contoso"),
            (PropertyKeys.Manager, "Carol"),
            (PropertyKeys.EditingTime, null),
            (PropertyKeys.Created, new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.FromHours(3))));
        var due = new DateTimeOffset(2025, 6, 1, 12, 0, 0, TimeSpan.Zero);
        changes.CustomProperties =
        [
            CustomProperty.Text("Клиент", "ООО «Ромашка»"),
            new CustomProperty("Budget", CustomPropertyType.Number, 1234.5),
            new CustomProperty("Count", CustomPropertyType.Number, 7.0),
            new CustomProperty("Approved", CustomPropertyType.Boolean, true),
            new CustomProperty("Due", CustomPropertyType.Date, due),
        ];

        var saved = Edit.Save(meta, changes);
        Assert.Equal("Отчёт <2024> & итоги", saved.GetValue(PropertyKeys.Title));
        Assert.Null(saved.GetValue(PropertyKeys.Author));
        Assert.Null(saved.GetValue(PropertyKeys.EditingTime));
        Assert.Equal(5, saved.CustomProperties.Count);
        Assert.Equal(changes.CustomProperties, saved.CustomProperties);

        using var doc = WordprocessingDocument.Open(path, false);
        Assert.Equal("Отчёт <2024> & итоги", doc.PackageProperties.Title);
        Assert.True(string.IsNullOrEmpty(doc.PackageProperties.Creator));
        Assert.Equal("Борис", doc.PackageProperties.LastModifiedBy);
        Assert.Equal(new DateTime(2024, 1, 2, 0, 4, 5, DateTimeKind.Utc), doc.PackageProperties.Created?.ToUniversalTime());
        Assert.Equal("Contoso", doc.ExtendedFilePropertiesPart!.Properties!.Company!.Text);
        Assert.Equal("Carol", doc.ExtendedFilePropertiesPart!.Properties!.Manager!.Text);
        Assert.Null(doc.ExtendedFilePropertiesPart!.Properties!.TotalTime);

        var custom = doc.CustomFilePropertiesPart!.Properties!.Elements<CustomDocumentProperty>().ToList();
        Assert.Equal(5, custom.Count);
        Assert.Equal("ООО «Ромашка»", custom.Single(p => p.Name == "Клиент").VTLPWSTR!.Text);
        Assert.Equal("1234.5", custom.Single(p => p.Name == "Budget").VTDouble!.Text);
        Assert.Equal("7", custom.Single(p => p.Name == "Count").VTInt32!.Text);
        Assert.Equal("true", custom.Single(p => p.Name == "Approved").VTBool!.Text);
        Assert.NotNull(custom.Single(p => p.Name == "Due").VTFileTime);
        Assert.Equal(Enumerable.Range(2, 5).Select(i => i.ToString()), custom.Select(p => p.PropertyId!.Value.ToString()));
    }

    [Fact]
    public void Adds_and_removes_the_custom_properties_part()
    {
        using var dir = new TempDir();
        var path = dir.File("book.xlsx");
        using (var doc = SpreadsheetDocument.Create(path, DocumentFormat.OpenXml.SpreadsheetDocumentType.Workbook))
        {
            var wb = doc.AddWorkbookPart();
            wb.Workbook = new Workbook(new Sheets());
        }

        var meta = MetadataService.Load(path);
        Assert.Equal(FormatFamily.Spreadsheet, meta.Format.Family);
        Assert.Empty(meta.CustomProperties);

        var changes = Edit.Values((PropertyKeys.Title, "Budget"), (PropertyKeys.Company, "ACME"));
        changes.CustomProperties = [CustomProperty.Text("Project", "Apollo")];
        meta = Edit.Save(meta, changes);

        using (var doc = SpreadsheetDocument.Open(path, false))
        {
            Assert.Equal("Budget", doc.PackageProperties.Title);
            Assert.Equal("ACME", doc.ExtendedFilePropertiesPart!.Properties!.Company!.Text);
            Assert.Equal("Apollo", doc.CustomFilePropertiesPart!.Properties!.Elements<CustomDocumentProperty>().Single().VTLPWSTR!.Text);
        }

        Edit.Save(meta, new MetadataChanges { CustomProperties = [] });
        using (var zip = ZipFile.OpenRead(path))
            Assert.DoesNotContain(zip.Entries, e => e.FullName.Contains("custom.xml"));
        using (var doc = SpreadsheetDocument.Open(path, false))
            Assert.Null(doc.CustomFilePropertiesPart);
    }
}
