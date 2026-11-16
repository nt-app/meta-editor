using System.Diagnostics;
using Windows.ApplicationModel.DataTransfer;

namespace MetaEditor.App.Services;

internal static class Shell
{
    public static void Open(string path) => Start(new ProcessStartInfo(path) { UseShellExecute = true });

    public static void ShowInFolder(string path) =>
        Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });

    public static void OpenUrl(string url) => Start(new ProcessStartInfo(url) { UseShellExecute = true });

    public static void CopyText(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
    }

    private static void Start(ProcessStartInfo info)
    {
        try
        {
            Process.Start(info)?.Dispose();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // No associated application; nothing useful to do.
        }
    }
}
