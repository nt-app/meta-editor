namespace MetaEditor.Core;

public enum FormatFamily
{
    Pdf,
    WordProcessing,
    Spreadsheet,
    Presentation,
    Drawing,
    Text,
    Other,
}

/// <summary>Describes the detected format of a file.</summary>
/// <param name="Id">Stable handler id: pdf, ooxml, odf, rtf, ole, text, file.</param>
/// <param name="Badge">Short label shown in the UI, e.g. "PDF" or "DOCX".</param>
public sealed record FormatInfo(string Id, string Badge, FormatFamily Family, string? Version = null);

public enum NoticeSeverity
{
    Info,
    Warning,
    Error,
}

/// <summary>A message about the document. <see cref="Code"/> is a localisation key, see <see cref="NoticeCodes"/>.</summary>
public sealed record DocumentNotice(string Code, NoticeSeverity Severity, string? Detail = null);

public static class NoticeCodes
{
    public const string Signed = "signed";
    public const string PdfPasswordProtected = "pdf.password";
    public const string PdfUnsupportedEncryption = "pdf.unsupportedEncryption";
    public const string PdfRepaired = "pdf.repaired";
    public const string PdfRevisions = "pdf.revisions";
    public const string PdfXmpUnreadable = "pdf.xmpUnreadable";
    public const string EncryptedOffice = "office.encrypted";
    public const string ReadError = "readError";
    public const string NoDocumentMetadata = "noDocumentMetadata";
}

/// <summary>A read-only fact about the document such as the page count.</summary>
/// <param name="Key">Localisation key, see <see cref="FactKeys"/>.</param>
/// <param name="Value">Display value. Values starting with '@' are localisation keys themselves.</param>
public sealed record DocumentFact(string Key, string Value);

public static class FactKeys
{
    public const string Format = "format";
    public const string Pages = "pages";
    public const string Words = "words";
    public const string Characters = "characters";
    public const string Lines = "lines";
    public const string Paragraphs = "paragraphs";
    public const string Slides = "slides";
    public const string Sheets = "sheets";
    public const string Encryption = "encryption";
    public const string PdfA = "pdfa";
    public const string Revisions = "revisions";
    public const string Encoding = "encoding";
    public const string LineEndings = "lineEndings";
    public const string Linearized = "linearized";
    public const string Tagged = "tagged";
}

/// <summary>Everything the editor knows about one file.</summary>
public sealed class DocumentMetadata
{
    public required string Path { get; init; }
    public required FormatInfo Format { get; init; }
    public required long Length { get; init; }

    /// <summary>Properties in display order. Includes file system properties.</summary>
    public required IReadOnlyList<PropertyDefinition> Properties { get; init; }

    /// <summary>Current values by key. Missing or <c>null</c> means "not set".</summary>
    public required IReadOnlyDictionary<string, object?> Values { get; init; }

    public bool SupportsCustomProperties { get; init; }

    /// <summary>Value types that can be used for new custom properties of this format.</summary>
    public IReadOnlyList<CustomPropertyType> CustomPropertyTypes { get; init; } = AllCustomTypes;

    public static readonly IReadOnlyList<CustomPropertyType> AllCustomTypes =
        [CustomPropertyType.Text, CustomPropertyType.Number, CustomPropertyType.Date, CustomPropertyType.Boolean];

    public IReadOnlyList<CustomProperty> CustomProperties { get; init; } = [];

    /// <summary>Names that cannot be used for custom properties because the format uses them for standard ones.</summary>
    public IReadOnlySet<string> ReservedCustomNames { get; init; } = new HashSet<string>();
    public IReadOnlyList<DocumentFact> Facts { get; init; } = [];
    public IReadOnlyList<DocumentNotice> Notices { get; init; } = [];

    /// <summary><c>false</c> when the document content cannot be written (file system properties can still be edited).</summary>
    public bool CanWriteContent { get; init; } = true;

    /// <summary>State captured by the handler while reading, passed back when writing.</summary>
    internal object? HandlerState { get; init; }

    internal Formats.IFormatHandler? Handler { get; init; }

    public object? GetValue(string key) => Values.TryGetValue(key, out var v) ? v : null;

    public PropertyDefinition? FindProperty(string key)
    {
        foreach (var p in Properties)
            if (p.Key == key) return p;
        return null;
    }
}
