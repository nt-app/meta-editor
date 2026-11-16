using System.Text.Json;
using System.Text.Json.Serialization;
using MetaEditor.Core;

namespace MetaEditor.App.Services;

public enum AppTheme
{
    System,
    Light,
    Dark,
}

/// <summary>User preferences stored in %LOCALAPPDATA%\MetaEditor\settings.json.</summary>
public sealed class AppSettings
{
    public AppTheme Theme { get; set; } = AppTheme.System;

    /// <summary>"system", "en" or "ru".</summary>
    public string Language { get; set; } = "system";

    public bool PreserveFileTimes { get; set; }

    public bool PdfRemoveRevisions { get; set; } = true;

    public int WindowWidth { get; set; }

    public int WindowHeight { get; set; }

    public bool WindowMaximized { get; set; }

    [JsonIgnore]
    public SaveOptions SaveOptions => new()
    {
        PreserveFileTimes = PreserveFileTimes,
        PdfMode = PdfRemoveRevisions ? PdfSaveMode.Rewrite : PdfSaveMode.Incremental,
    };

    private static string FilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MetaEditor", "settings.json");

    public static AppSettings Current { get; private set; } = new();

    public static void Load()
    {
        try
        {
            if (File.Exists(FilePath))
                Current = JsonSerializer.Deserialize(File.ReadAllText(FilePath), SettingsJsonContext.Default.AppSettings) ?? new AppSettings();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            Current = new AppSettings();
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, SettingsJsonContext.Default.AppSettings));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Preferences are not critical.
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;
