using System.Text;

namespace MetaEditor.Core.Tests;

public class RtfTests
{
    private const string Sample =
        "{\\rtf1\\ansi\\ansicpg1251\\deff0{\\fonttbl{\\f0\\fswiss Arial;}}{\\colortbl;\\red0\\green0\\blue0;}" +
        "{\\*\\generator Riched20 10.0.22621;}" +
        "{\\info{\\title Old title}{\\author \\'c8\\'e2\\'e0\\'ed}{\\operator Ivan}{\\creatim\\yr2020\\mo1\\dy2\\hr3\\min4}" +
        "{\\version7}{\\edmins12}{\\nofpages3}{\\nofwords100}}" +
        "{\\*\\userprops {\\propname Client}\\proptype30{\\staticval ACME}{\\propname Budget}\\proptype3{\\staticval 42}}" +
        "\\viewkind4\\uc1\\pard\\f0\\fs20 Hello \\'cf\\'f0\\'e8\\'e2\\'e5\\'f2 {\\b bold}\\par\n}";

    private static string Write(TempDir dir, string content, string name = "doc.rtf")
    {
        var path = dir.File(name);
        File.WriteAllBytes(path, Encoding.Latin1.GetBytes(content));
        return path;
    }

    [Fact]
    public void Reads_info_group_with_code_page()
    {
        using var dir = new TempDir();
        var meta = MetadataService.Load(Write(dir, Sample));

        Assert.Equal("rtf", meta.Format.Id);
        Assert.Equal("Old title", meta.GetValue(PropertyKeys.Title));
        Assert.Equal("Иван", meta.GetValue(PropertyKeys.Author));
        Assert.Equal("Ivan", meta.GetValue(PropertyKeys.LastModifiedBy));
        Assert.Equal("Riched20 10.0.22621", meta.GetValue(PropertyKeys.Application));
        Assert.Equal(7L, meta.GetValue(PropertyKeys.Revision));
        Assert.Equal(12L, meta.GetValue(PropertyKeys.EditingTime));
        Assert.Equal(new DateTime(2020, 1, 2, 3, 4, 0), ((DateTimeOffset)meta.GetValue(PropertyKeys.Created)!).DateTime);
        Assert.Equal([CustomProperty.Text("Client", "ACME"), new CustomProperty("Budget", CustomPropertyType.Number, 42.0)], meta.CustomProperties);
    }

    [Fact]
    public void Writes_unicode_values_and_keeps_the_body()
    {
        using var dir = new TempDir();
        var path = Write(dir, Sample);
        var meta = MetadataService.Load(path);

        var changes = Edit.Values(
            (PropertyKeys.Title, "Новый {заголовок} \\ 2024 🙂"),
            (PropertyKeys.Author, null),
            (PropertyKeys.Keywords, "rtf, тест"),
            (PropertyKeys.Company, "Contoso"),
            (PropertyKeys.Application, "Meta Editor"),
            (PropertyKeys.Modified, new DateTimeOffset(new DateTime(2024, 2, 3, 4, 5, 6, DateTimeKind.Local))));
        changes.CustomProperties = [CustomProperty.Text("Client", "Ромашка"), new CustomProperty("Done", CustomPropertyType.Boolean, true)];
        var saved = Edit.Save(meta, changes);

        Assert.Equal("Новый {заголовок} \\ 2024 🙂", saved.GetValue(PropertyKeys.Title));
        Assert.Null(saved.GetValue(PropertyKeys.Author));
        Assert.Equal("rtf, тест", saved.GetValue(PropertyKeys.Keywords));
        Assert.Equal("Contoso", saved.GetValue(PropertyKeys.Company));
        Assert.Equal("Ivan", saved.GetValue(PropertyKeys.LastModifiedBy));
        Assert.Equal("Meta Editor", saved.GetValue(PropertyKeys.Application));
        Assert.Equal(new DateTime(2024, 2, 3, 4, 5, 6), ((DateTimeOffset)saved.GetValue(PropertyKeys.Modified)!).DateTime);
        Assert.Equal(changes.CustomProperties, saved.CustomProperties);

        var text = Encoding.Latin1.GetString(File.ReadAllBytes(path));
        Assert.EndsWith("\\viewkind4\\uc1\\pard\\f0\\fs20 Hello \\'cf\\'f0\\'e8\\'e2\\'e5\\'f2 {\\b bold}\\par\n}", text);
        Assert.Contains("{\\nofpages3}", text);
        Assert.DoesNotContain("\\'c8\\'e2\\'e0\\'ed", text);
    }

    [Fact]
    public void Inserts_an_info_group_when_missing()
    {
        using var dir = new TempDir();
        var path = Write(dir, "{\\rtf1\\ansi{\\fonttbl{\\f0 Arial;}}\\f0 Plain text\\par}");
        var meta = MetadataService.Load(path);
        Assert.Null(meta.GetValue(PropertyKeys.Title));

        var saved = Edit.Save(meta, Edit.Values((PropertyKeys.Title, "Added"), (PropertyKeys.Author, "Me")));
        Assert.Equal("Added", saved.GetValue(PropertyKeys.Title));
        Assert.Equal("Me", saved.GetValue(PropertyKeys.Author));
        var text = Encoding.Latin1.GetString(File.ReadAllBytes(path));
        Assert.StartsWith("{\\rtf1\\ansi{\\fonttbl{\\f0 Arial;}}{\\info", text);
        Assert.EndsWith("\\f0 Plain text\\par}", text);
    }
}
