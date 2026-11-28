namespace MetaEditor.Core.Formats;

/// <summary>Reads and writes the embedded metadata of one family of file formats.</summary>
internal interface IFormatHandler
{
    bool CanHandle(FileProbe probe);

    MetadataBuilder Read(FileProbe probe);

    /// <summary>
    /// Writes a copy of <paramref name="sourcePath"/> with <paramref name="changes"/> applied to <paramref name="targetPath"/>.
    /// Only content (non file-system) changes are passed to handlers.
    /// </summary>
    void Write(string sourcePath, string targetPath, DocumentMetadata original, MetadataChanges changes,
        SaveOptions options, List<DocumentNotice> notices);
}

/// <summary>Collects what a handler has read from a file.</summary>
internal sealed class MetadataBuilder(FormatInfo format)
{
    public FormatInfo Format { get; set; } = format;
    public List<PropertyDefinition> Properties { get; } = [];
    public Dictionary<string, object?> Values { get; } = new(StringComparer.Ordinal);
    public bool SupportsCustomProperties { get; set; }
    public IReadOnlyList<CustomPropertyType> CustomPropertyTypes { get; set; } = DocumentMetadata.AllCustomTypes;
    public List<CustomProperty> CustomProperties { get; } = [];
    public IReadOnlySet<string> ReservedCustomNames { get; set; } = new HashSet<string>();
    public List<DocumentFact> Facts { get; } = [];
    public List<DocumentNotice> Notices { get; } = [];
    public bool CanWriteContent { get; set; } = true;
    public object? State { get; set; }

    public MetadataBuilder Add(string key, PropertyType type, string group, object? value, PropertyFlags flags = PropertyFlags.None)
    {
        Properties.Add(new PropertyDefinition(key, type, group, flags));
        Values[key] = Normalize(value);
        return this;
    }

    public MetadataBuilder Fact(string key, string? value)
    {
        if (!string.IsNullOrEmpty(value)) Facts.Add(new DocumentFact(key, value));
        return this;
    }

    public MetadataBuilder Fact(string key, long? value) =>
        value is { } v ? Fact(key, v.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)) : this;

    private static object? Normalize(object? value) => value switch
    {
        string s when s.Length == 0 => null,
        int i => (long)i,
        _ => value,
    };
}
