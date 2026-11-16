namespace MetaEditor.Core;

/// <summary>The edits to apply to one document.</summary>
public sealed class MetadataChanges
{
    /// <summary>New values by property key. A <c>null</c> value removes the property.</summary>
    public Dictionary<string, object?> Values { get; } = new(StringComparer.Ordinal);

    /// <summary>The complete new list of custom properties, or <c>null</c> when they are unchanged.</summary>
    public IReadOnlyList<CustomProperty>? CustomProperties { get; set; }

    public bool IsEmpty => Values.Count == 0 && CustomProperties is null;

    public bool HasContentChanges =>
        CustomProperties is not null || Values.Keys.Any(k => !PropertyKeys.IsFileSystem(k));

    public bool TryGet(string key, out object? value) => Values.TryGetValue(key, out value);

    public bool Contains(string key) => Values.ContainsKey(key);
}

public enum PdfSaveMode
{
    /// <summary>Rewrite the file so that previous metadata values do not remain inside it.</summary>
    Rewrite,
    /// <summary>Append an incremental update. Fast and keeps earlier revisions (and signatures) intact.</summary>
    Incremental,
}

public sealed class SaveOptions
{
    /// <summary>Keep the file system "modified" and "accessed" times unless they were edited explicitly.</summary>
    public bool PreserveFileTimes { get; init; }

    public PdfSaveMode PdfMode { get; init; } = PdfSaveMode.Rewrite;

    public static SaveOptions Default { get; } = new();
}

/// <summary>Result of a save operation.</summary>
public sealed record SaveResult(DocumentMetadata Metadata, IReadOnlyList<DocumentNotice> Notices);
