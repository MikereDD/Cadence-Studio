namespace CadenceStudio.App.Services;

/// <summary>Geometry of the expanded (Now Playing) spectrum bars.</summary>
internal static class VisualizerBarGeometry
{
    /// <summary>Tallest a main or mirrored expanded bar can draw: the MaxHeight of the MainWindow bar templates.</summary>
    public const double ExpandedBarCeiling = 76d;

    /// <summary>Height of a silent bar.</summary>
    public const double ExpandedBarFloor = 8d;

    /// <summary>
    /// Height a full-level bar may use. Bars draw in one half of the bars control (Horizon draws a reflection in the
    /// other; Mirrored draws both halves), and the templates cap them at <see cref="ExpandedBarCeiling"/>. Using the
    /// whole control height made every level above roughly 0.4 render at the same clipped ceiling.
    /// </summary>
    /// <param name="availableHeight">Bars control height minus 4 px, as supplied by MainWindow's layout.</param>
    public static double ExpandedMaximum(double availableHeight) =>
        Math.Clamp(availableHeight / 2d, ExpandedBarFloor + 1d, ExpandedBarCeiling);

    /// <summary>
    /// Height of a bar on a detached visualizer stage: the silence floor at level 0, the full stage at level 1.
    /// The window visualizer has its own stage and must not inherit the Now Playing ceiling.
    /// </summary>
    public static double StageHeight(double level, double stage) =>
        ExpandedHeight(level, Math.Max(ExpandedBarFloor, stage));

    public static double ExpandedHeight(double level, double maximum) =>
        ExpandedBarFloor + (double.IsNaN(level) ? 0d : Math.Clamp(level, 0d, 1d)) * Math.Max(0d, maximum - ExpandedBarFloor);
}
