using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MetaEditor.App.Services;
using MetaEditor.Core;
using MetaEditor.Core.FileSystem;

namespace MetaEditor.App.ViewModels;

public enum FieldKind
{
    Text,
    Multiline,
    Date,
    Integer,
    Boolean,
    Zone,
}

/// <summary>One property row in the editor. Works for a single file or for several files at once.</summary>
public sealed partial class FieldViewModel : ObservableObject
{
    private readonly IReadOnlyList<DocumentItem> _docs;
    private bool _syncing;

    public FieldViewModel(PropertyDefinition definition, IReadOnlyList<DocumentItem> docs)
    {
        Definition = definition;
        _docs = docs;
        Label = Loc.Get("Field." + definition.Key);
        Kind = definition.Key == PropertyKeys.FsZone
            ? FieldKind.Zone
            : definition.Type switch
            {
                PropertyType.MultilineText => FieldKind.Multiline,
                PropertyType.DateTime => FieldKind.Date,
                PropertyType.Integer => FieldKind.Integer,
                PropertyType.Boolean => FieldKind.Boolean,
                _ => FieldKind.Text,
            };
        IsEditable = docs.All(d => d.CanEdit(definition.Key)) && !definition.IsReadOnly;
        Refresh();
    }

    public PropertyDefinition Definition { get; }

    public string Key => Definition.Key;

    public string Label { get; }

    public FieldKind Kind { get; }

    public bool IsEditable { get; }

    public bool IsReadOnly => !IsEditable;

    public bool CanRemove => Definition.IsRemovable && _docs.All(d => d.CanEdit(Key));

    [ObservableProperty]
    public partial string Text { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool? IsChecked { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Placeholder))]
    public partial bool IsMixed { get; set; }

    [ObservableProperty]
    public partial bool IsModified { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorText { get; set; }

    public bool HasError => ErrorText is not null;

    public string Placeholder => IsMixed
        ? Loc.Get("MultipleValues")
        : Key == PropertyKeys.Keywords ? Loc.Get("KeywordsHint") : string.Empty;

    // ---- Zone.Identifier ("downloaded from the internet") ------------------------------------

    [ObservableProperty]
    public partial string ZoneTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ZoneDetail { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool ZoneRemoved { get; set; }

    public void Refresh()
    {
        _syncing = true;
        try
        {
            var values = _docs.Select(d => d.Value(Key)).ToList();
            var first = values.FirstOrDefault();
            IsMixed = values.Skip(1).Any(v => !DocumentItem.ValuesEqual(v, first));
            IsModified = _docs.Any(d => d.IsModified(Key));
            ErrorText = null;

            switch (Kind)
            {
                case FieldKind.Boolean:
                    IsChecked = IsMixed ? null : first as bool? ?? false;
                    break;
                case FieldKind.Zone:
                    var original = _docs.Select(d => d.Original(Key) as string).FirstOrDefault(v => v is not null);
                    var zone = ZoneIdentifier.Parse(original);
                    ZoneTitle = zone.ZoneId is { } id && Loc.TryGet("Zone." + id) is { } name ? name : Loc.Get("Zone.Unknown");
                    ZoneDetail = zone.HostUrl ?? zone.ReferrerUrl ?? string.Empty;
                    ZoneRemoved = _docs.All(d => d.Value(Key) is null);
                    break;
                default:
                    Text = IsMixed ? string.Empty : Format(first);
                    break;
            }
        }
        finally
        {
            _syncing = false;
        }
    }

    private string Format(object? value) => value switch
    {
        null => string.Empty,
        DateTimeOffset dto => Formatting.DateTime(dto),
        long n => n.ToString(CultureInfo.CurrentCulture),
        string s => s.ReplaceLineEndings("\r"),
        _ => value.ToString() ?? string.Empty,
    };

    private bool TryParse(string text, out object? value, out string? error)
    {
        error = null;
        value = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        switch (Kind)
        {
            case FieldKind.Date:
                if (Formatting.TryParseDateTime(text, out var date))
                {
                    value = date;
                    return true;
                }

                error = Loc.Format("InvalidDate", Formatting.DateExample);
                return false;
            case FieldKind.Integer:
                if (long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out var n) && n >= 0)
                {
                    value = n;
                    return true;
                }

                error = Loc.Get("InvalidNumber");
                return false;
            default:
                value = text.ReplaceLineEndings("\n");
                return true;
        }
    }

    partial void OnTextChanged(string value)
    {
        if (_syncing || !IsEditable) return;
        if (IsMixed && string.IsNullOrWhiteSpace(value))
        {
            foreach (var d in _docs) d.Revert(Key);
            IsModified = _docs.Any(d => d.IsModified(Key));
            ErrorText = null;
            return;
        }

        if (!TryParse(value, out var parsed, out var error))
        {
            ErrorText = error;
            return;
        }

        ErrorText = null;
        foreach (var d in _docs) d.SetValue(Key, parsed);
        IsMixed = false;
        IsModified = _docs.Any(d => d.IsModified(Key));
    }

    partial void OnIsCheckedChanged(bool? value)
    {
        if (_syncing || !IsEditable || value is not bool b) return;
        foreach (var d in _docs) d.SetValue(Key, b);
        IsMixed = false;
        IsModified = _docs.Any(d => d.IsModified(Key));
    }

    [RelayCommand]
    private void Revert()
    {
        foreach (var d in _docs) d.Revert(Key);
        Refresh();
    }

    [RelayCommand]
    private void Remove()
    {
        foreach (var d in _docs) d.SetValue(Key, null);
        Refresh();
    }

    [RelayCommand]
    private void SetNow() => Text = Formatting.DateTime(DateTimeOffset.Now);

    /// <summary>Applies a date picked in the calendar, keeping the current time of day.</summary>
    public void PickDate(DateTimeOffset date)
    {
        var current = !IsMixed && Formatting.TryParseDateTime(Text, out var parsed) ? parsed.LocalDateTime.TimeOfDay : TimeSpan.Zero;
        var local = new DateTime(date.Year, date.Month, date.Day, 0, 0, 0, DateTimeKind.Local) + current;
        Text = Formatting.DateTime(new DateTimeOffset(local));
    }

    public DateTimeOffset? CurrentDate => !IsMixed && Formatting.TryParseDateTime(Text, out var parsed) ? parsed : null;
}
