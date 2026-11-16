using MetaEditor.App.Services;
using Microsoft.UI.Xaml;

namespace MetaEditor.App;

public partial class App : Application
{
    private MainWindow? _window;

    public App()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => CrashLog.Write("Unhandled exception", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            CrashLog.Write("Unobserved task exception", e.Exception);
            e.SetObserved();
        };
        UnhandledException += (_, e) => CrashLog.Write("XAML unhandled exception", e.Exception, e.Message);

        AppSettings.Load();
        Loc.Initialize(AppSettings.Current.Language);
        InitializeComponent();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            _window = new MainWindow();
            _window.Activate();
        }
        catch (Exception e)
        {
            CrashLog.Write("Window creation failed", e);
            throw;
        }

        // Files passed on the command line ("Open with", drag onto the executable, Send to).
        var paths = Environment.GetCommandLineArgs().Skip(1).Where(p => File.Exists(p) || Directory.Exists(p)).ToList();
        if (paths.Count > 0) await _window.OpenAsync(paths);
    }
}
