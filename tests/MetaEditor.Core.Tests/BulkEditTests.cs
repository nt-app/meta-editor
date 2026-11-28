using MetaEditor.Core.Bulk;

namespace MetaEditor.Core.Tests;

public class BulkEditTests
{
    private static readonly DateTimeOffset From = new(2024, 1, 1, 9, 0, 0, TimeSpan.FromHours(3));
    private static readonly DateTimeOffset To = new(2024, 1, 31, 18, 30, 0, TimeSpan.FromHours(3));

    private static BulkEditRequest Random(BulkTarget target, BulkMode mode) => new()
    {
        Target = target,
        Mode = mode,
        From = From,
        To = To,
        Min = 1,
        Max = 3,
    };

    [Fact]
    public void Random_dates_stay_in_range_with_whole_seconds_and_vary()
    {
        var generator = new BulkValueGenerator(Random(BulkTarget.Property(PropertyKeys.Created), BulkMode.RandomDateTime), new Random(7));
        var values = Enumerable.Range(0, 200).Select(_ => (DateTimeOffset)generator.Next()!).ToList();

        Assert.All(values, v =>
        {
            Assert.InRange(v, From, To);
            Assert.Equal(0, v.Ticks % TimeSpan.TicksPerSecond);
        });
        Assert.True(values.Distinct().Count() > 150, "Every file should get its own random date.");
    }

    [Fact]
    public void Random_dates_never_fall_before_a_fractional_start()
    {
        var from = From.AddMilliseconds(500);
        var request = Random(BulkTarget.Property(PropertyKeys.Created), BulkMode.RandomDateTime) with { From = from, To = from.AddSeconds(2) };
        var generator = new BulkValueGenerator(request, new Random(5));
        Assert.All(Enumerable.Range(0, 50).Select(_ => (DateTimeOffset)generator.Next()!), v => Assert.InRange(v, from, request.To));

        // A range shorter than a whole second still yields a value inside it.
        var tiny = request with { To = from.AddMilliseconds(100) };
        Assert.InRange((DateTimeOffset)new BulkValueGenerator(tiny).Next()!, from, tiny.To);
    }

    [Fact]
    public void Standard_pdf_keys_are_not_used_as_custom_names()
    {
        using var dir = new TempDir();
        var pdfPath = dir.File("a.pdf");
        File.WriteAllBytes(pdfPath, PdfFactory.Classic("<< /Title (T) >>"));
        var pdf = MetadataService.Load(pdfPath);
        Assert.Contains("Title", pdf.ReservedCustomNames);

        var request = new BulkEditRequest { Target = BulkTarget.Custom("Title", CustomPropertyType.Text), Mode = BulkMode.SetValue, Value = "X" };
        Assert.Null(BulkEdit.Plan(pdf, pdf.CustomProperties, request, "X"));
    }

    [Fact]
    public void Random_numbers_cover_the_inclusive_range()
    {
        var generator = new BulkValueGenerator(Random(BulkTarget.Property(PropertyKeys.Revision), BulkMode.RandomNumber), new Random(11));
        var values = Enumerable.Range(0, 300).Select(_ => (long)generator.Next()!).ToHashSet();
        Assert.Equal([1L, 2L, 3L], values.Order());
    }

    [Fact]
    public void A_single_value_range_is_allowed()
    {
        var request = Random(BulkTarget.Property(PropertyKeys.Revision), BulkMode.RandomNumber) with { Min = 5, Max = 5 };
        Assert.Equal(5L, new BulkValueGenerator(request).Next());
        var dates = Random(BulkTarget.Property(PropertyKeys.Created), BulkMode.RandomDateTime) with { To = From };
        Assert.Equal(From, new BulkValueGenerator(dates).Next());
    }

    [Theory]
    [InlineData(BulkMode.RandomDateTime, BulkError.InvalidDateRange)]
    [InlineData(BulkMode.RandomNumber, BulkError.InvalidNumberRange)]
    [InlineData(BulkMode.SetValue, BulkError.MissingValue)]
    public void Invalid_requests_are_rejected(BulkMode mode, BulkError expected)
    {
        var request = new BulkEditRequest
        {
            Target = BulkTarget.Property(PropertyKeys.Created),
            Mode = mode,
            From = To,
            To = From,
            Min = 10,
            Max = 1,
            Value = string.Empty,
        };
        Assert.Equal(expected, request.Validate());
        Assert.Throws<ArgumentException>(() => new BulkValueGenerator(request));
    }

    [Fact]
    public void The_upper_bound_cannot_overflow()
    {
        var request = Random(BulkTarget.Property(PropertyKeys.Revision), BulkMode.RandomNumber) with { Min = 0, Max = long.MaxValue };
        Assert.Equal(BulkError.InvalidNumberRange, request.Validate());
        Assert.Equal(BulkError.MissingCustomName, (request with { Target = BulkTarget.Custom("  ", CustomPropertyType.Number) }).Validate());
    }

    [Fact]
    public void Values_are_converted_to_each_format()
    {
        using var dir = new TempDir();
        var docx = MetadataService.Load(OoxmlTests.CreateDocx(dir));
        var odt = MetadataService.Load(OdfTests.CreateOdt(dir));
        var request = Random(BulkTarget.Property(PropertyKeys.Revision), BulkMode.RandomNumber);

        // OOXML stores the revision as text, OpenDocument as a number.
        Assert.Equal("42", BulkEdit.Plan(docx, docx.CustomProperties, request, 42L)!.Value);
        Assert.Equal(42L, BulkEdit.Plan(odt, odt.CustomProperties, request, 42L)!.Value);

        var text = request with { Mode = BulkMode.SetValue, Value = "draft" };
        Assert.Equal("draft", BulkEdit.Plan(docx, docx.CustomProperties, text, "draft")!.Value);
        Assert.Null(BulkEdit.Plan(odt, odt.CustomProperties, text, "draft"));
    }

    [Fact]
    public void Unsupported_properties_and_modes_are_skipped()
    {
        using var dir = new TempDir();
        var pdfPath = dir.File("a.pdf");
        File.WriteAllBytes(pdfPath, PdfFactory.Classic("<< /Title (T) >>"));
        var pdf = MetadataService.Load(pdfPath);
        var txtPath = dir.File("notes.txt");
        File.WriteAllText(txtPath, "x");
        var txt = MetadataService.Load(txtPath);

        // PDF has no company field; text files have no document properties at all.
        var company = new BulkEditRequest { Target = BulkTarget.Property(PropertyKeys.Company), Mode = BulkMode.SetValue, Value = "ACME" };
        Assert.Null(BulkEdit.Plan(pdf, pdf.CustomProperties, company, "ACME"));
        var title = company with { Target = BulkTarget.Property(PropertyKeys.Title) };
        Assert.Null(BulkEdit.Plan(txt, txt.CustomProperties, title, "ACME"));

        // File times can be changed for any file but not removed.
        Assert.True(BulkEdit.Supports(txt, PropertyKeys.FsModified, BulkMode.RandomDateTime));
        Assert.False(BulkEdit.Supports(txt, PropertyKeys.FsModified, BulkMode.Clear));
        // The internet mark can only be removed, and only where it exists.
        Assert.False(BulkEdit.Supports(txt, PropertyKeys.FsZone, BulkMode.Clear));
    }

    [Fact]
    public void Custom_properties_are_added_replaced_and_removed()
    {
        using var dir = new TempDir();
        var docx = MetadataService.Load(OoxmlTests.CreateDocx(dir));
        var pdfPath = dir.File("a.pdf");
        File.WriteAllBytes(pdfPath, PdfFactory.Classic("<< /Title (T) /Batch (old) >>"));
        var pdf = MetadataService.Load(pdfPath);

        var number = new BulkEditRequest { Target = BulkTarget.Custom("Batch", CustomPropertyType.Number), Mode = BulkMode.RandomNumber, Min = 1, Max = 9 };
        var added = BulkEdit.Plan(docx, docx.CustomProperties, number, 7L)!.CustomProperties!;
        Assert.Equal(new CustomProperty("Batch", CustomPropertyType.Number, 7.0), Assert.Single(added));

        // PDF custom properties are text: the existing "Batch" entry is replaced with the text form.
        var replaced = BulkEdit.Plan(pdf, pdf.CustomProperties, number, 7L)!.CustomProperties!;
        Assert.Equal(CustomProperty.Text("Batch", "7"), Assert.Single(replaced));

        var clear = number with { Mode = BulkMode.Clear };
        Assert.Empty(BulkEdit.Plan(pdf, pdf.CustomProperties, clear, null)!.CustomProperties!);
        Assert.Null(BulkEdit.Plan(docx, docx.CustomProperties, clear, null));
    }

    [Fact]
    public void Random_dates_are_written_to_every_file()
    {
        using var dir = new TempDir();
        var paths = Enumerable.Range(0, 5).Select(i =>
        {
            var path = dir.File($"doc{i}.pdf");
            File.WriteAllBytes(path, PdfFactory.Classic("<< /Title (T) >>"));
            return path;
        }).ToList();

        var request = new BulkEditRequest
        {
            Target = BulkTarget.Property(PropertyKeys.Created),
            Mode = BulkMode.RandomDateTime,
            From = From,
            To = To,
        };
        var generator = new BulkValueGenerator(request, new Random(3));
        foreach (var path in paths)
        {
            var metadata = MetadataService.Load(path);
            var change = BulkEdit.Plan(metadata, metadata.CustomProperties, request, generator.Next())!;
            Edit.Save(metadata, Edit.Values((change.Key!, change.Value)));
        }

        var created = paths.Select(p => (DateTimeOffset)MetadataService.Load(p).GetValue(PropertyKeys.Created)!).ToList();
        Assert.All(created, c => Assert.InRange(c, From, To));
        Assert.True(created.Distinct().Count() > 1);
    }
}
