using System.Globalization;
using System.Windows.Data;
using CadenceStudio.Core.Enums;
using CadenceStudio.Core.Models;

namespace CadenceStudio.App.Converters;

/// <summary>Read-only Library projection; never opens media or infers identity from tags.</summary>
public sealed class LibraryPlaybackMarkerConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length != 4 || values[0] is not Track row || values[1] is not Track current ||
            values[2] is not PlaybackState state || values[3] is not false ||
            string.IsNullOrWhiteSpace(row.FilePath) || string.IsNullOrWhiteSpace(current.FilePath) ||
            !string.Equals(row.FilePath, current.FilePath, StringComparison.OrdinalIgnoreCase))
            return string.Empty;
        return state switch
        {
            PlaybackState.Playing => "Playing",
            PlaybackState.Paused => "Paused",
            _ => string.Empty
        };
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
