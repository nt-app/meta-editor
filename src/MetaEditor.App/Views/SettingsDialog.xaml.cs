using System.Reflection;
using MetaEditor.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MetaEditor.App.Views;

public sealed partial class SettingsDialog : ContentDialog
{
    public const string RepositoryUrl = "https://github.com/ntappw/meta-editor";

    private static readonly AppTheme[] Themes = [AppTheme.System, AppTheme.Light, AppTheme.Dark];
    private static readonly string[] Languages = ["system", "en", "ru"];

    private readonly MainWindow _window;
    private readonly string _initialLanguage;
    private bool _loading = true;

    public SettingsDialog(MainWindow window)
    {
        _window = window;
        InitializeComponent();
        var settings = AppSettings.Current;
        _initialLanguage = settings.Language;

        ThemeBox.ItemsSource = new[] { Loc.Get("Theme.System"), Loc.Get("Theme.Light"), Loc.Get("Theme.Dark") };
        ThemeBox.SelectedIndex = Math.Max(0, Array.IndexOf(Themes, settings.Theme));
        LanguageBox.ItemsSource = Languages.Select(l => Loc.Get("Language." + l)).ToList();
        LanguageBox.SelectedIndex = Math.Max(0, Array.IndexOf(Languages, settings.Language));
        PdfRewriteBox.IsChecked = settings.PdfRemoveRevisions;
        PreserveTimesBox.IsChecked = settings.PreserveFileTimes;

        var version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        var plus = version.IndexOf('+');
        VersionText.Text = Loc.Format("Settings.Version", plus > 0 ? version[..plus] : version);
        _loading = false;
    }

    private void ThemeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ThemeBox.SelectedIndex < 0) return;
        AppSettings.Current.Theme = Themes[ThemeBox.SelectedIndex];
        AppSettings.Current.Save();
        _window.ApplyTheme(AppSettings.Current.Theme);
        RequestedTheme = _window.Content is FrameworkElement root ? root.ActualTheme : ElementTheme.Default;
    }

    private void LanguageBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || LanguageBox.SelectedIndex < 0) return;
        AppSettings.Current.Language = Languages[LanguageBox.SelectedIndex];
        AppSettings.Current.Save();
        RestartHint.Visibility = Loc.Resolve(AppSettings.Current.Language) != Loc.Resolve(_initialLanguage) || AppSettings.Current.Language != _initialLanguage
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void Option_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        AppSettings.Current.PdfRemoveRevisions = PdfRewriteBox.IsChecked == true;
        AppSettings.Current.PreserveFileTimes = PreserveTimesBox.IsChecked == true;
        AppSettings.Current.Save();
    }

    private void Source_Click(object sender, RoutedEventArgs e) => Shell.OpenUrl(RepositoryUrl);
}
