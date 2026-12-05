using System.ComponentModel;
using System.Windows.Threading;

namespace CadenceStudio.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private DispatcherTimer? _preferenceSaveTimer;
    private bool _preferencePersistenceClosed;

    private void InitializePreferencePersistence()
    {
        if (_disposed || _preferenceSaveTimer is not null)
            return;

        _preferenceSaveTimer = new DispatcherTimer(
            DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(750)
        };

        _preferenceSaveTimer.Tick += PreferenceSaveTimer_Tick;
        PropertyChanged += PreferencePropertyChanged;
    }

    private void PreferencePropertyChanged(
        object? sender,
        PropertyChangedEventArgs e)
    {
        if (e.PropertyName is
            nameof(CurrentTheme) or
            nameof(CurrentTypography) or
            nameof(CurrentTextSize) or
            nameof(ReduceMotion) or
            nameof(CloseToTray) or
            nameof(MinimizeToTray) or
            nameof(StartWithWindows) or
            nameof(LocalSongChangePopupEnabled) or
            nameof(AmazonSongChangePopupEnabled) or
            nameof(SongChangePopupDurationSeconds) or
            nameof(SongChangePopupCorner) or
            nameof(SuppressPopupWhileCadenceFocused) or
            nameof(NowPlayingVisualizerMode) or
            nameof(IsNowPlayingVisualizerExperienceEnabled) or
            nameof(IsWindowVisualizerExperienceEnabled) or
            nameof(IsAlbumColorIntegrationEnabled) or
            nameof(IsWindowVisualizerAlwaysOnTop) or
            nameof(IsRememberWindowPlacementEnabled) or
            nameof(IsAutoOpenWindowVisualizerEnabled) or
            nameof(IsAmazonMusicVisualizationEnabled) or
            nameof(IsWindowPlaybackControlsEnabled) or
            nameof(WindowVisualizerModeLabel) or
            nameof(WindowVisualizerQualityLabel) or
            nameof(WindowVisualizerFrameRateLabel) or
            nameof(WindowVisualizerPreset) or
            nameof(NowPlayingMotionIntensity) or
            nameof(NowPlayingGlowIntensity) or
            nameof(WindowParticleIntensity) or
            nameof(WindowGlowIntensity) or
            nameof(WindowReflectionIntensity) or
            nameof(IsVisualizerEnabled) or
            nameof(VisualizerSensitivity) or
            nameof(VisualizerDecay) or
            nameof(VisualizerBarCount) or
            nameof(VisualizerPalette) or
            nameof(WindowFullscreenDisplayScope) or
            nameof(WindowFullscreenTargetDisplay))
        {
            SchedulePreferenceSave();
        }
    }

    private void SchedulePreferenceSave()
    {
        var timer = _preferenceSaveTimer;

        if (_disposed ||
            _preferencePersistenceClosed ||
            timer is null)
        {
            return;
        }

        var dispatcher = timer.Dispatcher;

        if (!dispatcher.CheckAccess())
        {
            if (!dispatcher.HasShutdownStarted &&
                !dispatcher.HasShutdownFinished)
            {
                _ = dispatcher.BeginInvoke(
                    DispatcherPriority.Background,
                    new Action(SchedulePreferenceSave));
            }

            return;
        }

        if (dispatcher.HasShutdownStarted ||
            dispatcher.HasShutdownFinished)
        {
            return;
        }

        timer.Stop();
        timer.Start();
    }

    private async void PreferenceSaveTimer_Tick(
        object? sender,
        EventArgs e)
    {
        _preferenceSaveTimer?.Stop();

        if (_disposed || _preferencePersistenceClosed)
            return;

        try
        {
            await SaveSessionAsync();
        }
        catch (Exception exception)
        {
            _logger.Error(
                "Automatic preference persistence failed.",
                exception);
        }
    }

    private void DisposePreferencePersistence()
    {
        _preferencePersistenceClosed = true;

        PropertyChanged -= PreferencePropertyChanged;

        if (_preferenceSaveTimer is { } timer)
        {
            timer.Stop();
            timer.Tick -= PreferenceSaveTimer_Tick;
            _preferenceSaveTimer = null;
        }
    }
}
