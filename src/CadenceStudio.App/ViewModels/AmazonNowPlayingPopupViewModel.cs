using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Threading.Tasks;
using CadenceStudio.App.Services;
using CadenceStudio.App.Models;

namespace CadenceStudio.App.ViewModels;

internal sealed class AmazonNowPlayingPopupViewModel
    : INotifyPropertyChanged
{
    private AmazonNowPlayingSnapshot _snapshot;
    private byte[]? _artwork;
    private bool _transportExecuting;

    public AmazonNowPlayingSnapshot Snapshot => _snapshot;

    public AmazonNowPlayingPopupViewModel(
        AmazonNowPlayingSnapshot snapshot,
        Func<AmazonTransportAction, Task<bool>> executeTransport,
        Func<bool> authorized,
        Func<bool> available)
    {
        _snapshot = snapshot;

        bool CanExecute() =>
            !_transportExecuting &&
            authorized() &&
            available();

        async Task<bool> ExecuteTransportAsync(
            AmazonTransportAction action)
        {
            if (!CanExecute())
                return false;

            _transportExecuting = true;

            try
            {
                RefreshTransportCommands();
                return await executeTransport(action);
            }
            finally
            {
                _transportExecuting = false;
                RefreshTransportCommands();
            }
        }

        PreviousCommand = new TransportCommand(
            () => ExecuteTransportAsync(AmazonTransportAction.Previous),
            CanExecute);

        TogglePlaybackCommand = new TransportCommand(
            () => ExecuteTransportAsync(AmazonTransportAction.TogglePlayback),
            CanExecute);

        NextCommand = new TransportCommand(
            () => ExecuteTransportAsync(AmazonTransportAction.Next),
            CanExecute);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string NowPlayingSourceLabel =>
        "AMAZON MUSIC - NOW PLAYING";

    public string TrackIdentity =>
        _snapshot.TrackIdentity;

    public Uri? ArtworkUri =>
        _snapshot.ArtworkUri;

    public string NowPlayingTitle =>
        _snapshot.Title;

    public string NowPlayingArtist =>
        _snapshot.Artist;

    public string NowPlayingAlbum =>
        _snapshot.Album;

    public bool IsPlaybackPlaying =>
        _snapshot.IsPlaying;

    public double PositionSeconds =>
        _snapshot.PositionSeconds;

    public double DurationSeconds =>
        _snapshot.DurationSeconds;

    public string PositionText => DurationSeconds > 0 ? Clock(PositionSeconds) : "—";
    public string DurationText => DurationSeconds > 0 ? Clock(DurationSeconds) : "—";

    private static string Clock(double seconds) => seconds >= 0 && seconds < TimeSpan.MaxValue.TotalSeconds
        ? MainWindowViewModel.FormatTime(TimeSpan.FromSeconds(seconds)) : "—";

    public byte[]? NowPlayingArtwork =>
        _artwork;

    public ICommand PreviousCommand { get; }

    public ICommand TogglePlaybackCommand { get; }

    public ICommand NextCommand { get; }

    public bool Update(AmazonNowPlayingSnapshot snapshot)
    {
        if (!string.Equals(
                TrackIdentity,
                snapshot.TrackIdentity,
                StringComparison.Ordinal))
            return false;

        var previous = _snapshot;
        _snapshot = snapshot;

        if (previous.IsPlaying != snapshot.IsPlaying)
            Notify(nameof(IsPlaybackPlaying));

        if (previous.PositionSeconds != snapshot.PositionSeconds)
        {
            Notify(nameof(PositionSeconds));
            Notify(nameof(PositionText));
        }

        if (previous.DurationSeconds != snapshot.DurationSeconds)
        {
            Notify(nameof(DurationSeconds));
            Notify(nameof(DurationText));
        }

        if (previous.ArtworkUri != snapshot.ArtworkUri)
        {
            ResetArtworkAttempts();
            _artwork = null;
            Notify(nameof(NowPlayingArtwork));
            Notify(nameof(ArtworkUri));
        }

        return true;
    }

    // Bounded artwork recovery for this popup's current artwork URI.
    private readonly AmazonArtworkRetryPolicy _artworkRetry = new();

    internal bool CanStartArtworkAttempt(DateTime utcNow) =>
        _artworkRetry.CanStart(utcNow);

    internal void RecordArtworkAttempt() => _artworkRetry.RecordAttempt();

    /// <summary>Returns true when another attempt is allowed later.</summary>
    internal bool ScheduleArtworkRetry(DateTime utcNow) =>
        _artworkRetry.ScheduleRetry(utcNow);

    private void ResetArtworkAttempts() => _artworkRetry.Reset();

    public void SetArtwork(byte[]? artwork)
    {
        _artwork = artwork;
        Notify(nameof(NowPlayingArtwork));
    }

    private void Notify(
        [CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(
            this,
            new PropertyChangedEventArgs(propertyName));
    }

    private sealed class TransportCommand(
        Func<Task<bool>> execute,
        Func<bool> authorized) : ICommand
    {
        private bool _executing;

        public event EventHandler? CanExecuteChanged;

        public bool CanExecute(object? parameter) =>
            !_executing && authorized();

        public async void Execute(object? parameter)
        {
            if (!CanExecute(parameter))
                return;

            _executing = true;

            try
            {
                Refresh();
                await execute();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"Amazon command: {ex.GetType().Name}");
            }
            finally
            {
                _executing = false;
                Refresh();
            }
        }

        public void Refresh() =>
            CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }

    public void RefreshTransportCommands()
    {
        ((TransportCommand)PreviousCommand).Refresh();
        ((TransportCommand)TogglePlaybackCommand).Refresh();
        ((TransportCommand)NextCommand).Refresh();
    }
}
