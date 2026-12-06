using System;
using System.Globalization;
using System.Windows.Data;
using CadenceStudio.App.Services;

namespace CadenceStudio.App.Converters;

/// <summary>
/// Maps a bar level (0..1) onto a detached visualizer stage of the height given as the converter parameter.
/// The window visualizer has its own stage, so it must not reuse the Now Playing bars' capped mapping.
/// </summary>
public sealed class VisualizerStageHeightConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var level = value is double number ? number : 0d;
        var stage = parameter is string text && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : VisualizerBarGeometry.ExpandedBarCeiling;
        return VisualizerBarGeometry.StageHeight(level, stage);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
