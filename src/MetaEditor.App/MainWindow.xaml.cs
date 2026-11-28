using System.Runtime.InteropServices;
using MetaEditor.App.Services;
using MetaEditor.App.ViewModels;
using MetaEditor.App.Views;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;

namespace MetaEditor.App;

public sealed partial class MainWindow : Window
{
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private bool _closeConfirmed;
    private bool _updatingSelection;

    public MainWindow()
    {
        InitializeComponent();
        ViewModel = new MainViewModel();

        Title = Loc.Get("AppName");
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        RestoreWindowSize();

        ApplyTheme(AppSettings.Current.Theme);
        Root.ActualThemeChanged += (_, _) => UpdateCaptionButtons();

        ViewModel.Notification += ShowToast;
        ViewModel.DocumentsAdded += SelectDocuments;
        ViewModel.BulkEditRequested += () => _ = ShowBulkEditAsync();
        ViewModel.Documents.CollectionChanged += (_, _) => UpdateCount();
        _toastTimer.Tick += (_, _) => HideToast();
        AppWindow.Closing += AppWindow_Closing;
    }

    public MainViewModel ViewModel { get; }

    public async Task OpenAsync(IEnumerable<string> paths) => await ViewModel.AddPathsAsync(paths);

    // ---- Window chrome -------------------------------------------------------------------------

    private void RestoreWindowSize()
    {
        var scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        var settings = AppSettings.Current;
        var width = settings.WindowWidth > 0 ? settings.WindowWidth : (int)(1180 * scale);
        var height = settings.WindowHeight > 0 ? settings.WindowHeight : (int)(780 * scale);
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        width = Math.Min(width, area.Width);
        height = Math.Min(height, area.Height);
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = (int)(760 * scale);
            presenter.PreferredMinimumHeight = (int)(520 * scale);
            if (settings.WindowMaximized) presenter.Maximize();
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    public void ApplyTheme(AppTheme theme)
    {
        Root.RequestedTheme = theme switch
        {
            AppTheme.Light => ElementTheme.Light,
            AppTheme.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        UpdateCaptionButtons();
    }

    private void UpdateCaptionButtons()
    {
        var dark = Root.ActualTheme == ElementTheme.Dark;
        var titleBar = AppWindow.TitleBar;
        var foreground = dark ? Colors.White : Color.FromArgb(0xFF, 0x1A, 0x1A, 0x1A);
        titleBar.ButtonForegroundColor = foreground;
        titleBar.ButtonHoverForegroundColor = foreground;
        titleBar.ButtonPressedForegroundColor = foreground;
        titleBar.ButtonInactiveForegroundColor = dark ? Color.FromArgb(0xFF, 0x80, 0x80, 0x80) : Color.FromArgb(0xFF, 0x9A, 0x9A, 0x9A);
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        titleBar.ButtonHoverBackgroundColor = dark ? Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x10, 0x00, 0x00, 0x00);
        titleBar.ButtonPressedBackgroundColor = dark ? Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x08, 0x00, 0x00, 0x00);
    }

    private async void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!_closeConfirmed && ViewModel.HasUnsaved)
        {
            args.Cancel = true;
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                RequestedTheme = Root.ActualTheme,
                Title = Loc.Get("Close.Title"),
                Content = ViewModel.UnsavedText,
                PrimaryButtonText = Loc.Get("Close.Save"),
                SecondaryButtonText = Loc.Get("Close.Discard"),
                CloseButtonText = Loc.Get("Cancel"),
                DefaultButton = ContentDialogButton.Primary,
            };
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.None) return;
            if (result == ContentDialogResult.Primary && !await ViewModel.SaveAsync(ViewModel.Documents.ToList())) return;
            _closeConfirmed = true;
            Close();
            return;
        }

        SaveWindowSize();
    }

    private void SaveWindowSize()
    {
        var settings = AppSettings.Current;
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized })
        {
            settings.WindowMaximized = true;
        }
        else
        {
            settings.WindowMaximized = false;
            settings.WindowWidth = AppWindow.Size.Width;
            settings.WindowHeight = AppWindow.Size.Height;
        }

        settings.Save();
    }

    // ---- Files ------------------------------------------------------------------------------------

    private void UpdateCount() =>
        CountText.Text = ViewModel.Documents.Count == 0 ? string.Empty : ViewModel.Documents.Count.ToString(System.Globalization.CultureInfo.CurrentCulture);

    private async void AddFiles_Click(object sender, RoutedEventArgs e) => await GuardAsync(async () =>
    {
        var picker = new FileOpenPicker { ViewMode = PickerViewMode.List };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var files = await picker.PickMultipleFilesAsync();
        if (files is { Count: > 0 })
            await ViewModel.AddPathsAsync(files.Select(f => f.Path));
    });

    private async void AddFolder_Click(object sender, RoutedEventArgs e) => await GuardAsync(async () =>
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var folder = await picker.PickSingleFolderAsync();
        if (folder is not null)
            await ViewModel.AddPathsAsync([folder.Path]);
    });

    /// <summary>Runs a UI action and reports failures instead of terminating the app.</summary>
    private async Task GuardAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            CrashLog.Write("UI action failed", e);
            ShowToast(e.Message, InfoBarSeverity.Error);
        }
    }

    private void SelectDocuments(IReadOnlyList<DocumentItem> items)
    {
        if (items.Count == 0) return;
        _updatingSelection = true;
        FileList.SelectedItems.Clear();
        _updatingSelection = false;
        FileList.SelectedItem = items[0];
        FileList.ScrollIntoView(items[0]);
    }

    private void FileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingSelection) return;
        ViewModel.Select(FileList.SelectedItems.OfType<DocumentItem>().ToList());
    }

    private async void FileList_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Delete)
        {
            e.Handled = true;
            await RemoveSelectedAsync();
        }
    }

    private async void RemoveSelected_Click(object sender, RoutedEventArgs e) => await RemoveSelectedAsync();

    private async void BulkEdit_Click(object sender, RoutedEventArgs e) => await ShowBulkEditAsync();

    private async void BulkEditAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await ShowBulkEditAsync();
    }

    /// <summary>Only one ContentDialog can be open at a time; ShowAsync throws otherwise.</summary>
    private bool IsDialogOpen() =>
        Root.XamlRoot is { } root &&
        Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(p => p.Child is ContentDialog);

    private async Task ShowBulkEditAsync()
    {
        if (ViewModel.Documents.Count == 0 || IsDialogOpen()) return;
        await GuardAsync(async () =>
        {
            var dialog = new BulkEditDialog(ViewModel.Documents.ToList(), FileList.SelectedItems.OfType<DocumentItem>().ToList())
            {
                XamlRoot = Root.XamlRoot,
                RequestedTheme = Root.ActualTheme,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || dialog.Request is not { } request) return;

            var result = ViewModel.ApplyBulkEdit(dialog.Targets, request);
            var skipped = result.Skipped > 0 ? " " + Loc.Plural("Bulk.Skipped", result.Skipped) : string.Empty;
            if (result.Changed > 0)
                ShowToast(Loc.Plural("Bulk.Done", result.Changed) + skipped + " " + Loc.Get("Bulk.Review"), InfoBarSeverity.Success);
            else if (result.Unchanged > 0)
                ShowToast(Loc.Get("Bulk.NoChange") + skipped, InfoBarSeverity.Informational);
            else
                ShowToast(Loc.Get("Bulk.Nothing"), InfoBarSeverity.Warning);
        });
    }

    private async void ClearList_Click(object sender, RoutedEventArgs e)
    {
        var all = ViewModel.Documents.ToList();
        if (await ConfirmDiscardAsync(all)) ViewModel.Clear();
    }

    private async Task RemoveSelectedAsync()
    {
        var selected = FileList.SelectedItems.OfType<DocumentItem>().ToList();
        if (selected.Count == 0 || !await ConfirmDiscardAsync(selected)) return;
        var index = FileList.SelectedIndex;
        ViewModel.Remove(selected);
        if (ViewModel.Documents.Count > 0)
            FileList.SelectedIndex = Math.Clamp(index, 0, ViewModel.Documents.Count - 1);
    }

    /// <summary>Asks before dropping unsaved edits. Returns true when it is fine to continue.</summary>
    private async Task<bool> ConfirmDiscardAsync(IReadOnlyList<DocumentItem> items)
    {
        var unsaved = items.Count(d => d.HasChanges);
        if (unsaved == 0) return true;
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.ActualTheme,
            Title = Loc.Get("Close.Title"),
            Content = Loc.Plural("UnsavedFiles", unsaved),
            PrimaryButtonText = Loc.Get("Close.Save"),
            SecondaryButtonText = Loc.Get("Close.Discard"),
            CloseButtonText = Loc.Get("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };
        var result = await dialog.ShowAsync();
        return result switch
        {
            ContentDialogResult.Primary => await ViewModel.SaveAsync(items),
            ContentDialogResult.Secondary => true,
            _ => false,
        };
    }

    // ---- Drag and drop ------------------------------------------------------------------------------

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.AcceptedOperation = DataPackageOperation.Link;
        e.DragUIOverride.IsCaptionVisible = false;
        e.DragUIOverride.IsGlyphVisible = false;
        DropOverlay.Visibility = Visibility.Visible;
    }

    private void Root_DragLeave(object sender, DragEventArgs e) => DropOverlay.Visibility = Visibility.Collapsed;

    private async void Root_Drop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = e.GetDeferral();
        await GuardAsync(async () =>
        {
            IReadOnlyList<IStorageItem> items;
            try
            {
                items = await e.DataView.GetStorageItemsAsync();
            }
            finally
            {
                deferral.Complete();
            }

            await ViewModel.AddPathsAsync(items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)));
        });
    }

    // ---- Notifications ----------------------------------------------------------------------------------

    private void ShowToast(string message, InfoBarSeverity severity)
    {
        Toast.Message = message;
        Toast.Severity = severity;
        Toast.IsOpen = true;
        ToastHost.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(severity == InfoBarSeverity.Error ? 8 : 4);
        _toastTimer.Start();
    }

    private void HideToast()
    {
        _toastTimer.Stop();
        ToastHost.Visibility = Visibility.Collapsed;
    }

    private void Toast_CloseButtonClick(InfoBar sender, object args)
    {
        HideToast();
        sender.IsOpen = true;
    }

    // ---- Settings ------------------------------------------------------------------------------------------

    private async void Settings_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SettingsDialog(this) { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme };
        await dialog.ShowAsync();
        // Notices depend on the PDF save mode.
        ViewModel.Select(ViewModel.Selection);
    }
}
