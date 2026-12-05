using CadenceStudio.App.Services;
using CadenceStudio.Core.Enums;

namespace CadenceStudio.App.ViewModels;

/// <summary>"Auto-open on playback" for the window visualizer; decisions live in <see cref="WindowVisualizerAutoOpen"/>.</summary>
public sealed partial class MainWindowViewModel
{
    private readonly WindowVisualizerAutoOpen _windowVisualizerAutoOpen = new();
    private LocalPlayback _autoOpenLocalPlayback = LocalPlayback.Stopped;
    private bool _windowVisualizerOpen;

    /// <summary>Raised when playback begins and the window visualizer should open (without taking focus).</summary>
    public event EventHandler? WindowVisualizerAutoOpenRequested;

    public void NotifyWindowVisualizerOpened() => _windowVisualizerOpen = true;

    /// <summary>The window visualizer closed. A user close suppresses auto-open for the rest of the session.</summary>
    public void NotifyWindowVisualizerClosed(bool closedByUser)
    {
        _windowVisualizerOpen = false;
        if (_disposed || !closedByUser)
        {
            return;
        }

        var wasSuppressed = _windowVisualizerAutoOpen.IsSuppressed;
        _windowVisualizerAutoOpen.WindowClosedByUser(CurrentAutoOpenSignals());
        if (!wasSuppressed && _windowVisualizerAutoOpen.IsSuppressed && Experience.AutoOpenOnPlayback)
        {
            _logger.Info("Window visualizer closed during playback; auto-open paused until playback stops.");
        }
    }

    private void ObserveLocalPlaybackForAutoOpen(PlaybackState state)
    {
        _autoOpenLocalPlayback = state switch
        {
            PlaybackState.Playing => LocalPlayback.Playing,
            PlaybackState.Paused => LocalPlayback.Paused,
            _ => LocalPlayback.Stopped
        };
        ReevaluateWindowVisualizerAutoOpen();
    }

    private void ReevaluateWindowVisualizerAutoOpen()
    {
        if (_disposed || !_windowVisualizerAutoOpen.Update(CurrentAutoOpenSignals()))
        {
            return;
        }

        _logger.Info($"Window visualizer auto-opened on playback ({(_amazonOwnsMediaKeys ? "Amazon Music" : "local")}).");
        WindowVisualizerAutoOpenRequested?.Invoke(this, EventArgs.Empty);
    }

    private AutoOpenSignals CurrentAutoOpenSignals() => new(
        Experience.AutoOpenOnPlayback,
        IsVisualizerEnabled,
        Experience.WindowVisualizerEnabled,
        _autoOpenLocalPlayback,
        _amazonOwnsMediaKeys,
        _amazonAudible,
        Experience.AmazonMusicVisualizationEnabled,
        _windowVisualizerOpen);
}
