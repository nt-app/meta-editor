using System.IO.Compression;
using System.Text;

namespace MetaEditor.Core.Tests;

public class OdfTests
{
    private const string Mime = "application/vnd.oasis.opendocument.text";

    private const string Meta = """
        <?xml version="1.0" encoding="UTF-8"?>
        <office:document-meta xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0" xmlns:meta="urn:oasis:names:tc:opendocument:xmlns:meta:1.0" xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:xlink="http://www.w3.org/1999/xlink" office:version="1.3">
          <office:meta>
            <meta:creation-date>2022-05-06T07:08:09.123000000</meta:creation-date>
            <dc:date>2022-06-07T08:09:10</dc:date>
            <meta:editing-duration>PT1H30M</meta:editing-duration>
            <meta:editing-cycles>4</meta:editing-cycles>
            <meta:generator>LibreOffice/7.6</meta:generator>
            <dc:title>Draft</dc:title>
            <meta:keyword>one</meta:keyword>
            <meta:keyword>two</meta:keyword>
            <meta:initial-creator>Alice</meta:initial-creator>
            <dc:creator>Bob</dc:creator>
            <meta:document-statistic meta:page-count="2" meta:word-count="345"/>
            <meta:user-defined meta:name="Client" meta:value-type="string">ACME</meta:user-defined>
            <meta:user-defined meta:name="Weird" meta:value-type="time">PT2H</meta:user-defined>
          </office:meta>
        </office:document-meta>
        """;

    internal static string CreateOdt(TempDir dir)
    {
        var path = dir.File("doc.odt");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            var mime = zip.CreateEntry("mimetype", CompressionLevel.NoCompression);
            using (var s = mime.Open()) s.Write(Encoding.ASCII.GetBytes(Mime));
            Add(zip, "content.xml", "<office:document-content xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\"/>");
            Add(zip, "meta.xml", Meta);
            Add(zip, "META-INF/manifest.xml",
                "<manifest:manifest xmlns:manifest=\"urn:oasis:names:tc:opendocument:xmlns:manifest:1.0\">" +
                "<manifest:file-entry manifest:full-path=\"/\" manifest:media-type=\"" + Mime + "\"/>" +
                "<manifest:file-entry manifest:full-path=\"meta.xml\" manifest:media-type=\"text/xml\"/></manifest:manifest>");
        }

        return path;

        static void Add(ZipArchive zip, string name, string text)
        {
            using var s = zip.CreateEntry(name).Open();
            s.Write(Encoding.UTF8.GetBytes(text));
        }
    }

    [Fact]
    public void Reads_meta_xml()
    {
        using var dir = new TempDir();
        var meta = MetadataService.Load(CreateOdt(dir));

        Assert.Equal("odf", meta.Format.Id);
        Assert.Equal("ODT", meta.Format.Badge);
        Assert.Equal("Draft", meta.GetValue(PropertyKeys.Title));
        Assert.Equal("one, two", meta.GetValue(PropertyKeys.Keywords));
        Assert.Equal("Alice", meta.GetValue(PropertyKeys.Author));
        Assert.Equal("Bob", meta.GetValue(PropertyKeys.LastModifiedBy));
        Assert.Equal(90L, meta.GetValue(PropertyKeys.EditingTime));
        Assert.Equal(4L, meta.GetValue(PropertyKeys.Revision));
        Assert.Equal(new DateTime(2022, 5, 6, 7, 8, 9, 123), ((DateTimeOffset)meta.GetValue(PropertyKeys.Created)!).DateTime);
        Assert.Contains(meta.Facts, f => f.Key == FactKeys.Words && f.Value.Replace(" ", "").Replace(" ", "").Replace(",", "") == "345");
        Assert.Equal(2, meta.CustomProperties.Count);
        Assert.Equal(CustomPropertyType.Other, meta.CustomProperties[1].Type);
    }

    [Fact]
    public void Writes_meta_xml_and_keeps_the_package_valid()
    {
        using var dir = new TempDir();
        var path = CreateOdt(dir);
        var meta = MetadataService.Load(path);

        var changes = Edit.Values(
            (PropertyKeys.Title, "Итоговая версия"),
            (PropertyKeys.Keywords, "три; четыре, пять"),
            (PropertyKeys.LastModifiedBy, null),
            (PropertyKeys.EditingTime, 5L),
            (PropertyKeys.Comments, "Line 1\nLine 2"));
        changes.CustomProperties = [CustomProperty.Text("Client", "Contoso"), meta.CustomProperties[1], new CustomProperty("Score", CustomPropertyType.Number, 9.5)];
        var saved = Edit.Save(meta, changes);

        Assert.Equal("Итоговая версия", saved.GetValue(PropertyKeys.Title));
        Assert.Equal("три, четыре, пять", saved.GetValue(PropertyKeys.Keywords));
        Assert.Null(saved.GetValue(PropertyKeys.LastModifiedBy));
        Assert.Equal(5L, saved.GetValue(PropertyKeys.EditingTime));
        Assert.Equal("Line 1\nLine 2", saved.GetValue(PropertyKeys.Comments));
        Assert.Equal(3, saved.CustomProperties.Count);
        Assert.Equal("PT2H", saved.CustomProperties[1].Value);

        // The "mimetype" entry must stay first and uncompressed.
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(0x04034B50, BitConverter.ToInt32(bytes, 0));
        Assert.Equal(0, BitConverter.ToUInt16(bytes, 8));
        var nameLength = BitConverter.ToUInt16(bytes, 26);
        Assert.Equal("mimetype", Encoding.ASCII.GetString(bytes, 30, nameLength));
        var extraLength = BitConverter.ToUInt16(bytes, 28);
        Assert.Equal(Mime, Encoding.ASCII.GetString(bytes, 30 + nameLength + extraLength, Mime.Length));
    }
}
