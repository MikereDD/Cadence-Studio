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

    /// <summary>
    /// V1.8 B-11B: whether a local playback snapshot that is not Playing may clear the spectrum. Only the active
    /// source may clear it: while Amazon owns playback, a paused or stopped local track (whose position updates
    /// arrive every 250 ms) must not clear the Amazon spectrum.
    /// </summary>
    public static bool LocalSnapshotClearsSpectrum(bool amazonIsSource, bool localPlaying) =>
        !amazonIsSource && !localPlaying;

    /// <summary>
    /// V1.8 B-11B: whether stopping Amazon analysis clears the spectrum. Amazon frames are what is shown unless
    /// local playback is playing, so the bars are cleared when Amazon analysis stops (pause, mute, opt-out,
    /// browser exit or a hand-over to a local track that is not yet playing). A playing local track keeps the bars.
    /// </summary>
    public static bool AmazonStopClearsSpectrum(bool localPlaying) => !localPlaying;

    /// <summary>Activity text while Amazon plays but its visualization has not been opted in to.</summary>
    public static string? DisabledNotice(bool amazonIsSource, bool amazonVisualizationEnabled) =>
        amazonIsSource && !amazonVisualizationEnabled
            ? "Amazon Music visualization off \u2022 enable it in Settings \u2192 Visualizers"
            : null;
}
