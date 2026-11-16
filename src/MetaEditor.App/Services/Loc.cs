using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Microsoft.UI.Xaml.Markup;

namespace MetaEditor.App.Services;

/// <summary>UI strings. English is the fallback; Russian is used when chosen in settings or by the system.</summary>
public static class Loc
{
    private static Dictionary<string, string> _strings = [];
    private static Dictionary<string, string> _fallback = [];

    public static string Language { get; private set; } = "en";

    public static readonly string[] Supported = ["en", "ru"];

    public static void Initialize(string? preference)
    {
        _fallback = Load("en");
        Language = Resolve(preference);
        _strings = Language == "en" ? _fallback : Load(Language);
    }

    /// <summary>"system" picks Russian when either the display language or the regional format is Russian.</summary>
    public static string Resolve(string? preference)
    {
        if (preference is "en" or "ru") return preference;
        var ui = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        var region = CultureInfo.CurrentCulture.TwoLetterISOLanguageName;
        return ui == "ru" || region == "ru" ? "ru" : "en";
    }

    private static Dictionary<string, string> Load(string language)
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream($"MetaEditor.App.Strings.{language}.json");
        if (stream is null) return [];
        using var doc = JsonDocument.Parse(stream);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in doc.RootElement.EnumerateObject())
            result[p.Name] = p.Value.GetString() ?? string.Empty;
        return result;
    }

    public static string Get(string key) =>
        _strings.TryGetValue(key, out var value) ? value :
        _fallback.TryGetValue(key, out value) ? value : key;

    public static string? TryGet(string key) =>
        _strings.TryGetValue(key, out var value) ? value :
        _fallback.TryGetValue(key, out value) ? value : null;

    public static string Format(string key, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, Get(key), args);

    /// <summary>Picks the plural form for a count. Keys: "{key}.one", "{key}.few", "{key}.many" (Russian) or "{key}.one"/"{key}.many".</summary>
    public static string Plural(string key, long count)
    {
        string form;
        if (Language == "ru")
        {
            var n10 = count % 10;
            var n100 = count % 100;
            form = n10 == 1 && n100 != 11 ? "one" : n10 is >= 2 and <= 4 && n100 is < 12 or > 14 ? "few" : "many";
        }
        else
        {
            form = count == 1 ? "one" : "many";
        }

        var text = TryGet($"{key}.{form}") ?? Get($"{key}.many");
        return string.Format(CultureInfo.CurrentCulture, text, count);
    }
}

/// <summary>XAML markup extension: <c>Text="{l:Str Key=Save}"</c>.</summary>
[MarkupExtensionReturnType(ReturnType = typeof(string))]
public sealed partial class Str : MarkupExtension
{
    public string Key { get; set; } = string.Empty;

    protected override object ProvideValue() => Loc.Get(Key);
}
