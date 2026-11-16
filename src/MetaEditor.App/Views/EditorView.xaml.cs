using MetaEditor.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace MetaEditor.App.Views;

public sealed partial class EditorView : UserControl
{
    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(nameof(ViewModel), typeof(EditorViewModel), typeof(EditorView),
            new PropertyMetadata(null, (d, _) => ((EditorView)d).OnViewModelChanged()));

    private FieldViewModel? _dateField;
    private bool _settingCalendar;

    public EditorView()
    {
        InitializeComponent();
    }

    public EditorViewModel? ViewModel
    {
        get => (EditorViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    private string? _lastPath;

    private void OnViewModelChanged()
    {
        // Keep the scroll position when the same file is re-rendered (after saving), reset it otherwise.
        var path = ViewModel?.Single?.Path ?? ViewModel?.Title;
        if (path != _lastPath)
        {
            // Wait for the new content to be laid out, otherwise the old offset wins.
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () => Scroller?.ChangeView(null, 0, null, true));
        }

        _lastPath = path;
    }

    private void DateFlyout_Opening(object sender, object e)
    {
        if (sender is not Flyout flyout) return;
        _dateField = (flyout.Target as FrameworkElement)?.DataContext as FieldViewModel;
        if (flyout.Content is StackPanel { Children: [CalendarView calendar, ..] })
        {
            _settingCalendar = true;
            calendar.SelectedDates.Clear();
            if (_dateField?.CurrentDate is { } date)
            {
                calendar.SelectedDates.Add(date);
                calendar.SetDisplayDate(date);
            }
            else
            {
                calendar.SetDisplayDate(DateTimeOffset.Now);
            }

            _settingCalendar = false;
        }
    }

    private void Calendar_SelectedDatesChanged(CalendarView sender, CalendarViewSelectedDatesChangedEventArgs args)
    {
        if (_settingCalendar || _dateField is null || args.AddedDates.Count == 0) return;
        _dateField.PickDate(args.AddedDates[0]);
        CloseFlyout(sender);
    }

    private void DateNow_Click(object sender, RoutedEventArgs e)
    {
        _dateField?.SetNowCommand.Execute(null);
        CloseFlyout(sender as DependencyObject);
    }

    private void DateClear_Click(object sender, RoutedEventArgs e)
    {
        if (_dateField is not null) _dateField.Text = string.Empty;
        CloseFlyout(sender as DependencyObject);
    }

    private static void CloseFlyout(DependencyObject? element)
    {
        foreach (var popup in VisualTreeHelperPopups(element))
            popup.IsOpen = false;
    }

    private static IEnumerable<Popup> VisualTreeHelperPopups(DependencyObject? element)
    {
        if (element is not UIElement ui || ui.XamlRoot is null) yield break;
        foreach (var popup in Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(ui.XamlRoot))
            if (popup.Child is FlyoutPresenter) yield return popup;
    }

    private void NoticeAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: NoticeItem notice }) notice.Action?.Invoke();
    }
}
