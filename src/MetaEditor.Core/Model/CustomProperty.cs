using System.Globalization;

namespace MetaEditor.Core;

public enum CustomPropertyType
{
    Text,
    Number,
    Date,
    Boolean,
    /// <summary>A value of a type the editor does not understand. It is preserved as-is and cannot be edited.</summary>
    Other,
}

/// <summary>
/// A user-defined document property. <see cref="Value"/> is a <see cref="string"/>, <see cref="double"/>,
/// <see cref="DateTimeOffset"/> or <see cref="bool"/> depending on <see cref="Type"/>; for
/// <see cref="CustomPropertyType.Other"/> it is a display string and <see cref="Raw"/> carries the original data.
/// </summary>
public sealed record CustomProperty(string Name, CustomPropertyType Type, object Value)
{
    /// <summary>Format specific payload used to write unsupported values back unchanged.</summary>
    public object? Raw { get; init; }

    public static CustomProperty Text(string name, string value) => new(name, CustomPropertyType.Text, value);

    public string DisplayValue => Value switch
    {
        double d => d.ToString("G15", CultureInfo.CurrentCulture),
        DateTimeOffset dt => dt.LocalDateTime.ToString("g", CultureInfo.CurrentCulture),
        bool b => b ? "true" : "false",
        _ => Value?.ToString() ?? string.Empty,
    };

    public bool Equals(CustomProperty? other) =>
        other is not null && Name == other.Name && Type == other.Type && Equals(Value, other.Value);

    public override int GetHashCode() => HashCode.Combine(Name, Type, Value);

    /// <summary>Normalises a value for the given type, returning <c>null</c> if it cannot be converted.</summary>
    public static object? Coerce(CustomPropertyType type, object? value) => type switch
    {
        CustomPropertyType.Text => value?.ToString() ?? string.Empty,
        CustomPropertyType.Number => value switch
        {
            double d => d,
            long l => (double)l,
            int i => (double)i,
            string s when double.TryParse(s, NumberStyles.Float, CultureInfo.CurrentCulture, out var d) => d,
            string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
            _ => null,
        },
        CustomPropertyType.Date => value switch
        {
            DateTimeOffset dto => dto,
            DateTime dt => new DateTimeOffset(dt),
            string s when DateTimeOffset.TryParse(s, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out var d) => d,
            _ => null,
        },
        CustomPropertyType.Boolean => value switch
        {
            bool b => b,
            string s when bool.TryParse(s, out var b) => b,
            _ => null,
        },
        _ => value,
    };
}
