using System.Text;

namespace MetaEditor.Core.Tests;

/// <summary>A temporary directory that is deleted when the test finishes.</summary>
public sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "MetaEditorTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public string Fixture(string name)
    {
        var source = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", name);
        var target = File(name);
        System.IO.File.Copy(source, target, overwrite: true);
        return target;
    }

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories))
                System.IO.File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

internal static class Edit
{
    public static MetadataChanges Values(params (string Key, object? Value)[] values)
    {
        var changes = new MetadataChanges();
        foreach (var (key, value) in values) changes.Values[key] = value;
        return changes;
    }

    public static DocumentMetadata Save(DocumentMetadata metadata, MetadataChanges changes, PdfSaveMode pdfMode = PdfSaveMode.Rewrite) =>
        MetadataService.Save(metadata, changes, new SaveOptions { PdfMode = pdfMode }).Metadata;

    public static bool Contains(byte[] haystack, string needle) =>
        haystack.AsSpan().IndexOf(Encoding.Latin1.GetBytes(needle)) >= 0;
}
