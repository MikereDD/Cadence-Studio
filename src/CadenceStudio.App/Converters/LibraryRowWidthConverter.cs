using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace CadenceStudio.App.Converters;

public sealed class LibraryRowWidthConverter : IValueConverter, IMultiValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not double width || double.IsNaN(width) || double.IsInfinity(width))
        {
            return 0d;
        }

        var reserved = 34d;
        if (parameter is string text && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            reserved = parsed;
        }

        return Math.Max(0d, width - reserved);
    }

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 4 || values[0] is not TreeViewItem item)
            return new Thickness(0, 1, 0, 1);

        var depth = 0;
        for (var parent = ItemsControl.ItemsControlFromItemContainer(item); parent is TreeViewItem ancestor;
             parent = ItemsControl.ItemsControlFromItemContainer(ancestor))
            depth++;

        // Keep native indentation at the first three levels. Beyond that, offset
        // only the measured indentation added by the parent template. DataContext
        // is also an input so recycled containers recalculate their logical depth.
        if (depth <= 3 || values[2] is not double available || values[3] is not double parentWidth ||
            !double.IsFinite(available) || !double.IsFinite(parentWidth) || available <= 0 || parentWidth <= 0)
            return new Thickness(0, 1, 0, 1);
        return new Thickness(-Math.Max(0, parentWidth - available), 1, 0, 1);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
