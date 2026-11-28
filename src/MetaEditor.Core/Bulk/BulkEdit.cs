using System.Globalization;

namespace MetaEditor.Core.Bulk;

/// <summary>How the new value of a bulk edit is produced.</summary>
public enum BulkMode
{
    /// <summary>The same value for every file.</summary>
    SetValue,

    /// <summary>Remove the property (or, for the internet zone mark, remove the mark).</summary>
    Clear,

    /// <summary>An independent random date and time from <see cref="BulkEditRequest.From"/>..<see cref="BulkEditRequest.To"/> for every file.</summary>
    RandomDateTime,

    /// <summary>An independent random whole number from <see cref="BulkEditRequest.Min"/>..<see cref="BulkEditRequest.Max"/> for every file.</summary>
    RandomNumber,
}

/// <summary>The property a bulk edit changes: a standard property by key, or a custom property by name.</summary>
public sealed record BulkTarget
{
    private BulkTarget(string? key, string? customName, CustomPropertyType customType)
    {
        Key = key;
        CustomName = customName;
        CustomType = customType;
    }

    public string? Key { get; }

    public string? CustomName { get; }

    public CustomPropertyType CustomType { get; }

    public bool IsCustom => CustomName is not null;

    public static BulkTarget Property(string key) => new(key, null, CustomPropertyType.Text);

    public static BulkTarget Custom(string name, CustomPropertyType type) => new(null, name.Trim(), type);
}

public enum BulkError
{
    None,
    MissingValue,
    InvalidDateRange,
    InvalidNumberRange,
    MissingCustomName,
    UnsupportedMode,
}

/// <summary>A bulk edit: which property, and how to compute its new value for every file.</summary>
public sealed record BulkEditRequest
{
    public required BulkTarget Target { get; init; }

    public required BulkMode Mode { get; init; }

    /// <summary>For <see cref="BulkMode.SetValue"/>: a <see cref="string"/>, <see cref="long"/>, <see cref="double"/>,
    /// <see cref="DateTimeOffset"/> or <see cref="bool"/>.</summary>
    public object? Value { get; init; }

    public DateTimeOffset From { get; init; }

    public DateTimeOffset To { get; init; }

    public long Min { get; init; }

    public long Max { get; init; }

    public BulkError Validate()
    {
        if (Target.IsCustom && string.IsNullOrWhiteSpace(Target.CustomName)) return BulkError.MissingCustomName;
        if (!Target.IsCustom && string.IsNullOrEmpty(Target.Key)) return BulkError.UnsupportedMode;
        return Mode switch
        {
            BulkMode.SetValue when Value is null or string { Length: 0 } => BulkError.MissingValue,
            BulkMode.RandomDateTime when From > To => BulkError.InvalidDateRange,
            // The upper bound is inclusive, so Max + 1 must still be representable.
            BulkMode.RandomNumber when Min > Max || Max == long.MaxValue => BulkError.InvalidNumberRange,
            _ => BulkError.None,
        };
    }
}

/// <summary>Produces the raw value for each file. Random modes give every call an independent value.</summary>
public sealed class BulkValueGenerator
{
    private readonly BulkEditRequest _request;
    private readonly Random _random;

    public BulkValueGenerator(BulkEditRequest request, Random? random = null)
    {
        var error = request.Validate();
        if (error != BulkError.None) throw new ArgumentException($"Invalid bulk edit: {error}.", nameof(request));
        _request = request;
        _random = random ?? Random.Shared;
    }

    public object? Next() => _request.Mode switch
    {
        BulkMode.SetValue => _request.Value,
        BulkMode.Clear => null,
        BulkMode.RandomDateTime => NextDate(),
        BulkMode.RandomNumber => _random.NextInt64(_request.Min, _request.Max + 1),
        _ => throw new InvalidOperationException(),
    };

    private DateTimeOffset NextDate()
    {
        // Whole seconds (the formats store at most second precision) that still lie inside the range.
        var from = CeilingToSeconds(_request.From);
        var to = TruncateToSeconds(_request.To);
        if (from > to) return _request.From.ToLocalTime();
        var seconds = (long)(to - from).TotalSeconds;
        var offset = seconds <= 0 ? 0 : _random.NextInt64(0, seconds + 1);
        return from.AddSeconds(offset).ToLocalTime();
    }

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value) =>
        value.AddTicks(-(value.Ticks % TimeSpan.TicksPerSecond));

    private static DateTimeOffset CeilingToSeconds(DateTimeOffset value)
    {
        var truncated = TruncateToSeconds(value);
        return truncated == value ? value : truncated.AddSeconds(1);
    }
}

/// <summary>The change a bulk edit makes to one document.</summary>
/// <param name="Key">Standard property to set, or <c>null</c> when custom properties change.</param>
/// <param name="CustomProperties">The complete new custom property list, when the target is a custom property.</param>
public sealed record BulkChange(string? Key, object? Value, IReadOnlyList<CustomProperty>? CustomProperties);

public static class BulkEdit
{
    /// <summary>
    /// Works out how a raw value applies to one document: converts it to the type the document uses for the
    /// property, or returns <c>null</c> when the document does not support the property or cannot hold the value.
    /// </summary>
    /// <param name="currentCustom">The document's custom properties including edits that are not saved yet.</param>
    public static BulkChange? Plan(DocumentMetadata metadata, IReadOnlyList<CustomProperty> currentCustom, BulkEditRequest request, object? raw)
    {
        var clear = request.Mode == BulkMode.Clear;
        return request.Target.IsCustom
            ? PlanCustom(metadata, currentCustom, request.Target, raw, clear)
            : PlanProperty(metadata, request.Target.Key!, raw, clear);
    }

    /// <summary>Whether a standard property can be changed in this document in the given mode.</summary>
    public static bool Supports(DocumentMetadata metadata, string key, BulkMode mode)
    {
        if (metadata.FindProperty(key) is not { } definition) return false;
        var fileSystem = PropertyKeys.IsFileSystem(key);
        if (!fileSystem && !metadata.CanWriteContent) return false;
        if (definition.IsRemovable) return mode == BulkMode.Clear;
        if (definition.IsReadOnly) return false;
        // File times and attributes always exist; they can be changed but not removed.
        return !(fileSystem && mode == BulkMode.Clear);
    }

    private static BulkChange? PlanProperty(DocumentMetadata metadata, string key, object? raw, bool clear)
    {
        if (!Supports(metadata, key, clear ? BulkMode.Clear : BulkMode.SetValue)) return null;
        if (clear) return new BulkChange(key, null, null);
        var definition = metadata.FindProperty(key)!;
        return TryConvert(raw, definition.Type, out var value) ? new BulkChange(key, value, null) : null;
    }

    private static BulkChange? PlanCustom(DocumentMetadata metadata, IReadOnlyList<CustomProperty> current, BulkTarget target, object? raw, bool clear)
    {
        if (!metadata.SupportsCustomProperties || !metadata.CanWriteContent) return null;
        var name = target.CustomName!;
        // Names the format keeps for its standard properties (e.g. PDF "Title") cannot be custom properties.
        if (metadata.ReservedCustomNames.Contains(name)) return null;
        var index = -1;
        for (var i = 0; i < current.Count; i++)
        {
            if (!string.Equals(current[i].Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            index = i;
            break;
        }

        var list = current.ToList();
        if (clear)
        {
            if (index < 0) return null;
            list.RemoveAt(index);
            return new BulkChange(null, null, list);
        }

        // Formats such as PDF only store text: fall back to the text form of the value.
        var type = metadata.CustomPropertyTypes.Contains(target.CustomType) ? target.CustomType : CustomPropertyType.Text;
        if (!metadata.CustomPropertyTypes.Contains(type) || !TryConvertCustom(raw, type, out var value)) return null;

        var property = new CustomProperty(index >= 0 ? current[index].Name : name, type, value!);
        if (index >= 0) list[index] = property;
        else list.Add(property);
        return new BulkChange(null, null, list);
    }

    /// <summary>Converts a raw bulk value to the CLR type used for a property of the given type.</summary>
    public static bool TryConvert(object? raw, PropertyType type, out object? value)
    {
        value = null;
        switch (type)
        {
            case PropertyType.Text or PropertyType.MultilineText:
                value = raw switch
                {
                    string s => s,
                    long or int or double => Convert.ToString(raw, CultureInfo.InvariantCulture),
                    _ => null,
                };
                return value is not null;
            case PropertyType.Integer:
                value = raw switch
                {
                    long l => l,
                    int i => (long)i,
                    double d when Math.Abs(d % 1) < double.Epsilon && d is >= long.MinValue and <= long.MaxValue => (long)d,
                    string s when long.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) => n,
                    _ => null,
                };
                return value is not null;
            case PropertyType.DateTime:
                value = raw as DateTimeOffset?;
                return value is not null;
            case PropertyType.Boolean:
                value = raw as bool?;
                return value is not null;
            default:
                return false;
        }
    }

    /// <summary>Converts a raw bulk value to the CLR type used for a custom property of the given type.</summary>
    public static bool TryConvertCustom(object? raw, CustomPropertyType type, out object? value)
    {
        value = type switch
        {
            CustomPropertyType.Text => raw switch
            {
                string s => s,
                long or int or double => Convert.ToString(raw, CultureInfo.InvariantCulture),
                DateTimeOffset d => d.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                bool b => b ? "true" : "false",
                _ => null,
            },
            CustomPropertyType.Number => raw switch
            {
                long l => (double)l,
                int i => (double)i,
                double d => d,
                _ => null,
            },
            CustomPropertyType.Date => raw as DateTimeOffset?,
            CustomPropertyType.Boolean => raw as bool?,
            _ => null,
        };
        return value is not null;
    }
}
