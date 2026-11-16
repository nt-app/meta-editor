using System.Globalization;

namespace MetaEditor.App.Services;

/// <summary>Culture-aware formatting and parsing of values shown in the editor.</summary>
public static class Formatting
{
    public static string Size(long bytes)
    {
        string[] units = Loc.Language == "ru" ? ["Б", "КБ", "МБ", "ГБ"] : ["B", "KB", "MB", "GB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? $"{bytes.ToString("N0", CultureInfo.CurrentCulture)} {units[0]}"
            : $"{value.ToString(value < 10 ? "0.#" : "0", CultureInfo.CurrentCulture)} {units[unit]}";
    }

    /// <summary>Full date and time in the user's regional format, e.g. 16.11.2026 21:08:27.</summary>
    public static string DateTime(DateTimeOffset value) =>
        value.LocalDateTime.ToString(DateTimePattern, CultureInfo.CurrentCulture);

    private static string DateTimePattern
    {
        get
        {
            var f = CultureInfo.CurrentCulture.DateTimeFormat;
            return f.ShortDatePattern + " " + f.LongTimePattern;
        }
    }

    public static string DateExample => DateTime(new DateTimeOffset(2024, 3, 15, 14, 30, 0, TimeZoneInfo.Local.GetUtcOffset(new System.DateTime(2024, 3, 15))));

    public static bool TryParseDateTime(string text, out DateTimeOffset value)
    {
        text = text.Trim();
        var culture = CultureInfo.CurrentCulture;
        string[] iso = ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd"];
        if (System.DateTime.TryParseExact(text, iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var exact) ||
            System.DateTime.TryParse(text, culture, DateTimeStyles.AssumeLocal | DateTimeStyles.AllowWhiteSpaces, out exact))
        {
            value = new DateTimeOffset(System.DateTime.SpecifyKind(exact, DateTimeKind.Local));
            return true;
        }

        value = default;
        return false;
    }

    public static string Number(double value) => value.ToString("G15", CultureInfo.CurrentCulture);

    public static bool TryParseNumber(string text, out double value) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out value) ||
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    /// <summary>Localised value of a read-only fact; values starting with '@' are keys.</summary>
    public static string Fact(string value) => value.StartsWith('@') ? Loc.Get("Fact." + value[1..]) : value;
}
