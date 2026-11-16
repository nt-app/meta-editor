using MetaEditor.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MetaEditor.App.Controls;

/// <summary>A small colour-coded label such as "PDF" or "DOCX".</summary>
public sealed partial class FormatBadge : UserControl
{
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.Register(nameof(Text), typeof(string), typeof(FormatBadge), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty FamilyProperty =
        DependencyProperty.Register(nameof(Family), typeof(FormatFamily), typeof(FormatBadge),
            new PropertyMetadata(FormatFamily.Other, (d, _) => ((FormatBadge)d).UpdateState()));

    public FormatBadge()
    {
        InitializeComponent();
        Loaded += (_, _) => UpdateState();
    }

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public FormatFamily Family
    {
        get => (FormatFamily)GetValue(FamilyProperty);
        set => SetValue(FamilyProperty, value);
    }

    private void UpdateState() => VisualStateManager.GoToState(this, Family + "State", false);
}
