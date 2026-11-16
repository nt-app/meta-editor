using Microsoft.UI.Xaml;

namespace MetaEditor.App.Services;

/// <summary>Small helper functions used from x:Bind expressions.</summary>
public static class Bind
{
    public static Visibility Visible(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility Collapsed(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    public static Visibility VisibleIf(object? value) => value is null ? Visibility.Collapsed : Visibility.Visible;

    public static Visibility CollapsedIf(object? value) => value is null ? Visibility.Visible : Visibility.Collapsed;

    public static bool Not(bool value) => !value;

    public static bool IsNotNull(object? value) => value is not null;

    public static Visibility VisibleWhenNoSelection(bool hasDocuments, bool hasSelection) =>
        hasDocuments && !hasSelection ? Visibility.Visible : Visibility.Collapsed;
}
