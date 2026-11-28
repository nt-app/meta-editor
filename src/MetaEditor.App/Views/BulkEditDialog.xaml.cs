using System.Globalization;
using MetaEditor.App.Services;
using MetaEditor.App.ViewModels;
using MetaEditor.Core;
using MetaEditor.Core.Bulk;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MetaEditor.App.Views;

/// <summary>Sets one property in many files: a fixed value, a random date and time, or a random number.</summary>
public sealed partial class BulkEditDialog : ContentDialog
{
    private static readonly string[] GroupOrder =
        [PropertyGroups.Description, PropertyGroups.People, PropertyGroups.Dates, PropertyGroups.Origin, PropertyGroups.FileSystem];

    private static readonly CustomPropertyType[] CustomTypes =
        [CustomPropertyType.Text, CustomPropertyType.Number, CustomPropertyType.Date, CustomPropertyType.Boolean];

    private readonly IReadOnlyList<DocumentItem> _all;
    private readonly IReadOnlyList<DocumentItem> _selected;
    private List<BulkMode> _modes = [];

    /// <summary>
    /// A property that can be chosen in the list. A class rather than a record on purpose: ComboBox ignores a new
    /// SelectedItem that is Equal to the old one, and then clears it when the items are replaced.
    /// </summary>
    private sealed class PropertyOption(string? key, PropertyType type, string label)
    {
        public string? Key { get; } = key;
        public PropertyType Type { get; } = type;
        public string Label { get; } = label;
        public bool IsCustom => Key is null;
        public bool IsFileSystem => Key is not null && PropertyKeys.IsFileSystem(Key);
        public override string ToString() => Label;
    }

    public BulkEditDialog(IReadOnlyList<DocumentItem> all, IReadOnlyList<DocumentItem> selected)
    {
        _all = all;
        _selected = selected;
        InitializeComponent();

        ScopeBox.ItemsSource = new[]
        {
            Loc.Format("Bulk.ScopeSelected", selected.Count),
            Loc.Format("Bulk.ScopeAll", all.Count),
        };
        ScopeBox.SelectedIndex = selected.Count > 1 ? 0 : 1;

        CustomTypeBox.ItemsSource = CustomTypes.Select(t => Loc.Get("Type." + t)).ToList();
        CustomTypeBox.SelectedIndex = 0;

        // DateTimeOffset(DateTime) takes the UTC offset of that date, which matters across a DST change.
        FromBox.Text = Formatting.DateTime(new DateTimeOffset(DateTime.Today.AddDays(-30)));
        ToBox.Text = Formatting.DateTime(DateTimeOffset.Now);
        FromBox.PlaceholderText = ToBox.PlaceholderText = Formatting.DateExample;
        RebuildProperties();
    }

    /// <summary>The files to change, valid after the dialog closed with the primary button.</summary>
    internal IReadOnlyList<DocumentItem> Targets => ScopeBox.SelectedIndex == 0 ? _selected : _all;

    /// <summary>The edit to apply, valid after the dialog closed with the primary button.</summary>
    internal BulkEditRequest? Request { get; private set; }

    private IEnumerable<DocumentItem> ReadyTargets =>
        Targets.Where(d => d.State == DocumentState.Ready && d.Metadata is not null);

    private PropertyOption? SelectedOption => PropertyBox.SelectedItem as PropertyOption;

    private CustomPropertyType SelectedCustomType =>
        CustomTypeBox.SelectedIndex >= 0 ? CustomTypes[CustomTypeBox.SelectedIndex] : CustomPropertyType.Text;

    private (RadioButton Button, BulkMode Mode)[] ModeButtons =>
        [(ModeSet, BulkMode.SetValue), (ModeRandomDate, BulkMode.RandomDateTime), (ModeRandomNumber, BulkMode.RandomNumber), (ModeClear, BulkMode.Clear)];

    private BulkMode? SelectedMode
    {
        get
        {
            foreach (var (button, mode) in ModeButtons)
                if (button.IsChecked == true && _modes.Contains(mode)) return mode;
            return null;
        }
    }

    private void ScopeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PropertyBox is not null) RebuildProperties();
    }

    /// <summary>Lists every property at least one of the target files can change.</summary>
    private void RebuildProperties()
    {
        var previous = SelectedOption;
        var seen = new Dictionary<string, PropertyDefinition>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var doc in ReadyTargets)
        {
            foreach (var definition in doc.Metadata!.Properties)
            {
                if (seen.ContainsKey(definition.Key)) continue;
                if (!BulkEdit.Supports(doc.Metadata, definition.Key, BulkMode.SetValue) &&
                    !BulkEdit.Supports(doc.Metadata, definition.Key, BulkMode.Clear)) continue;
                seen[definition.Key] = definition;
                order.Add(definition.Key);
            }
        }

        var options = order
            .OrderBy(k => Array.IndexOf(GroupOrder, seen[k].Group))
            .Select(k => new PropertyOption(k, seen[k].Type, $"{Loc.Get("Section." + seen[k].Group)} · {Loc.Get("Field." + k)}"))
            .ToList();
        options.Add(new PropertyOption(null, PropertyType.Text, Loc.Get("Bulk.CustomProperty")));

        // Keep the list (and the selection) when the other scope offers the same properties.
        if (PropertyBox.ItemsSource is List<PropertyOption> current &&
            current.Select(o => (o.Key, o.Type)).SequenceEqual(options.Select(o => (o.Key, o.Type)))) return;

        PropertyBox.ItemsSource = options;
        var match = options.FirstOrDefault(o => previous is not null && o.Key == previous.Key) ?? options[0];
        PropertyBox.SelectedItem = match;
        // Replacing ItemsSource can reset the selection after this call returns; restore it once things settle.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (PropertyBox.SelectedItem is null) PropertyBox.SelectedItem = match;
        });
    }

    private void PropertyBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => RebuildModes();

    private void CustomTypeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ModeSet is not null) RebuildModes();
    }

    private bool _updatingModes;

    private void Mode_Checked(object sender, RoutedEventArgs e)
    {
        if (!_updatingModes) UpdateInputs();
    }

    /// <summary>Offers only the ways of filling that make sense for the chosen property.</summary>
    private void RebuildModes()
    {
        if (SelectedOption is not { } option) return;
        CustomPanel.Visibility = option.IsCustom ? Visibility.Visible : Visibility.Collapsed;
        var previous = SelectedMode;

        _modes = option switch
        {
            { Key: PropertyKeys.FsZone } => [BulkMode.Clear],
            { IsCustom: true } => SelectedCustomType switch
            {
                CustomPropertyType.Date => [BulkMode.SetValue, BulkMode.RandomDateTime, BulkMode.Clear],
                CustomPropertyType.Boolean => [BulkMode.SetValue, BulkMode.Clear],
                _ => [BulkMode.SetValue, BulkMode.RandomNumber, BulkMode.Clear],
            },
            { Type: PropertyType.DateTime } => option.IsFileSystem
                ? [BulkMode.SetValue, BulkMode.RandomDateTime]
                : [BulkMode.SetValue, BulkMode.RandomDateTime, BulkMode.Clear],
            { Type: PropertyType.Boolean } => [BulkMode.SetValue],
            _ => [BulkMode.SetValue, BulkMode.RandomNumber, BulkMode.Clear],
        };

        // Static radio buttons are shown or hidden; RadioButtons with a changing ItemsSource loses its selection.
        _updatingModes = true;
        ModeClear.Content = Loc.Get(option.Key == PropertyKeys.FsZone ? "Bulk.Mode.RemoveMark" : "Bulk.Mode.Clear");
        var selected = previous is { } p && _modes.Contains(p) ? p : _modes[0];
        foreach (var (button, mode) in ModeButtons)
        {
            button.Visibility = _modes.Contains(mode) ? Visibility.Visible : Visibility.Collapsed;
            button.IsChecked = mode == selected;
        }

        _updatingModes = false;
        UpdateInputs();
    }

    private PropertyType EffectiveType(PropertyOption option) => option.IsCustom
        ? SelectedCustomType switch
        {
            CustomPropertyType.Date => PropertyType.DateTime,
            CustomPropertyType.Boolean => PropertyType.Boolean,
            CustomPropertyType.Number => PropertyType.Integer,
            _ => PropertyType.Text,
        }
        : option.Type;

    private PropertyType? _valueType;

    private void UpdateInputs()
    {
        ErrorBar.IsOpen = false;
        if (SelectedOption is not { } option || SelectedMode is not { } mode) return;
        var type = EffectiveType(option);
        var setValue = mode == BulkMode.SetValue;

        ValueBox.Visibility = setValue && type != PropertyType.Boolean ? Visibility.Visible : Visibility.Collapsed;
        BoolBox.Visibility = setValue && type == PropertyType.Boolean ? Visibility.Visible : Visibility.Collapsed;
        DateRangePanel.Visibility = mode == BulkMode.RandomDateTime ? Visibility.Visible : Visibility.Collapsed;
        NumberRangePanel.Visibility = mode == BulkMode.RandomNumber ? Visibility.Visible : Visibility.Collapsed;

        ValueBox.PlaceholderText = type switch
        {
            PropertyType.DateTime => Formatting.DateExample,
            PropertyType.Integer when option.IsCustom => Formatting.Number(1234.5),
            PropertyType.Integer => "1",
            _ => string.Empty,
        };
        // A value typed for one kind of property must not end up in another (a date in every Title, say).
        if (_valueType != type)
        {
            ValueBox.Text = type == PropertyType.DateTime ? Formatting.DateTime(DateTimeOffset.Now) : string.Empty;
            _valueType = type;
        }

        HintText.Text = mode switch
        {
            BulkMode.RandomDateTime or BulkMode.RandomNumber => Loc.Get("Bulk.RandomHint"),
            BulkMode.Clear => Loc.Get(option.Key == PropertyKeys.FsZone ? "Bulk.RemoveMarkHint" : "Bulk.ClearHint"),
            _ => Loc.Get("Bulk.SetHint"),
        };
    }

    private void Dialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var error = BuildRequest(out var request);
        if (error is not null)
        {
            ErrorBar.Message = error;
            ErrorBar.IsOpen = true;
            args.Cancel = true;
            return;
        }

        Request = request;
    }

    /// <summary>Validates the inputs. Returns a message for the user, or null when the request is ready.</summary>
    private string? BuildRequest(out BulkEditRequest? request)
    {
        request = null;
        if (!ReadyTargets.Any()) return Loc.Get("Bulk.Error.NoFiles");
        if (SelectedOption is not { } option || SelectedMode is not { } mode) return Loc.Get("Bulk.Error.NoProperty");

        BulkTarget target;
        if (option.IsCustom)
        {
            if (string.IsNullOrWhiteSpace(CustomNameBox.Text)) return Loc.Get("Bulk.Error.CustomName");
            target = BulkTarget.Custom(CustomNameBox.Text, SelectedCustomType);
        }
        else
        {
            target = BulkTarget.Property(option.Key!);
        }

        var type = EffectiveType(option);
        object? value = null;
        DateTimeOffset from = default, to = default;
        long min = 0, max = 0;

        switch (mode)
        {
            case BulkMode.SetValue:
                var text = ValueBox.Text.Trim();
                switch (type)
                {
                    case PropertyType.Boolean:
                        value = BoolBox.IsChecked == true;
                        break;
                    case PropertyType.DateTime:
                        if (!Formatting.TryParseDateTime(text, out var date)) return Loc.Format("InvalidDate", Formatting.DateExample);
                        value = date;
                        break;
                    case PropertyType.Integer when option.IsCustom:
                        if (!Formatting.TryParseNumber(text, out var number)) return Loc.Get("Bulk.Error.Number");
                        value = number;
                        break;
                    case PropertyType.Integer:
                        if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.CurrentCulture, out var whole)) return Loc.Get("InvalidNumber");
                        value = whole;
                        break;
                    default:
                        if (text.Length == 0) return Loc.Get("Bulk.Error.Value");
                        value = text;
                        break;
                }

                break;
            case BulkMode.RandomDateTime:
                if (!Formatting.TryParseDateTime(FromBox.Text, out from) || !Formatting.TryParseDateTime(ToBox.Text, out to))
                    return Loc.Format("InvalidDate", Formatting.DateExample);
                break;
            case BulkMode.RandomNumber:
                if (!TryWhole(MinBox, out min) || !TryWhole(MaxBox, out max)) return Loc.Get("InvalidNumber");
                break;
        }

        request = new BulkEditRequest { Target = target, Mode = mode, Value = value, From = from, To = to, Min = min, Max = max };
        return request.Validate() switch
        {
            BulkError.None => null,
            BulkError.InvalidDateRange => Loc.Get("Bulk.Error.DateRange"),
            BulkError.InvalidNumberRange => Loc.Get("Bulk.Error.NumberRange"),
            BulkError.MissingCustomName => Loc.Get("Bulk.Error.CustomName"),
            BulkError.MissingValue => Loc.Get("Bulk.Error.Value"),
            _ => Loc.Get("Bulk.Error.NoProperty"),
        };
    }

    private static bool TryWhole(TextBox box, out long result)
    {
        // Spaces are accepted as digit groups ("10 000"). Commas and dots are not: "1,5" must be an error,
        // not 15.
        var text = box.Text.Trim().Replace(" ", string.Empty).Replace(" ", string.Empty).Replace(" ", string.Empty);
        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
    }
}
