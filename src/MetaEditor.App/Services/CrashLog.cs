namespace MetaEditor.App.Services;

/// <summary>Writes unexpected errors to %LOCALAPPDATA%\MetaEditor\errors.log for troubleshooting.</summary>
internal static class CrashLog
{
    public static string FilePath { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MetaEditor", "errors.log");

    public static void Write(string context, Exception? exception, string? message = null)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var text = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] {context}{Environment.NewLine}" +
                       (message is null ? string.Empty : message + Environment.NewLine) +
                       exception + Environment.NewLine + Environment.NewLine;
            File.AppendAllText(FilePath, text);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Nothing else we can do.
        }
    }
}
