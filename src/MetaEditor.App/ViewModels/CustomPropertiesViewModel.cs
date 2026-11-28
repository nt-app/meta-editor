using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MetaEditor.App.Services;
using MetaEditor.Core;

namespace MetaEditor.App.ViewModels;

public sealed record TypeOption(CustomPropertyType Type, string Label);

/// <summary>Editable list of user-defined properties of one document.</summary>
public sealed partial class CustomPropertiesViewModel : ObservableObject
{
    private readonly DocumentItem _doc;
    private bool _loading;

    public CustomPropertiesViewModel(DocumentItem doc)
    {
        _doc = doc;
        var allowed = doc.Metadata?.CustomPropertyTypes ?? DocumentMetadata.AllCustomTypes;
        TypeOptions = allowed.Select(t => new TypeOption(t, Loc.Get("Type." + t))).ToList();
        TypeLabels = TypeOptions.Select(o => o.Label).ToList();
        TextOnly = TypeOptions.Count == 1;
        Reload();
    }

    public ObservableCollection<CustomPropertyRow> Rows { get; } = [];

    public IReadOnlyList<TypeOption> TypeOptions { get; }

    public IReadOnlyList<string> TypeLabels { get; }

    public bool TextOnly { get; }

    public bool CanChangeType => !TextOnly;

    [ObservableProperty]
    public partial bool IsModified { get; set; }

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    public void Reload()
    {
        _loading = true;
        Rows.Clear();
        foreach (var p in _doc.CustomProperties)
            Rows.Add(new CustomPropertyRow(this, p));
        _loading = false;
        IsEmpty = Rows.Count == 0;
        IsModified = _doc.CustomModified;
    }

    [RelayCommand]
    private void Add()
    {
        var row = new CustomPropertyRow(this, null) { IsNew = true };
        Rows.Add(row);
        IsEmpty = false;
        row.Validate();
    }

    internal void Remove(CustomPropertyRow row)
    {
        Rows.Remove(row);
        IsEmpty = Rows.Count == 0;
        Commit();
    }

    [RelayCommand]
    private void Revert()
    {
        _doc.RevertCustom();
        Reload();
    }

    internal int TypeIndex(CustomPropertyType type)
    {
        for (var i = 0; i < TypeOptions.Count; i++)
            if (TypeOptions[i].Type == type) return i;
        return 0;
    }

    internal CustomPropertyType TypeAt(int index) =>
        index >= 0 && index < TypeOptions.Count ? TypeOptions[index].Type : CustomPropertyType.Text;

    /// <summary>The format stores this name as a standard property, so it would not be saved as a custom one.</summary>
    internal bool IsReserved(CustomPropertyRow row) =>
        _doc.Metadata?.ReservedCustomNames.Contains(row.Name.Trim()) == true;

    internal bool IsDuplicate(CustomPropertyRow row) =>
        Rows.Any(r => r != row && string.Equals(r.Name.Trim(), row.Name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Pushes the valid rows to the document as its new custom property list.</summary>
    internal void Commit()
    {
        if (_loading) return;
        foreach (var r in Rows) r.Validate();
        var list = new List<CustomProperty>();
        foreach (var r in Rows)
            if (r.ToProperty() is { } p) list.Add(p);
        _doc.SetCustomProperties(list);
        IsModified = _doc.CustomModified;
    }
}

public sealed partial class CustomPropertyRow : ObservableObject
{
    private readonly CustomPropertiesViewModel _owner;
    private readonly object? _raw;
    private readonly bool _initializing;

    public CustomPropertyRow(CustomPropertiesViewModel owner, CustomProperty? property)
    {
        _owner = owner;
        _initializing = true;
        if (property is not null)
        {
            Name = property.Name;
            IsOther = property.Type == CustomPropertyType.Other;
            _raw = property.Raw;
            OtherValue = property.Value?.ToString() ?? string.Empty;
            TypeIndex = IsOther ? 0 : owner.TypeIndex(property.Type);
            switch (property.Value)
            {
                case bool b:
                    BoolValue = b;
                    break;
                case double d:
                    ValueText = Formatting.Number(d);
                    break;
                case DateTimeOffset dto:
                    ValueText = Formatting.DateTime(dto);
                    break;
                default:
                    ValueText = property.Value?.ToString() ?? string.Empty;
                    break;
            }
        }

        _initializing = false;
    }

    public bool IsNew { get; init; }

    public bool IsOther { get; }

    public string OtherValue { get; } = string.Empty;

    public IReadOnlyList<string> TypeLabels => _owner.TypeLabels;

    public bool CanChangeType => _owner.CanChangeType && !IsOther;

    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBoolean), nameof(IsTextual), nameof(ValuePlaceholder))]
    public partial int TypeIndex { get; set; }

    [ObservableProperty]
    public partial string ValueText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool BoolValue { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNameError))]
    public partial string? NameError { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasValueError))]
    public partial string? ValueError { get; set; }

    public bool HasNameError => NameError is not null;

    public bool HasValueError => ValueError is not null;

    public CustomPropertyType Type => IsOther ? CustomPropertyType.Other : _owner.TypeAt(TypeIndex);

    public bool IsBoolean => !IsOther && Type == CustomPropertyType.Boolean;

    public bool IsTextual => !IsOther && Type != CustomPropertyType.Boolean;

    public string ValuePlaceholder => Type switch
    {
        CustomPropertyType.Date => Formatting.DateExample,
        CustomPropertyType.Number => Formatting.Number(1234.5),
        _ => Loc.Get("Custom.Value"),
    };

    [RelayCommand]
    private void Delete() => _owner.Remove(this);

    partial void OnNameChanged(string value) => Changed();

    partial void OnTypeIndexChanged(int value) => Changed();

    partial void OnValueTextChanged(string value) => Changed();

    partial void OnBoolValueChanged(bool value) => Changed();

    private void Changed()
    {
        if (_initializing) return;
        _owner.Commit();
    }

    public void Validate()
    {
        NameError = string.IsNullOrWhiteSpace(Name) ? Loc.Get("Custom.EmptyName")
            : _owner.IsDuplicate(this) ? Loc.Get("Custom.DuplicateName")
            : _owner.IsReserved(this) ? Loc.Get("Custom.Reserved")
            : null;
        ValueError = IsTextual && ConvertValue() is null ? Loc.Get("Custom.BadValue") : null;
    }

    private object? ConvertValue() => Type switch
    {
        CustomPropertyType.Text => ValueText.ReplaceLineEndings("\n"),
        CustomPropertyType.Number => Formatting.TryParseNumber(ValueText, out var d) ? d : null,
        CustomPropertyType.Date => Formatting.TryParseDateTime(ValueText, out var dto) ? dto : null,
        CustomPropertyType.Boolean => BoolValue,
        _ => OtherValue,
    };

    public CustomProperty? ToProperty()
    {
        if (NameError is not null || ValueError is not null) return null;
        if (IsOther) return new CustomProperty(Name.Trim(), CustomPropertyType.Other, OtherValue) { Raw = _raw };
        var value = ConvertValue();
        return value is null ? null : new CustomProperty(Name.Trim(), Type, value);
    }
}
