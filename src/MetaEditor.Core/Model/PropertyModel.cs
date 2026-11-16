namespace MetaEditor.Core;

/// <summary>Value type of a metadata property. Determines the CLR type stored in <see cref="DocumentMetadata.Values"/>.</summary>
public enum PropertyType
{
    /// <summary><see cref="string"/></summary>
    Text,
    /// <summary><see cref="string"/>, may contain line breaks.</summary>
    MultilineText,
    /// <summary><see cref="DateTimeOffset"/></summary>
    DateTime,
    /// <summary><see cref="long"/></summary>
    Integer,
    /// <summary><see cref="bool"/></summary>
    Boolean,
}

[Flags]
public enum PropertyFlags
{
    None = 0,
    /// <summary>The value is shown but cannot be edited.</summary>
    ReadOnly = 1,
    /// <summary>A read-only value that can still be removed (e.g. the "downloaded from the internet" mark).</summary>
    Removable = 2,
}

/// <summary>Describes one editable (or displayable) property of a document.</summary>
/// <param name="Key">Canonical key, see <see cref="PropertyKeys"/>. Equal keys mean the same concept across formats.</param>
public sealed record PropertyDefinition(string Key, PropertyType Type, string Group, PropertyFlags Flags = PropertyFlags.None)
{
    public bool IsReadOnly => (Flags & PropertyFlags.ReadOnly) != 0;
    public bool IsRemovable => (Flags & PropertyFlags.Removable) != 0;
}

/// <summary>Groups used to lay properties out in sections.</summary>
public static class PropertyGroups
{
    public const string Description = "description";
    public const string People = "people";
    public const string Dates = "dates";
    public const string Origin = "origin";
    public const string FileSystem = "file";
}

/// <summary>Canonical property keys shared by all format handlers.</summary>
public static class PropertyKeys
{
    // Description
    public const string Title = "title";
    public const string Subject = "subject";
    public const string Keywords = "keywords";
    public const string Comments = "comments";
    public const string Category = "category";
    public const string ContentStatus = "contentStatus";
    public const string Language = "language";

    // People
    public const string Author = "author";
    public const string LastModifiedBy = "lastModifiedBy";
    public const string Manager = "manager";
    public const string Company = "company";

    // Dates
    public const string Created = "created";
    public const string Modified = "modified";
    public const string Printed = "printed";

    // Origin
    public const string Application = "application";
    public const string AppVersion = "appVersion";
    public const string Producer = "producer";
    public const string Template = "template";
    public const string Revision = "revision";
    public const string EditingTime = "editingTime";
    public const string HyperlinkBase = "hyperlinkBase";

    // File system (available for every file)
    public const string FsCreated = "fs.created";
    public const string FsModified = "fs.modified";
    public const string FsAccessed = "fs.accessed";
    public const string FsReadOnly = "fs.readOnly";
    public const string FsHidden = "fs.hidden";
    public const string FsZone = "fs.zone";

    public static bool IsFileSystem(string key) => key.StartsWith("fs.", StringComparison.Ordinal);

    /// <summary>Properties that usually identify a person or an organisation.</summary>
    public static readonly IReadOnlySet<string> Personal = new HashSet<string>(StringComparer.Ordinal)
    {
        Author, LastModifiedBy, Manager, Company, Template, HyperlinkBase,
    };
}
