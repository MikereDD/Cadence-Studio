using System.Windows;
using System.Windows.Controls;

namespace CadenceStudio.App.Converters;

/// <summary>
/// Chooses the label template for string content of a filled (primary or destructive) action button.
/// It mirrors WPF's own ContentPresenter rule: a plain TextBlock, or AccessText when the string contains
/// an access-key marker. This keeps exactly the layout and access keys of the secondary button.
/// The templates exist so that the label colour can be set as a local value. Otherwise the application's
/// implicit TextBlock style (TextPrimaryBrush) would override the on-action text colour.
/// Non-string content falls back to the default ContentPresenter behaviour.
/// </summary>
public sealed class ActionLabelTemplateSelector : DataTemplateSelector
{
    public DataTemplate? TextTemplate { get; set; }

    public DataTemplate? AccessTextTemplate { get; set; }

    public override DataTemplate? SelectTemplate(object item, DependencyObject container)
    {
        if (item is string text)
        {
            return text.Contains('_') ? AccessTextTemplate : TextTemplate;
        }

        return base.SelectTemplate(item, container);
    }
}
