namespace CadenceStudio.App.Services;

internal enum LocalPlayback
{
    Stopped,
    Playing,
    Paused
}

/// <summary>Playback and preference picture the auto-open decision depends on.</summary>
internal readonly record struct AutoOpenSignals(
    bool AutoOpenEnabled,
    bool VisualizerEnabled,
    bool WindowVisualizerEnabled,
    LocalPlayback LocalState,
    bool AmazonIsSource,
    bool AmazonAudible,
    bool AmazonVisualizationEnabled,
    bool WindowOpen);

/// <summary>
/// "Auto-open on playback": opens the window visualizer when playback begins.
/// <list type="bullet">
/// <item>Only the transition into playing triggers; repeated updates and track changes do not.</item>
/// <item>Requires the auto-open setting, the master visualizer switch and the window visualizer experience.
/// Amazon Music playback additionally requires the Amazon visualization opt-in (otherwise the window would be empty).</item>
/// <item>Never requests a second window while one is open.</item>
/// <item>A window the user closes during a listening session stays closed until that session ends: local playback
/// stops, or Amazon Music stops being the playback source. Pause and resume keep the session. Re-enabling the
/// setting clears the suppression.</item>
/// </list>
/// </summary>
internal sealed class WindowVisualizerAutoOpen
{
    private bool _wasPlaying;
    private bool _suppressed;

    public bool IsSuppressed => _suppressed;

    /// <summary>Returns true when the window visualizer should be opened now.</summary>
    public bool Update(AutoOpenSignals signals)
    {
        var playing = IsPlaying(signals);
        if (!IsSessionActive(signals))
        {
            _suppressed = false;
        }

        var started = playing && !_wasPlaying;
        _wasPlaying = playing;

        if (!started || _suppressed || signals.WindowOpen)
            return false;

        if (!signals.AutoOpenEnabled || !signals.VisualizerEnabled || !signals.WindowVisualizerEnabled)
            return false;

        return !signals.AmazonIsSource || signals.AmazonVisualizationEnabled;
    }

    /// <summary>The user closed the window visualizer; respected for the rest of the listening session.</summary>
    public void WindowClosedByUser(AutoOpenSignals signals)
    {
        if (IsSessionActive(signals))
        {
            _suppressed = true;
        }
    }

    public void AutoOpenSettingChanged() => _suppressed = false;

    private static bool IsPlaying(AutoOpenSignals signals) =>
        signals.AmazonIsSource ? signals.AmazonAudible : signals.LocalState == LocalPlayback.Playing;

    private static bool IsSessionActive(AutoOpenSignals signals) =>
        signals.AmazonIsSource || signals.LocalState != LocalPlayback.Stopped;
}
