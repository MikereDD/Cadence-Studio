namespace CadenceStudio.App.Services;

/// <summary>
/// Decides which process, if any, the Amazon Music visualizer analyses: only the Amazon
/// browser process, only while Amazon is the playback source and audible, the visualizer
/// (master switch) is enabled and the user has opted in to Amazon Music visualization.
/// Pause and mute are inaudible states, so analysis stops with them.
/// </summary>
internal static class AmazonVisualizerPolicy
{
    public static int? TargetProcess(
        bool amazonIsSource,
        bool amazonAudible,
        bool visualizerEnabled,
        bool amazonVisualizationEnabled,
        int? browserProcessId) =>
        amazonIsSource && amazonAudible && visualizerEnabled && amazonVisualizationEnabled && browserProcessId is > 0
            ? browserProcessId
            : null;

    /// <summary>Activity text while Amazon plays but its visualization has not been opted in to.</summary>
    public static string? DisabledNotice(bool amazonIsSource, bool amazonVisualizationEnabled) =>
        amazonIsSource && !amazonVisualizationEnabled
            ? "Amazon Music visualization off \u2022 enable it in Settings \u2192 Visualizers"
            : null;
}
