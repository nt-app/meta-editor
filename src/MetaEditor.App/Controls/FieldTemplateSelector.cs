using MetaEditor.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MetaEditor.App.Controls;

public sealed partial class FieldTemplateSelector : DataTemplateSelector
{
    public DataTemplate? Text { get; set; }
    public DataTemplate? Multiline { get; set; }
    public DataTemplate? Date { get; set; }
    public DataTemplate? Integer { get; set; }
    public DataTemplate? Boolean { get; set; }
    public DataTemplate? Zone { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => Select(item);

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => Select(item);

    private DataTemplate? Select(object item) => (item as FieldViewModel)?.Kind switch
    {
        FieldKind.Multiline => Multiline,
        FieldKind.Date => Date,
        FieldKind.Integer => Integer,
        FieldKind.Boolean => Boolean,
        FieldKind.Zone => Zone,
        _ => Text,
    };
}
