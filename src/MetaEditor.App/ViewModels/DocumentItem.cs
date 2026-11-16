using CommunityToolkit.Mvvm.ComponentModel;
using MetaEditor.App.Services;
using MetaEditor.Core;

namespace MetaEditor.App.ViewModels;

public enum DocumentState
{
    Loading,
    Ready,
    Failed,
}

/// <summary>A file in the list, together with the edits that have not been saved yet.</summary>
public sealed partial class DocumentItem : ObservableObject
{
    private readonly Dictionary<string, object?> _pending = new(StringComparer.Ordinal);
    private List<CustomProperty>? _pendingCustom;

    public DocumentItem(string path)
    {
        Path = path;
        FileName = System.IO.Path.GetFileName(path);
        Folder = System.IO.Path.GetDirectoryName(path) ?? string.Empty;
        var ext = System.IO.Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
        Badge = ext.Length is > 0 and <= 5 ? ext : "FILE";
    }

    public string Path { get; }

    public string FileName { get; }

    public string Folder { get; }

    /// <summary>The last two folders of the path, e.g. "…\Projects\Reports".</summary>
    public string FolderShort
    {
        get
        {
            var parts = Folder.Split(System.IO.Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length <= 2 ? Folder : "…\\" + string.Join("\\", parts[^2..]);
        }
    }

    [ObservableProperty]
    public partial string Badge { get; set; }

    [ObservableProperty]
    public partial FormatFamily Family { get; set; } = FormatFamily.Other;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLoading))]
    public partial DocumentState State { get; set; } = DocumentState.Loading;

    [ObservableProperty]
    public partial DocumentMetadata? Metadata { get; set; }

    /// <summary>Error from reading or saving, shown in the editor.</summary>
    [ObservableProperty]
    public partial string? Error { get; set; }

    [ObservableProperty]
    public partial SaveErrorKind? ErrorKind { get; set; }

    [ObservableProperty]
    public partial bool IsSaving { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChanges))]
    public partial int ChangeCount { get; set; }

    public bool HasChanges => ChangeCount > 0;

    public bool IsLoading => State == DocumentState.Loading;

    /// <summary>Raised when pending edits change.</summary>
    public event EventHandler? EditsChanged;

    /// <summary>Raised when the underlying metadata has been (re)loaded.</summary>
    public event EventHandler? Reloaded;

    public void Loaded(DocumentMetadata metadata)
    {
        Metadata = metadata;
        Badge = metadata.Format.Badge;
        Family = metadata.Format.Family;
        _pending.Clear();
        _pendingCustom = null;
        Error = null;
        ErrorKind = null;
        State = DocumentState.Ready;
        Update();
        Reloaded?.Invoke(this, EventArgs.Empty);
    }

    public void Failed(string message)
    {
        Error = message;
        State = DocumentState.Failed;
        Reloaded?.Invoke(this, EventArgs.Empty);
    }

    public PropertyDefinition? Definition(string key) => Metadata?.FindProperty(key);

    public bool CanEdit(string key)
    {
        if (Metadata is null || Definition(key) is not { } def) return false;
        if (!PropertyKeys.IsFileSystem(key) && !Metadata.CanWriteContent) return false;
        return !def.IsReadOnly || def.IsRemovable;
    }

    public object? Original(string key) => Metadata?.GetValue(key);

    public object? Value(string key) => _pending.TryGetValue(key, out var v) ? v : Original(key);

    public bool IsModified(string key) => _pending.ContainsKey(key);

    public void SetValue(string key, object? value)
    {
        if (!CanEdit(key)) return;
        if (ValuesEqual(value, Original(key))) _pending.Remove(key);
        else _pending[key] = value;
        Update();
    }

    public void Revert(string key)
    {
        if (_pending.Remove(key)) Update();
    }

    public void RevertAll()
    {
        _pending.Clear();
        _pendingCustom = null;
        Error = null;
        ErrorKind = null;
        Update();
        Reloaded?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<CustomProperty> CustomProperties => _pendingCustom ?? (IReadOnlyList<CustomProperty>?)Metadata?.CustomProperties ?? [];

    public bool CustomModified => _pendingCustom is not null;

    public void SetCustomProperties(IReadOnlyList<CustomProperty> properties)
    {
        var original = Metadata?.CustomProperties ?? [];
        _pendingCustom = properties.SequenceEqual(original) ? null : properties.ToList();
        Update();
    }

    public void RevertCustom()
    {
        if (_pendingCustom is null) return;
        _pendingCustom = null;
        Update();
    }

    public MetadataChanges BuildChanges()
    {
        var changes = new MetadataChanges { CustomProperties = _pendingCustom };
        foreach (var (key, value) in _pending) changes.Values[key] = value;
        return changes;
    }

    /// <summary>Clears author, editor and organisation fields.</summary>
    public void RemovePersonalInformation()
    {
        if (Metadata is null) return;
        foreach (var key in PropertyKeys.Personal)
            if (CanEdit(key) && Original(key) is not null) SetValue(key, null);
        if (Metadata.SupportsCustomProperties)
        {
            var kept = CustomProperties.Where(p => !LooksPersonal(p.Name)).ToList();
            if (kept.Count != CustomProperties.Count) SetCustomProperties(kept);
        }
    }

    private static bool LooksPersonal(string name) =>
        name.Contains("author", StringComparison.OrdinalIgnoreCase) || name.Contains("email", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("owner", StringComparison.OrdinalIgnoreCase);

    /// <summary>Removes every editable document property (not file attributes).</summary>
    public void ClearAllProperties()
    {
        if (Metadata is null) return;
        foreach (var def in Metadata.Properties)
            if (!PropertyKeys.IsFileSystem(def.Key) && CanEdit(def.Key)) SetValue(def.Key, null);
        if (Metadata.SupportsCustomProperties && CustomProperties.Count > 0) SetCustomProperties([]);
    }

    private void Update()
    {
        ChangeCount = _pending.Count + (_pendingCustom is null ? 0 : 1);
        EditsChanged?.Invoke(this, EventArgs.Empty);
    }

    public static bool ValuesEqual(object? a, object? b)
    {
        if (a is string { Length: 0 }) a = null;
        if (b is string { Length: 0 }) b = null;
        return (a, b) switch
        {
            (null, null) => true,
            (DateTimeOffset x, DateTimeOffset y) => Math.Abs((x - y).TotalSeconds) < 1,
            (string x, string y) => x.ReplaceLineEndings("\n") == y.ReplaceLineEndings("\n"),
            _ => Equals(a, b),
        };
    }

    public string FormatLabel => Loc.Get("Format." + Family);

    /// <summary>Used by UI Automation (screen readers) as the list item name.</summary>
    public override string ToString() => FileName;

    public string SizeText => Metadata is null ? string.Empty : Formatting.Size(Metadata.Length);
}
