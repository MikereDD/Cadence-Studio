using System.Globalization;
using System.Windows;
using System.Windows.Data;
using CadenceStudio.App.ViewModels;
using CadenceStudio.Core.Models;
namespace CadenceStudio.App.Converters;

/// <summary>UI-only projections of already-indexed data. No metadata or media IO.</summary>
public sealed class LibraryRowPresentationConverter : IValueConverter, IMultiValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => parameter switch
    {
        "Compact" => value is double width && width < 320d,
        "Folder" => value is LibraryFolderNode ? Visibility.Visible : Visibility.Collapsed,
        "Track" => value is Track ? Visibility.Visible : Visibility.Collapsed,
        _ => DependencyProperty.UnsetValue
    };
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (parameter is "Count" && values.Length == 2 && values[0] is int count)
            return values[1] is double width && width < 320d
                ? count.ToString(culture) : $"{count.ToString(culture)} {(count == 1 ? "track" : "tracks")}";
        if (parameter is "Subtitle" && values.Length == 2)
        {
            var artist = values[0] as string;
            var duration = values[1] is TimeSpan time && time > TimeSpan.Zero
                ? time.ToString(time.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss", culture) : null;
            return string.Join(" · ", new[] { artist, duration }.Where(s => !string.IsNullOrWhiteSpace(s)));
        }
        return string.Empty;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
